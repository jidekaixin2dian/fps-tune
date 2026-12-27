using System.IO;
using System.Windows;
using System.Windows.Controls;
using FpsTune.Wpf.Core;
using FpsTune.Wpf.Services;

namespace FpsTune.Wpf.Views;

public partial class GameLibraryView : UserControl
{
    private sealed record GameRow(StateStore.GameProfile Profile, bool Accessible, string ProcessLabel, bool Current)
    {
        public string Name => new GameSwitcherItem(Profile.Name, Profile.Id, Profile.ExePath).DisplayLabel;
        public string CurrentLabel => Current ? Str.T("Str.LibraryCurrent") : "";
    }
    private IReadOnlyList<GameRow> _games = [];
    private RemovedGame? _removed;
    private bool _removedWasCurrent;
    private int _generation;
    private bool _loading, _filtering, _readFailed;
    public GameLibraryView()
    {
        InitializeComponent();
        Loaded += (_, _) => { GameContextService.GameSwitched += ContextChanged; RefreshLibrary(); };
        Unloaded += (_, _) => { CancelRetest(); GameContextService.GameSwitched -= ContextChanged; _generation++; _loading = false; };
    }
    private void ContextChanged() { if (!_loading) RefreshLibrary(); }
    private async void RefreshLibrary(string? selectedId = null, string? resultMessage = null)
    {
        CancelRetest();
        var generation = ++_generation; _loading = true;
        var selected = selectedId ?? (GameList.SelectedItem as GameRow)?.Profile.Id;
        var currentPath = AppState.GamePath;
        DiscoverButton.IsEnabled = AddGameButton.IsEnabled = RefreshButton.IsEnabled = false;
        EmptyStatePanel.IsEnabled = false;
        DetailPanel.IsEnabled = false; StatusText.Text = Str.T("Str.LibraryLoading");
        try
        {
            var rows = await Task.Run(() => GameLibraryService.Read().Select(p =>
            {
                var accessible = File.Exists(p.ExePath);
                var observation = accessible ? AutoPerformanceSessionService.ObserveProcess(p.ExePath) : new GameProcessObservation(null, false);
                var label = Str.T(!accessible ? "Str.LibraryInaccessible" : !observation.Reliable ? "Str.LibraryProcessUnknown"
                    : observation.Run is null ? "Str.LibraryNotRunning" : "Str.LibraryRunning");
                return new GameRow(p, accessible, label, p.ExePath.Equals(currentPath, StringComparison.OrdinalIgnoreCase));
            }).OrderBy(r => r.Name).ToArray());
            if (generation != _generation || !IsLoaded) return;
            _readFailed = false;
            _games = rows; ApplySearch(selected ?? rows.FirstOrDefault(r => r.Current)?.Profile.Id ?? rows.FirstOrDefault()?.Profile.Id);
            StatusText.Text = resultMessage ?? Str.T("Str.LibraryCount", rows.Length);
        }
        catch (Exception ex)
        {
            if (generation == _generation)
            {
                _readFailed = true;
                _games = []; GameList.ItemsSource = null;
                EmptyText.Text = StatusText.Text = PrivacyScrub.Sanitize(ex.Message); EmptyText.Visibility = Visibility.Visible;
            }
        }
        finally
        {
            if (generation == _generation)
            {
                _loading = false;
                EmptyStatePanel.IsEnabled = RefreshButton.IsEnabled = true;
                DiscoverButton.IsEnabled = AddGameButton.IsEnabled = SearchBox.IsEnabled = !_readFailed;
                ShowGame();
            }
        }
    }
    private void ClearSearch_Click(object sender, RoutedEventArgs e) => SearchBox.Clear();
    private void Search_Changed(object sender, TextChangedEventArgs e)
    { if (GameList is not null) ApplySearch((GameList.SelectedItem as GameRow)?.Profile.Id); }
    private void ApplySearch(string? selected)
    {
        var q = SearchBox.Text.Trim();
        var rows = _games.Where(g => g.Name.Contains(q, StringComparison.OrdinalIgnoreCase) || g.Profile.ExePath.Contains(q, StringComparison.OrdinalIgnoreCase)).ToArray();
        var previous = GameList.SelectedItem;
        _filtering = true;
        try
        {
            GameList.ItemsSource = rows;
            GameList.SelectedItem = rows.FirstOrDefault(r => r.Profile.Id == selected) ?? rows.FirstOrDefault();
        }
        finally { _filtering = false; }
        if (!_loading && !ReferenceEquals(previous, GameList.SelectedItem)) ShowGame();
        EmptyText.Visibility = rows.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyText.Text = Str.T(_games.Count == 0 ? "Str.LibraryEmpty" : "Str.LibraryNoMatch");
    }
    private void Game_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_filtering && !_loading) ShowGame();
    }
    private void ShowGame()
    {
        CancelRetest();
        var row = GameList.SelectedItem as GameRow;
        DetailPanel.IsEnabled = row is not null && !_loading;
        if (EmptyStatePanel is not null && DetailScroll is not null)
        {
            var showEmpty = row is null && _games.Count == 0 && !_loading && !_readFailed;
            LoadFailure.Visibility = _readFailed && !_loading ? Visibility.Visible : Visibility.Collapsed;
            LibraryRail.Visibility = LibraryActions.Visibility = showEmpty ? Visibility.Collapsed : Visibility.Visible;
            EmptyStatePanel.Visibility = showEmpty ? Visibility.Visible : Visibility.Collapsed;
            NoMatchPanel.Visibility = row is null && _games.Count > 0 && !_loading ? Visibility.Visible : Visibility.Collapsed;
            DetailScroll.Visibility = row is null ? Visibility.Collapsed : Visibility.Visible;
        }
        if (row is null) { GameNameText.Text = GamePathText.Text = ProcessText.Text = PlanText.Text = RecordingText.Text = NameBox.Text = ""; return; }
        TuningButton.Visibility = GameTuning.Identify(row.Profile.ExePath) is not null ? Visibility.Visible : Visibility.Collapsed;
        TuningButton.IsEnabled = row.Accessible;
        GameNameText.Text = row.Name; GamePathText.Text = row.Profile.ExePath; ProcessText.Text = row.ProcessLabel; NameBox.Text = row.Profile.Name;
        SelectGameButton.IsEnabled = DetectGameButton.IsEnabled = PlanButton.IsEnabled = RecordButton.IsEnabled = DisplayButton.IsEnabled = row.Accessible;
        try { PlanText.Text = PreparationPlanStore.Describe(PreparationPlanStore.Resolve(row.Profile.ExePath)); }
        catch (Exception ex) { PlanText.Text = PrivacyScrub.Sanitize(ex.Message); }
        try
        {
            var template = SessionTemplateStore.Load(row.Profile.ExePath);
            RecordingText.Text = template is null ? Str.T("Str.SessionTemplateMissing") : Str.T("Str.LibraryRecording", SessionConditionRules.Describe(template));
        }
        catch (Exception ex) { RecordingText.Text = PrivacyScrub.Sanitize(ex.Message); }
        RefreshGainArchive(row);
    }

    /// <summary>收益档案卡（0.5.0 M3）：这个游戏的对照次数、最佳确认收益与增益趋势。</summary>
    private void RefreshGainArchive(GameRow? row)
    {
        CancelRetest();
        VersionPanel.Visibility = Visibility.Collapsed;
        GainHintText.Text = "";
        GainChart.Children.Clear();
        if (row is null) { GainSummaryText.Text = ""; return; }
        try
        {
            var gameId = Path.GetFileNameWithoutExtension(row.Profile.ExePath);
            var archive = GainArchiveService.Load();
            var entries = archive.Entries
                .Where(e => string.Equals(e.GameId, gameId, StringComparison.OrdinalIgnoreCase))
                .OrderBy(e => e.At).ToList();
            if (entries.Count == 0)
            {
                GainSummaryText.Text = Str.T("Str.GainArchiveEmpty");
                return;
            }
            var (best, latest, count) = GainArchiveService.Summary(archive, gameId);
            GainSummaryText.Text = Str.T(entries.Any(e => e.AcrossReboot) ? "Str.GainArchiveMeasured" : "Str.GainArchiveSummary", count,
                best?.AvgDiffPct is { } diff ? diff.ToString("+0.#;-0.#;0") + "%" : "—",
                latest!.At.ToLocalTime().ToString("MM-dd HH:mm"));
            if (latest.AcrossReboot) GainSummaryText.Text += " · " + Str.T("Str.RebootComparisonTitle");
            // 增益趋势：最近 20 次对照的平均帧率变化（%），正负都画。
            MiniChart.Draw(GainChart,
                entries.Where(e => e.AvgDiffPct is { }).TakeLast(20).Select(e => e.AvgDiffPct!.Value).ToList(),
                "AccentBrush", 20);
            // 指纹提示：该游戏的全部结论都来自别的机器/显卡环境时如实说明，只作参考。
            var fingerprint = GainArchiveService.CurrentFingerprint();
            var baseline = GainBaseline.Select(entries, GainArchiveService.CurrentMachineKey(),
                ConsoleDashboardData.GameKey(row.Profile.ExePath), fingerprint);
            if (baseline is not null) ShowVersions(baseline, row);
            else if (entries.All(e => !string.Equals(e.MachineFingerprint, fingerprint, StringComparison.Ordinal)))
                GainHintText.Text = Str.T("Str.GainArchiveForeign");
        }
        catch (Exception ex) { GainSummaryText.Text = PrivacyScrub.Sanitize(ex.Message); }
    }

    private void GainExport_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = Str.T("Str.GainArchiveExport"),
            Filter = "JSON|*.json",
            FileName = $"FpsTune-GainArchive-{DateTime.Now:yyyyMMdd}.json",
        };
        if (dialog.ShowDialog() != true) return;
        try
        {
            var count = GainArchiveService.Export(dialog.FileName);
            StatusText.Text = Str.T("Str.GainArchiveExported", count);
        }
        catch (Exception ex) { StatusText.Text = PrivacyScrub.Sanitize(ex.Message); }
    }

    private void GainImport_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Title = Str.T("Str.GainArchiveImport"), Filter = "JSON|*.json" };
        if (dialog.ShowDialog() != true) return;
        try
        {
            // 先预演：告诉用户会新增几条、跳过几条重复，确认后才写入。
            var preview = GainArchiveService.PreviewImport(dialog.FileName);
            if (!preview.Ok) { StatusText.Text = preview.Error; return; }
            var confirmed = DialogService.Confirm(Str.T("Str.GainArchiveImport"),
                Str.T("Str.GainArchivePreview", preview.NewCount, preview.DuplicateCount), danger: false);
            if (!confirmed) return;
            var result = GainArchiveService.Import(dialog.FileName);
            StatusText.Text = result.Ok
                ? Str.T("Str.GainArchiveImported", result.NewCount)
                : result.Error;
            RefreshGainArchive(GameList.SelectedItem as GameRow);
        }
        catch (Exception ex) { StatusText.Text = PrivacyScrub.Sanitize(ex.Message); }
    }
    private bool CanEdit()
    {
        if (!_loading && !GameContextService.IsBusy && !App.SessionService.IsRunning) return true;
        StatusText.Text = Str.T("Str.LibraryBusy"); return false;
    }
    private bool SelectTarget()
    {
        if (GameList.SelectedItem is not GameRow row || _loading) return false;
        if (!row.Profile.ExePath.Equals(AppState.GamePath, StringComparison.OrdinalIgnoreCase) && !CanEdit()) return false;
        if (GamePreparationService.IsRunning) { StatusText.Text = Str.T("Str.LibraryBusy"); return false; }
        if (!File.Exists(row.Profile.ExePath)) { StatusText.Text = Str.T("Str.LibraryInaccessible"); return false; }
        if (!GameContextService.SwitchTo(row.Profile.ExePath)) { StatusText.Text = Str.T("Str.LibraryBusy"); return false; }
        return true;
    }
    private void Select_Click(object sender, RoutedEventArgs e) { if (SelectTarget()) RefreshLibrary(); }
    private void Route_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string route } || Window.GetWindow(this) is not MainWindow main) return;
        if (SelectTarget()) main.NavigateTo(route);
    }
    private void AutoRecord_Click(object sender, RoutedEventArgs e)
    { if (!_loading && GameList.SelectedItem is GameRow row && Window.GetWindow(this) is MainWindow main) main.OpenRecordingOptions(row.Profile.ExePath); }
    private void Tuning_Click(object sender, RoutedEventArgs e) => OpenSelectedTuning();
    internal bool OpenSelectedTuning()
    {
        if (_loading || GameList.SelectedItem is not GameRow row || Window.GetWindow(this) is not MainWindow main ||
            GameTuning.Identify(row.Profile.ExePath) is null) return false;
        var path = row.Profile.ExePath;
        if (!CanEdit() || !SelectTarget()) return true;
        if (string.Equals(AppState.GamePath, path, StringComparison.OrdinalIgnoreCase)) main.OpenGameTuning(path);
        else StatusText.Text = Str.T("Str.PlanGameChanged");
        return true;
    }
    private void PreparationHistory_Click(object sender, RoutedEventArgs e)
    {
        if (_loading || GameList.SelectedItem is not GameRow row) return;
        var dialog = new PreparationHistoryWindow(row.Profile.ExePath) { Owner = Window.GetWindow(this) };
        DialogService.PrepareWindowForTest?.Invoke(dialog); dialog.ShowDialog();
    }
    private async void Plan_Click(object sender, RoutedEventArgs e)
    {
        if (!CanEdit() || !SelectTarget()) return;
        if (Window.GetWindow(this) is MainWindow main) await main.OpenPreparationSettingsAsync();
    }
    private void Rename_Click(object sender, RoutedEventArgs e)
    {
        if (!CanEdit() || GameList.SelectedItem is not GameRow row) return;
        try { GameLibraryService.Rename(row.Profile, NameBox.Text); GameContextService.NotifyLibraryChanged(); RefreshLibrary(row.Profile.Id); }
        catch (Exception ex) { StatusText.Text = PrivacyScrub.Sanitize(ex.Message); }
    }
    private void Remove_Click(object sender, RoutedEventArgs e)
    {
        if (!CanEdit() || GameList.SelectedItem is not GameRow row) return;
        var path = row.Profile.ExePath; var settings = SettingsService.Current;
        if (settings.AutoRecordGames.Contains(path, StringComparer.OrdinalIgnoreCase)
            || settings.AutoProfileBindings.Any(b => b.Enabled && b.ExePath.Equals(path, StringComparison.OrdinalIgnoreCase)))
        { StatusText.Text = Str.T("Str.LibraryLinkedAutomation"); return; }
        if (!DialogService.Confirm(Str.T("Str.LibraryRemove"), Str.T("Str.LibraryRemoveConfirm", row.Name), danger: true)) return;
        if (!CanEdit()) return;
        try
        {
            _removed = GameLibraryService.Remove(row.Profile); _removedWasCurrent = row.Current; UndoRemoveButton.IsEnabled = true;
            GameContextService.NotifyLibraryChanged(); RefreshLibrary();
        }
        catch (Exception ex) { StatusText.Text = PrivacyScrub.Sanitize(ex.Message); }
    }
    private void UndoRemove_Click(object sender, RoutedEventArgs e)
    {
        if (!CanEdit() || _removed is not { } removed) return;
        try
        {
            GameLibraryService.UndoRemove(removed); _removed = null; UndoRemoveButton.IsEnabled = false;
            if (_removedWasCurrent && AppState.GamePath is null && File.Exists(removed.Profile.ExePath)) GameContextService.SwitchTo(removed.Profile.ExePath);
            GameContextService.NotifyLibraryChanged(); RefreshLibrary(removed.Profile.Id);
        }
        catch (Exception ex) { StatusText.Text = PrivacyScrub.Sanitize(ex.Message); }
    }
    private void Add_Click(object sender, RoutedEventArgs e)
    {
        if (!CanEdit()) return;
        try { var game = GameContextService.PickAndAddGame(Window.GetWindow(this)); if (game is not null) { GameContextService.NotifyLibraryChanged(); RefreshLibrary(game.Id); } }
        catch (Exception ex) { StatusText.Text = PrivacyScrub.Sanitize(ex.Message); }
    }
    private async void Discover_Click(object sender, RoutedEventArgs e)
    {
        if (!CanEdit()) return;
        var generation = ++_generation; _loading = true; EmptyStatePanel.IsEnabled = false; DiscoverButton.IsEnabled = AddGameButton.IsEnabled = RefreshButton.IsEnabled = false;
        string? message = null; var added = 0;
        try
        {
            var candidates = await Task.Run(() => GamePathService.DetectAll(refresh: true).ToArray());
            if (generation != _generation || !IsLoaded) return;
            foreach (var game in candidates.Where(c => File.Exists(c.ExePath)))
            {
                var known = StateStore.FindGameByPath(game.ExePath) is not null;
                StateStore.AddGame(game.ExePath); if (!known) added++;
            }
            message = Str.T("Str.LibraryDiscovered", added);
            GameContextService.NotifyLibraryChanged();
        }
        catch (Exception ex) { message = Str.T("Str.LibraryDiscoverFailed", added, PrivacyScrub.Sanitize(ex.Message)); }
        finally
        {
            if (generation == _generation)
            { _loading = false; EmptyStatePanel.IsEnabled = true; DiscoverButton.IsEnabled = AddGameButton.IsEnabled = RefreshButton.IsEnabled = true; RefreshLibrary(resultMessage: message); }
        }
    }
    private void Refresh_Click(object sender, RoutedEventArgs e) => RefreshLibrary();
}
