using System.Text.Json;
using FpsTune.Wpf.Services;
using Xunit;

namespace FpsTune.Wpf.Tests;

/// <summary>
/// 全屏自动切换：判定 / 去抖 / 闸门 / 互斥。
///
/// 全部通过注入 <see cref="IForegroundProbe"/> 与假 gamma API 来跑，**不碰真实窗口与真实显示器**：
/// 判定逻辑是本功能最容易出错也最容易做错的地方（全屏切换瞬间状态会抖好几次），
/// 所以把它做成纯状态机再加测试，而不是靠肉眼在游戏里看。
/// </summary>
[Collection("BackupService serial")]
public sealed class FullscreenDetectorTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "fpstune-fullscreen-" + Guid.NewGuid().ToString("N"));

    private const string DisplayId = "ID-A";
    private static readonly PixelRect Screen1080p = new(0, 0, 1920, 1080);

    public FullscreenDetectorTests()
    {
        Directory.CreateDirectory(_root);
        UserDataPaths.RootOverride = _root;
        FullscreenPendingStore.DirectoryOverride = Path.Combine(_root, "pending");
        AutoProfileActivityStore.OverrideDir = _root;
        SettingsService.Load();
        FullscreenDetector.DisplayIdentityOverride = _ => DisplayId;
    }

    public void Dispose()
    {
        DisplayTopology.Override = null;
        FullscreenDetector.DisplayIdentityOverride = null;
        TransientGamma.ApiOverride = null;
        FullscreenPendingStore.DirectoryOverride = null;
        AutoProfileActivityStore.OverrideDir = null;
        UserDataPaths.RootOverride = null;
        try { Directory.Delete(_root, true); } catch { }
    }

    // ---------- 假探针 ----------

    private sealed class FakeProbe : IForegroundProbe
    {
        internal nint Window { get; set; } = 11;
        internal string? Process { get; set; } = "cs2.exe";
        internal PixelRect? Bounds { get; set; } = Screen1080p;
        internal PixelRect Monitor { get; set; } = Screen1080p;
        internal string Device { get; set; } = @"\\.\DISPLAY1";
        internal bool MonitorReadable { get; set; } = true;
        internal int? Notification { get; set; } = 5;
        internal bool Cloaked { get; set; }
        internal string? ClassName { get; set; } = "UnrealWindow";
        internal bool CaptionOrBorder { get; set; }

        public nint GetForegroundWindow() => Window;
        public nint GetShellWindow() => 22;
        public nint GetDesktopWindow() => 33;
        public bool TryGetProcessName(nint window, out string processName)
        {
            processName = Process ?? "";
            return Process is not null;
        }
        public bool TryGetWindowBounds(nint window, out PixelRect bounds)
        {
            bounds = Bounds ?? default;
            return Bounds is not null;
        }
        public bool TryGetMonitor(nint window, out PixelRect bounds, out string gdiDeviceName)
        {
            bounds = Monitor;
            gdiDeviceName = Device;
            return MonitorReadable;
        }
        public bool TryGetNotificationState(out int state)
        {
            state = Notification ?? 0;
            return Notification is not null;
        }
        public bool IsCloaked(nint window) => Cloaked;
        public bool HasCaptionOrBorder(nint window) => CaptionOrBorder;
        public string? ClassNameOf(nint window) => ClassName;
    }

    private static ForegroundScreenState Evaluate(FakeProbe probe, out string? identity, out string? process)
        => new FullscreenDetector(probe).Evaluate(out identity, out process);

    // ---------- 判定 ----------

    [Fact]
    public void Borderless_fullscreen_when_window_covers_the_monitor()
    {
        var state = Evaluate(new FakeProbe(), out var identity, out var process);
        Assert.Equal(ForegroundScreenState.FullscreenBorderless, state);
        Assert.Equal(DisplayId, identity);
        Assert.Equal("cs2.exe", process);
    }

    [Fact]
    public void Borderless_fullscreen_tolerates_two_pixel_offset()
    {
        // DPI 缩放/投影会让窗口矩形与显示器矩形差 1-2px。
        var probe = new FakeProbe { Bounds = new PixelRect(2, 0, 1922, 1080) };
        Assert.Equal(ForegroundScreenState.FullscreenBorderless, Evaluate(probe, out _, out _));
    }

    [Fact]
    public void Bordered_maximized_window_is_not_fullscreen()
    {
        // 真机实测：Windows 最大化窗口的 DWM 扩展边框被外扩到屏幕边缘，与无边框全屏同形，
        // 只靠矩形会把"窗口化最大化"误判成全屏，必须有样式闸门。
        var probe = new FakeProbe { CaptionOrBorder = true };
        Assert.Equal(ForegroundScreenState.NotFullscreen, Evaluate(probe, out _, out _));
    }

    [Fact]
    public void Bordered_window_still_counts_as_exclusive_when_the_shell_reports_d3d_fullscreen()
    {
        // 独占全屏可能仍带样式位，靠 notification == 3 兜住，别被样式闸门连坐。
        var probe = new FakeProbe { CaptionOrBorder = true, Notification = 3 };
        Assert.Equal(ForegroundScreenState.FullscreenExclusive, Evaluate(probe, out _, out _));
    }

    [Fact]
    public void Window_far_larger_than_its_monitor_is_not_fullscreen()
    {
        // 非 PMv2 进程会把逻辑像素与物理像素混用：窗口"覆盖"显示器其实是坐标系错位。
        var probe = new FakeProbe { Bounds = new PixelRect(-8, -8, 2568, 1608) };
        Assert.Equal(ForegroundScreenState.NotFullscreen, Evaluate(probe, out _, out _));
    }

    [Fact]
    public void Exclusive_fullscreen_falls_back_to_notification_state()    {
        // 独占全屏下窗口矩形可能小于显示器，靠 SHQueryUserNotificationState == 3 兜住。
        var probe = new FakeProbe { Bounds = new PixelRect(0, 0, 1280, 720), Notification = 3 };
        Assert.Equal(ForegroundScreenState.FullscreenExclusive, Evaluate(probe, out _, out _));
    }

    [Fact]
    public void Windowed_game_is_not_fullscreen()
    {
        var probe = new FakeProbe { Bounds = new PixelRect(100, 100, 1380, 820), Notification = 5 };
        Assert.Equal(ForegroundScreenState.NotFullscreen, Evaluate(probe, out _, out _));
    }

    [Fact]
    public void Busy_notification_state_is_not_treated_as_fullscreen()
    {
        // QUNS_BUSY(2) 在演示与部分 UWP 全屏下也会返回，不能当全屏。
        var probe = new FakeProbe { Bounds = new PixelRect(10, 10, 900, 600), Notification = 2 };
        Assert.Equal(ForegroundScreenState.NotFullscreen, Evaluate(probe, out _, out _));
    }

    [Fact]
    public void Shell_and_desktop_windows_are_never_fullscreen()
    {
        Assert.Equal(ForegroundScreenState.NotFullscreen, Evaluate(new FakeProbe { Window = 22 }, out _, out _));
        Assert.Equal(ForegroundScreenState.NotFullscreen, Evaluate(new FakeProbe { Window = 33 }, out _, out _));
    }

    [Theory]
    [InlineData("Progman")]
    [InlineData("WorkerW")]
    [InlineData("Shell_TrayWnd")]
    [InlineData("Windows.UI.Core.CoreWindow")]
    public void Desktop_shell_window_classes_are_never_fullscreen(string className)
    {
        var probe = new FakeProbe { ClassName = className };
        Assert.Equal(ForegroundScreenState.NotFullscreen, Evaluate(probe, out _, out _));
    }

    [Fact]
    public void Cloaked_window_is_never_fullscreen()
    {
        Assert.Equal(ForegroundScreenState.NotFullscreen, Evaluate(new FakeProbe { Cloaked = true }, out _, out _));
    }

    [Fact]
    public void Unreadable_process_name_is_unknown_not_not_fullscreen()
    {
        // 受保护进程（反作弊）取不到名字时必须是 Unknown：当成「不是全屏」会在切换瞬间误还原。
        Assert.Equal(ForegroundScreenState.Unknown, Evaluate(new FakeProbe { Process = null }, out _, out _));
    }

    [Fact]
    public void Unknown_display_identity_is_unknown()
    {
        FullscreenDetector.DisplayIdentityOverride = _ => null;
        Assert.Equal(ForegroundScreenState.Unknown, Evaluate(new FakeProbe(), out var identity, out _));
        Assert.Null(identity);
    }

    [Fact]
    public void Failed_notification_query_without_covering_bounds_is_unknown()
    {
        var probe = new FakeProbe { Bounds = new PixelRect(0, 0, 800, 600), Notification = null };
        Assert.Equal(ForegroundScreenState.Unknown, Evaluate(probe, out _, out _));
    }

    [Fact]
    public void Monitor_that_cannot_be_read_is_unknown()
    {
        Assert.Equal(ForegroundScreenState.Unknown, Evaluate(new FakeProbe { MonitorReadable = false }, out _, out _));
    }

    [Fact]
    public void Fullscreen_targets_the_monitor_the_window_is_on_not_the_primary()
    {
        // 副屏：窗口矩形与副屏矩形对齐，身份必须解析成副屏。
        FullscreenDetector.DisplayIdentityOverride = device =>
            device.EndsWith("DISPLAY2", StringComparison.OrdinalIgnoreCase) ? "ID-B" : DisplayId;
        var probe = new FakeProbe
        {
            Monitor = new PixelRect(1920, 0, 3840, 1080),
            Bounds = new PixelRect(1920, 0, 3840, 1080),
            Device = @"\\.\DISPLAY2",
        };
        Assert.Equal(ForegroundScreenState.FullscreenBorderless, Evaluate(probe, out var identity, out _));
        Assert.Equal("ID-B", identity);
    }

    // ---------- 去抖 ----------

    private static readonly DateTime T0 = new(2026, 11, 1, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Enter_needs_four_consecutive_fullscreen_samples()
    {
        var debouncer = new FullscreenDebouncer(cooldown: TimeSpan.Zero);
        for (var i = 0; i < 3; i++)
            Assert.False(debouncer.Update(ForegroundScreenState.FullscreenBorderless, T0.AddMilliseconds(i * 500)));
        Assert.True(debouncer.Update(ForegroundScreenState.FullscreenBorderless, T0.AddMilliseconds(1500)));
        Assert.True(debouncer.Committed);
    }

    [Fact]
    public void Exit_needs_only_two_samples_because_desktop_tint_is_annoying()
    {
        var debouncer = new FullscreenDebouncer(cooldown: TimeSpan.Zero);
        for (var i = 0; i < 4; i++) debouncer.Update(ForegroundScreenState.FullscreenBorderless, T0.AddMilliseconds(i * 500));
        Assert.True(debouncer.Committed);

        Assert.False(debouncer.Update(ForegroundScreenState.NotFullscreen, T0.AddSeconds(10)));
        Assert.True(debouncer.Update(ForegroundScreenState.NotFullscreen, T0.AddSeconds(10.5)));
        Assert.False(debouncer.Committed);
    }

    [Fact]
    public void Unknown_samples_do_not_leave_the_window_within_the_grace()
    {
        var debouncer = new FullscreenDebouncer(cooldown: TimeSpan.Zero);
        for (var i = 0; i < 4; i++) debouncer.Update(ForegroundScreenState.FullscreenBorderless, T0.AddMilliseconds(i * 500));
        Assert.True(debouncer.Committed);

        // 宽限期（3 秒）之内一直读不到前台：保持生效，不被一次读失败打断。
        foreach (var offset in new[] { 4.5, 5.0, 5.5, 6.0, 6.5, 7.0 })
            Assert.False(debouncer.Update(ForegroundScreenState.Unknown, T0.AddSeconds(offset)));
        Assert.True(debouncer.Committed);
        Assert.Equal(4, debouncer.SampleCount);
    }

    [Fact]
    public void Unknown_foreground_beyond_the_grace_commits_an_exit()
    {
        // 全屏窗口关闭后前台读不出任何东西：这里是「关掉窗口、只在程序退出时才还原」的最小复现。
        var debouncer = new FullscreenDebouncer(cooldown: TimeSpan.Zero);
        for (var i = 0; i < 4; i++) debouncer.Update(ForegroundScreenState.FullscreenBorderless, T0.AddMilliseconds(i * 500));
        Assert.True(debouncer.Committed);

        Assert.False(debouncer.Update(ForegroundScreenState.Unknown, T0.AddSeconds(10)));
        Assert.False(debouncer.Update(ForegroundScreenState.Unknown, T0.AddSeconds(12.5)));
        Assert.True(debouncer.Committed);

        Assert.True(debouncer.Update(ForegroundScreenState.Unknown, T0.AddSeconds(13.1)));
        Assert.False(debouncer.Committed);
    }

    [Fact]
    public void A_readable_sample_restarts_the_unknown_grace()
    {
        var debouncer = new FullscreenDebouncer(cooldown: TimeSpan.Zero);
        for (var i = 0; i < 4; i++) debouncer.Update(ForegroundScreenState.FullscreenBorderless, T0.AddMilliseconds(i * 500));
        Assert.True(debouncer.Committed);

        Assert.False(debouncer.Update(ForegroundScreenState.Unknown, T0.AddSeconds(10)));
        // 中间又能读到了：宽限期重新起算，别把交替读失败累计成退出。
        Assert.False(debouncer.Update(ForegroundScreenState.FullscreenBorderless, T0.AddSeconds(12)));
        Assert.False(debouncer.Update(ForegroundScreenState.Unknown, T0.AddSeconds(14)));
        Assert.True(debouncer.Committed);

        Assert.True(debouncer.Update(ForegroundScreenState.Unknown, T0.AddSeconds(17.1)));
        Assert.False(debouncer.Committed);
    }

    [Fact]
    public void Unknown_before_engagement_never_counts_as_an_exit()
    {
        // 进入阶段读不到前台时仍然只丢弃，不能把切换瞬间的抖动判成「从没进过全屏」。
        var debouncer = new FullscreenDebouncer(cooldown: TimeSpan.Zero);
        for (var i = 0; i < 3; i++) debouncer.Update(ForegroundScreenState.FullscreenBorderless, T0.AddMilliseconds(i * 500));
        Assert.False(debouncer.Committed);

        for (var i = 0; i < 10; i++)
            Assert.False(debouncer.Update(ForegroundScreenState.Unknown, T0.AddSeconds(5 + i)));
        Assert.False(debouncer.Committed);
        Assert.False(debouncer.HasDecision);
    }

    [Fact]
    public void Cooldown_blocks_an_immediate_flip()
    {
        var debouncer = new FullscreenDebouncer(cooldown: TimeSpan.FromSeconds(2));
        for (var i = 0; i < 4; i++) debouncer.Update(ForegroundScreenState.FullscreenBorderless, T0.AddMilliseconds(i * 500));
        Assert.True(debouncer.Committed);

        // 刚进入就立刻退出（Alt-Tab 连按）：冷却期内不许刷写。
        Assert.False(debouncer.Update(ForegroundScreenState.NotFullscreen, T0.AddMilliseconds(1600)));
        Assert.False(debouncer.Update(ForegroundScreenState.NotFullscreen, T0.AddMilliseconds(1700)));
        Assert.True(debouncer.Committed);

        // 冷却过后才允许还原。
        Assert.True(debouncer.Update(ForegroundScreenState.NotFullscreen, T0.AddSeconds(30)));
        Assert.False(debouncer.Committed);
    }

    [Fact]
    public void First_stable_windowed_state_decides_without_acting()
    {
        var debouncer = new FullscreenDebouncer(cooldown: TimeSpan.Zero);
        for (var i = 0; i < 4; i++)
            Assert.False(debouncer.Update(ForegroundScreenState.NotFullscreen, T0.AddMilliseconds(i * 500)));
        Assert.True(debouncer.HasDecision);
        Assert.False(debouncer.Committed);
    }

    [Fact]
    public void Reset_clears_the_decision_after_a_settings_change()
    {
        var debouncer = new FullscreenDebouncer(cooldown: TimeSpan.Zero);
        for (var i = 0; i < 4; i++) debouncer.Update(ForegroundScreenState.FullscreenBorderless, T0.AddMilliseconds(i * 500));
        Assert.True(debouncer.Committed);

        debouncer.Reset();
        Assert.False(debouncer.Committed);
        Assert.False(debouncer.HasDecision);
        Assert.Equal(0, debouncer.SampleCount);
    }

    // ---------- 闸门与互斥 ----------

    [Fact]
    public void Only_for_games_filter_ignores_fullscreen_apps_that_are_not_known_games()
    {
        EnableFullscreen(onlyForGames: true);
        var watcher = new FullscreenPresetWatcher(
            new FakeProbe { Process = "notepad.exe" }, new FullscreenDebouncer(cooldown: TimeSpan.Zero));

        for (var i = 0; i < 4; i++) watcher.Poll();

        Assert.Null(watcher.Status.ActivePreset);
    }

    [Fact]
    public void Disabled_switch_never_engages()
    {
        EnableFullscreen(onlyForGames: false, enabled: false);
        var watcher = new FullscreenPresetWatcher(
            new FakeProbe(), new FullscreenDebouncer(cooldown: TimeSpan.Zero));

        for (var i = 0; i < 6; i++) watcher.Poll();

        Assert.Null(watcher.Status.ActivePreset);
    }

    [Fact]
    public void Missing_preset_never_engages()
    {
        EnableFullscreen(onlyForGames: false, preset: "");
        var watcher = new FullscreenPresetWatcher(
            new FakeProbe(), new FullscreenDebouncer(cooldown: TimeSpan.Zero));

        for (var i = 0; i < 6; i++) watcher.Poll();

        Assert.Null(watcher.Status.ActivePreset);
    }

    [Fact]
    public void Fullscreen_watcher_takes_over_from_the_foreground_rule_watcher()
    {
        // 互斥：两个都开时只生效全屏方案，进程规则暂停。
        EnableFullscreen(onlyForGames: false);
        var settings = SettingsService.Current;
        settings.FilterWatcherEnabled = true;
        SettingsService.Save(settings);

        Assert.True(FullscreenPresetWatcher.SuppressesForegroundRules);

        settings.FilterWatcherEnabled = false;
        settings.FullscreenPresetEnabled = false;
        SettingsService.Save(settings);
        Assert.False(FullscreenPresetWatcher.SuppressesForegroundRules);
    }

    // ---------- 端到端（假显示 + 假 gamma） ----------

    private sealed class FakeGamma : IScreenGammaApi
    {
        internal ushort[] Ramp = LinearRamp();
        internal int Writes;
        internal bool FailAfterWrite;

        public bool IsHdr(IccDisplayInfo display) => false;
        public ushort[] Read(IccDisplayInfo display) => (ushort[])Ramp.Clone();
        public void Write(IccDisplayInfo display, ushort[] ramp)
        {
            Ramp = (ushort[])ramp.Clone();
            Writes++;
            if (FailAfterWrite) throw new InvalidOperationException("display write failed");
        }
    }

    [Fact]
    public void Fullscreen_and_program_watchers_restore_each_others_ramps_before_applying()
    {
        EnableFullscreen(onlyForGames: false, enabled: false, preset: nameof(IccFilterPreset.Vivid), channel: "gamma");
        var settings = SettingsService.Current;
        settings.FilterWatcherEnabled = true;
        settings.FilterApplyNotify = false;
        DisplayTopology.Override = () => DisplayTopology.MarkIndependent([
            new IccDisplayInfo(@"\\.\DISPLAY1", 123, 0, 0, "0001", true, DisplayId, "Screen A", true),
        ]);
        var baseline = LinearRamp();
        var gamma = new FakeGamma { Ramp = baseline.ToArray() };
        TransientGamma.ApiOverride = gamma;
        ScreenColorService.ApiOverride = gamma;
        ForegroundFilterWatcher.ForegroundProcessOverride = () => new("cs2.exe");
        ForegroundFilterWatcher.DisplayOverride = () => DisplayId;
        IccAppRuleStore.Invalidate();
        IccAppRuleStore.Save([new("cs2.exe", "", IncludeScreen: true, Screen: new(Brightness: 4))]);

        try
        {
            using var program = new ForegroundFilterWatcher();
            using var fullscreen = new FullscreenPresetWatcher(new FakeProbe(), new FullscreenDebouncer(cooldown: TimeSpan.Zero));
            program.Poll(); program.Poll();
            var programRamp = ScreenColorService.BuildRamp(new ScreenColorSettings(Brightness: 4), baseline);
            Assert.Equal(programRamp, gamma.Ramp);

            settings.FullscreenPresetEnabled = true;
            // 全屏轮询先执行，验证不需要等独立程序守护先处理开关。
            for (var i = 0; i < 4; i++) fullscreen.Poll();
            var fullscreenRamp = ScreenColorService.BuildRamp(ScreenColorSettings.ForPreset(IccFilterPreset.Vivid), baseline);
            Assert.Equal(fullscreenRamp, gamma.Ramp);
            program.Poll();

            settings.FullscreenPresetEnabled = false;
            program.Poll(); program.Poll();
            Assert.Equal(fullscreenRamp, gamma.Ramp);
            fullscreen.Poll();
            Assert.Equal(baseline, gamma.Ramp);
            program.Poll(); program.Poll();
            Assert.Equal(programRamp, gamma.Ramp);

            program.Dispose();
            Assert.Equal(baseline, gamma.Ramp);
            Assert.False(PerAppFilterExecution.RestoreOnStartup());
            Assert.False(FullscreenPendingStore.HasPending());
        }
        finally
        {
            settings.FilterWatcherEnabled = false;
            settings.FullscreenPresetEnabled = false;
            ScreenColorService.ApiOverride = null;
            ForegroundFilterWatcher.ForegroundProcessOverride = null;
            ForegroundFilterWatcher.DisplayOverride = null;
            IccAppRuleStore.Invalidate();
        }
    }

    [Fact]
    public void Orchestrator_restores_the_old_screen_owner_before_the_other_channel_can_take_over()
    {
        var settings = SettingsService.Current;
        settings.FilterWatcherEnabled = true;
        settings.FullscreenPresetEnabled = false;
        settings.FullscreenPresetOnlyForGames = false;
        settings.FullscreenPresetChannel = "gamma";
        settings.FullscreenPresetName = nameof(IccFilterPreset.Vivid);
        DisplayTopology.Override = () => DisplayTopology.MarkIndependent([
            new IccDisplayInfo(@"\\.\DISPLAY1", 123, 0, 0, "0001", true, DisplayId, "Screen A", true),
        ]);
        var gamma = new FakeGamma { Ramp = LinearRamp() };
        TransientGamma.ApiOverride = gamma;
        ScreenColorService.ApiOverride = gamma;
        FullscreenPresetWatcher.ProbeFactory = () => new FakeProbe();
        ForegroundFilterWatcher.ForegroundProcessOverride = () => new("cs2.exe");
        ForegroundFilterWatcher.DisplayOverride = () => DisplayId;
        IccAppRuleStore.Invalidate();
        IccAppRuleStore.Save([new("cs2.exe", "", IncludeScreen: true, Screen: new(Brightness: 4))]);
        try
        {
            using var session = new PerformanceSessionService();
            using var guard = new GameSessionOrchestrator(session);
            guard.PollScreen(false);
            guard.PollScreen(false);
            Assert.True(PerAppFilterExecution.HasPending);
            settings.FullscreenPresetEnabled = true;
            for (var i = 0; i < 4; i++) guard.PollScreen(false);
            Assert.False(PerAppFilterExecution.HasPending);
            Assert.True(FullscreenPendingStore.HasPending());
            Assert.Equal(LinearRamp(), FullscreenPendingStore.Load()!.Original);
            guard.PollScreen(true);
            Assert.Equal(LinearRamp(), gamma.Ramp);
            Assert.False(FullscreenPendingStore.HasPending());
        }
        finally
        {
            settings.FilterWatcherEnabled = settings.FullscreenPresetEnabled = false;
            ScreenColorService.ApiOverride = null;
            FullscreenPresetWatcher.ProbeFactory = null;
            ForegroundFilterWatcher.ForegroundProcessOverride = null;
            ForegroundFilterWatcher.DisplayOverride = null;
            IccAppRuleStore.Invalidate();
        }
    }

    private static ushort[] LinearRamp() => Enumerable.Range(0, 768).Select(i => (ushort)((i % 256) * 257)).ToArray();

    /// <summary>驱动读回永远不一致（拒收曲线）：用来验证「拒收后回滚」的两条分支。</summary>
    private sealed class RejectingGamma : IScreenGammaApi
    {
        private static readonly ushort[] Linear = LinearRamp();
        internal bool FailRollback { get; init; }
        internal int Writes;

        public bool IsHdr(IccDisplayInfo display) => false;

        // 永远返回线性曲线：写进去的请求曲线读回来必然不一致。
        public ushort[] Read(IccDisplayInfo display) => (ushort[])Linear.Clone();

        public void Write(IccDisplayInfo display, ushort[] ramp)
        {
            Writes++;
            // 第 1 次是请求曲线（读回会被拒），第 2 次是回滚写原曲线。
            if (Writes >= 2 && FailRollback) throw new InvalidOperationException("模拟回滚写屏失败");
        }
    }

    [Fact]
    public void Rejected_curve_rolls_back_to_the_original_and_drops_the_credential()
    {
        // 回滚成功 = 屏幕已回到原曲线，凭证没有存在的必要（以前的文案说「备份已保留」，到这里是错的）。
        DisplayTopology.Override = () => DisplayTopology.MarkIndependent([
            new IccDisplayInfo(@"\\.\DISPLAY1", 123, 0, 0, "0001", true, DisplayId, "Screen A", true),
        ]);
        var gamma = new RejectingGamma();
        TransientGamma.ApiOverride = gamma;
        var logged = new List<string>();
        ErrorLog.WriteOverride = logged.Add;
        try
        {
            var ex = Assert.Throws<InvalidOperationException>(() => { _ = TransientGamma.Apply(DisplayId, IccFilterPreset.Vivid); });

            Assert.Equal(Str.T("Str.ColorRollbackRestored"), ex.Message);
            Assert.Equal(2, gamma.Writes);
            Assert.False(File.Exists(FullscreenPendingStore.FilePath));
            Assert.Empty(logged);
        }
        finally { ErrorLog.WriteOverride = null; }
    }

    [Fact]
    public void Failed_rollback_keeps_the_restore_credential_and_lands_in_the_error_log()
    {
        // 回滚也失败：屏上可能停着一套没被接受的 LUT。凭证必须留着，否则下次启动「没有待还原记录」，
        // 用户就只能靠手动还原；错误也不能再被 catch {} 吞掉。
        DisplayTopology.Override = () => DisplayTopology.MarkIndependent([
            new IccDisplayInfo(@"\\.\DISPLAY1", 123, 0, 0, "0001", true, DisplayId, "Screen A", true),
        ]);
        TransientGamma.ApiOverride = new RejectingGamma { FailRollback = true };
        var logged = new List<string>();
        ErrorLog.WriteOverride = logged.Add;
        try
        {
            var ex = Assert.Throws<InvalidOperationException>(() => { _ = TransientGamma.Apply(DisplayId, IccFilterPreset.Vivid); });

            Assert.Equal(Str.T("Str.ColorRollbackFailed"), ex.Message);
            Assert.True(File.Exists(FullscreenPendingStore.FilePath));
            Assert.Single(logged);
            Assert.Contains("FullscreenGammaRollback", logged[0]);
        }
        finally { ErrorLog.WriteOverride = null; }
    }

    [Fact]
    public void A_write_error_that_changed_the_ramp_keeps_a_receipt_the_restore_command_can_use()
    {
        DisplayTopology.Override = () => DisplayTopology.MarkIndependent([
            new IccDisplayInfo(@"\\.\DISPLAY1", 123, 0, 0, "0001", true, DisplayId, "Screen A", true),
        ]);
        var baseline = LinearRamp();
        var gamma = new FakeGamma { Ramp = baseline.ToArray(), FailAfterWrite = true };
        TransientGamma.ApiOverride = gamma;

        Assert.Throws<InvalidOperationException>(() => TransientGamma.Apply(DisplayId, IccFilterPreset.Vivid));
        Assert.False(baseline.SequenceEqual(gamma.Ramp));
        Assert.True(FullscreenPendingStore.HasPending());

        var pending = Assert.IsType<FullscreenPending>(FullscreenPendingStore.Load());
        Assert.Equal(FullscreenPendingStore.LegacyVersion, pending.Version);
        var owner = Assert.IsType<FilterRecoveryOwner>(pending.Owner);
        using var live = new StringWriter();
        Assert.Equal(0, CliHost.Run(["-FilterRestore", "-Json"], live));
        Assert.Equal(1, gamma.Writes);
        Assert.True(FullscreenPendingStore.HasPending());

        // PID exists but belongs to a different process lifetime, so logon recovery can proceed.
        FullscreenPendingStore.Save(pending with { Owner = owner with { StartedUtcTicks = owner.StartedUtcTicks - 1 } });
        using var failed = new StringWriter();
        Assert.Equal(1, CliHost.Run(["-FilterRestore", "-Json"], failed));
        using var failure = JsonDocument.Parse(failed.ToString());
        Assert.Equal(1, failure.RootElement.GetProperty("errors").GetArrayLength());
        Assert.True(FullscreenPendingStore.HasPending());

        gamma.FailAfterWrite = false;
        using var succeeded = new StringWriter();
        Assert.Equal(0, CliHost.Run(["-FilterRestore", "-Json"], succeeded));
        Assert.Equal(baseline, gamma.Ramp);
        Assert.False(FullscreenPendingStore.HasPending());
    }

    [Fact]
    public void Fullscreen_icc_keeps_the_desktop_association_and_manual_backup_across_a_failed_restore()
    {
        using var display = new MultiDisplayColorTests();
        FullscreenDetector.DisplayIdentityOverride = _ => "A";
        EnableFullscreen(onlyForGames: false, channel: FullscreenPresetWatcher.ChannelIcc);
        IccFilterService.Apply(IccFilterPreset.Warm, "A");
        var desktop = display.Profiles["A"].ToArray();
        var hadReceiptAtWrite = false;
        display.BeforeIccWrite = () => hadReceiptAtWrite = FullscreenPendingStore.HasPending();

        using var watcher = new FullscreenPresetWatcher(new FakeProbe(), new FullscreenDebouncer(cooldown: TimeSpan.Zero));
        for (var i = 0; i < 4; i++) watcher.Poll();
        Assert.NotNull(watcher.Status.ActivePreset);
        Assert.True(hadReceiptAtWrite);
        Assert.Equal("FpsTune-Vivid-v4.icc", display.Profiles["A"].Last());
        display.BeforeIccWrite = null;

        display.IgnoreIccRestore = true;
        SettingsService.Current.FullscreenPresetEnabled = false;
        watcher.Poll();
        Assert.True(FullscreenPendingStore.HasPending());
        Assert.True(IccFilterService.HasRestorableBackup("A"));

        display.IgnoreIccRestore = false;
        Assert.True(FullscreenPresetWatcher.RestoreOnStartup());
        Assert.False(FullscreenPendingStore.HasPending());
        Assert.Equal(desktop, display.Profiles["A"]);
        Assert.True(IccFilterService.Restore("A"));
        Assert.Equal(new[] { "a.icm" }, display.Profiles["A"]);
    }

    [Fact]
    public void Missing_fullscreen_icc_backup_preserves_the_marker_for_recovery()
    {
        using var display = new MultiDisplayColorTests();
        FullscreenDetector.DisplayIdentityOverride = _ => "A";
        EnableFullscreen(onlyForGames: false, channel: FullscreenPresetWatcher.ChannelIcc);
        var watcher = new FullscreenPresetWatcher(new FakeProbe(), new FullscreenDebouncer(cooldown: TimeSpan.Zero));
        for (var i = 0; i < 4; i++) watcher.Poll();
        var path = Assert.Single(Directory.GetFiles(Path.Combine(display.Root, "icc", "fullscreen"), "backup-*.json"));
        var saved = File.ReadAllBytes(path);
        File.Delete(path);
        watcher.Dispose();
        Assert.True(FullscreenPendingStore.HasPending());
        Assert.False(FullscreenPresetWatcher.RestoreOnStartup());
        File.WriteAllBytes(path, saved);
        Assert.True(FullscreenPresetWatcher.RestoreOnStartup());
        Assert.Equal(["a.icm"], display.Profiles["A"]);
    }

    [Fact]
    public void Fullscreen_disposal_cannot_restore_or_delete_a_replacement_receipt()
    {
        using var display = new MultiDisplayColorTests();
        FullscreenDetector.DisplayIdentityOverride = _ => "A";
        EnableFullscreen(onlyForGames: false, channel: FullscreenPresetWatcher.ChannelIcc);
        var watcher = new FullscreenPresetWatcher(new FakeProbe(), new FullscreenDebouncer(cooldown: TimeSpan.Zero));
        for (var i = 0; i < 4; i++) watcher.Poll();
        var current = Assert.IsType<FullscreenPending>(FullscreenPendingStore.Load());
        var newer = current with { AppliedAt = current.AppliedAt.AddSeconds(10) };
        FullscreenPendingStore.Save(newer);
        display.Writes.Clear();
        watcher.Dispose();
        Assert.Equal(newer, FullscreenPendingStore.Load());
        Assert.Empty(display.Writes);
    }

    [Fact]
    public void Fullscreen_receipt_blocks_program_and_manual_baseline_capture()
    {
        using var display = new MultiDisplayColorTests();
        FullscreenDetector.DisplayIdentityOverride = _ => "A";
        EnableFullscreen(onlyForGames: false, channel: FullscreenPresetWatcher.ChannelIcc);
        using var watcher = new FullscreenPresetWatcher(new FakeProbe(), new FullscreenDebouncer(cooldown: TimeSpan.Zero));
        for (var i = 0; i < 4; i++) watcher.Poll();
        Assert.True(FullscreenPendingStore.HasPending());
        display.Writes.Clear();
        Assert.Throws<InvalidOperationException>(() => PerAppFilterExecution.Apply("A", new("game.exe", "generated:Warm")));
        Assert.Throws<InvalidOperationException>(() => IccFilterService.Apply(IccFilterPreset.Cool, "A"));
        Assert.Empty(display.Writes);
        Assert.False(PerAppFilterExecution.HasPending);
    }

    [Fact]
    public void Fullscreen_icc_still_restores_receipts_from_the_legacy_backup_directory()
    {
        using var display = new MultiDisplayColorTests();
        IccFilterService.Apply(IccFilterPreset.Vivid, "A");
        FullscreenPendingStore.Save(new FullscreenPending(FullscreenPendingStore.LegacyVersion, "A",
            FullscreenPresetWatcher.ChannelIcc, nameof(IccFilterPreset.Vivid), DateTime.Now));

        Assert.True(FullscreenPresetWatcher.RestoreOnStartup());
        Assert.False(FullscreenPendingStore.HasPending());
        Assert.Equal(new[] { "a.icm" }, display.Profiles["A"]);
        Assert.False(IccFilterService.HasRestorableBackup("A"));
    }

    [Fact]
    public void Fullscreen_engage_applies_on_top_of_the_current_ramp_and_restores_the_snapshot()
    {
        EnableFullscreen(onlyForGames: true, preset: nameof(IccFilterPreset.Vivid), channel: "gamma");
        DisplayTopology.Override = () => DisplayTopology.MarkIndependent([
            new IccDisplayInfo(@"\\.\DISPLAY1", 123, 0, 0, "0001", true, DisplayId, "Screen A", true),
        ]);

        // 用户已经在「画面与色彩」里调过：当前 ramp 不是线性。
        var gamma = new FakeGamma { Ramp = ScreenColorService.BuildRamp(new ScreenColorSettings(Contrast: 104), LinearRamp()) };
        var userRamp = (ushort[])gamma.Ramp.Clone();
        TransientGamma.ApiOverride = gamma;

        var probe = new FakeProbe();
        var watcher = new FullscreenPresetWatcher(probe, new FullscreenDebouncer(cooldown: TimeSpan.Zero));

        for (var i = 0; i < 4; i++) watcher.Poll();
        Assert.NotNull(watcher.Status.ActivePreset);
        Assert.NotEqual(userRamp, gamma.Ramp);
        Assert.True(File.Exists(FullscreenPendingStore.FilePath));

        // 退出全屏 → 写回进入时的快照，而不是硬件默认曲线。
        probe.Bounds = new PixelRect(100, 100, 900, 600);
        probe.Notification = 5;
        for (var i = 0; i < 2; i++) watcher.Poll();

        Assert.Null(watcher.Status.ActivePreset);
        Assert.Equal(userRamp, gamma.Ramp);
        Assert.False(File.Exists(FullscreenPendingStore.FilePath));
    }

    [Theory]
    [InlineData(true)]   // 前台句柄归零：窗口被销毁、系统没回落到任何窗口
    [InlineData(false)]  // 前台落回本程序窗口：进程名读不出来
    public void Closing_the_fullscreen_window_reverts_without_waiting_for_app_exit(bool foregroundGone)
    {
        // 用户视角的原始投诉：关掉游戏窗口后屏幕颜色一直偏着，只有退出程序才还原。
        // 宽限期在测试里设成 0，避免真等 3 秒；产品用默认 3 秒。
        EnableFullscreen(onlyForGames: false, preset: nameof(IccFilterPreset.Vivid), channel: "gamma");
        DisplayTopology.Override = () => DisplayTopology.MarkIndependent([
            new IccDisplayInfo(@"\\.\DISPLAY1", 123, 0, 0, "0001", true, DisplayId, "Screen A", true),
        ]);

        var gamma = new FakeGamma { Ramp = LinearRamp() };
        var userRamp = (ushort[])gamma.Ramp.Clone();
        TransientGamma.ApiOverride = gamma;

        var probe = new FakeProbe();
        var watcher = new FullscreenPresetWatcher(probe,
            new FullscreenDebouncer(cooldown: TimeSpan.Zero, unknownGrace: TimeSpan.Zero));

        for (var i = 0; i < 4; i++) watcher.Poll();
        Assert.NotNull(watcher.Status.ActivePreset);
        Assert.NotEqual(userRamp, gamma.Ramp);

        if (foregroundGone) probe.Window = 0;
        else probe.Process = null;

        watcher.Poll();

        Assert.Null(watcher.Status.ActivePreset);
        Assert.Equal(userRamp, gamma.Ramp);
        Assert.False(File.Exists(FullscreenPendingStore.FilePath));
    }

    [Fact]
    public void Pending_receipt_from_a_crashed_run_is_restored_on_next_start()
    {
        DisplayTopology.Override = () => DisplayTopology.MarkIndependent([
            new IccDisplayInfo(@"\\.\DISPLAY1", 123, 0, 0, "0001", true, DisplayId, "Screen A", true),
        ]);
        var gamma = new FakeGamma { Ramp = LinearRamp() };
        TransientGamma.ApiOverride = gamma;

        var original = (ushort[])gamma.Ramp.Clone();
        var expected = ScreenColorService.BuildRamp(ScreenColorSettings.ForPreset(IccFilterPreset.Vivid), original);

        // 模拟「应用后进程被杀」：屏上是 expected，磁盘上留着凭证。
        gamma.Ramp = (ushort[])expected.Clone();
        FullscreenPendingStore.Save(new FullscreenPending(
            FullscreenPendingStore.CurrentVersion, DisplayId, FullscreenPresetWatcher.ChannelGamma,
            nameof(IccFilterPreset.Vivid), DateTime.Now, original, expected));

        Assert.True(FullscreenPresetWatcher.RestoreOnStartup());
        Assert.Equal(original, gamma.Ramp);
        Assert.False(File.Exists(FullscreenPendingStore.FilePath));
    }

    [Fact]
    public void Pending_receipt_is_cleared_when_the_screen_already_holds_the_original_curve()
    {
        DisplayTopology.Override = () => DisplayTopology.MarkIndependent([
            new IccDisplayInfo(@"\\.\DISPLAY1", 123, 0, 0, "0001", true, DisplayId, "Screen A", true),
        ]);
        var gamma = new FakeGamma { Ramp = LinearRamp() };
        TransientGamma.ApiOverride = gamma;

        var original = (ushort[])gamma.Ramp.Clone();
        var expected = ScreenColorService.BuildRamp(ScreenColorSettings.ForPreset(IccFilterPreset.Vivid), original);
        FullscreenPendingStore.Save(new FullscreenPending(
            FullscreenPendingStore.CurrentVersion, DisplayId, FullscreenPresetWatcher.ChannelGamma,
            nameof(IccFilterPreset.Vivid), DateTime.Now, original, expected));

        // 屏上已经是原始曲线（例如用户自己还原过）：不应报“被外部接管”，凭证也不该留。
        Assert.True(FullscreenPresetWatcher.RestoreOnStartup());
        Assert.Equal(original, gamma.Ramp);
        Assert.False(File.Exists(FullscreenPendingStore.FilePath));
    }

    [Fact]
    public void Startup_restore_refuses_to_overwrite_when_the_user_changed_colors_meanwhile()
    {
        DisplayTopology.Override = () => DisplayTopology.MarkIndependent([
            new IccDisplayInfo(@"\\.\DISPLAY1", 123, 0, 0, "0001", true, DisplayId, "Screen A", true),
        ]);
        var gamma = new FakeGamma { Ramp = LinearRamp() };
        TransientGamma.ApiOverride = gamma;

        var original = (ushort[])gamma.Ramp.Clone();
        var expected = ScreenColorService.BuildRamp(ScreenColorSettings.ForPreset(IccFilterPreset.Vivid), original);
        FullscreenPendingStore.Save(new FullscreenPending(
            FullscreenPendingStore.CurrentVersion, DisplayId, FullscreenPresetWatcher.ChannelGamma,
            nameof(IccFilterPreset.Vivid), DateTime.Now, original, expected));

        // 屏上已经不是我们写的那一版：拒绝覆盖，并保留凭证。
        var foreign = ScreenColorService.BuildRamp(new ScreenColorSettings(Gamma: 1.2), original);
        gamma.Ramp = (ushort[])foreign.Clone();

        Assert.False(FullscreenPresetWatcher.RestoreOnStartup());
        Assert.Equal(foreign, gamma.Ramp);
        Assert.True(File.Exists(FullscreenPendingStore.FilePath));
    }

    [Fact]
    public void Simultaneous_program_and_fullscreen_claims_on_the_same_output_block_both_recovery_paths()
    {
        DisplayTopology.Override = () => DisplayTopology.MarkIndependent([
            new IccDisplayInfo(@"\\.\DISPLAY1", 123, 0, 0, "0001", true, DisplayId, "Screen A", true),
        ]);
        var gamma = new FakeGamma { Ramp = LinearRamp() };
        TransientGamma.ApiOverride = gamma;
        var pending = TransientGamma.Apply(DisplayId, IccFilterPreset.Vivid);
        var path = Path.Combine(_root, "game-filters", "perapp-pending.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(new
        {
            SchemaVersion = 2, Identity = DisplayId, ProcessName = "fixture.exe", Preset = "test", CreatedAt = DateTime.Now
        }));
        Assert.Throws<InvalidOperationException>(() => PerAppFilterExecution.RestoreOnStartup());
        Assert.False(FullscreenPresetWatcher.RestoreOnStartup());
        Assert.Equal(1, gamma.Writes);
        Assert.True(FullscreenPendingStore.HasPending());
        Assert.True(File.Exists(path));
        File.Delete(path);
        Assert.True(FullscreenPresetWatcher.RestoreOnStartup());
        Assert.Equal(pending.Original, gamma.Ramp);
    }

    [Fact]
    public void Unknown_foreground_does_not_bypass_game_only_fullscreen_grace()
    {
        EnableFullscreen(onlyForGames: true);
        DisplayTopology.Override = () => DisplayTopology.MarkIndependent([
            new IccDisplayInfo(@"\\.\DISPLAY1", 123, 0, 0, "0001", true, DisplayId, "Screen A", true),
        ]);
        var gamma = new FakeGamma { Ramp = LinearRamp() };
        TransientGamma.ApiOverride = gamma;
        var probe = new FakeProbe();
        using var watcher = new FullscreenPresetWatcher(probe, new FullscreenDebouncer(cooldown: TimeSpan.Zero));
        for (var i = 0; i < 4; i++) watcher.Poll();
        Assert.True(watcher.Applied);
        probe.Window = 0;
        for (var i = 0; i < 4; i++) watcher.Poll();
        Assert.True(watcher.Applied);
        Assert.Equal(1, gamma.Writes);
    }

    private static void EnableFullscreen(bool onlyForGames, bool enabled = true,
        string preset = nameof(IccFilterPreset.Vivid), string channel = "gamma")
    {
        var settings = SettingsService.Current;
        settings.FullscreenPresetEnabled = enabled;
        settings.FullscreenPresetOnlyForGames = onlyForGames;
        settings.FullscreenPresetName = preset;
        settings.FullscreenPresetChannel = channel;
        SettingsService.Save(settings);
    }
}
