using System.Diagnostics;
using System.IO;
using FpsTune.Wpf.Services;
using FpsTune.Wpf.Views;
using Xunit;

namespace FpsTune.Wpf.Tests;

/// <summary>
/// Regression tests for FPS capture reliability & standalone live HUD FPS monitoring:
/// - PresentMon CLI flags (--stop_existing_session, lightweight live mode)
/// - Permission error classification (real denial vs benign Performance Log Users warning)
/// - Header-only CSV fallback + internal timeout vs caller cancellation
/// - DXGI Desktop Duplication interval math (static screen = 0 frames, accumulated frames split)
/// - Standalone LiveHudFpsMonitor lifecycle & Session handoff + delayed game auto-attach
/// - LoadLatestCaptureSeries skips failed run.json directories
/// </summary>
[Collection("BackupService serial")]
public sealed class FpsReliabilityTests : IDisposable
{
    private readonly string _tempDir;

    public FpsReliabilityTests()
    {
        _tempDir = Path.Combine(DlssFeedbackTests.RepoRoot(), "work", "test-temp", "fps-rel-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        PresentMonSampler.ProcessRunnerOverride = null;
        PresentMonSampler.HelpProbeOverride = null;
        UserDataPaths.RootOverride = null;
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public void BuildV2Arguments_always_stops_existing_session_and_supports_light_live_mode()
    {
        var standard = PresentMonSampler.BuildV2Arguments("FpsTune", 42, "game.exe", seconds: 10);
        Assert.Contains("--stop_existing_session", standard);
        Assert.DoesNotContain("--no_track_input", standard);
        Assert.DoesNotContain("--no_track_gpu", standard);

        var live = PresentMonSampler.BuildV2Arguments("FpsTune-Session", 42, "", lightLiveMode: true);
        Assert.Contains("--stop_existing_session", live);
        Assert.Contains("--no_track_input", live);
        Assert.Contains("--no_track_gpu", live);
    }

    [Fact]
    public void BuildAttempts_assigns_unique_session_names_across_parallel_captures()
    {
        var first = PresentMonSampler.BuildAttempts(PresentMonSampler.ArgsFamily.V2, 101, "game.exe", 10, "a.csv");
        var second = PresentMonSampler.BuildAttempts(PresentMonSampler.ArgsFamily.V2, 202, "game.exe", 10, "b.csv");

        static string SessionOf(string[] args) => args[Array.IndexOf(args, "--session_name") + 1];
        Assert.NotEqual(SessionOf(first[0]), SessionOf(second[0]));
        // Retries within a single capture share one session name so fallback cleans up its own attempt.
        Assert.Equal(SessionOf(first[0]), SessionOf(first[^1]));
    }

    [Fact]
    public void NativeEtwControl_uses_valid_x64_struct_offsets_accepted_by_windows_etw()
    {
        if (IntPtr.Size == 8)
        {
            Assert.Equal(120, NativeEtwControl.PropertiesSize);
            Assert.Equal(112, NativeEtwControl.LogFileNameOffsetField);
            Assert.Equal(116, NativeEtwControl.LoggerNameOffsetField);
        }
        // ControlTraceW on a non-existent session must return ERROR_WMI_INSTANCE_NOT_FOUND (4201)
        // or ERROR_ACCESS_DENIED (5), NEVER ERROR_INVALID_PARAMETER (87).
        var status = NativeEtwControl.StopSessionRaw("FpsTune-NonExistent-" + Guid.NewGuid().ToString("N")[..12]);
        Assert.NotEqual(87u, status);
    }

    [Fact]
    public void HasPermissionError_distinguishes_real_denial_from_benign_warning_or_session_conflict()
    {
        Assert.True(PresentMonSampler.HasPermissionError("error: failed to start trace session: access denied."));
        Assert.True(PresentMonSampler.HasPermissionError("PresentMon requires either administrative privileges or Performance Log Users."));
        Assert.True(PresentMonSampler.HasPermissionError("Access denied when opening session."));

        // Benign warning printed for Performance Log Users must NOT trigger fatal NoPermission.
        Assert.False(PresentMonSampler.HasPermissionError(
            "warning: PresentMon requires elevated privilege in order to query processes that are short-running."));
        // Generic session conflict without access denied must NOT be mislabeled as NoPermission.
        Assert.False(PresentMonSampler.HasPermissionError(
            "error: failed to start trace session: session already exists."));
    }

    [Fact]
    public async Task CaptureAsync_skips_header_only_stdout_and_succeeds_on_fallback_attempt()
    {
        var csvOut = Path.Combine(_tempDir, "frames.csv");
        var calls = 0;
        double firstEnd = 0, secondStart = 0;
        PresentMonSampler.HelpProbeOverride = _ => "--timed --output_stdout --output_file";
        PresentMonSampler.ProcessRunnerOverride = (_, args, _) =>
        {
            calls++;
            if (calls == 1)
            {
                // First attempt exits 0 but only writes CSV header (0 frames) -> must NOT short-circuit!
                firstEnd = Stopwatch.GetTimestamp() * (1000d / Stopwatch.Frequency);
                return Task.FromResult((0, new[] { "Application,msBetweenPresents" }, Array.Empty<string>()));
            }
            // Second attempt writes valid frames
            secondStart = Stopwatch.GetTimestamp() * (1000d / Stopwatch.Frequency);
            var lines = new[] { "Application,msBetweenPresents" }
                .Concat(Enumerable.Repeat("game.exe,8.0", 40)).ToArray();
            return Task.FromResult((0, lines, Array.Empty<string>()));
        };

        var outcome = await PresentMonSampler.CaptureAsync(
            "fake-pm.exe", 123, "game.exe", 10, csvOut, CancellationToken.None);

        Assert.True(outcome.Sampled);
        Assert.Equal(2, calls);
        Assert.InRange(outcome.AttemptStartQpcMs!.Value, firstEnd, secondStart);
        Assert.True(outcome.SampleElapsedMs >= 0);
        Assert.True(File.Exists(csvOut));
    }

    [Fact]
    public async Task CaptureAsync_treats_internal_timeout_as_failure_not_user_cancellation()
    {
        var csvOut = Path.Combine(_tempDir, "timeout.csv");
        PresentMonSampler.HelpProbeOverride = _ => "--timed --output_stdout";
        PresentMonSampler.ProcessRunnerOverride = (_, _, token) =>
            throw new OperationCanceledException("internal timeout", token);

        using var callerCts = new CancellationTokenSource();
        var outcome = await PresentMonSampler.CaptureAsync(
            "fake-pm.exe", 123, "game.exe", 5, csvOut, callerCts.Token);

        Assert.False(outcome.Sampled);
    }

    [Fact]
    public async Task CaptureAsync_surfaces_permission_error_even_when_exit_code_is_zero()
    {
        var csvOut = Path.Combine(_tempDir, "perm.csv");
        PresentMonSampler.HelpProbeOverride = _ => "--timed --output_stdout";
        PresentMonSampler.ProcessRunnerOverride = (_, _, _) =>
            Task.FromResult((0, Array.Empty<string>(), new[] { "error: failed to start trace session: access denied." }));

        var outcome = await PresentMonSampler.CaptureAsync(
            "fake-pm.exe", 123, "game.exe", 5, csvOut, CancellationToken.None);

        Assert.False(outcome.Sampled);
        Assert.Equal(CaptureGuidance.NoPermission, outcome.FailureReason);
    }

    [Fact]
    public void Dxgi_present_batch_math_reports_average_rate_without_fabricating_per_frame_p1_low()
    {
        const long freq = 10_000_000; // 10 MHz QPC

        // First frame (prev = 0) or static screen (accumulated = 0) -> no batch emitted
        Assert.False(DxgiScreenFpsMonitor.TryComputePresentBatch(0, freq, 1, freq, out _, out _));
        Assert.False(DxgiScreenFpsMonitor.TryComputePresentBatch(freq, freq + 166_667, 0, freq, out _, out _));
        Assert.False(DxgiScreenFpsMonitor.TryComputePresentBatch(freq, freq, 1, freq, out _, out _));

        // 2 accumulated frames over 16ms -> exact batch (16ms, 2 frames) -> 125 average FPS, HasPerFrameMetrics = false
        Assert.True(DxgiScreenFpsMonitor.TryComputePresentBatch(freq, freq + 160_000, 2, freq, out var elapsedMs, out var frames));
        Assert.InRange(elapsedMs, 15.9, 16.1);
        Assert.Equal(2u, frames);

        // 240 frames over 1000ms -> actual 240 count preserved (not clamped to 120); >1000 overflow discarded
        Assert.True(DxgiScreenFpsMonitor.TryComputePresentBatch(freq, freq + freq, 240, freq, out var highMs, out var highFrames));
        Assert.InRange(highMs, 999.0, 1001.0);
        Assert.Equal(240u, highFrames);
        Assert.False(DxgiScreenFpsMonitor.TryComputePresentBatch(freq, freq + freq, 1500, freq, out _, out _));

        var rate = new DesktopRateWindow(() => 1000);
        rate.SetEnabled(true);
        for (var i = 0; i < 20; i++)
            rate.Add(16.0, 2); // 40 frames in 320 ms = 125 FPS
        var snap = rate.Read();
        Assert.NotNull(snap);
        Assert.InRange(snap!.Fps, 124.5, 125.5);
        Assert.False(snap.HasPerFrameMetrics);
    }

    [Fact]
    public async Task LiveHudFpsMonitor_StreamSingleSwapChainAsync_isolates_single_chain_and_flags_dual_active_chains()
    {
        var singleCsv = string.Join('\n',
        [
            "SwapChainAddress,MsBetweenPresents,Dropped",
            "0x100,16.0,0", "0x100,16.0,0", "0x100,16.0,0", "0x200,33.0,0", "0x100,16.0,0"
        ]);
        var singleFrames = new List<double>();
        var singleAmbiguous = false;
        using (var reader = new StringReader(singleCsv))
            await LiveHudFpsMonitor.StreamSingleSwapChainAsync(reader, singleFrames.Add, () => singleAmbiguous = true);
        Assert.False(singleAmbiguous);
        Assert.Equal(4, singleFrames.Count);
        Assert.All(singleFrames, ms => Assert.Equal(16.0, ms));

        var dualCsv = string.Join('\n',
        [
            "SwapChainAddress,MsBetweenPresents,Dropped",
            "0x100,16.0,0", "0x100,16.0,0", "0x100,16.0,0",
            "0x200,33.0,0", "0x200,33.0,0", "0x200,33.0,0"
        ]);
        var dualAmbiguous = false;
        using (var reader = new StringReader(dualCsv))
            await LiveHudFpsMonitor.StreamSingleSwapChainAsync(reader, _ => { }, () => dualAmbiguous = true);
        Assert.True(dualAmbiguous);
    }

    [Fact]
    public void SessionConditionRules_flags_partial_fps_coverage_when_game_attached_late()
    {
        var start = new DateTime(2026, 12, 9, 10, 0, 0);
        var cond = SessionConditionRules.CaptureGame(@"C:\Games\cs2.exe",
            new SessionConditions(Width: 1920, Height: 1080, Quality: "Low", Scene: "Mirage", TargetSeconds: 60));
        var full = new PerformanceSession("a", "Full", start, start.AddSeconds(60), 1, 1, [],
            Fps: new SessionFpsStats(3600, 120, 90, 11, 0), Conditions: cond, FpsStartedAt: start);
        var late = new PerformanceSession("b", "Late", start, start.AddSeconds(60), 1, 1, [],
            Fps: new SessionFpsStats(300, 120, 90, 11, 0), Conditions: cond, FpsStartedAt: start.AddSeconds(55));

        var diffs = SessionConditionRules.Differences(full, late);
        Assert.Contains(Str.T("Str.ConditionFpsPartialCoverage"), diffs);
    }

    [Fact]
    public void ProcessIdentity_sibling_scope_isolates_catalog_game_and_blocks_cross_game_library_match()
    {
        var apexScope = ProcessIdentity.ResolveSiblingScope(@"D:\CustomLibrary\Apex Legends\r5apex.exe");
        Assert.NotNull(apexScope);
        Assert.Equal(@"D:\CustomLibrary\Apex Legends", apexScope!.Value.InstallRoot);
        Assert.Contains("r5apex_dx12", apexScope.Value.AllowedProcessNames);
        Assert.DoesNotContain("cs2", apexScope.Value.AllowedProcessNames);

        var cs2LauncherScope = ProcessIdentity.ResolveSiblingScope(@"D:\CustomLibrary\Counter-Strike Global Offensive\Launcher\cs2_launcher.exe");
        Assert.NotNull(cs2LauncherScope);
        Assert.Equal(@"D:\CustomLibrary\Counter-Strike Global Offensive", cs2LauncherScope!.Value.InstallRoot);
        Assert.Contains("cs2", cs2LauncherScope.Value.AllowedProcessNames);
        Assert.DoesNotContain("r5apex", cs2LauncherScope.Value.AllowedProcessNames);

        // Marvel Rivals launcher must resolve to real Unreal client binary Marvel-Win64-Shipping.
        var rivalsScope = ProcessIdentity.ResolveSiblingScope(@"D:\SteamLibrary\steamapps\common\MarvelRivals\MarvelRivals_Launcher.exe");
        Assert.NotNull(rivalsScope);
        Assert.Contains("Marvel-Win64-Shipping", rivalsScope!.Value.AllowedProcessNames);

        // Unknown custom game must NOT climb into shared library folder and grab unrelated catalog games.
        Assert.Null(ProcessIdentity.ResolveSiblingScope(@"D:\CustomLibrary\MyUnknownGame\Launcher.exe"));
    }

    [Fact]
    public void LiveHudFpsMonitor_excludes_shell_processes_and_times_out_silent_etw_streams()
    {
        Assert.False(LiveHudFpsMonitor.IsEligibleLiveTarget("explorer", 1000));
        Assert.False(LiveHudFpsMonitor.IsEligibleLiveTarget("dwm.exe", 1000));
        Assert.False(LiveHudFpsMonitor.IsEligibleLiveTarget("FpsTune", 1000));
        Assert.False(LiveHudFpsMonitor.IsEligibleLiveTarget("cs2", Environment.ProcessId));
        Assert.True(LiveHudFpsMonitor.IsEligibleLiveTarget("cs2.exe", 999999));
        Assert.True(LiveHudFpsMonitor.IsEligibleLiveTarget("DeltaForceClient-Win64-Shipping", 999999));

        // Silent ETW stream with 0 frames must fall back after 4s even without stderr loss warnings.
        Assert.False(LiveHudFpsMonitor.IsEtwStalledWithoutFrames(framesSeen: 0, startedTickMs: 1000, nowTickMs: 3500, eventsLost: false));
        Assert.True(LiveHudFpsMonitor.IsEtwStalledWithoutFrames(framesSeen: 0, startedTickMs: 1000, nowTickMs: 5000, eventsLost: false));
        Assert.False(LiveHudFpsMonitor.IsEtwStalledWithoutFrames(framesSeen: 1, startedTickMs: 1000, nowTickMs: 9000, eventsLost: true));
    }

    [Fact]
    public void Standalone_live_monitor_hands_off_cleanly_and_attributes_evidence_honestly()
    {
        UserDataPaths.RootOverride = _tempDir;
        var fakeMonitor = new FakeLiveMonitor();
        var rows = new[] { "FrameTime" }.Concat(Enumerable.Repeat("8", 40)).ToArray();

        using var service = new PerformanceSessionService(
            (interval, cap) => new MetricsSampler(interval, cap, () => new(DateTime.Now, 25, 40, 50, 1UL << 30, 8UL << 30)),
            () => new SessionFpsRecorder(() => "pm.exe", _ => Process.GetCurrentProcess(), _ => new Process(), _ => Task.FromResult(rows), _ => { }),
            () => fakeMonitor,
            autoAttachEnabled: false);

        // SessionView subscription must enable live session FPS WITHOUT starting standalone monitor while idle.
        service.SetLiveFpsSubscription("session-view", true, includeStandalone: false);
        Assert.False(fakeMonitor.Running);

        // Requesting HUD live FPS while idle starts standalone monitor
        service.RequestLiveFps(true);
        Assert.True(fakeMonitor.Running);
        Assert.Equal(LiveFpsSource.DesktopPresent, service.CurrentLiveFpsSource);
        Assert.Equal(120, service.CurrentLiveFps!.Fps);
        Assert.False(service.CurrentLiveFps.HasPerFrameMetrics);

        // Starting a Performance Session MUST stop standalone monitor first and reset HUD timeline
        var resets = 0;
        service.LiveFpsReset += () => resets++;
        Assert.True(service.Start("Game A Session"));
        Assert.False(fakeMonitor.Running);
        Assert.True(resets >= 1);
        Assert.Equal("session-render", service.ResolveEvidenceAttribution().Source);

        // Stopping the session resumes standalone monitor and evidence MUST NOT reuse Game A's name
        service.Stop(save: false);
        Assert.True(fakeMonitor.Running);
        var afterStop = service.ResolveEvidenceAttribution();
        Assert.Equal("desktop-present", afterStop.Source);
        Assert.False(afterStop.HasPerFrameStutter);
        Assert.DoesNotContain("Game A", afterStop.GameName);

        // Closing HUD stops standalone monitor even while session-view subscription remains
        service.RequestLiveFps(false);
        Assert.False(fakeMonitor.Running);
        service.SetLiveFpsSubscription("session-view", false, includeStandalone: false);
    }

    [Fact]
    public void LoadLatestCaptureSeries_skips_failed_run_json_and_picks_previous_valid_capture()
    {
        UserDataPaths.RootOverride = _tempDir;
        var captures = Path.Combine(_tempDir, "captures");
        var olderOk = Path.Combine(captures, "capture-20261209-010000-aaaaaa");
        var newerFail = Path.Combine(captures, "capture-20261209-020000-bbbbbb");
        var newestOrphan = Path.Combine(captures, "capture-20261209-030000-cccccc");
        Directory.CreateDirectory(olderOk);
        Directory.CreateDirectory(newerFail);
        Directory.CreateDirectory(newestOrphan);

        var validCsv = "msBetweenPresents,msUntilDisplayed,msGPUBusy\n"
            + string.Concat(Enumerable.Repeat("8.0,10.0,6.0\n", 40));
        File.WriteAllText(Path.Combine(olderOk, "frames.csv"), validCsv);
        File.WriteAllText(Path.Combine(olderOk, "run.json"), """{"id":"ok","frames":40,"error":null}""");
        File.SetLastWriteTimeUtc(Path.Combine(olderOk, "frames.csv"), DateTime.UtcNow.AddMinutes(-5));

        File.WriteAllText(Path.Combine(newerFail, "frames.csv"), validCsv);
        File.WriteAllText(Path.Combine(newerFail, "run.json"), """{"id":"fail","frames":0,"error":"permission denied"}""");
        File.SetLastWriteTimeUtc(Path.Combine(newerFail, "frames.csv"), DateTime.UtcNow.AddMinutes(-1));

        // Orphan frames.csv with NO run.json receipt (failed file-output fallback) must also be skipped!
        File.WriteAllText(Path.Combine(newestOrphan, "frames.csv"), validCsv);
        File.SetLastWriteTimeUtc(Path.Combine(newestOrphan, "frames.csv"), DateTime.UtcNow);

        var loaded = SessionView.LoadLatestCaptureSeries();
        Assert.NotNull(loaded);
        Assert.Equal(40, loaded!.FrameTimesMs.Count);
    }

    [Fact]
    public void Dxgi_monitor_starts_and_disposes_cleanly_on_windows_without_admin()
    {
        using var monitor = new DxgiScreenFpsMonitor((_, _) => { });
        monitor.Start();
        Thread.Sleep(250);
        // Must not throw or crash with AccessViolation on real Windows COM vtable calls
        monitor.Dispose();
    }

    [Fact]
    public async Task Manual_session_auto_attaches_only_when_game_is_selected_and_appears_later()
    {
        UserDataPaths.RootOverride = _tempDir;
        var gameRunning = false;
        var rows = new[] { "FrameTime" }.Concat(Enumerable.Repeat("8", 40)).ToArray();

        using var service = new PerformanceSessionService(
            (interval, cap) => new MetricsSampler(interval, cap, () => new(DateTime.Now, 25, 40, 50, 1UL << 30, 8UL << 30)),
            () => new SessionFpsRecorder(
                findPresentMon: () => "pm.exe",
                findGameProcess: _ => gameRunning ? Process.GetCurrentProcess() : null,
                startProcess: _ => new Process(),
                readOutput: _ => Task.FromResult(rows),
                kill: _ => { }),
            createLiveMonitor: null,
            autoAttachEnabled: true);

        var oldGame = AppState.GamePath;
        try
        {
            // No game selected -> IsWaitingForGameAttach must be false (must not promise auto-attach).
            AppState.GamePath = null;
            Assert.True(service.Start("No Game Test"));
            Assert.False(service.IsWaitingForGameAttach);
            service.Stop(save: false);

            // With game selected -> waits until game launches, then attaches cleanly.
            AppState.GamePath = @"C:\Games\TestGame.exe";
            Assert.True(service.Start("Delayed Attach Test"));
            Assert.True(service.IsWaitingForGameAttach);

            // Simulate the game launching after the user already clicked "Start Recording"
            var attached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            service.StateChanged += () => { if (!service.IsWaitingForGameAttach) attached.TrySetResult(); };
            gameRunning = true;
            service.TryDelayedAutoAttach(force: true);
            await attached.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(service.IsWaitingForGameAttach);

            var saved = service.Stop(save: true);
            Assert.NotNull(saved?.Fps);
            Assert.Equal(40, saved!.Fps!.Samples);
        }
        finally
        {
            AppState.GamePath = oldGame;
        }
    }

    [Fact]
    public void UpdateRecovery_snapshot_skips_junction_inside_backup_module()
    {
        var userRoot = Path.Combine(_tempDir, "userdata");
        var externalDir = Path.Combine(_tempDir, "external-other-app");
        Directory.CreateDirectory(Path.Combine(userRoot, "backup"));
        Directory.CreateDirectory(externalDir);
        File.WriteAllText(Path.Combine(userRoot, "backup", "mine.json"), "ok");
        File.WriteAllText(Path.Combine(externalDir, "secret.txt"), "do-not-zip");

        var junction = Path.Combine(userRoot, "backup", "linked-ext");
        using (var proc = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{junction}\" \"{externalDir}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        })!)
        {
            proc.WaitForExit(5000);
        }
        Assert.True(Directory.Exists(junction));

        UserDataPaths.RootOverride = userRoot;
        var id = Guid.NewGuid().ToString("N");
        try
        {
            UpdateRecovery.Snapshot(id);
            using var zip = System.IO.Compression.ZipFile.OpenRead(UpdateRecovery.AttemptPath(id, "settings-backups.zip"));
            Assert.Contains(zip.Entries, e => e.FullName == "backup/mine.json");
            Assert.DoesNotContain(zip.Entries, e => e.FullName.Contains("secret.txt", StringComparison.OrdinalIgnoreCase));

            // Automatic update cache cleanup must also refuse to delete files inside a linked attempt directory.
            var attemptsDir = UpdateRecovery.OwnedPath("attempts");
            Directory.CreateDirectory(attemptsDir);
            var extTarget = Path.Combine(_tempDir, "external-keep");
            Directory.CreateDirectory(extTarget);
            File.WriteAllText(Path.Combine(extTarget, "settings-backups.zip"), "keep-me");
            var linkedAttemptId = Guid.NewGuid().ToString("N");
            var linkedAttempt = Path.Combine(attemptsDir, linkedAttemptId);
            using (var proc = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{linkedAttempt}\" \"{extTarget}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            })!)
            {
                proc.WaitForExit(5000);
            }
            try
            {
                UpdateRecovery.DiscardUnpublishedAttempt(linkedAttemptId);
                Assert.True(File.Exists(Path.Combine(extTarget, "settings-backups.zip")));
            }
            finally
            {
                try { Directory.Delete(linkedAttempt); } catch { }
            }
        }
        finally
        {
            try { Directory.Delete(junction); } catch { }
        }
    }

    private sealed class FakeLiveMonitor : ILiveHudFpsMonitor
    {
        public bool Running { get; private set; }
        public LiveFpsSource Source => Running ? LiveFpsSource.DesktopPresent : LiveFpsSource.None;
        public string? TargetName => null;
        public string? UnavailableReasonKey => null;
        public event Action<double>? FrameObserved;
        public event Action? SourceReset;
        public event Action? StateChanged;
        public void Start() { Running = true; StateChanged?.Invoke(); }
        public void Stop() { Running = false; SourceReset?.Invoke(); StateChanged?.Invoke(); }
        public LiveFpsSnapshot? ReadLive() => Running ? new LiveFpsSnapshot(60, 0.5, 120, 0, HasPerFrameMetrics: false) : null;
        public void Dispose() { Running = false; _ = FrameObserved; }
    }
}
