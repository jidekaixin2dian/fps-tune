using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using FpsTune.Wpf.Core;
using FpsTune.Wpf.Services;

namespace FpsTune.Wpf.Views;

public partial class GameTuningView : UserControl
{
    private sealed record Source(string Path, string Label) { public override string ToString() => Label; }
    private readonly string _gamePath;
    private readonly CompetitiveGame _game;
    private readonly GameTuningCapabilities _caps;
    private readonly IReadOnlyList<string>? _candidates;
    private GameVideoConfig? _config;
    private bool _closed;
    internal string GamePath => _gamePath;
    internal string? CheckedPlan => _checks?.Cpu?.PlanGuid;
    internal event Action? ChangeTarget;
    internal event Action<SessionConditions>? RecordingRequested;
    internal bool IsBusy => DriverSettings.IsBusy || _adviceCapture is not null || FrameFixPanel.IsChanging || LatencyPanel.IsBusy;
    private int _checkGeneration, _loadGeneration;
    private TuningSystemChecks? _checks;
    private bool _showDpc;
    internal void ShowBusy() => StatusText.Text = Str.T("Str.TuneBusyNotice");
    private int _configGeneration;
    private bool _bindingSources;
    internal SessionConditions? Recording { get; private set; }
    internal Action<string> CopyText = Clipboard.SetText;
    public GameTuningView(string gamePath) : this(gamePath, null) { }
    internal GameTuningView(string gamePath, IReadOnlyList<string>? candidates)
    {
        _gamePath = gamePath; _game = GameTuning.Identify(gamePath) ?? throw new ArgumentException(Str.T("Str.TuningUnsupported"));
        _caps = GameTuning.CapabilitiesFor(gamePath, _game);
        _candidates = candidates; InitializeComponent();
        var delta = _game == CompetitiveGame.DeltaForce;
        var val = _game == CompetitiveGame.Valorant;
        var name = GameContextService.DisplayNameFor(gamePath);
        if (val && name.Equals("VALORANT", StringComparison.OrdinalIgnoreCase))
            name = Str.T("Str.TuneValName");
        GameTitle.Text = Str.T("Str.TuneGameHeader", name);
        GameTitle.ToolTip = gamePath;
        GameGuide.Text = delta ? Str.T("Str.TuneDeltaGuide")
            : val ? Str.T("Str.TuneValGuide")
            : GameTuning.Guide(gamePath);
        SceneText.Text = Str.T("Str.TuningSceneHint", GameTuning.Scene(gamePath));
        BenchIntro.Text = Str.T("Str.TuneBenchGuide", GameTuning.Scene(gamePath));
        Cs2Tab.Visibility = _caps.SupportsConsoleCommands ? Visibility.Visible : Visibility.Collapsed;
        DeltaDlssCard.Visibility = PreparationButton.Visibility = _caps.SupportsDlssCard ? Visibility.Visible : Visibility.Collapsed;
        FrameFixTab.Visibility = _caps.SupportsCacheRepair ? Visibility.Visible : Visibility.Collapsed;
        CpuTab.Visibility = _caps.SupportsCpuChecks ? Visibility.Visible : Visibility.Collapsed;
        AdviceTab.Visibility = SystemTab.Visibility = ExtrasTab.Visibility = HasAdvice ? Visibility.Visible : Visibility.Collapsed;
        SpecialButton.Content = Str.T(_caps.SupportsCpuChecks ? "Str.TuneCpuTab"
            : _caps.SupportsCacheRepair ? "Str.TuneCacheTab"
            : _caps.SupportsConsoleCommands ? "Str.TuningCs2Tab" : "Str.TuningConfigTab");
        FilterText.Text = Str.T(val ? "Str.TuneValVisual" : delta ? "Str.TuneDeltaVisual" : "Str.TuneGenericVisual");
        AudioText.Text = Str.T(val ? "Str.TuneValAudio" : delta ? "Str.TuneDeltaAudio" : "Str.TuneGenericAudio");
        BenchmarkCard.Visibility = _caps.SupportsBenchmark ? Visibility.Visible : Visibility.Collapsed;
        DriverSettings.BusyChanged += UpdateBusy;
        FrameFixPanel.BusyChanged += UpdateBusy;
        LatencyPanel.BusyChanged += UpdateBusy;
        LatencyPanel.CanStart = CanAct;
        OpenSection(null);
        UpdateCommand();
        Loaded += OnLoaded;
        Unloaded += (_, _) => Deactivate();
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        _closed = false;
        var generation = ++_loadGeneration;
        if (FrameFixTab.IsChecked == true) FrameFixPanel.Reload(_gamePath);
        if (_showDpc) FocusDpc();
        if (HasAdvice)
        {
            AdviceCaptureButton.IsEnabled = false;
            _ = RefreshChecksAsync();
        }
        if (SourceBox.SelectedItem is Source) await LoadSourceAsync();
        else await DiscoverAsync();
        if (!Current(generation)) return;
        if (HasAdvice && _config is null) await ReadAdviceAsync();
    }

    private bool Current(int generation) => !_closed && generation == _loadGeneration &&
        string.Equals(AppState.GamePath, _gamePath, StringComparison.OrdinalIgnoreCase);

    internal void Deactivate()
    {
        _closed = true;
        ++_configGeneration; ++_adviceGeneration; ++_checkGeneration; ++_loadGeneration;
        _adviceCapture?.Cancel();
        _adviceReader?.Cancel();
        _adviceRead = false;
    }

    internal void OpenSection(string? section)
    {
        _showDpc = section == "dpc";
        var tab = section switch
        {
            "config" => ConfigTab, "cache" when FrameFixTab.Visibility == Visibility.Visible => FrameFixTab,
            "cpu" or "dpc" when _game == CompetitiveGame.Valorant => CpuTab,
            "bench" => BenchTab, _ => HasAdvice ? AdviceTab : ConfigTab
        };
        if (tab.IsChecked == true && IsLoaded) ShowSection();
        else tab.IsChecked = true;
        Dispatcher.InvokeAsync(() =>
        {
            if (_closed || !IsVisible) return;
            tab.Focus();
            if (_showDpc) FocusDpc();
        }, DispatcherPriority.Loaded);
    }

    private void FocusDpc()
    {
        _showDpc = false;
        Dispatcher.InvokeAsync(() => { if (LatencyPanel.IsVisible) LatencyPanel.BringIntoView(); }, DispatcherPriority.Loaded);
    }

    private void UpdateBusy()
    {
        SwitchButton.IsEnabled = SectionRail.IsEnabled = !IsBusy;
        if (!IsBusy && StatusText.Text == Str.T("Str.TuneBusyNotice")) StatusText.Text = "";
    }

    private async Task DiscoverAsync()
    {
        var generation = _loadGeneration;
        try
        {
            var paths = _candidates ?? await Task.Run(() => GameVideoConfig.Discover(_gamePath, _game));
            if (!Current(generation)) return;
            _bindingSources = true;
            try
            {
                SourceBox.ItemsSource = paths.Select((p, i) => new Source(p, Str.T("Str.TuneFileSource", i + 1,
                    Path.GetFileName(p), File.GetLastWriteTime(p)))).ToArray();
                SourceBox.SelectedIndex = paths.Count == 1 ? 0 : -1;
            }
            finally { _bindingSources = false; }
            ConfigStatus.Text = Str.T(paths.Count == 0 ? _game switch
            {
                CompetitiveGame.Valorant => "Str.TuneNoValConfig",
                CompetitiveGame.Cs2 or CompetitiveGame.Csgo => "Str.TuneNoCsConfig",
                _ => "Str.TuneNoDeltaConfig"
            } : paths.Count > 1 ? "Str.TuningSelectAccount" : "Str.TuningReading");
            if (paths.Count == 1) await LoadSourceAsync();
            RefreshAdviceSettings();
        }
        catch (Exception ex) { if (Current(generation)) ConfigStatus.Text = OperationDiagnostics.Scrub(ex.Message); }
    }
    private async void Source_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_bindingSources) await LoadSourceAsync();
    }
    private async Task LoadSourceAsync()
    {
        var generation = ++_configGeneration;
        var lastSource = _config?.Path;
        _config = null;
        _adviceReader?.Cancel();
        ++_adviceGeneration;
        _adviceRead = false;
        AdviceCaptureButton.IsEnabled = false;
        if (!string.Equals(lastSource, (SourceBox.SelectedItem as Source)?.Path, StringComparison.OrdinalIgnoreCase))
        {
            _adviceResult = _previousAdvice = null;
            RouteConfirmed.IsChecked = false;
            FrameGenerationBox.SelectedIndex = 0;
        }
        StatusText.Text = "";
        SaveBaselineButton.IsEnabled = PrepareRecordButton.IsEnabled = false; ConfigRows.ItemsSource = null;
        SourcePathText.Text = BaselineStatus.Text = "";
        SourcePathText.ToolTip = null;
        RefreshAdviceSettings();
        if (SourceBox.SelectedItem is not Source source)
        {
            AdviceCaptureButton.IsEnabled = !IsBusy;
            return;
        }
        ConfigStatus.Text = Str.T("Str.TuningReading");
        try
        {
            var config = await Task.Run(() => GameVideoConfig.Read(source.Path, _game));
            if (_closed || generation != _configGeneration || !string.Equals(_gamePath, AppState.GamePath, StringComparison.OrdinalIgnoreCase)) return;
            _config = config; SourcePathText.Text = config.Path; SourcePathText.ToolTip = config.Path;
            ConfigStatus.Text = Str.T("Str.TuningConfigTime", config.LastWrite);
            PrepareRecordButton.IsEnabled = true; ShowComparison();
            RefreshAdviceSettings();
            if (HasAdvice) await ReadAdviceAsync();
        }
        catch (Exception ex)
        {
            if (generation != _configGeneration || _closed) return;
            ConfigStatus.Text = PrivacyScrub.Sanitize(ex.Message);
            _adviceResult = _previousAdvice = null;
            RefreshAdviceSettings();
            AdviceCaptureButton.IsEnabled = !IsBusy;
        }
    }
    private void ShowComparison()
    {
        if (_config is not { } config) return;
        GameConfigBaseline? baseline = null; string? baselineError = null;
        try { baseline = GameConfigBaselines.Load(_gamePath, config.Path); }
        catch (Exception ex) { baselineError = PrivacyScrub.Sanitize(ex.Message); }
        var changed = 0;
        ConfigRows.ItemsSource = GameVideoConfig.FieldsFor(_game).Select(key =>
        {
            var difference = baseline is not null && baseline.Values.GetValueOrDefault(key) != config.Values.GetValueOrDefault(key);
            if (difference) changed++;
            return new { Label = GameVideoConfig.Label(key), Before = baseline is null ? "—" : GameVideoConfig.DisplayValue(key, baseline.Values.GetValueOrDefault(key)),
                After = config.DisplayValue(key), Changed = difference, Hint = GameTuningChecks.Explain(key, _game, config) };
        }).ToArray();
        BaselineStatus.Text = baselineError ?? (baseline is null ? Str.T("Str.TuningNoBaseline") : Str.T("Str.TuningBaselineTime", baseline.SavedAt.ToLocalTime(), changed));
        SaveBaselineButton.IsEnabled = baselineError is null;
    }
    private GameVideoConfig FreshConfig()
    {
        if (_config is null) throw new InvalidOperationException(Str.T("Str.TuningSelectAccount"));
        return _config.Fresh(_game);
    }
    private void SaveBaseline_Click(object sender, RoutedEventArgs e)
    {
        if (!CanAct()) return;
        try { GameConfigBaselines.Save(_gamePath, _config ?? throw new InvalidOperationException(Str.T("Str.TuningSelectAccount"))); ShowComparison(); StatusText.Text = Str.T("Str.TuningBaselineSaved"); }
        catch (Exception ex) { StatusText.Text = PrivacyScrub.Sanitize(ex.Message); }
    }
    private async void Reload_Click(object sender, RoutedEventArgs e)
    {
        if (IsBusy) return;
        if (SourceBox.SelectedItem is not null) await LoadSourceAsync();
        else
        {
            await DiscoverAsync();
            if (HasAdvice && _config is null) await ReadAdviceAsync();
        }
    }
    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        if (IsBusy) return;
        var picker = new Microsoft.Win32.OpenFileDialog
        {
            Title = Str.T("Str.TuningChooseFile"),
            Filter = _game switch
            {
                CompetitiveGame.Cs2 => "CS2|cs2_video.txt",
                CompetitiveGame.Csgo => "CS:GO|csgo_video.txt",
                CompetitiveGame.Valorant => Str.T("Str.TuneConfigFilter"),
                _ => "GameUserSettings|GameUserSettings.ini",
            },
        };
        if (picker.ShowDialog(Window.GetWindow(this)) != true || _closed || !CanAct()) return;
        if (!GameVideoConfig.ValidFileName(picker.FileName, _game))
        {
            StatusText.Text = Str.T("Str.TuningConfigUnreadable");
            return;
        }
        SourceBox.ItemsSource = new[] { new Source(picker.FileName, Path.GetFileName(picker.FileName)) }; SourceBox.SelectedIndex = 0;
    }
    private void PrepareRecord_Click(object sender, RoutedEventArgs e)
    {
        if (!CanAct()) return;
        try
        {
            var seconds = int.Parse((string)((ComboBoxItem)DurationBox.SelectedItem).Tag, CultureInfo.InvariantCulture);
            Recording = GameTuning.RecordingConditions(FreshConfig(), _game, seconds, _gamePath);
            if (Window.GetWindow(this) is MainWindow main) main.FromTuning(_gamePath, "session", conditions: Recording);
            else RecordingRequested?.Invoke(Recording);
        }
        catch (Exception ex) { StatusText.Text = PrivacyScrub.Sanitize(ex.Message); }
    }
    private bool CanAct()
    {
        if (_closed || !string.Equals(_gamePath, AppState.GamePath, StringComparison.OrdinalIgnoreCase)) { StatusText.Text = Str.T("Str.PlanGameChanged"); return false; }
        if (IsBusy || GameContextService.IsBusy || App.SessionService.IsRunning || App.SessionService.IsStopping)
        { StatusText.Text = Str.T("Str.TuningBusy"); return false; }
        return true;
    }
    internal Task ChangeDriverAsync(bool restore) => DriverSettings.ChangeDriverAsync(restore);
    private void Tab_Changed(object sender, RoutedEventArgs e)
    {
        if (FrameFixPanel is null) return;
        ShowSection();
        if (!IsLoaded) return;
        if (AdviceTab.IsChecked == true || BenchTab.IsChecked == true) _ = ReadAdviceAsync();
        if (CpuTab.IsChecked == true || SystemTab.IsChecked == true || AdviceTab.IsChecked == true) _ = RefreshChecksAsync();
    }

    private void ShowSection()
    {
        foreach (var (tab, panel) in new (RadioButton, FrameworkElement)[]
        {
            (ConfigTab, ConfigPanel), (AdviceTab, AdvicePanel), (DriverTab, DriverPanel),
            (Cs2Tab, CommandPanel), (FrameFixTab, FrameFixPanel), (BenchTab, BenchPanel),
            (CpuTab, CpuPanel), (SystemTab, SystemPanel), (ExtrasTab, ExtrasPanel)
        }) panel.Visibility = tab.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        if (FrameFixTab.IsChecked == true && IsLoaded) FrameFixPanel.Reload(_gamePath);
        ContentScroll.ScrollToHome();
    }

    private void Switch_Click(object sender, RoutedEventArgs e)
    {
        if (CanAct()) ChangeTarget?.Invoke();
    }
    private void Special_Click(object sender, RoutedEventArgs e)
    {
        if (_caps.SupportsCpuChecks) CpuTab.IsChecked = true;
        else if (_caps.SupportsCacheRepair) FrameFixTab.IsChecked = true;
        else if (_caps.SupportsConsoleCommands) Cs2Tab.IsChecked = true;
        else ConfigTab.IsChecked = true;
    }
    private void System_Click(object sender, RoutedEventArgs e) => SystemTab.IsChecked = true;
    private void Config_Click(object sender, RoutedEventArgs e) => ConfigTab.IsChecked = true;
    private void Bench_Click(object sender, RoutedEventArgs e) => BenchTab.IsChecked = true;
    private void ToPage(string route, string? target = null)
    {
        if (CanAct() && Window.GetWindow(this) is MainWindow main) main.FromTuning(_gamePath, route, target);
    }
    private void Prepare_Click(object sender, RoutedEventArgs e) => ToPage("home");
    private void Review_Click(object sender, RoutedEventArgs e) => ToPage("opt", (string)((Button)sender).Tag);
    private void Backup_Click(object sender, RoutedEventArgs e) => ToPage("backup", (string)((Button)sender).Tag);
    private void Extras_Click(object sender, RoutedEventArgs e) => ToPage((string)((Button)sender).Tag);
    private void ExtrasRestore_Click(object sender, RoutedEventArgs e) => ToPage((string)((Button)sender).Tag, "restore");
    private async void RefreshTuning_Click(object sender, RoutedEventArgs e) => await RefreshChecksAsync();

    private async Task RefreshChecksAsync()
    {
        var generation = ++_checkGeneration;
        SettingsNote.Text = Str.T("Str.TuningReading");
        RefreshTuningButton.IsEnabled = false;
        try
        {
            var (checks, pending) = await Task.Run(() =>
            {
                var result = GameTuningChecks.Read(_gamePath, _game);
                var pending = BackupService.EnumeratePendingRecords().Select(p => p.Record)
                    .Where(r => ChangeAudit.ForTuning(r, _gamePath, result.Cpu?.PlanGuid))
                    .Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
                return (result, pending);
            });
            if (_closed || generation != _checkGeneration ||
                !string.Equals(_gamePath, AppState.GamePath, StringComparison.OrdinalIgnoreCase)) return;
            _checks = checks;
            if (checks.Cpu is { } cpu)
            {
                CpuPower.Text = cpu.PowerSummary;
                CpuLimit.Text = cpu.FrequencySummary;
                CpuLayout.Text = cpu.HybridSummary;
                SecureState.Text = cpu.SecureBootSummary;
            }
            var items = checks.Items.ToList();
            foreach (var id in new[] { "cpu-max-ac", "cpu-freq-unlock", "cpu-pcore-sched" })
                if (checks.Cpu is not null && pending.Contains(id) && items.All(i => i.Id != id))
                    items.Add(new(id, OptimizationCatalog.Items.First(x => x.Id == id).DisplayName, Str.T("Str.TuneExistingBackup"), true));
            SystemRows.ItemsSource = items.Select(i => new
            {
                i.Title, i.Detail, i.Id, CanReview = !i.Ready,
                Action = Str.T(i.Ready ? "Str.TuneNoChange" : "Str.TuneReview"),
                HasBackup = pending.Contains(i.Id),
                RestoreLabel = Str.T(pending.Contains(i.Id) ? "Str.TuneReviewBackup" : "Str.TuneNoCopy")
            }).ToArray();
            SettingsNote.Text = "";
            RenderAdvice();
        }
        catch (Exception ex)
        {
            if (_closed || generation != _checkGeneration ||
                !string.Equals(_gamePath, AppState.GamePath, StringComparison.OrdinalIgnoreCase)) return;
            SettingsNote.Text = OperationDiagnostics.Scrub(ex.Message);
        }
        finally { if (generation == _checkGeneration) RefreshTuningButton.IsEnabled = true; }
    }

    private void Command_Changed(object sender, TextChangedEventArgs e) { if (CommandPreview is not null) UpdateCommand(); }
    private void UpdateCommand()
    {
        try { CommandPreview.Text = GameTuning.Cs2Commands(Cs2Foreground.Text, Cs2Menu.Text); CopyCommandButton.IsEnabled = true; CommandStatus.Text = ""; }
        catch (Exception ex) { CommandPreview.Text = ""; CopyCommandButton.IsEnabled = false; CommandStatus.Text = ex.Message; }
    }
    private void CopyCommand_Click(object sender, RoutedEventArgs e)
    {
        try { var text = GameTuning.Cs2Commands(Cs2Foreground.Text, Cs2Menu.Text); CopyText(text); CommandStatus.Text = Str.T("Str.TuningCommandCopied"); }
        catch (Exception ex) { CommandStatus.Text = PrivacyScrub.Sanitize(ex.Message); }
    }
    private void Display_Click(object sender, RoutedEventArgs e) => ToPage("display");
    private void BootHelp_Click(object sender, RoutedEventArgs e) => ProductLinks.Open(GameTuningChecks.Help);
    private void Official_Click(object sender, RoutedEventArgs e) => ProductLinks.Open(GameTuning.Source(_gamePath));
}
