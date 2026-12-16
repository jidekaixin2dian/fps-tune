using System.IO;
using System.Text;
using System.Windows;
using FpsTune.Wpf.Core;
using FpsTune.Wpf.Services;
using FpsTune.Wpf.Views;
using System.Windows.Threading;

namespace FpsTune.Wpf;

public partial class App : Application
{
    private AutoProfileService? _autoProfileService;
    private GameTimerResolutionService? _gameTimer;
    private GameSessionAutomationService? _sessionAutomation;
    private ForegroundFilterWatcher? _filterWatcher;
    private FullscreenPresetWatcher? _fullscreenPreset;

    internal static MemoryAutoCleanupService? MemoryAutomation { get; private set; }
    internal static AutoPerformanceSessionService? AutomaticRecording { get; private set; }
    internal static GameTimerResolutionService? GameTimer => Current is App app ? app._gameTimer : null;
    internal static GameSessionAutomationService? SessionAutomation => Current is App app ? app._sessionAutomation : null;
    internal static ForegroundFilterWatcher? FilterWatcher => Current is App app ? app._filterWatcher : null;
    internal static FullscreenPresetWatcher? FullscreenPreset => Current is App app ? app._fullscreenPreset : null;
    private static CrosshairOverlayWindow? _crosshair;
    internal static CrosshairOverlayWindow? CrosshairOverlay => _crosshair;
    private static PerformanceHudService? _hud;
    internal static PerformanceHudService Hud => _hud ??= new();
    internal static bool HasVisibleHud => _hud?.IsVisible == true;
    internal static void CloseHud() => _hud?.Close();

    /// <summary>外置准星：按设置创建/显示/更新/关闭（幂等）。</summary>
    internal static void ApplyCrosshairSettings()
    {
        var config = CrosshairConfig.FromSettings();
        if (config.Enabled)
        {
            (Current?.MainWindow as MainWindow)?.CancelPendingTrayTrim();
            if (_crosshair is null)
            {
                _crosshair = new CrosshairOverlayWindow();
                _crosshair.Show();
                _crosshair.StartPolling();
            }
            else _crosshair.ApplyConfig(config);
        }
        else
        {
            _crosshair?.Close();
            _crosshair = null;
        }
    }
    private static MetricsSampler? _liveMetrics;
    private static volatile bool _previewWindowVisible;
    public static MetricsSampler LiveMetrics => _liveMetrics ??= new(
        TimeSpan.FromSeconds(UiPerformance.LowSpec ? 3 : 1), 120);

    /// <summary>性能会话服务：应用级单例，页面切换不影响运行中的会话。</summary>
    public static PerformanceSessionService SessionService { get; } = new();

    static App()
    {
        SessionService.StateChanged += UpdateLiveMetrics;
        SessionService.Sampled += sample =>
        {
            if (_liveMetrics?.HasSubscribers == true && _previewWindowVisible)
                _liveMetrics.PublishExternal(sample, SessionService.CurrentUnavailableReasons);
        };
    }

    private static bool PreviewWindowVisible => HasVisibleHud || Current?.MainWindow is { IsVisible: true } window
        && window.WindowState != WindowState.Minimized;

    internal static void UpdateLiveMetrics()
    {
        if (Current is not { } app) return;
        if (!app.Dispatcher.CheckAccess())
        {
            if (!app.Dispatcher.HasShutdownStarted) _ = app.Dispatcher.InvokeAsync(UpdateLiveMetrics);
            return;
        }
        _previewWindowVisible = PreviewWindowVisible;
        if (HasVisibleHud || SessionService.IsRunning) (app.MainWindow as MainWindow)?.CancelPendingTrayTrim();
        if (_liveMetrics is null) return;
        if (_previewWindowVisible && _liveMetrics.HasSubscribers && !SessionService.IsRunning)
            _liveMetrics.Start();
        else
            _liveMetrics.Stop();
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        if (e.Args is ["-DpcLatencyWorker", var seconds, var reportPath, var parentPid, var parentStarted])
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            Shutdown(DpcLatencyService.RunElevatedWorker(seconds, reportPath, parentPid, parentStarted));
            return;
        }
        if (e.Args is ["-ResolutionGuard", var token])
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            try { Shutdown(ResolutionService.RunGuard(token)); }
            catch { Shutdown(1); } // Headless recovery never opens a competing window.
            return;
        }
        // In-process render verification never starts tray, updates, profiles or migrations.
        if (UserDataPaths.RootOverride is not null)
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            return;
        }
        // 无头 CLI 模式：命令行以已知动词（-Detect/-Apply/...）开头时不进 GUI，执行完直接退出。
        if (e.Args.Length > 0 && CliHost.IsCliInvocation(e.Args))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            Shutdown(CliHost.Run(e.Args));
            return;
        }

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        SettingsService.Load();
        // 设置文件读不出来时不能装作没事：否则用户看到的是「所有开关/布局/绑定全变默认」，
        // 而且这一轮的内存默认值会被后续任何一次保存写回磁盘。原因与「本轮不回写」都要说清楚。
        var settingsWarning = SettingsService.LoadWarning;
        LangService.Load();
        LangService.Apply(LangService.ZhCn);
        UiPerformance.LowSpec = SettingsService.Current.LowSpecMode;
        // 主题在启动画面显示前就位，保证 splash 第一帧就是正确配色
        ThemeManager.Initialize();
        ThemeManager.SetMode(
            string.IsNullOrWhiteSpace(SettingsService.Current.ThemeMode) ? "dark" : SettingsService.Current.ThemeMode);
        AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;

        // 启动画面：先于主窗显示，让"整个软件完全加载出来之前"有可见反馈。
        // 主窗的构建（XAML 解析 + 首页实例化）在 splash 首帧渲染之后进行（ApplicationIdle 排在 Render 之后）。
        var splash = new Views.SplashWindow();
        splash.Show();

        // 预热硬件信息：WMI 查询较慢，后台先取好并落缓存，首页加载时直接命中
        _ = Task.Run(() =>
        {
            try { HardwareInfoService.Get(); }
            catch
            {
                // 预热失败不阻塞启动；页面自会按原路径重试
            }
        });

        ShutdownMode = ShutdownMode.OnMainWindowClose;
        base.OnStartup(e);
        Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
        {
            splash.SetPhase(48, Str.T("Str.SplashPhaseRestore"));
            LegacyMigrations.LogIfPresent();
        // 判定存储已并入收益档案：旧 verdicts.json 只导一次，失败下次启动再试。
        LegacyVerdictImport.RunOnce();
            // 上次异常退出遗留的运行中会话快照：样本足够则转正为一条历史会话
            try
            {
                PerformanceSessionStore.RecoverInterruptedSession();
                PerformanceSessionStore.EnforceRetention();
            }
            catch
            {
                // 恢复失败不阻塞启动
            }

            splash.SetPhase(80, Str.T("Str.SplashPhaseBuild"));
            GameContextService.RestoreSavedSelection();
            var mainWindow = new MainWindow();
            MainWindow = mainWindow;
            mainWindow.BeginStartupUpdateRecovery();
            mainWindow.IsVisibleChanged += (_, _) =>
            {
                UpdateLiveMetrics();
            };
            mainWindow.StateChanged += (_, _) => UpdateLiveMetrics();
            // 加载期间主界面不出现：先以 0 不透明度、不进任务栏、不抢焦点地 Show 出来，
            // 只为让页面开始加载并产生首帧；加载完成后再显形、恢复任务栏与激活。
            var wantedTaskbar = mainWindow.ShowInTaskbar;
            mainWindow.ShowInTaskbar = false;
            mainWindow.ShowActivated = false;
            mainWindow.Opacity = 0;
            void Reveal()
            {
                try
                {
                    mainWindow.ShowInTaskbar = wantedTaskbar;
                    mainWindow.Opacity = 1;
                    mainWindow.Activate();
                    if (e.Args is [AdminHelper.ReviewVerb, ..])
                    {
                        if (AdminHelper.ReadReview(e.Args, AppState.GamePath) is { } ids)
                            mainWindow.ReviewOptimizationItems(ids);
                        else DialogService.Warning(Str.T("Str.ReviewTitle"), Str.T("Str.ReviewResumeInvalid"));
                    }
                }
                catch { /* 显形失败按原样显示，不阻塞启动 */ }
                void QueueStartupIntro()
                {
                    _ = mainWindow.Dispatcher.InvokeAsync(() => mainWindow.ShowStartupVersionIntro(() =>
                    {
                        try { PromptInstallRepair(); }
                        catch { /* 询问失败不影响启动 */ }
                        if (mainWindow.IsVisible && !string.IsNullOrWhiteSpace(settingsWarning))
                        {
                            var body = SettingsService.SettingsFileCorrupt
                                ? Str.T("Str.SettingsCorruptBody", settingsWarning, Path.Combine(UserDataPaths.Root, "settings.json"))
                                : Str.T("Str.SettingsLoadFailedBody", settingsWarning, Path.Combine(UserDataPaths.Root, "settings.json"));
                            DialogService.Warning(Str.T("Str.SettingsLoadFailedTitle"), body);
                        }
                    }), DispatcherPriority.ApplicationIdle);
                }
                if (splash.IsVisible) splash.Closed += (_, _) => QueueStartupIntro();
                else QueueStartupIntro();
            }
            // 首帧渲染 ≠ 首页数据就绪（控制台概览首启要跑后台检测、经典概览要等 WMI）。
            // splash 等到「首帧 + 首页数据就绪信号」双条件齐备才放行，超时兜底防启动卡死。
            _ = StartupPresentation.CompleteAsync(mainWindow, splash, reveal: Reveal);
            mainWindow.Closed += (_, _) =>
            {
                try { splash.Close(); } catch { /* 已关闭则忽略 */ }
            };
            mainWindow.Show();
            splash.SetPhase(92, Str.T("Str.SplashPhaseData"));
            _autoProfileService = new AutoProfileService();
            _autoProfileService.Start();
            _gameTimer = new GameTimerResolutionService();
            _gameTimer.Start();
            _sessionAutomation = new GameSessionAutomationService();
            _sessionAutomation.Start();
            _filterWatcher = new ForegroundFilterWatcher();
            _filterWatcher.Start();
            // 全屏方案守护：先做一次崩溃残留还原，再开始轮询。
            _fullscreenPreset = new FullscreenPresetWatcher();
            _fullscreenPreset.Start();
            // 开机还原自启动项随功能开关同步（该写写、该删删，幂等；失败不影响本程序）。
            try { FilterRestoreAutostart.Sync(); }
            catch { /* 同步失败不影响启动 */ }
            ApplyCrosshairSettings();
            MemoryAutomation = new MemoryAutoCleanupService();
            MemoryAutomation.Start();
            AutomaticRecording = new AutoPerformanceSessionService(SessionService);
            AutomaticRecording.ApplySettings();

        }));
    }

    /// <summary>
    /// 启动时只问一次：安装记录还在、但卸载项或快捷方式已被清掉时，给出修复选项。
    /// 用户拒绝就记进设置，下次不再问；设置页「安装信息」仍可随时手动修。
    /// </summary>
    private static void PromptInstallRepair()
    {
        if (SettingsService.Current.InstallRepairDeclined) return;
        var state = InstallIntegrity.Inspect();
        if (state is null || state.IsComplete) return;
        var labels = state.Details.Select(d => d.Gap switch
        {
            InstallGap.UninstallEntry => Str.T("Str.InstallGapUninstall"),
            InstallGap.StartMenuShortcut => Str.T("Str.InstallGapStartMenu"),
            InstallGap.DesktopShortcut => Str.T("Str.InstallGapDesktop"),
            _ => "",
        }).Where(s => s.Length > 0).ToArray();
        if (labels.Length == 0) return; // 只剩「目录里有额外文件」不打扰用户

        var proceed = DialogService.Confirm(
            Str.T("Str.InstallRepairTitle"),
            Str.T("Str.InstallRepairBody") + "\n\n" + string.Join("\n", labels),
            confirmText: Str.T("Str.InstallRepair"),
            cancelText: Str.T("Str.InstallRepairLater"));
        if (!proceed)
        {
            SettingsService.Current.InstallRepairDeclined = true;
            SettingsService.Save(SettingsService.Current);
            return;
        }
        var result = InstallIntegrity.Repair(state);
        if (result.Ok) DialogService.Info(Str.T("Str.InstallInfoTitle"), Str.T("Str.InstallRepairOk") + "\n" + string.Join("\n", result.Steps));
        else DialogService.Warning(Str.T("Str.InstallRepairTitle"), Str.T("Str.InstallRepairFailed", result.Summary));
    }

    protected override void OnExit(ExitEventArgs e)
    {
        AutomaticRecording?.Dispose();
        _gameTimer?.Dispose();
        _sessionAutomation?.Dispose();
        _filterWatcher?.Dispose();
        _fullscreenPreset?.Dispose();
        _crosshair?.Close();
        CloseHud();
        _liveMetrics?.Dispose();
        SessionService.Dispose();
        _autoProfileService?.Dispose();
        MemoryAutomation?.Dispose();
        TrayService.Dispose();
        base.OnExit(e);
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        LogException(e.Exception);
        DialogService.Warning(
            "FPS 帧律",
            "程序发生错误：\n\n" + e.Exception.Message + "\n\n详细信息已写入日志。");
        e.Handled = true;
    }

    private void OnUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception ex)
            LogException(ex);
    }

    private static void LogException(Exception ex) => Services.ErrorLog.Write("UnhandledException", ex);
}
