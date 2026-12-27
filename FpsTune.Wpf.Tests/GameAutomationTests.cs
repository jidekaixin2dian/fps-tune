using System.Buffers.Binary;
using FpsTune.Wpf.Core;
using FpsTune.Wpf.Services;
using Xunit;

namespace FpsTune.Wpf.Tests;

/// <summary>
/// 0.4.0 续轮：游戏自动化套件专项。
/// 启动/退出边沿状态机、自动开局准备的执行与跳过、自动最高刷新率的切换与还原、
/// 本局小结通知构造。全部注入 fake，不触碰真实显示器、准备流程与录制。
/// </summary>
[Collection("BackupService serial")]
public sealed class GameAutomationTests : IDisposable
{
    private readonly string _dir;

    public GameAutomationTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "fps-tune-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        AutoProfileActivityStore.OverrideDir = _dir;
        UserDataPaths.RootOverride = _dir;
    }

    public void Dispose()
    {
        AutoProfileActivityStore.OverrideDir = null;
        UserDataPaths.RootOverride = null;
        TrayService.NotifyOverride = null;
        NativeProcessScheduling.ReadOverride = null;
        NativeProcessScheduling.WriteAffinityOverride = null;
        NativeProcessScheduling.WritePriorityOverride = null;
    }

    private static StateStore.GameProfile Game(string name = "Fixture", string exe = @"C:\Games\Fixture.exe")
        => new("g1", exe, name, DateTime.Now);

    private static IccDisplayInfo Display(string device = @"\\.\DISPLAY1")
        => new(device, 1u, 0, 0u, "sub", true, FriendlyName: "主显示器");

    [Fact]
    public void Automation_disarms_its_timer_and_skips_discovery_when_disabled_then_resumes_on_setting_change()
    {
        var settings = SettingsService.Current;
        var old = (settings.AutoPreparationEnabled, settings.AutoRefreshBoostEnabled, settings.AutoAffinityIsolateEnabled);
        (settings.AutoPreparationEnabled, settings.AutoRefreshBoostEnabled, settings.AutoAffinityIsolateEnabled) = (false, false, false);
        try
        {
            var calls = 0;
            using var service = new GameSessionAutomationService
            {
                GamesProvider = () => { calls++; return []; },
            };
            service.Start();
            service.Poll();
            Assert.False(service.IsPollingScheduled);
            Assert.Equal(0, calls);
            settings.AutoPreparationEnabled = true;
            service.ApplySettings();
            Assert.True(service.IsPollingScheduled);
            Assert.True(calls > 0);
            settings.AutoPreparationEnabled = false;
            service.ApplySettings();
            Assert.False(service.IsPollingScheduled);
            var afterDisable = calls;
            service.Poll();
            Assert.Equal(afterDisable, calls);
        }
        finally { (settings.AutoPreparationEnabled, settings.AutoRefreshBoostEnabled, settings.AutoAffinityIsolateEnabled) = old; }
    }

    [Fact]
    public void Automation_retries_pending_restore_after_all_switches_are_off_without_scanning_processes()
    {
        var settings = SettingsService.Current;
        var old = (settings.AutoPreparationEnabled, settings.AutoRefreshBoostEnabled, settings.AutoAffinityIsolateEnabled);
        var oldBackoff = GameSessionAutomationService.RefreshRetryBackoff;
        (settings.AutoPreparationEnabled, settings.AutoRefreshBoostEnabled, settings.AutoAffinityIsolateEnabled) = (false, true, false);
        GameSessionAutomationService.RefreshRetryBackoff = TimeSpan.Zero;
        try
        {
            var display = Display();
            var fake = new FlakyModeApi();
            var discoveries = 0;
            var running = false;
            using var service = new GameSessionAutomationService
            {
                GamesProvider = () => { discoveries++; return [Game()]; },
                Probe = _ => new(running ? new GameProcessRun(100, 1) : null),
                ModeApi = fake,
                DisplaysProvider = () => [display],
            };
            service.Poll();
            running = true;
            service.Poll();
            Assert.Equal(165, fake.Hz(display.GdiDeviceName));

            var beforeDisable = discoveries;
            fake.FailDevice = display.GdiDeviceName;
            settings.AutoRefreshBoostEnabled = false;
            service.ApplySettings();
            Assert.Equal(165, fake.Hz(display.GdiDeviceName));
            fake.FailDevice = null;
            service.Poll();
            Assert.Equal(60, fake.Hz(display.GdiDeviceName));
            Assert.Equal(beforeDisable, discoveries);
        }
        finally
        {
            GameSessionAutomationService.RefreshRetryBackoff = oldBackoff;
            (settings.AutoPreparationEnabled, settings.AutoRefreshBoostEnabled, settings.AutoAffinityIsolateEnabled) = old;
        }
    }

    [Fact]
    public void Automation_runs_preparation_on_launch_edge_once_per_launch()
    {
        var settings = SettingsService.Current;
        var oldPrep = settings.AutoPreparationEnabled;
        var oldRefresh = settings.AutoRefreshBoostEnabled;
        settings.AutoPreparationEnabled = true;
        settings.AutoRefreshBoostEnabled = false;
        try
        {
            var runs = new List<string>();
            var game = Game();
            var running = false;
            using var service = new GameSessionAutomationService
            {
                GamesProvider = () => [game],
                Probe = _ => new GameProcessObservation(running ? new GameProcessRun(100, 1) : null),
                PreparationResolver = _ => new GamePreparationOptions { Configured = true, CleanMemory = false, ApplyIcc = true, IccPreset = IccFilterPreset.Warm, DisplayIdentity = "DISPLAY1" },
                PreparationRunner = (options, exe, gameAlreadyStarted) =>
                {
                    Assert.True(gameAlreadyStarted);
                    runs.Add(exe);
                    return Task.FromResult<IReadOnlyList<PreparationStep>>([new("s", true, "ok")]);
                },
            };
            service.Poll(); // 基线：应用启动时游戏已在运行不算启动
            Assert.Empty(runs);
            running = true; service.Poll(); // 启动边沿 → 执行一次
            service.Poll(); // 已在运行：不是新边沿
            running = false; service.Poll();
            running = true; service.Poll(); // 再次启动 → 再执行
            Assert.Equal(2, runs.Count);
            Assert.All(runs, exe => Assert.Equal(game.ExePath, exe));
            var details = AutoProfileActivityStore.Load().Where(e => e.Kind == AutoProfileActivityStore.KindInfo).ToList();
            Assert.True(details.Count >= 2);
        }
        finally
        {
            settings.AutoPreparationEnabled = oldPrep;
            settings.AutoRefreshBoostEnabled = oldRefresh;
            SettingsService.Save(settings);
        }
    }

    [Fact]
    public void Automation_skips_preparation_without_a_configured_plan()
    {
        var settings = SettingsService.Current;
        var oldPrep = settings.AutoPreparationEnabled;
        var oldRefresh = settings.AutoRefreshBoostEnabled;
        settings.AutoPreparationEnabled = true;
        settings.AutoRefreshBoostEnabled = false;
        try
        {
            var runs = 0;
            var game = Game();
            var running = false;
            using var service = new GameSessionAutomationService
            {
                GamesProvider = () => [game],
                Probe = _ => new GameProcessObservation(running ? new GameProcessRun(100, 1) : null),
                PreparationResolver = _ => new GamePreparationOptions { Configured = false },
                PreparationRunner = (options, exe, gameAlreadyStarted) => { runs++; return Task.FromResult<IReadOnlyList<PreparationStep>>([]); },
            };
            service.Poll();
            running = true; service.Poll();
            Assert.Equal(0, runs); // 未配置方案：跳过并记录
        }
        finally
        {
            settings.AutoPreparationEnabled = oldPrep;
            settings.AutoRefreshBoostEnabled = oldRefresh;
            SettingsService.Save(settings);
        }
    }

    [Fact]
    public void Automation_engages_max_refresh_on_start_and_restores_after_all_games_exit()
    {
        var settings = SettingsService.Current;
        var oldPrep = settings.AutoPreparationEnabled;
        var oldRefresh = settings.AutoRefreshBoostEnabled;
        settings.AutoPreparationEnabled = false;
        settings.AutoRefreshBoostEnabled = true;
        var display = Display();
        var fake = new FakeModeApi(currentHz: 60);
        try
        {
            var game = Game();
            var running = false;
            using var service = new GameSessionAutomationService
            {
                GamesProvider = () => [game],
                ModeApi = fake,
                DisplaysProvider = () => [display],
                Probe = _ => new GameProcessObservation(running ? new GameProcessRun(100, 1) : null),
            };
            service.Poll(); // 基线
            running = true; service.Poll(); // 启动 → 60 → 165
            Assert.Equal(165, fake.CurrentHz);
            Assert.Equal([(display.GdiDeviceName, 165)], fake.Applied);
            running = false; service.Poll(); // 全部退出 → 还原 60
            Assert.Equal(60, fake.CurrentHz);
            Assert.Equal(2, fake.Applied.Count);
            Assert.Equal((display.GdiDeviceName, 60), fake.Applied[1]);
        }
        finally
        {
            settings.AutoPreparationEnabled = oldPrep;
            settings.AutoRefreshBoostEnabled = oldRefresh;
            SettingsService.Save(settings);
        }
    }

    [Fact]
    public void Automation_disabling_switch_mid_game_restores_immediately()
    {
        var settings = SettingsService.Current;
        var oldPrep = settings.AutoPreparationEnabled;
        var oldRefresh = settings.AutoRefreshBoostEnabled;
        settings.AutoPreparationEnabled = false;
        settings.AutoRefreshBoostEnabled = true;
        var display = Display();
        var fake = new FakeModeApi(currentHz: 60);
        try
        {
            var game = Game();
            var running = false;
            using var service = new GameSessionAutomationService
            {
                GamesProvider = () => [game],
                ModeApi = fake,
                DisplaysProvider = () => [display],
                Probe = _ => new GameProcessObservation(running ? new GameProcessRun(100, 1) : null),
            };
            service.Poll();
            running = true; service.Poll();
            Assert.Equal(165, fake.CurrentHz);
            // 游戏运行中关闭开关：立即还原，不留挂起状态
            settings.AutoRefreshBoostEnabled = false;
            service.ApplySettings();
            Assert.Equal(60, fake.CurrentHz);
            Assert.Equal(2, fake.Applied.Count);
        }
        finally
        {
            settings.AutoPreparationEnabled = oldPrep;
            settings.AutoRefreshBoostEnabled = oldRefresh;
            SettingsService.Save(settings);
        }
    }

    [Theory]
    [InlineData("crash")]
    [InlineData("readback-error")]
    [InlineData("hotplug")]
    [InlineData("drift")]
    [InlineData("blocked-journal")]
    [InlineData("new-boot")]
    [InlineData("lost-while-active")]
    [InlineData("corrupt-before")]
    public void Refresh_boost_recovers_only_its_exact_mode_and_physical_display(string fault)
    {
        var settings = SettingsService.Current;
        var previous = (settings.AutoPreparationEnabled, settings.AutoRefreshBoostEnabled);
        var oldBoot = RebootComparison.BootOverride;
        var boot = Guid.NewGuid();
        RebootComparison.BootOverride = () => boot;
        var original = Display() with { Identity = "panel-A" };
        var display = original;
        var api = new FakeModeApi(60) { FailReadAfterWrite = fault == "readback-error" };
        var running = false;
        GameSessionAutomationService Session() => new()
        {
            GamesProvider = () => [Game()],
            ModeApi = api,
            DisplaysProvider = () => [display],
            Probe = _ => new(running ? new GameProcessRun(100, 1) : null)
        };
        try
        {
            settings.AutoPreparationEnabled = false;
            settings.AutoRefreshBoostEnabled = true;
            if (fault == "blocked-journal") File.WriteAllText(Path.Combine(_dir, "session"), "blocked");
            // Deliberately drop this service without Dispose to model an unclean exit.
            var first = Session();
            first.Poll();
            running = true;
            first.Poll();
            if (fault == "blocked-journal")
            {
                Assert.Empty(api.Applied);
                return;
            }
            if (fault != "readback-error") Assert.Equal(165, api.CurrentHz);
            if (fault == "hotplug") display = original with { Identity = "panel-B" };
            if (fault == "drift") api.CurrentHz = 120;
            if (fault == "new-boot") boot = Guid.NewGuid();
            settings.AutoRefreshBoostEnabled = false;
            var receipt = Path.Combine(_dir, "session", "refresh-pending.json");
            if (fault == "lost-while-active")
            {
                File.Delete(receipt);
                first.Poll();
                Assert.Equal(60, api.CurrentHz);
                Assert.False(first.NeedsRecovery);
                Assert.False(File.Exists(receipt));
                return;
            }
            if (fault == "corrupt-before")
            {
                var data = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(receipt))!;
                data["Entries"]![0]!["Before"]!["Hz"] = 120;
                File.WriteAllText(receipt, data.ToJsonString());
                using var recovery = Session();
                recovery.Poll();
                Assert.Equal(165, api.CurrentHz);
                Assert.True(recovery.NeedsRecovery);
                Assert.True(File.Exists(receipt));
                return;
            }
            if (fault is "hotplug" or "drift")
            {
                first.Poll();
                Assert.Single(api.Applied);
                display = original;
            }
            using var restarted = Session();
            restarted.Poll();
            restarted.Poll();
            Assert.Equal(fault switch { "drift" => 120, "new-boot" => 165, _ => 60 }, api.CurrentHz);
            Assert.Equal(fault is "drift" or "new-boot" ? 1 : 2, api.Applied.Count);
            Assert.False(restarted.NeedsRecovery);
        }
        finally
        {
            RebootComparison.BootOverride = oldBoot;
            (settings.AutoPreparationEnabled, settings.AutoRefreshBoostEnabled) = previous;
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Refresh_and_manual_resolution_must_not_capture_each_others_temporary_baseline(bool manualFirst)
    {
        using var display = new ResolutionTests.Fixture { Current = new(2560, 1440, 60) };
        var settings = SettingsService.Current;
        var original = (settings.AutoPreparationEnabled, settings.AutoRefreshBoostEnabled);
        var running = false;
        settings.AutoPreparationEnabled = false;
        settings.AutoRefreshBoostEnabled = true;
        try
        {
            using var service = new GameSessionAutomationService
            {
                ModeApi = display,
                DisplaysProvider = () => [display.Display],
                GamesProvider = () => [Game()],
                Probe = _ => new(running ? new GameProcessRun(100, 1) : null)
            };
            service.Poll();
            if (manualFirst) display.Begin(1280, 960, 144);
            running = true;
            service.Poll();
            if (manualFirst)
            {
                Assert.Equal(144, display.Current.Hz);
                Assert.False(service.RefreshEngaged);
                return;
            }
            Assert.Equal(240, display.Current.Hz);
            Assert.Throws<InvalidOperationException>(() => display.Begin(1280, 960, 144));
            Assert.Equal(240, display.Current.Hz);
        }
        finally { (settings.AutoPreparationEnabled, settings.AutoRefreshBoostEnabled) = original; }
    }

    [Fact]
    public void PickTarget_prefers_highest_hz_same_resolution_and_skips_when_already_max()
    {
        var current = new DisplayMode(2560, 1440, 60);
        DisplayMode[] modes =
        [
            new(2560, 1440, 144), new(2560, 1440, 165), new(2560, 1440, 60),
            new(1920, 1080, 240), // 不同分辨率不参与
        ];
        Assert.Equal(165, GameSessionAutomationService.PickTarget(current, modes)?.Hz);
        Assert.Null(GameSessionAutomationService.PickTarget(new DisplayMode(2560, 1440, 165), modes));
    }

    [Fact]
    public void Session_summary_notifies_only_with_reliable_fps_data()
    {
        var notifications = new List<(string Title, string Message)>();
        TrayService.NotifyOverride = (t, m) => notifications.Add((t, m));
        var withFps = new PerformanceSession("s1", "对局", DateTime.Now.AddMinutes(-20), DateTime.Now, 1, 1,
            [], Fps: new SessionFpsStats(1000, 142.4, 98.1, 12.3, 3));
        var summary = AutoPerformanceSessionService.BuildSummary(withFps);
        Assert.NotNull(summary);
        TrayService.NotifyComplete(summary!.Value.Title, summary.Value.Message);
        Assert.Single(notifications);

        var withoutFps = withFps with { Fps = null };
        Assert.Null(AutoPerformanceSessionService.BuildSummary(withoutFps));
        var emptyFps = withFps with { Fps = new SessionFpsStats(0, 0, 0, 0, 0) };
        Assert.Null(AutoPerformanceSessionService.BuildSummary(emptyFps));
        Assert.Single(notifications); // 无数据不通知
    }

    [Fact]
    public void Split_masks_hybrid_splits_and_homogeneous_does_not()
    {
        var (game, bg) = CpuTopology.SplitMasks([1, 1, 1, 1, 0, 0]);
        Assert.Equal(0b001111u, game);
        Assert.Equal(0b110000u, bg);
        var (sameGame, sameBg) = CpuTopology.SplitMasks([0, 0, 0, 0]);
        Assert.Equal(0b1111u, sameGame);
        Assert.Equal(0u, sameBg); // 同构不隔离亲和性
        if (Environment.Is64BitProcess) Assert.Equal((nuint)uint.MaxValue, CpuTopology.SplitMasks(new ushort[32]).GameMask);
    }

    [Fact]
    public void Native_core_entries_are_read_in_processor_mask_order()
    {
        var entries = new byte[96];
        static void WriteEntry(Span<byte> entry, byte efficiency, ulong mask)
        {
            BinaryPrimitives.WriteInt32LittleEndian(entry[4..], 48);
            entry[9] = efficiency;
            BinaryPrimitives.WriteUInt16LittleEndian(entry[30..], 1);
            BinaryPrimitives.WriteUInt64LittleEndian(entry[32..], mask);
        }
        WriteEntry(entries.AsSpan(0, 48), 0, 0b1000);
        WriteEntry(entries.AsSpan(48, 48), 1, 0b0111);
        Assert.Equal(new ushort[] { 1, 1, 1, 0 }, CpuTopology.ParseCoreClasses(entries, 4));
        BinaryPrimitives.WriteUInt16LittleEndian(entries.AsSpan(48 + 40), 1);
        Assert.Empty(CpuTopology.ParseCoreClasses(entries, 4));
    }

    [Fact]
    public void Automation_refresh_restore_retries_failed_displays_instead_of_claiming_restored()
    {
        // 回归：还原阶段一台显示器临时失败（驱动重置/拓扑抖动），原实现无条件清空备份并把
        // 状态置为「已还原」——失败设备停在提升后的刷新率，原模式数据已丢且无法重试。
        var settings = SettingsService.Current;
        var oldPrep = settings.AutoPreparationEnabled;
        var oldRefresh = settings.AutoRefreshBoostEnabled;
        var oldBackoff = GameSessionAutomationService.RefreshRetryBackoff;
        settings.AutoPreparationEnabled = false;
        settings.AutoRefreshBoostEnabled = true;
        GameSessionAutomationService.RefreshRetryBackoff = TimeSpan.FromMilliseconds(200);
        var good = Display(@"\\.\DISPLAY1");
        var flaky = Display(@"\\.\DISPLAY2");
        var fake = new FlakyModeApi();
        try
        {
            var game = Game();
            var running = false;
            using var service = new GameSessionAutomationService
            {
                GamesProvider = () => [game],
                ModeApi = fake,
                DisplaysProvider = () => [good, flaky],
                Probe = _ => new GameProcessObservation(running ? new GameProcessRun(100, 1) : null),
            };
            service.Poll(); // 基线（游戏已在跑不算启动边沿）
            running = true; service.Poll(); // 启动 → 两台都提到 165
            Assert.Equal(165, fake.Hz(good.GdiDeviceName));
            Assert.Equal(165, fake.Hz(flaky.GdiDeviceName));

            fake.FailDevice = flaky.GdiDeviceName;
            running = false; service.Poll(); // 退出还原：第一台成功，第二台失败
            Assert.Equal(60, fake.Hz(good.GdiDeviceName));
            Assert.Equal(165, fake.Hz(flaky.GdiDeviceName));

            service.Poll(); // 退避期内不重试
            Assert.Equal(165, fake.Hz(flaky.GdiDeviceName));

            fake.FailDevice = null;
            Thread.Sleep(250);
            service.Poll(); // 退避到期 → 只剩失败设备的备份，重试成功
            Assert.Equal(60, fake.Hz(flaky.GdiDeviceName));
        }
        finally
        {
            GameSessionAutomationService.RefreshRetryBackoff = oldBackoff;
            settings.AutoPreparationEnabled = oldPrep;
            settings.AutoRefreshBoostEnabled = oldRefresh;
            SettingsService.Save(settings);
        }
    }

    [Fact]
    public void Automation_affinity_restore_skips_reused_pids()
    {
        // 回归：还原按裸 PID 写回，PID 被新进程复用时会把旧掩码/低优先级写到无关进程上；
        // 现在以启动时间为身份，对不上就跳过。
        var settings = SettingsService.Current;
        var oldAffinity = settings.AutoAffinityIsolateEnabled;
        var oldApps = settings.MemoryBackgroundApps;
        settings.AutoAffinityIsolateEnabled = true;
        settings.AutoPreparationEnabled = false;
        settings.AutoRefreshBoostEnabled = false;
        settings.MemoryBackgroundApps = [@"C:\Apps\Fan.exe"];
        var state = new Dictionary<int, (nuint Affinity, uint Priority)> { [501] = (0b111111u, 0x20) };
        NativeProcessScheduling.ReadOverride = pid => state.TryGetValue(pid, out var v) ? v : null;
        NativeProcessScheduling.WriteAffinityOverride = (pid, mask) => { if (state.ContainsKey(pid)) { state[pid] = (mask, state[pid].Priority); return true; } return false; };
        NativeProcessScheduling.WritePriorityOverride = (pid, prio) => { if (state.ContainsKey(pid)) { state[pid] = (state[pid].Affinity, prio); return true; } return false; };
        var running = true;
        var engaged = false;
        try
        {
            var game = Game();
            using var service = new GameSessionAutomationService
            {
                GamesProvider = () => [game],
                Probe = _ => new GameProcessObservation(running ? new GameProcessRun(100, 1) : null),
                EfficiencyClassesProvider = () => [1, 1, 1, 1, 0, 0],
                PidsByPathOverride = _ => [501],
                // 隔离时启动时间 = T；还原时 PID 501 已是"另一个进程"（启动时间不同）
                ProcessStartedAtOverride = _ => engaged ? DateTime.UnixEpoch : DateTime.UnixEpoch + TimeSpan.FromMinutes(1),
            };
            service.Poll(); // 基线
            service.Poll(); // 启动边沿 → 隔离
            engaged = true;
            Assert.Equal(0b110000u, state[501].Affinity);

            running = false; service.Poll(); // 全部退出 → 身份不符，一个字节都不写
            Assert.Equal(0b110000u, state[501].Affinity); // 复用进程保持原样（测试里即隔离值），没有被还原写覆盖
            Assert.Equal(NativeProcessScheduling.PriorityBelowNormal, state[501].Priority);
        }
        finally
        {
            settings.AutoAffinityIsolateEnabled = oldAffinity;
            settings.MemoryBackgroundApps = oldApps;
            SettingsService.Save(settings);
        }
    }

    private sealed class FlakyModeApi : IDisplayModeApi
    {
        private readonly Dictionary<string, int> _hz = new(StringComparer.OrdinalIgnoreCase);
        public string? FailDevice { get; set; }
        public int Hz(string device) => _hz.TryGetValue(device, out var hz) ? hz : 60;

        public DisplayMode Read(IccDisplayInfo display) => new(2560, 1440, Hz(display.GdiDeviceName));
        public IReadOnlyList<DisplayMode> Modes(IccDisplayInfo display) =>
        [
            new(2560, 1440, 60), new(2560, 1440, 120), new(2560, 1440, 165),
        ];
        public void Test(IccDisplayInfo display, DisplayMode mode) => Apply(display, mode);
        public void Apply(IccDisplayInfo display, DisplayMode mode)
        {
            if (display.GdiDeviceName.Equals(FailDevice, StringComparison.OrdinalIgnoreCase))
                throw new IOException("flaky display");
            _hz[display.GdiDeviceName] = mode.Hz;
        }
    }

    [Fact]
    public async Task Affinity_isolation_throttles_selected_apps_and_restores_on_exit()
    {
        var settings = SettingsService.Current;
        var oldAffinity = settings.AutoAffinityIsolateEnabled;
        var oldApps = settings.MemoryBackgroundApps;
        settings.AutoAffinityIsolateEnabled = true;
        settings.AutoPreparationEnabled = false;
        settings.AutoRefreshBoostEnabled = false;
        settings.MemoryBackgroundApps = [@"C:\Apps\Fan.exe"];
        var state = new Dictionary<int, (nuint Affinity, uint Priority)>
        {
            [501] = (0b111111u, 0x20), [502] = (0b111111u, 0x20),
        };
        NativeProcessScheduling.ReadOverride = pid => state.TryGetValue(pid, out var v) ? v : null;
        NativeProcessScheduling.WriteAffinityOverride = (pid, mask) => { if (state.ContainsKey(pid)) { state[pid] = (mask, state[pid].Priority); return true; } return false; };
        NativeProcessScheduling.WritePriorityOverride = (pid, prio) => { if (state.ContainsKey(pid)) { state[pid] = (state[pid].Affinity, prio); return true; } return false; };
        var running = false;
        var pids = new[] { 501, 502 };
        try
        {
            var game = Game();
            using var service = new GameSessionAutomationService
            {
                GamesProvider = () => [game],
                Probe = _ => new GameProcessObservation(running ? new GameProcessRun(100, 1) : null),
                EfficiencyClassesProvider = () => [1, 1, 1, 1, 0, 0],
                PidsByPathOverride = _ => pids,
                ProcessStartedAtOverride = pid => DateTime.UnixEpoch + TimeSpan.FromMinutes(pid), // 身份稳定：PID 复用核对放行
            };
            service.Poll(); // 基线
            running = true; service.Poll(); // 启动 → 隔离到 E 核（bits 4-5）+ BelowNormal
            Assert.Equal(0b110000u, state[501].Affinity);
            Assert.Equal(0b110000u, state[502].Affinity);
            Assert.Equal(NativeProcessScheduling.PriorityBelowNormal, state[501].Priority);
            pids = [501, 502, 503]; // 游戏运行中新进程 → 下轮轮询同样被隔离
            state[503] = (0b111111u, 0x20);
            service.Poll();
            Assert.Equal(0b110000u, state[503].Affinity);
            running = false; service.Poll(); // 全部退出 → 还原
            Assert.Equal(0b111111u, state[501].Affinity);
            Assert.Equal(0x20u, state[501].Priority);
            Assert.Equal(0b111111u, state[503].Affinity);
        }
        finally
        {
            settings.AutoAffinityIsolateEnabled = oldAffinity;
            settings.MemoryBackgroundApps = oldApps;
            SettingsService.Save(settings);
        }
    }

    [Fact]
    public async Task Affinity_isolation_restores_immediately_when_toggled_off_mid_game()
    {
        var settings = SettingsService.Current;
        var oldAffinity = settings.AutoAffinityIsolateEnabled;
        var oldApps = settings.MemoryBackgroundApps;
        settings.AutoAffinityIsolateEnabled = true;
        settings.AutoPreparationEnabled = false;
        settings.AutoRefreshBoostEnabled = false;
        settings.MemoryBackgroundApps = [@"C:\Apps\Fan.exe"];
        var state = new Dictionary<int, (nuint Affinity, uint Priority)> { [501] = (0b111111u, 0x20) };
        NativeProcessScheduling.ReadOverride = pid => state.TryGetValue(pid, out var v) ? v : null;
        NativeProcessScheduling.WriteAffinityOverride = (pid, mask) => { if (state.ContainsKey(pid)) { state[pid] = (mask, state[pid].Priority); return true; } return false; };
        NativeProcessScheduling.WritePriorityOverride = (pid, prio) => { if (state.ContainsKey(pid)) { state[pid] = (state[pid].Affinity, prio); return true; } return false; };
        var running = true;
        try
        {
            var game = Game();
            using var service = new GameSessionAutomationService
            {
                GamesProvider = () => [game],
                Probe = _ => new GameProcessObservation(running ? new GameProcessRun(100, 1) : null),
                EfficiencyClassesProvider = () => [1, 1, 1, 1, 0, 0],
                PidsByPathOverride = _ => [501],
                ProcessStartedAtOverride = pid => DateTime.UnixEpoch + TimeSpan.FromMinutes(pid),
            };
            service.Poll(); // 基线
            service.Poll(); // 启动边沿
            Assert.Equal(0b110000u, state[501].Affinity);
            settings.AutoAffinityIsolateEnabled = false; // 运行中关闭：立即还原
            service.ApplySettings();
            Assert.Equal(0b111111u, state[501].Affinity);
            Assert.Equal(0x20u, state[501].Priority);
        }
        finally
        {
            settings.AutoAffinityIsolateEnabled = oldAffinity;
            settings.MemoryBackgroundApps = oldApps;
            SettingsService.Save(settings);
        }
    }

    [Fact]
    public async Task Filter_library_rule_store_and_watcher_follow_foreground()
    {
        // 库：内置资产可读、元数据带说明；生成式预设走 generated: 前缀，其余为 .icc 资产
        var presets = GameFilterLibrary.Presets;
        Assert.True(presets.Count > 30, $"presets={presets.Count}");
        Assert.All(presets, p =>
            Assert.True(p.FileName.StartsWith("generated:", StringComparison.Ordinal)
                || p.FileName.EndsWith(".icc", StringComparison.OrdinalIgnoreCase),
                $"unexpected FileName: {p.FileName}"));
        var bytes = GameFilterLibrary.ReadPreset(presets[0].FileName);
        Assert.Equal("acsp", System.Text.Encoding.ASCII.GetString(bytes, 36, 4)); // ICC 签名在 36 偏移
        // 规则表：保存/匹配/上限
        IccAppRuleStore.Save([new FilterAppRule("cs2", presets[0].FileName), new FilterAppRule("cs2", presets[1].FileName)]);
        Assert.Equal(presets[0].FileName, Assert.Single(IccAppRuleStore.Rules).PresetFileName);
        Assert.NotNull(IccAppRuleStore.Match("CS2.EXE"));
        Assert.Null(IccAppRuleStore.Match("other.exe"));
        // 守护：连续两次确认后应用；离开同样需确认，避免切窗抖动。
        var applied = new List<string?>(); var restores = 0;
        ForegroundFilterWatcher.ApplyOverride = _ => { applied.Add("apply"); return true; };
        ForegroundFilterWatcher.RestoreOverride = () => { restores++; return true; };
        ForegroundFilterWatcher.ForegroundProcessOverride = () => new("cs2");
        ForegroundFilterWatcher.DisplayOverride = () => "DISPLAY1";
        var settings = SettingsService.Current;
        var oldWatcher = settings.FilterWatcherEnabled;
        settings.FilterWatcherEnabled = true;
        try
        {
            using var watcher = new ForegroundFilterWatcher();
            watcher.Poll(); watcher.Poll();
            Assert.True(watcher.Status.ActivePreset is not null);
            ForegroundFilterWatcher.ForegroundProcessOverride = () => new("explorer");
            watcher.Poll(); watcher.Poll();
            Assert.Null(watcher.Status.ActivePreset);
            Assert.Equal(1, restores);
        }
        finally
        {
            settings.FilterWatcherEnabled = oldWatcher;
            SettingsService.Save(settings);
            ForegroundFilterWatcher.ApplyOverride = null;
            ForegroundFilterWatcher.RestoreOverride = null;
            ForegroundFilterWatcher.ForegroundProcessOverride = null;
            ForegroundFilterWatcher.DisplayOverride = null;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Delta_frame_fix_rejects_cache_inside_the_game_tree(bool modernLayout)
    {
        var root = Path.Combine(Path.GetTempPath(), "fps-tune-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "Saved", "PSOCache"));
        Directory.CreateDirectory(Path.Combine(root, "Saved", "Settings"));
        File.WriteAllText(Path.Combine(root, "Saved", "Settings", "user.cfg"), "graphics");
        File.WriteAllText(Path.Combine(root, "Saved", "PSOCache", "shader.bin"), "12345");
        var exeDir = modernLayout ? Path.Combine(root, "Binaries", "Win64") : root;
        Directory.CreateDirectory(exeDir);
        var gameExe = Path.Combine(exeDir, DeltaFrameFixService.GameExecutable);
        File.WriteAllText(gameExe, "stub");
        var decoy = Path.Combine(exeDir, "Saved", "PSOCache");
        if (modernLayout) Directory.CreateDirectory(decoy);
        var fakeDx = Path.Combine(root, "DxCache");
        Directory.CreateDirectory(fakeDx);
        File.WriteAllText(Path.Combine(fakeDx, "shader.bin"), "stub");
        DeltaFrameFixService.DxCacheDirOverride = fakeDx;
        DeltaFrameFixService.GameRunningOverride = () => false;
        try
        {
            var scan = DeltaFrameFixService.Scan(gameExe);
            Assert.True(scan.GameFound);
            Assert.Equal(root, scan.GameDir);
            Assert.Equal(5, scan.PsoCacheBytes);
            Assert.Equal(8, scan.SavedBytes);
            Assert.Null(scan.CachePlan);
            Assert.NotNull(scan.DxError);
            Assert.False(DeltaFrameFixService.FixPsoCache(gameExe).Succeeded);
            Assert.False(Assert.Single(DeltaFrameFixService.FixLegacy(gameExe)).Succeeded);
            Assert.Empty(Directory.GetDirectories(root, "Saved.bak-*"));
            Assert.Empty(Directory.GetDirectories(Path.Combine(root, "Saved"), "PSOCache.bak-*"));
            if (modernLayout) Assert.True(Directory.Exists(decoy));
            Assert.Equal("graphics", File.ReadAllText(Path.Combine(root, "Saved", "Settings", "user.cfg")));
            Assert.Equal("12345", File.ReadAllText(Path.Combine(root, "Saved", "PSOCache", "shader.bin")));
            Assert.Equal("stub", File.ReadAllText(Path.Combine(fakeDx, "shader.bin")));
        }
        finally
        {
            DeltaFrameFixService.DxCacheDirOverride = null;
            DeltaFrameFixService.GameRunningOverride = null;
            try { Directory.Delete(root, recursive: true); } catch { /* 清理失败可忽略 */ }
        }
    }

    [Fact]
    public void Delta_frame_fix_steps_revert_individually_and_keep_the_backup_on_conflict()
    {
        var sandbox = Directory.CreateTempSubdirectory("fps-cache-").FullName;
        var root = Path.Combine(sandbox, "Game");
        Directory.CreateDirectory(Path.Combine(root, "Saved", "PSOCache"));
        File.WriteAllText(Path.Combine(root, "Saved", "PSOCache", "shared.bin"), "shader");
        Directory.CreateDirectory(Path.Combine(root, "Saved", "Settings"));
        File.WriteAllText(Path.Combine(root, "Saved", "Settings", "user.cfg"), "graphics");
        File.WriteAllText(Path.Combine(root, "DeltaForceClient-Win64-Shipping.exe"), "stub");
        var gameExe = Path.Combine(root, "DeltaForceClient-Win64-Shipping.exe");
        var fakeDx = Path.Combine(sandbox, "DxCache");
        Directory.CreateDirectory(fakeDx);
        File.WriteAllText(Path.Combine(fakeDx, "shader.bin"), "stub");
        DeltaFrameFixService.DxCacheDirOverride = fakeDx;
        DeltaFrameFixService.GameRunningOverride = () => false;
        try
        {
            string[] Snapshot() => Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
                .Order().Select(file => file + "|" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(file)))).ToArray();
            var original = Snapshot();
            var first = Assert.IsType<SharedCachePlan>(DeltaFrameFixService.Scan(gameExe).CachePlan);
            Assert.True(DeltaFrameFixService.ChangeSharedCache(gameExe, first, false).Succeeded);
            Assert.False(Directory.Exists(fakeDx));
            var second = Assert.IsType<SharedCachePlan>(DeltaFrameFixService.Scan(gameExe).CachePlan);
            Assert.NotNull(second.Restore);
            Assert.False(DeltaFrameFixService.ChangeSharedCache(gameExe, first, true).Succeeded);
            Assert.True(DeltaFrameFixService.ChangeSharedCache(gameExe, second, true).Succeeded);
            Assert.Equal("stub", File.ReadAllText(Path.Combine(fakeDx, "shader.bin")));
            Assert.Null(DeltaFrameFixService.Scan(gameExe).DxBackup);
            Assert.Equal(original, Snapshot());
        }
        finally
        {
            DeltaFrameFixService.DxCacheDirOverride = null;
            DeltaFrameFixService.GameRunningOverride = null;
            try { Directory.Delete(sandbox, recursive: true); } catch { /* 清理失败可忽略 */ }
        }
    }

    [Fact]
    public void Crosshair_color_math_round_trips_between_hex_and_hsv()
    {
        Assert.True(CrosshairColorMath.TryParse("#FF3B30", out var parsed));
        Assert.Equal((byte)0xFF, parsed.R);
        Assert.Equal((byte)0x3B, parsed.G);
        Assert.False(CrosshairColorMath.TryParse("12", out _));
        Assert.False(CrosshairColorMath.TryParse("zzzzzz", out _));

        var (hue, saturation, value) = CrosshairColorMath.ToHsv((0x00, 0xFF, 0x66));
        Assert.InRange(hue, 143, 146);
        Assert.Equal(100d, saturation, 3);
        Assert.Equal(100d, value, 3);

        Assert.Equal("#00FF00", CrosshairColorMath.FromHsv(120, 100, 100));
        Assert.Equal("#FFFFFF", CrosshairColorMath.FromHsv(0, 0, 100));
        Assert.Equal("#000000", CrosshairColorMath.FromHsv(0, 0, 0));

        // 调色盘滑杆步进是 1 度 / 1%，预设色经过这一格后应当还原成同一个颜色（允许 ±4 量化误差）。
        foreach (var hex in CrosshairColorMath.Presets)
        {
            Assert.True(CrosshairColorMath.TryParse(hex, out var rgb), hex);
            var (h, s, v) = CrosshairColorMath.ToHsv(rgb);
            Assert.True(CrosshairColorMath.TryParse(CrosshairColorMath.FromHsv(Math.Round(h), Math.Round(s), Math.Round(v)), out var round), hex);
            Assert.InRange(Math.Abs(round.R - rgb.R), 0, 4);
            Assert.InRange(Math.Abs(round.G - rgb.G), 0, 4);
            Assert.InRange(Math.Abs(round.B - rgb.B), 0, 4);
        }
    }

    [Fact]
    public void Crosshair_config_normalizes_and_adaptive_hide()
    {
        Assert.Equal("cross", CrosshairConfig.NormalizeStyle("CROSS"));
        Assert.Equal("cross", CrosshairConfig.NormalizeStyle("bogus"));
        Assert.Equal("dot", CrosshairConfig.NormalizeStyle("dot"));
        Assert.Equal("#00FF66", CrosshairConfig.NormalizeColor("00ff66"));
        Assert.Equal("#00FF66", CrosshairConfig.NormalizeColor("nope"));
        Assert.Equal("#1A2B3C", CrosshairConfig.NormalizeColor("#1a2b3c"));

        var config = new CrosshairConfig(true, "cross", "#00FF66", 12, 4, 2, 90, AdaptiveHide: true);
        Assert.True(config.ShouldHide(rightButtonHeld: true, selfForeground: false));  // AW 据枪隐藏
        Assert.False(config.ShouldHide(rightButtonHeld: false, selfForeground: false));
        Assert.True(config.ShouldHide(rightButtonHeld: false, selfForeground: true)); // 自家前台隐藏
        var nonAdaptive = config with { AdaptiveHide = false };
        Assert.False(nonAdaptive.ShouldHide(rightButtonHeld: true, selfForeground: false));
    }

    [Fact]
    public async Task Crosshair_input_state_reads_right_button_with_injection()
    {
        NativeInputState.RightButtonOverride = () => true;
        Assert.True(NativeInputState.RightButtonHeld());
        NativeInputState.RightButtonOverride = () => false;
        Assert.False(NativeInputState.RightButtonHeld());
        NativeInputState.RightButtonOverride = null;
        // 真实 API 冒烟：不抛异常即可（值取决于物理按键状态）
        _ = NativeInputState.RightButtonHeld();
        await Task.CompletedTask;
    }

    private sealed class FakeModeApi(int currentHz) : IDisplayModeApi
    {
        public int CurrentHz { get; set; } = currentHz;
        public List<(string Device, int Hz)> Applied { get; } = new();

        public bool FailReadAfterWrite { get; set; }
        public DisplayMode Read(IccDisplayInfo display)
        {
            if (FailReadAfterWrite && Applied.Count > 0)
            {
                FailReadAfterWrite = false;
                throw new IOException("simulated interrupted readback");
            }
            return new(2560, 1440, CurrentHz);
        }
        public IReadOnlyList<DisplayMode> Modes(IccDisplayInfo display) =>
        [
            new(2560, 1440, 60), new(2560, 1440, 120), new(2560, 1440, 165),
        ];
        public void Test(IccDisplayInfo display, DisplayMode mode) => Apply(display, mode);
        public void Apply(IccDisplayInfo display, DisplayMode mode)
        {
            Applied.Add((display.GdiDeviceName, mode.Hz));
            CurrentHz = mode.Hz;
        }
    }
}
