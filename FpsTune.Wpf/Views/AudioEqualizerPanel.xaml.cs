using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using FpsTune.Wpf.Services;

namespace FpsTune.Wpf.Views;

public partial class AudioEqualizerPanel : UserControl
{
    /// <summary>「输出到」下拉里代表跟随系统默认的哨兵项，不对应任何真实端点。</summary>
    private const string FollowDeviceId = "follow-default";
    private readonly List<Slider> _bands = [];
    // 默认输出由系统策略决定，注册表里没有「谁是默认」的标记，只能按固定节流问一次系统。
    private readonly DispatcherTimer _deviceWatch = new() { Interval = TimeSpan.FromMilliseconds(AudioEqualizerService.PollIntervalMs) };
    private EqualizerEngine? _engine;
    private bool _busy, _syncing, _bandsLoaded, _watching, _loadedTuning;
    private bool _reconcileOutput;
    private int _auditionGeneration;
    private string _auditionMode = "off"; // "off" | "tuned" | "original"
    private CancellationTokenSource? _auditionCts;
    private static readonly (string Name, double[] Gains)[] Presets = [
        (Str.T("Str.EqFlat"), new double[10]), (Str.T("Str.EqFootsteps"), [-4,-3,-2,0,1,2,3,3,1,0]),
        (Str.T("Str.EqVoice"), [-2,-2,-1,0,2,3,3,1,0,-1]), (Str.T("Str.EqBass"), [5,4,3,1,0,0,0,0,0,0]),
        // 参考实现场景预设移植（取自本地研究资料，命名保持中文场景名）
        (Str.T("Str.EqSceneGame"), [0,0,2,2,2,0,-1,-1,2,2]),
        (Str.T("Str.EqSceneMusic"), [0,2,2,1,0,0,0,-1,0,2]),
        (Str.T("Str.EqSceneVoiceRich"), [0,-4,-2,2,4,5,3,3,5,-11]),        (Str.T("Str.EqSceneMovie"), [0,0,2,0,2,2,1,-1,0,2]),
        (Str.T("Str.EqSceneStreaming"), [0,0,0,0,1,1,1,-1,0,2]),
        (Str.T("Str.EqSceneTv"), [0,0,1,0,1,0,1,-1,-1,2]),
        (Str.T("Str.EqSceneVolume"), [0,3,2,2,0,0,1,1,2,2]),
        (Str.T("Str.EqSceneLight"), [0,-1,1,1,-1,-1,-2,-1,-1,1])];
    internal void RevealRestore() => Dispatcher.InvokeAsync(() =>
    {
        if (IsVisible) EqActions.BringIntoView();
    }, System.Windows.Threading.DispatcherPriority.Loaded);

    public AudioEqualizerPanel()
    {
        InitializeComponent();
        foreach (var hz in EqualizerSettings.Frequencies)
        {
            var panel = new StackPanel { Margin = new Thickness(4, 0, 4, 0) };
            var title = new TextBlock { Text = hz >= 1000 ? hz / 1000 + "k" : hz.ToString(), HorizontalAlignment = HorizontalAlignment.Center };
            title.SetResourceReference(StyleProperty, "MutedTextStyle");
            var slider = new Slider { Minimum = -12, Maximum = 12, Value = 0, Orientation = Orientation.Vertical,
                Height = 150, TickFrequency = .5, IsSnapToTickEnabled = true, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0,10,0,8) };
            slider.Style = (Style)FindResource("VerticalEqSlider");
            System.Windows.Automation.AutomationProperties.SetName(slider, hz + Str.T("Str.EqHzGain"));
            var value = new TextBlock { Text = "0 dB", HorizontalAlignment = HorizontalAlignment.Center };
            value.SetResourceReference(StyleProperty, "MutedTextStyle");
            slider.ValueChanged += (_, _) => { value.Text = slider.Value.ToString("0.#") + " dB"; UpdateHeadroom(); if (!_syncing) EqualizerPresetCombo.SelectedIndex = -1; };
            panel.Children.Add(title); panel.Children.Add(slider); panel.Children.Add(value); BandsGrid.Children.Add(panel); _bands.Add(slider);
        }
        EqualizerPresetCombo.ItemsSource = Presets.Select(p => p.Name); EqualizerPresetCombo.SelectedIndex = 0;
        UpdateGameAudioPreview();
        _deviceWatch.Tick += async (_, _) => await WatchDefaultOutputAsync();
        // 只有这一页真的在屏幕上时才轮询默认输出，切走就停，避免后台一直问系统；试听也立刻停止避免漏音。
        Unloaded += (_, _) => { _deviceWatch.Stop(); StopAudition(); };
        IsVisibleChanged += (_, e) =>
        {
            if (e.NewValue is true) { _reconcileOutput = true; _deviceWatch.Start(); }
            else { _deviceWatch.Stop(); StopAudition(); }
        };
        Loaded += async (_, _) => { await RefreshAsync(); if (IsVisible) { _reconcileOutput = true; _deviceWatch.Start(); } };
    }
    private void Preset_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing || _bands.Count != 10 || EqualizerPresetCombo.SelectedIndex < 0) return;
        var gains = Presets[EqualizerPresetCombo.SelectedIndex].Gains;
        _syncing = true;
        try { for (var i = 0; i < _bands.Count; i++) _bands[i].Value = gains[i]; }
        finally { _syncing = false; }
        UpdateHeadroom();
    }
    private void Preamp_Changed(object sender, RoutedPropertyChangedEventArgs<double> e) => UpdateHeadroom();

    /// <summary>当前三个旋钮的取值。设置文件里存的就是它，用来下次回填。</summary>
    private GameAudioTuning ReadTuning()
        => new(WindSlider.Value, StepSlider.Value, TamerSlider.Value);

    private void GameAudio_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        UpdateGameAudioPreview();
        if (_auditionMode == "tuned")
            _ = PlayAuditionAsync(tuned: true, debounceMs: 120);
    }

    private void ResponseCanvas_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateGameAudioPreview();

    /// <summary>
    /// 把旋钮值算成曲线画出来。这里**只预览、不写盘**——真正落到十段滑块是「生成曲线」按钮的事，
    /// 免得用户随手拖一下就把手上调好的曲线覆盖掉。
    /// </summary>
    private void UpdateGameAudioPreview()
    {
        if (ResponseLine is null || WindValueText is null) return;
        var tuning = ReadTuning();
        var result = GameAudioProfile.Compute(tuning);

        WindValueText.Text = tuning.WindNoise.ToString("0") + "%";
        StepValueText.Text = tuning.Footstep.ToString("0") + "%";
        TamerValueText.Text = tuning.ExplosionTamer.ToString("0") + "%";
        GameAudioSummaryText.Text = Str.T("Str.GameAudioSummary",
            result.WindCut, result.FootstepBoost, result.TamerHeadroom);

        var width = ResponseCanvas.ActualWidth;
        var height = ResponseCanvas.ActualHeight;
        // 还没布局出来的时候 ActualWidth/Height 都是 0，画不出东西；等 SizeChanged 再来一次。
        if (width < 2 || height < 2) return;

        var points = new PointCollection(result.Gains.Length);
        for (var i = 0; i < result.Gains.Length; i++)
        {
            // 纵轴固定 -12..+12 dB：换任何曲线都在同一个刻度上，才看得出强弱变化。
            var x = width * i / (result.Gains.Length - 1);
            var y = (12 - result.Gains[i]) / 24 * height;
            points.Add(new Point(x, y));
        }
        ResponseLine.Points = points;

        // 0 dB 参考线，让人一眼看出哪几段是往下压的。
        var zero = height / 2;
        ResponseBaseline.X1 = 0; ResponseBaseline.X2 = width;
        ResponseBaseline.Y1 = zero; ResponseBaseline.Y2 = zero;
    }

    /// <summary>把算出来的曲线写进十段滑块（不起应用，仍要用户点「应用」才写系统）。</summary>
    private void PushCurve(GameAudioResult result)
    {
        _syncing = true;
        try
        {
            for (var i = 0; i < _bands.Count; i++) _bands[i].Value = result.Gains[i];
            PreampSlider.Value = result.Preamp;
            EqualizerPresetCombo.SelectedIndex = -1;
        }
        finally { _syncing = false; }
        UpdateHeadroom();
        UpdateGameAudioPreview();
    }

    private void GameAudioGenerate_Click(object sender, RoutedEventArgs e)
    {
        PushCurve(GameAudioProfile.Compute(ReadTuning()));
        EqStatus.Text = Str.T("Str.GameAudioGenerated");
    }

    private void GameAudioReset_Click(object sender, RoutedEventArgs e)
    {
        // 恢复推荐 = 三个旋钮回零 + 曲线回到推荐起点，两个动作一起做才不会留下「旋钮 60% 但曲线是默认」的错位。
        _syncing = true;
        try { WindSlider.Value = 0; StepSlider.Value = 0; TamerSlider.Value = 0; }
        finally { _syncing = false; }
        PushCurve(GameAudioProfile.Compute(GameAudioTuning.Off));
        EqStatus.Text = Str.T("Str.GameAudioResetDone");
        if (_auditionMode == "tuned")
            _ = PlayAuditionAsync(tuned: true, debounceMs: 60);
    }

    private void AuditionTuned_Click(object sender, RoutedEventArgs e) => _ = PlayAuditionAsync(tuned: true);

    private void AuditionOriginal_Click(object sender, RoutedEventArgs e) => _ = PlayAuditionAsync(tuned: false);

    private void AuditionStop_Click(object sender, RoutedEventArgs e) => StopAudition();

    internal async Task PlayAuditionAsync(bool tuned, int debounceMs = 0)
    {
        var generation = ++_auditionGeneration;
        _auditionCts?.Cancel();
        _auditionCts?.Dispose();
        var cts = new CancellationTokenSource();
        _auditionCts = cts;
        var token = cts.Token;

        _auditionMode = tuned ? "tuned" : "original";
        if (AuditionStopButton is not null) AuditionStopButton.IsEnabled = true;
        if (AuditionStatusText is not null)
            AuditionStatusText.Text = Str.T(tuned ? "Str.AuditionRendering" : "Str.AuditionPlayingOriginal");
        try
        {
            if (debounceMs > 0)
                await Task.Delay(debounceMs, token);
            var result = tuned ? GameAudioProfile.Compute(ReadTuning()) : null;
            var wav = await Task.Run(() => tuned ? AudioPreviewDsp.RenderTunedWav(result!, token) : AudioPreviewDsp.ReferenceWav, token);
            if (token.IsCancellationRequested || generation != _auditionGeneration || _auditionMode == "off") return;
            var ok = AudioPreviewPlayer.PlayLoop(wav);
            if (AuditionStatusText is not null)
                AuditionStatusText.Text = !ok
                    ? Str.T("Str.AuditionPlayFailed")
                    : Str.T(tuned ? "Str.AuditionPlayingTuned" : "Str.AuditionPlayingOriginal");
            if (!ok)
            {
                _auditionMode = "off";
                if (AuditionStopButton is not null) AuditionStopButton.IsEnabled = false;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // 被新一次拖动或停止试听取代，安静退出。
        }
        catch (Exception ex)
        {
            if (generation != _auditionGeneration) return;
            _auditionMode = "off";
            if (AuditionStopButton is not null) AuditionStopButton.IsEnabled = false;
            if (AuditionStatusText is not null) AuditionStatusText.Text = PrivacyScrub.Sanitize(ex.Message);
        }
    }

    internal void StopAudition()
    {
        ++_auditionGeneration;
        _auditionCts?.Cancel();
        _auditionCts?.Dispose();
        _auditionCts = null;
        _auditionMode = "off";
        AudioPreviewPlayer.Stop();
        if (AuditionStopButton is not null) AuditionStopButton.IsEnabled = false;
        if (AuditionStatusText is not null) AuditionStatusText.Text = "";
    }
    private void UpdateHeadroom()
    {
        if (PreampText is null || _bands.Count != 10) return;
        var actual = Math.Min(PreampSlider.Value, -Math.Max(0, _bands.Max(s => s.Value)));
        PreampText.Text = Str.T("Str.EqHeadroom", actual.ToString("0.#"));
    }
    private async Task RefreshAsync()
    {
        if (_busy || _watching) return;
        _busy = true;
        IsEnabled = false;
        try
        {
            var picked = (OutputCombo.SelectedItem as AudioOutput)?.Id;
            var snapshot = await Task.Run(() => (Engine: AudioEqualizerService.FindEngine(), Outputs: AudioEqualizerService.Outputs()));
            _engine = snapshot.Engine;
            var saved = SettingsService.Current.EqualizerDraft ?? AudioEqualizerService.SavedSettings();
            var choices = new List<AudioOutput> { new(FollowDeviceId, Str.T("Str.EqFollowSystemDefault")) };
            choices.AddRange(snapshot.Outputs);
            OutputCombo.ItemsSource = choices;
            var wanted = SettingsService.Current.AudioFollowDefaultOutput ? FollowDeviceId : (picked ?? saved?.DeviceId);
            OutputCombo.SelectedItem = choices.FirstOrDefault(d => AudioEqualizerService.SameDevice(d.Id, wanted));
            if (saved is not null && !_bandsLoaded)
            {
                saved.Validate(); _syncing = true;
                try { for (var i = 0; i < 10; i++) _bands[i].Value = saved.Gains[i]; PreampSlider.Value = saved.Preamp; EnabledCheck.IsChecked = saved.Enabled; EqualizerPresetCombo.SelectedIndex = -1; }
                finally { _syncing = false; }
                _bandsLoaded = true;
            }
            if (!_loadedTuning)
            {
                var tuning = (SettingsService.Current.GameAudioTuningDraft ?? GameAudioTuning.Off).Normalized();
                _syncing = true;
                try { WindSlider.Value = tuning.WindNoise; StepSlider.Value = tuning.Footstep; TamerSlider.Value = tuning.ExplosionTamer; }
                finally { _syncing = false; }
                _loadedTuning = true;
            }
            UpdateGameAudioPreview();
            await UpdateOutputStateAsync();
            // 没有引擎就说没有，不拿「首次使用」含糊过去，更不假装写成功。
            EngineStatus.Text = _engine is null
                ? Str.T("Str.EqEngineMissing")
                : Str.T("Str.EqFound");
            PauseTakeoverCheck.IsChecked = AudioEqualizerService.TakeoverPaused;
            UpdateHeadroom();
        }
        catch (Exception ex) { EqStatus.Text = ex.Message; }
        finally { _busy = false; IsEnabled = true; UpdateButtons(); }
    }
    /// <summary>「均衡器写在 X / 当前输出是 Y」与「跟到 Y」按钮以及只读 APO 体检状态的显示。</summary>
    private async Task UpdateOutputStateAsync()
    {
        var (current, target, audit) = await Task.Run(() => (
            AudioEqualizerService.DefaultOutput(),
            AudioEqualizerService.AppliedTarget(),
            AudioEqualizerService.AuditStatus()));
        DefaultOutputText.Text = current is null ? Str.T("Str.EqNoDefaultOutput") : Str.T("Str.EqDefaultOutput", current.Name);
        var mismatch = target is not null && current is not null && !AudioEqualizerService.SameDevice(target.Id, current.Id);
        MismatchText.Text = mismatch ? Str.T("Str.EqOutputMismatch", target!.Name, current!.Name) : "";
        MismatchText.Visibility = mismatch ? Visibility.Visible : Visibility.Collapsed;
        WrittenToText.Text = target is null || mismatch ? "" : Str.T("Str.EqWrittenTo", target.Name);
        WrittenToText.Visibility = target is not null && !mismatch ? Visibility.Visible : Visibility.Collapsed;
        FollowNowButton.Content = mismatch ? Str.T("Str.EqFollowButton", current!.Name) : "";
        FollowNowButton.Visibility = mismatch ? Visibility.Visible : Visibility.Collapsed;
        if (AuditStatusText is not null) AuditStatusText.Text = audit.Summary;
    }
    private void UpdateButtons()
    {
        var writable = _engine is not null && !_watching && !AudioEqualizerService.TakeoverPaused;
        DeviceSetupButton.IsEnabled = _engine is not null;
        EqApplyButton.IsEnabled = writable;
        EqRestoreButton.IsEnabled = !_watching && AudioEqualizerService.HasBackup;
        PauseTakeoverCheck.IsEnabled = !_watching;
        if (FollowNowButton.Visibility == Visibility.Visible) FollowNowButton.IsEnabled = writable;
    }
    private async Task WatchDefaultOutputAsync()
    {
        if (!IsVisible || _busy || _watching) return;
        _watching = true;
        UpdateButtons();
        try
        {
            var follow = SettingsService.Current.AudioFollowDefaultOutput;
            var reconcile = _reconcileOutput;
            _reconcileOutput = false;
            var result = await Task.Run(() => AudioEqualizerService.MonitorDefaultOutput(follow, reconcile));
            if (result?.Key == "Str.EqFollowBusy") _reconcileOutput = true;
            if (result is { Key: not "Str.EqFollowAlready" }) EqStatus.Text = result.Message;
            await UpdateOutputStateAsync();
        }
        catch (Exception ex) { EqStatus.Text = ex.Message; }
        finally { _watching = false; UpdateButtons(); }
    }
    private async void FollowNow_Click(object sender, RoutedEventArgs e)
    {
        await Run(() => AudioEqualizerService.FollowDefaultOutput().Message);
    }
    private void PauseTakeover_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            AudioEqualizerService.TakeoverPaused = PauseTakeoverCheck.IsChecked == true;
            if (!AudioEqualizerService.TakeoverPaused) _reconcileOutput = true;
            EqStatus.Text = AudioEqualizerService.TakeoverPaused ? Str.T("Str.EqTakeoverPaused") : Str.T("Str.EqTakeoverResumed");
        }
        catch (Exception ex)
        {
            EqStatus.Text = ex.Message;
            PauseTakeoverCheck.IsChecked = AudioEqualizerService.TakeoverPaused;
        }
        UpdateButtons();
    }
    private EqualizerSettings ReadSettings()
    {
        if (OutputCombo.SelectedItem is not AudioOutput output) throw new InvalidOperationException(Str.T("Str.EqChooseOutput"));
        // 跟随系统默认时按「此刻的默认设备」写入；读不到就说读不到，不拿列表第一台顶上。
        var deviceId = output.Id == FollowDeviceId ? AudioEqualizerService.DefaultOutput()?.Id : output.Id;
        if (deviceId is null) throw new InvalidOperationException(Str.T("Str.EqNoDefaultOutput"));
        var settings = new EqualizerSettings(deviceId, _bands.Select(s => s.Value).ToArray(), PreampSlider.Value, EnabledCheck.IsChecked == true);
        settings.Validate(); return settings;
    }
    private void Save_Click(object sender, RoutedEventArgs e)
    {
        var previous = SettingsService.Current.EqualizerDraft;
        var previousTuning = SettingsService.Current.GameAudioTuningDraft;
        // 曲线和三个旋钮是同一次「保存方案」的两半：只存一半会导致下次打开时旋钮显示 0% 但曲线是听声曲线。
        var result = SettingBinder.Persist(
            () => { SettingsService.Current.EqualizerDraft = ReadSettings(); SettingsService.Current.GameAudioTuningDraft = ReadTuning(); },
            () => { SettingsService.Current.EqualizerDraft = previous; SettingsService.Current.GameAudioTuningDraft = previousTuning; });
        EqStatus.Text = result.Message(Str.T("Str.EqSaved"));
    }
    private async void Apply_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _watching) return;
        try
        {
            var settings = ReadSettings();
            var follow = (OutputCombo.SelectedItem as AudioOutput)?.Id == FollowDeviceId;
            await Run(() => { AudioEqualizerService.Apply(settings); return settings.Enabled
                ? Str.T("Str.EqApplied")
                : Str.T("Str.EqBypassed"); }, () =>
            {
                SettingsService.Current.AudioFollowDefaultOutput = follow;
                SettingsService.Current.EqualizerDraft = settings;
                SettingsService.Current.GameAudioTuningDraft = ReadTuning();
                SettingsService.Save(SettingsService.Current);
            });
        }
        catch (Exception ex) { EqStatus.Text = ex.Message; }
    }
    private async void Restore_Click(object sender, RoutedEventArgs e) => await Run(() => AudioEqualizerService.Restore() ? Str.T("Str.EqRestored") : Str.T("Str.EqNoBackup"));
    private async Task Run(Func<string> work, Action? afterSuccess = null)
    {
        if (_busy || _watching) return;
        _busy = true; IsEnabled = false;
        try
        {
            EqStatus.Text = await Task.Run(work);
            afterSuccess?.Invoke();
            await UpdateOutputStateAsync();
        }
        catch (UnauthorizedAccessException) { EqStatus.Text = Str.T("Str.EqPermission"); }
        catch (Exception ex) { EqStatus.Text = ex.Message; }
        finally { _busy = false; IsEnabled = true; UpdateButtons(); }
    }
    private void Install_Click(object sender, RoutedEventArgs e) => ProductLinks.Open("https://sourceforge.net/projects/equalizerapo/");
    private void DeviceSetup_Click(object sender, RoutedEventArgs e)
    {
        try { if (_engine is not null) Process.Start(new ProcessStartInfo(_engine.DeviceTool) { UseShellExecute = true }); }
        catch (Exception ex) { EqStatus.Text = ex.Message; }
    }
    private async void Refresh_Click(object sender, RoutedEventArgs e) => await RefreshAsync();
}
