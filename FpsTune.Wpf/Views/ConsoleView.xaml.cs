using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.IO;
using FpsTune.Wpf.Core;
using FpsTune.Wpf.Services;

namespace FpsTune.Wpf.Views;

public partial class ConsoleView : UserControl
{
    private MetricsSampler? _sampler;
    private Window? _owner;
    private bool _refreshing;
    private bool _locating;
    private bool _quickCleaningMemory;
    private readonly MemoryCleanupService _quickMemory;
    private readonly BackgroundMemoryService _quickBackground;
    private string? _lastPreparationGame;
    private string? _dashboardGame;
    private CancellationTokenSource? _dashboardLoad;
    private ConsoleDashboardComparison? _comparison;
    private double? _memoryTotalGiB;

    // 概览对所有 FPS 游戏通用（红线四：游戏相关只做路径级适配）：
    // 基础建议三项（游戏模式/后台录制/显卡偏好）是系统层设置，不挑游戏。
    private bool GameLocated => !string.IsNullOrWhiteSpace(AppState.GamePath)
        && System.IO.File.Exists(AppState.GamePath);
    private bool GameReady => GameLocated && AppState.Items.Count > 0
        && string.Equals(AppState.DetectJson?["gamePath"]?.GetValue<string>(), AppState.GamePath, StringComparison.OrdinalIgnoreCase);

    private void UpdatePreparation()
    {
        // 指标卡"已优化"格：随检测状态刷新（原 RebuildRows 职责，优化项列表移除后并入此处）。
        if (TunedText is not null)
        {
            var tuned = AppState.Items.Where(i => OptimizationCatalog.Items.FirstOrDefault(d => d.Id == i.Id)?.Available != false).ToArray();
            var tunedCount = tuned.Count(i => i.Optimized);
            TunedText.Text = tuned.Length > 0 ? $"{tunedCount}/{tuned.Length}" : "—";
        }
        var count = DeltaPreparation.PendingItems(AppState.Items, GameReady).Count;
        var firstRun = !StateStore.HasSeenOnboarding;
        var readiness = _locating ? Str.T("Str.LocatingAndDetecting") : !GameReady
            ? GameLocated ? Str.T("Str.GameSelectedRefreshDetect") : Str.T("Str.LocateGameForAdvice")
            : count > 0 ? (firstRun
                ? Str.T("Str.FirstRunAdviceIntro", count)
                : Str.T("Str.ConsoleReadyCount", count))
            : Str.T("Str.BasicsOk");
        GameReadyText.Text = _preparing ? Str.T("Str.PrepareRunning")
            : _locating || _refreshing ? Str.T("Str.LocatingAndDetecting")
            : Str.T(GameLocated ? "Str.ConsoleGameFound" : "Str.ConsoleChooseGame");
        GameStatusLed.SetResourceReference(System.Windows.Shapes.Shape.FillProperty,
            GameLocated || _preparing ? "ConsoleAccentBrush" : "ConsolePanelBrush");
        GameStatusLed.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty,
            GameLocated || _preparing ? "ConsoleAccentBrush" : "ConsoleMutedBrush");
        GameReadyText.ToolTip = readiness;
        LocateDeltaButton.Content = GameLocated && !GameReady ? Str.T("Str.RefreshDetect") : Str.T("Str.ConsoleLocateGame");
        PrepareDeltaButton.IsEnabled = GameLocated && !_refreshing && !_locating && !_preparing;
        PrepareDeltaButton.Content = count > 0
            ? Str.T("Str.ConsoleBasicAdviceCount", count)
            : Str.T("Str.ConsoleBasicAdvice");
        PrepareDeltaButton.ToolTip = Str.T("Str.BasicAdviceGuideTip");
        StartPreparationButton.IsEnabled = ConfigurePreparationButton.IsEnabled = !_preparing && !_refreshing && !_locating;
        var preparedHere = _lastPreparationGame is not null && string.Equals(_lastPreparationGame, AppState.GamePath, StringComparison.OrdinalIgnoreCase);
        ConfigurePreparationButton.Visibility = _preparing ? Visibility.Collapsed : Visibility.Visible;
        PreparationRestoreButton.Visibility = !_preparing && preparedHere ? Visibility.Visible : Visibility.Collapsed;
        StartPreparationButton.Content = Str.T(_preparing ? "Str.PrepareRunning" : !GameLocated ? "Str.ConsoleOpenGames"
            : preparedHere ? "Str.ConsolePrepareAgain" : "Str.PrepareTitle");
        StartPreparationButton.Tag = FindResource(_preparing ? "ConsoleTimerIcon" : GameLocated ? "ConsolePlayIcon" : "ConsoleGamesIcon");
        try { PreparationPlanText.Text = PreparationPlanStore.Describe(PreparationPlanStore.Resolve(AppState.GamePath)); }
        catch (Exception ex)
        {
            PreparationPlanText.Text = PrivacyScrub.Sanitize(ex.Message);
            StartPreparationButton.IsEnabled = false;
        }
    }

    private async void LocateDelta_Click(object sender, RoutedEventArgs e)
    {
        if (_locating || _refreshing || Window.GetWindow(this) is not MainWindow main) return;
        _locating = true;
        LocateDeltaButton.IsEnabled = false;
        UpdatePreparation();
        try
        {
            if (GameLocated && !GameReady) { await RefreshDataAsync(); return; }
            // DetectAll 只返回已知游戏的主程序（各游戏 Shipping exe），不再限定三角洲
            var games = await Task.Run(() => GamePathService.DetectAll(refresh: true).ToList());
            string? path = games.Count == 1 ? games[0].ExePath : null;
            if (path is null)
            {
                var picker = new Microsoft.Win32.OpenFileDialog
                {
                    Title = Str.T("Str.PickGameExeHint"),
                    Filter = Str.T("Str.PickGameExeFilter"), CheckFileExists = true
                };
                if (picker.ShowDialog(main) != true) return;
                path = picker.FileName;
            }
            if (!System.IO.File.Exists(path) || !string.Equals(System.IO.Path.GetExtension(path), ".exe", StringComparison.OrdinalIgnoreCase))
            {
                DialogService.Warning(Str.T("Str.SelectGameMainExe"), Str.T("Str.MustPickGameExe"));
                return;
            }
            var profile = StateStore.AddGame(path);   // 0.2.0 M2：定位即建档（已有档幂等返回）
            GameContextService.SwitchTo(profile.ExePath);
            await RefreshDataAsync();
        }
        catch (Exception ex) { DialogService.Warning(Str.T("Str.GameLocateIncomplete"), PrivacyScrub.Sanitize(ex.Message)); }
        finally { _locating = false; LocateDeltaButton.IsEnabled = true; RefreshGameSwitcher(); UpdatePreparation(); }
    }

    private void PrepareDelta_Click(object sender, RoutedEventArgs e)
    {
        UpdatePreparation();
        if (!PrepareDeltaButton.IsEnabled) return;
        if (Window.GetWindow(this) is not MainWindow main) return;

        var ids = DeltaPreparation.PendingItems(AppState.Items, GameReady);
        if (GameReady && ids.Count == 0)
        {
            DialogService.Info(Str.T("Str.BasicAdvice"), Str.T("Str.BasicAdviceAllReady"));
            return;
        }
        if (GameReady && StateStore.HasSeenOnboarding)
            main.ReviewSelection(ids);
        else
            // P3-9：首次先做一次只读体检（控制台概览此前直接跳优化、跳过了检测页）
            _ = main.ReviewSelectionWithIntroAsync(ids);
    }

    private void DeltaSession_Click(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is MainWindow main) main.OpenDeltaSession();
    }

    private void DeltaRestore_Click(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is MainWindow main) main.NavigateTo("backup");
    }

    private void TriageCard_Click(object sender, RoutedEventArgs e)
    {
        var window = new TriageCardWindow { Owner = Window.GetWindow(this) };
        window.ShowDialog();
    }

    public ConsoleView() : this(new GamePreparationService()) { }
    internal ConsoleView(GamePreparationService preparation, MemoryCleanupService? quickMemory = null,
        BackgroundMemoryService? quickBackground = null)
    {
        _preparation = preparation;
        _quickMemory = quickMemory ?? new();
        _quickBackground = quickBackground ?? new();
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += (_, _) =>
        {
            GameContextService.GameSwitched -= OnGameContextSwitched;
            ConsoleDashboardData.ComparisonCompleted -= OnComparisonCompleted;
            _dashboardLoad?.Cancel();
            UtilitiesPopup.IsOpen = false;
            StopMonitor();
            if (_owner is not null) _owner.IsVisibleChanged -= OwnerVisibilityChanged;
            _owner = null;
        };
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        GameContextService.GameSwitched += OnGameContextSwitched;
        ConsoleDashboardData.ComparisonCompleted += OnComparisonCompleted;
        RefreshGameSwitcher();
        RefreshRecentPages();
        _owner = Window.GetWindow(this);
        if (_owner is not null) _owner.IsVisibleChanged += OwnerVisibilityChanged;
        StartMonitor();
        UpdatePreparation();
        _ = LoadDashboardAsync();
        // 首页数据就绪信号（splash 放行条件）：首个实时样本落定后上报，避免进入界面仍是一片 "—"。
        TryNotifyHomeDataReady();
    }

    private bool _metricsSeen;

    private void TryNotifyHomeDataReady()
    {
        if (_metricsSeen && _owner is MainWindow main)
            main.NotifyHomeDataReady();
    }

    private async Task RefreshDataAsync()
    {
        if (_refreshing || Window.GetWindow(this) is not MainWindow main) return;
        _refreshing = true;
        UpdatePreparation();
        try
        {
            await main.RefreshDetectionAsync();
        }
        finally
        {
            _refreshing = false;
            UpdatePreparation();
        }
    }

    private void OwnerVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (IsVisible) StartMonitor(); else StopMonitor();
    }

    private void StartMonitor()
    {
        if (_sampler is not null || !IsVisible) return;
        _sampler = App.LiveMetrics;
        _sampler.Sampled += ShowMetrics;
        App.UpdateLiveMetrics();
        if (_sampler.Buffer.LastOrDefault() is { } latest) ShowMetrics(latest);
    }

    private void StopMonitor()
    {
        if (_sampler is null) return;
        _sampler.Sampled -= ShowMetrics;
        _sampler = null;
        App.UpdateLiveMetrics();
    }

    private void ShowMetrics(MetricSample sample)
    {
        _metricsSeen = true;
        TryNotifyHomeDataReady();
        ShowMetric(CpuText, CpuMeter, sample.CpuPercent, "cpu");
        ShowMetric(MemoryText, MemoryMeter, sample.MemoryPercent, "mem");
        ShowMetric(GpuText, GpuMeter, sample.GpuPercent, "gpu");
        ShowTrend(CpuTrend, CpuMeter, sample.CpuPercent, static item => item.CpuPercent);
        ShowTrend(GpuTrend, GpuMeter, sample.GpuPercent, static item => item.GpuPercent);
        MemoryDetail.Text = _memoryTotalGiB is { } total && sample.MemoryPercent is { } percent && double.IsFinite(percent)
            ? $"{total * Math.Clamp(percent, 0, 100) / 100:0.0} / {total:0.#} GB" : string.Empty;
    }

    private void ShowTrend(System.Windows.Shapes.Path trace, ProgressBar meter, double? latest, Func<MetricSample, double?> pick)
    {
        var buffer = _sampler?.Buffer;
        if (UiPerformance.LowSpec || latest is not { } value || !double.IsFinite(value) || buffer is null || buffer.Count < 2)
        {
            trace.Data = null;
            meter.Visibility = Visibility.Visible;
            return;
        }

        var samples = buffer.Skip(Math.Max(0, buffer.Count - 18)).Select(pick).ToArray();
        var valid = samples.OfType<double>().Where(double.IsFinite).ToArray();
        if (valid.Length < 2)
        {
            trace.Data = null;
            meter.Visibility = Visibility.Visible;
            return;
        }

        var lower = Math.Max(0, valid.Min() - 5);
        var range = Math.Max(12, Math.Min(100, valid.Max() + 5) - lower);
        var geometry = new StreamGeometry();
        using (var context = geometry.Open())
        {
            var connected = false;
            for (var i = 0; i < samples.Length; i++)
            {
                if (samples[i] is not { } point || !double.IsFinite(point)) { connected = false; continue; }
                var position = new Point(1 + i * 94d / (samples.Length - 1), 20 - (point - lower) * 17 / range);
                if (connected) context.LineTo(position, true, false);
                else context.BeginFigure(position, false, false);
                connected = true;
            }
        }
        geometry.Freeze();
        trace.Data = geometry;
        meter.Visibility = Visibility.Hidden;
    }

    private void ShowMetric(TextBlock text, ProgressBar meter, double? value, string key)
    {
        var available = value is { } n && double.IsFinite(n);
        text.Text = available ? $"{value:0}%" : "—";
        meter.Value = available ? Math.Clamp(value!.Value, 0, 100) : 0;
        text.ToolTip = available ? Str.T("Str.LiveLocalSampling") : _sampler?.UnavailableReasons.GetValueOrDefault(key) ?? Str.T("Str.LoadingMetrics");
    }

// ---------- 0.2.0 M2：多游戏切换（状态在 GameContextService，这里只管 UI） ----------

    private bool _suppressGameSwitch;

    private void RefreshGameSwitcher()
    {
        _suppressGameSwitch = true;
        try
        {
            var items = GameContextService.BuildSwitcherItems();
            GameSwitcher.ItemsSource = items;
            GameSwitcher.SelectedItem = GameContextService.SelectedItem(items);
        }
        finally
        {
            _suppressGameSwitch = false;
        }
    }

    private void GameSwitcher_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressGameSwitch) return;
        if (GameSwitcher.SelectedItem is not GameSwitcherItem vm) return;
        if (vm.ProfileId is null)
        {
            var added = GameContextService.PickAndAddGame(Window.GetWindow(this));
            RefreshGameSwitcher();
            if (added is not null)
                GameContextService.SwitchTo(added.ExePath, detectIfMissing: true);
            return;
        }
        SwitchToGame(vm.ExePath!);
    }

    private void SwitchToGame(string exePath)
    {
        if (GameContextService.IsBusy)
        {
            RefreshGameSwitcher();
            DialogService.Warning(Str.T("Str.AppName"), Str.T("Str.SwitchBlockedDetecting"));
            return;
        }
        if (!GameContextService.SwitchTo(exePath)) RefreshGameSwitcher();
    }

    private void OnGameContextSwitched()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(OnGameContextSwitched);
            return;
        }
        RefreshGameSwitcher();
        UpdatePreparation();
        PreparationStatus.Visibility = Visibility.Collapsed;
        _ = LoadDashboardAsync();
    }

    private void Console_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var w = e.NewSize.Width;
        var h = e.NewSize.Height;
        var compact = w < 1000;
        var shortHeight = h < 650;
        var ultra = w >= 2000 && h >= 1060;
        var large = !ultra && w >= 1520 && h >= 820;

        // 全屏与大屏下放开拘束：左右同步放大字号与图标，减少上下空洞，让 1080p/2K 饱满有质感。
        var sideMargin = ultra ? 48 : large ? 36 : compact ? 16 : 28;
        var topMargin = ultra ? 20 : large ? 16 : shortHeight ? 6 : compact ? 10 : 14;
        Workspace.Margin = new Thickness(sideMargin, topMargin, sideMargin, 0);
        ConsoleHeaderBar.Padding = new Thickness(0, 0, 0, ultra ? 14 : large ? 12 : 8);

        var gap = ultra ? 34 : large ? 28 : compact ? 14 : 24;
        LeftGap.Width = RightGap.Width = DeckGapLeft.Width = DeckGapRight.Width = new GridLength(gap);
        DashboardStage.Margin = new Thickness(0, ultra ? 10 : large ? 8 : shortHeight ? 0 : 8, 0, ultra ? 10 : large ? 8 : shortHeight ? 0 : 8);

        ConsoleTitleText.FontSize = ultra ? 38 : large ? 32 : 26;
        var headerLinkFont = ultra ? 16 : large ? 15 : 13;
        TunedLabelText.FontSize = headerLinkFont;
        TunedText.FontSize = ultra ? 18 : large ? 16.5 : 14;
        foreach (var btn in new[] { BottleneckButton, HeaderQuickButton, QuickTuningButton, HomeStutterHistoryButton, UtilitiesButton })
        {
            btn.FontSize = headerLinkFont;
            btn.Height = ultra ? 42 : large ? 38 : 34;
        }

        // 左右两栏等量齐观：左边硬件型号与图标同步大胆放大，和右边实时负载形成平衡的视觉体量。
        var sectionFont = ultra ? 21 : large ? 18.5 : 15;
        var labelFont = ultra ? 16.5 : large ? 15 : 13;
        var hwValFont = ultra ? 25 : large ? 21.5 : 15.5;
        var metricFont = ultra ? 50 : large ? 43 : 34;
        var rowPad = ultra ? 17 : large ? 13 : shortHeight ? 6 : 8;
        var loadPad = ultra ? 20 : large ? 15 : shortHeight ? 7 : 9;

        HardwareSectionTitle.FontSize = LoadSectionTitle.FontSize = sectionFont;
        HardwareHeaderBorder.Padding = LoadHeaderBorder.Padding = new Thickness(0, 0, 0, ultra ? 13 : large ? 10 : 7);
        var hdrIconSize = ultra ? 20 : large ? 18 : 15;
        var itemIconSize = ultra ? 16.5 : large ? 15 : 13;
        HardwareHeaderIcon.Width = HardwareHeaderIcon.Height = hdrIconSize;
        LoadHeaderIcon.Width = hdrIconSize;
        LoadHeaderIcon.Height = hdrIconSize * 0.88;
        foreach (var icon in new[] { HardwareCpuIcon, HardwareGpuIcon, HardwareMemIcon, HardwareDisplayIcon })
            icon.Width = icon.Height = itemIconSize;

        foreach (var lbl in new[] { HardwareCpuLabel, HardwareGpuLabel, HardwareMemLabel, HardwareDisplayLabel, CpuLoadLabel, GpuLoadLabel, MemoryLoadLabel, HardwareCpuDetail, HardwareGpuDetail, HardwareMemoryDetail, HardwareDisplayDetail, MemoryDetail })
            lbl.FontSize = labelFont;
        foreach (var val in new[] { HardwareCpu, HardwareGpu, HardwareMemory, HardwareDisplay })
            val.FontSize = hwValFont;
        foreach (var row in new[] { HardwareRowCpu, HardwareRowGpu, HardwareRowMem })
            row.Padding = new Thickness(0, rowPad, 0, rowPad);
        HardwareRowDisplay.Margin = new Thickness(0, rowPad, 0, 0);

        CpuText.FontSize = GpuText.FontSize = MemoryText.FontSize = metricFont;
        foreach (var row in new[] { LoadRowCpu, LoadRowGpu })
            row.Padding = new Thickness(0, loadPad, 0, loadPad);
        LoadRowMem.Margin = new Thickness(0, loadPad, 0, 0);
        var trendW = ultra ? 172 : large ? 142 : 96;
        var trendH = ultra ? 38 : large ? 31 : 23;
        CpuTrendHost.Width = GpuTrendHost.Width = MemoryMeter.Width = trendW;
        CpuTrendHost.Height = GpuTrendHost.Height = trendH;

        // 中央芯片与主按钮：2K/全屏下进一步撑开气场，消除上下大空档。
        ConsoleChip.Height = ultra ? 464 : large ? 386 : shortHeight ? 136 : 256;
        StageHalo.Width = ultra ? 960 : large ? 800 : 640;
        StageHalo.Height = ultra ? 600 : large ? 500 : 400;
        GameSwitcher.FontSize = ultra ? 38 : large ? 33 : 26;
        GameSwitcher.Height = ultra ? 62 : large ? 56 : 48;
        GameReadyText.FontSize = ultra ? 17 : large ? 15.5 : 13;
        var heroBtnH = ultra ? 56 : large ? 50 : 44;
        var heroBtnFont = ultra ? 17 : large ? 16 : 14;
        foreach (var btn in new[] { StartPreparationButton, ConfigurePreparationButton, CancelPreparationButton, PreparationRestoreButton })
        {
            btn.Height = heroBtnH;
            btn.FontSize = heroBtnFont;
            btn.MinWidth = ultra ? 186 : large ? 168 : btn == StartPreparationButton ? 148 : 122;
        }

        // 下方 3 列快捷卡：图标徽章 + 更大卡片体量 + 饱满瓷砖，彻底干掉空荡感。
        ConsoleQuickDeck.Padding = new Thickness(0, ultra ? 22 : large ? 16 : shortHeight ? 4 : 12, 0, ultra ? 22 : large ? 16 : shortHeight ? 4 : 12);
        var cardPad = ultra ? new Thickness(26, 22, 26, 22) : large ? new Thickness(20, 16, 20, 16) : new Thickness(12, 8, 12, 8);
        var cardMinH = ultra ? 210 : large ? 164 : 0;
        foreach (var card in new[] { DeckCardMemory, DeckCardHealth, DeckCardShortcuts })
        {
            card.Padding = cardPad;
            card.MinHeight = cardMinH;
        }
        var badgeSize = ultra ? 34 : large ? 30 : shortHeight ? 22 : 26;
        foreach (var badge in new[] { DeckMemoryBadge, DeckHealthBadge, DeckShortcutsBadge })
            badge.Width = badge.Height = badgeSize;

        var deckTitleFont = ultra ? 20 : large ? 18 : 14;
        var deckBodyFont = ultra ? 16.5 : large ? 15 : 13;
        var deckBtnH = ultra ? 46 : large ? 42 : shortHeight ? 28 : 34;
        var deckBtnFont = ultra ? 16 : large ? 15 : 13;
        DeckMemoryTitle.FontSize = DeckHealthTitle.FontSize = DeckShortcutsTitle.FontSize = deckTitleFont;
        QuickMemoryStatus.FontSize = QuickBottleneckSummary.FontSize = deckBodyFont;
        QuickMemoryStatus.MaxHeight = QuickBottleneckSummary.MaxHeight = ultra ? 88 : large ? 72 : shortHeight ? 18 : 38;
        QuickMemoryStatus.Margin = QuickBottleneckSummary.Margin = ultra ? new Thickness(0, 12, 0, 18) : large ? new Thickness(0, 10, 0, 14) : new Thickness(0, 4, 0, 6);

        foreach (var btn in new[] { QuickCleanMemoryButton, QuickMemoryAdvancedButton, QuickHealthActionButton })
        {
            btn.Height = deckBtnH;
            btn.FontSize = deckBtnFont;
        }
        var tileH = ultra ? 54 : large ? 46 : shortHeight ? 28 : 34;
        foreach (var tile in new[] { DeckShortcutQuick, DeckShortcutFilters, DeckShortcutCrosshair, DeckShortcutTools })
        {
            tile.Height = tileH;
            tile.FontSize = deckBtnFont;
        }

        // 底部最近对照条。
        RecentComparisonStrip.MinHeight = ultra ? 58 : large ? 50 : 38;
        RecentComparisonStrip.Padding = new Thickness(0, ultra ? 12 : large ? 10 : 6, 0, ultra ? 12 : large ? 10 : 6);
        var stripFont = ultra ? 16 : large ? 14.5 : 13;
        ComparisonTitleText.FontSize = ComparisonText.FontSize = ComparisonDelta.FontSize = ComparisonButton.FontSize = stripFont;
    }

    private void StutterHistory_Click(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is { } owner) StutterHistoryWindow.ShowFor(owner);
    }


    private void HomeQuickCard_Click(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is MainWindow main) main.NavigateTo("quick");
    }

    private void Bottleneck_Click(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is MainWindow main) main.NavigateTo("detect");
    }

    private void HomeTools_Click(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is MainWindow main) main.NavigateTo("tools");
    }

    private void QuickCrosshair_Click(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is MainWindow main) main.NavigateTo("crosshair");
    }

    private async void QuickCleanMemory_Click(object sender, RoutedEventArgs e)
    {
        if (_quickCleaningMemory || _preparing) return;
        _quickCleaningMemory = true;
        QuickCleanMemoryButton.IsEnabled = false;
        QuickCleanMemoryButton.Content = Str.T("Str.ConsoleDeckMemoryBusy");
        QuickMemoryStatus.SetResourceReference(TextBlock.ForegroundProperty, "ConsoleLabelBrush");
        try
        {
            var result = await Task.Run(() => _quickMemory.RunStandaloneQuickClean(_quickBackground));
            QuickMemoryStatus.Text = result.Message;
            QuickMemoryStatus.SetResourceReference(TextBlock.ForegroundProperty, result.Ok ? "OkBrush" : "WarningBrush");
        }
        catch (Exception ex)
        {
            QuickMemoryStatus.Text = PrivacyScrub.Sanitize(ex.Message);
            QuickMemoryStatus.SetResourceReference(TextBlock.ForegroundProperty, "WarningBrush");
        }
        finally
        {
            _quickCleaningMemory = false;
            QuickCleanMemoryButton.IsEnabled = true;
            QuickCleanMemoryButton.SetResourceReference(ContentControl.ContentProperty, "Str.ConsoleDeckMemoryAction");
        }
    }

    internal void FocusTop()
    { ConsoleScroll.ScrollToTop(); GameSwitcher.Focus(); }

    private void Utilities_Click(object sender, RoutedEventArgs e) => UtilitiesPopup.IsOpen = !UtilitiesPopup.IsOpen;

    private void UtilitiesPopup_Opened(object? sender, EventArgs e)
    {
        if (!Mouse.PrimaryDevice.LeftButton.Equals(MouseButtonState.Pressed)) LocateDeltaButton.Focus();
    }

    private void UtilitiesPopup_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        UtilitiesPopup.IsOpen = false;
        UtilitiesButton.Focus();
        e.Handled = true;
    }

    private void UtilitiesPopup_Action(object sender, RoutedEventArgs e)
    {
        UtilitiesPopup.IsOpen = false;
        if (IsVisible) UtilitiesButton.Focus();
    }

    private void RefreshRecentPages()
    {
        if (RecentPagesPanel is null) return;
        RecentPagesPanel.Children.Clear();
        var recent = SettingsService.Current.RecentPages ?? [];
        foreach (var key in recent)
        {
            var title = PageTitle(key);
            if (title.Length == 0) continue;
            var chip = new Button
            {
                Content = title,
                Style = (Style)FindResource("ConsoleLinkStyle"),
                Height = 34,
                Margin = new Thickness(0, 0, 8, 8),
            };
            chip.Click += (_, _) => { if (Window.GetWindow(this) is MainWindow main) main.NavigateTo(key); };
            RecentPagesPanel.Children.Add(chip);
        }
        RecentPagesSection.Visibility = RecentPagesPanel.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private static string PageTitle(string key) => key switch
    {
        "games" => Str.T("Str.NavGames"),
        "quick" => Str.T("Str.QuickOptTitle"),
        "detect" => Str.T("Str.NavDetect"),
        "opt" => Str.T("Str.NavOpt"),
        "display" => Str.T("Str.NavDisplayPage"),
        "filters" => Str.T("Str.NavFilters"),
        "session" => Str.T("Str.NavSession"),
        "backup" => Str.T("Str.NavBackup"),
        "startup" => Str.T("Str.NavStartup"),
        "tools" => Str.T("Str.NavTools"),
        "settings" => Str.T("Str.NavSettings"),
        _ => "",
    };

    private void OnComparisonCompleted()
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(OnComparisonCompleted); return; }
        if (IsLoaded) _ = LoadDashboardAsync();
    }

    private async Task LoadDashboardAsync()
    {
        var game = AppState.GamePath;
        if (!string.Equals(game, _dashboardGame, StringComparison.OrdinalIgnoreCase))
        {
            _dashboardGame = game;
            _comparison = null;
            UpdateComparison();
        }
        _dashboardLoad?.Cancel();
        using var request = new CancellationTokenSource();
        _dashboardLoad = request;
        try
        {
            var handle = _owner is null ? 0 : new WindowInteropHelper(_owner).Handle;
            var data = await ConsoleDashboardData.LoadAsync(game, handle, request.Token);
            if (request.IsCancellationRequested || !IsLoaded) return;
            HardwareCpu.Text = ConsoleDashboardData.ShortCpuLabel(data.Cpu);
            HardwareCpu.ToolTip = data.Cpu ?? "—";
            HardwareCpuDetail.Text = data.PhysicalCores is > 0
                ? Str.T("Str.ConsoleCoresThreads", data.PhysicalCores.Value, Environment.ProcessorCount)
                : Str.T("Str.ConsoleThreads", Environment.ProcessorCount);
            var (gpuName, gpuDetail) = ConsoleDashboardData.SplitGpuLabel(data.Gpu);
            HardwareGpu.Text = gpuName;
            HardwareGpu.ToolTip = data.Gpu ?? "—";
            HardwareGpuDetail.Text = gpuDetail;
            HardwareGpuDetail.Visibility = string.IsNullOrEmpty(gpuDetail) ? Visibility.Collapsed : Visibility.Visible;
            _memoryTotalGiB = data.MemoryTotalGiB;
            HardwareMemory.Text = _memoryTotalGiB is { } total ? $"{total:0.#} GB" : "—";
            if (data.MemoryTopology is { } topo && (topo.StickCount > 0 || !string.IsNullOrWhiteSpace(topo.DdrType) || topo.RunningMHz is > 0))
            {
                var spec = topo.FormatShort();
                HardwareMemoryDetail.Text = topo.StickCount > 0 ? Str.T("Str.ConsoleMemoryDetailCount", spec, topo.StickCount) : spec;
                HardwareMemoryDetail.Visibility = Visibility.Visible;
            }
            else
            {
                HardwareMemoryDetail.Text = string.Empty;
                HardwareMemoryDetail.Visibility = Visibility.Collapsed;
            }
            if (data.BottleneckAttentionCount > 0)
            {
                BottleneckButton.Content = Str.T("Str.ConsoleBottleneckAlert", data.BottleneckAttentionCount);
                BottleneckButton.ToolTip = data.BottleneckSummary;
                BottleneckButton.SetResourceReference(Control.ForegroundProperty, "WarningBrush");
                BottleneckButton.Visibility = Visibility.Visible;
                QuickBottleneckSummary.Text = string.IsNullOrWhiteSpace(data.BottleneckSummary)
                    ? Str.T("Str.ConsoleBottleneckAlert", data.BottleneckAttentionCount)
                    : data.BottleneckSummary.Replace("\n", " · ");
                QuickBottleneckSummary.ToolTip = data.BottleneckSummary;
                QuickBottleneckSummary.SetResourceReference(TextBlock.ForegroundProperty, "WarningBrush");
            }
            else
            {
                BottleneckButton.Visibility = Visibility.Collapsed;
                QuickBottleneckSummary.Text = Str.T("Str.ConsoleDeckHealthGood");
                QuickBottleneckSummary.ToolTip = null;
                QuickBottleneckSummary.SetResourceReference(TextBlock.ForegroundProperty, "OkBrush");
            }
            HardwareDisplay.Text = data.DisplayWidth is { } width && data.DisplayHeight is { } height ? $"{width} × {height}" : "—";
            HardwareDisplayDetail.Text = data.DisplayHz is { } hz ? $"{hz} Hz" : string.Empty;
            _comparison = data.RecentComparison;
            UpdateComparison();
            if (_sampler?.Buffer.LastOrDefault() is { } latest) ShowMetrics(latest);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex) { FailureLog.Record("console.dashboard", ex); }
        finally { if (ReferenceEquals(_dashboardLoad, request)) _dashboardLoad = null; }
    }

    private void UpdateComparison()
    {
        ComparisonButton.Content = Str.T(_comparison is null ? "Str.RecordMatch" : "Str.ConsoleViewComparison");
        ComparisonDelta.Text = string.Empty;
        if (_comparison is not { } reading)
        {
            ComparisonText.Text = Str.T("Str.ConsoleNoComparison");
            return;
        }
        var hasLow = reading.OnePercentLowBefore.HasValue && reading.OnePercentLowAfter.HasValue;
        var before = reading.OnePercentLowBefore ?? reading.AverageBefore;
        var after = reading.OnePercentLowAfter ?? reading.AverageAfter;
        ComparisonText.Text = Str.T("Str.ConsoleFramePair", Str.T(hasLow ? "Str.ConsoleOnePercentLow" : "Str.ConsoleAverageFps"), before, after);
        if (before > 0) ComparisonDelta.Text = $"{100 * (after - before) / before:+0.0;-0.0;0.0}%";
    }

    private void OpenComparison_Click(object sender, RoutedEventArgs e)
    {
        if (_comparison is not { } reading) { DeltaSession_Click(sender, e); return; }
        var average = Str.T("Str.ConsoleFramePair", Str.T("Str.ConsoleAverageFps"), reading.AverageBefore, reading.AverageAfter);
        var summary = Str.T("Str.ConsoleComparisonDate", reading.At.ToLocalTime()) + "\n\n" + average;
        if (reading.OnePercentLowBefore is { } lowBefore && reading.OnePercentLowAfter is { } lowAfter)
            summary += "\n" + Str.T("Str.ConsoleFramePair", Str.T("Str.ConsoleOnePercentLow"), lowBefore, lowAfter);
        DialogService.Info(Str.T("Str.ConsoleRecentComparison"), summary);
    }
}
