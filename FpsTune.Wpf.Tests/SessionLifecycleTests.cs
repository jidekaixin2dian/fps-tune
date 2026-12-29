using System.Diagnostics;
using FpsTune.Wpf.Services;
using Xunit;

namespace FpsTune.Wpf.Tests;

[Collection("BackupService serial")]
public sealed class SessionLifecycleTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("fpstune-session-");
    private readonly string? _previous = PerformanceSessionStore.OverrideDir;

    public SessionLifecycleTests() => PerformanceSessionStore.OverrideDir = _directory.FullName;

    public void Dispose()
    {
        PerformanceSessionStore.OverrideDir = _previous;
        PerformanceSessionStore.DeleteFileOverride = null;
        PerformanceSessionStore.WriteActiveTombstoneOverride = null;
        _directory.Delete(true);
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Wall = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
        public TimeSpan Ticks;
        public override DateTimeOffset GetUtcNow() => Wall;
        public override long GetTimestamp() => Ticks.Ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    }

    private sealed class Feed : ISessionSampler
    {
        private Func<DateTime>? _timestamp;
        private readonly List<MetricSample> _samples = [];
        public event Action<MetricSample>? Sampled;
        public IReadOnlyDictionary<string, string> UnavailableReasons { get; } = new Dictionary<string, string>();
        public IReadOnlyList<MetricSample> Buffer => _samples;
        public int Disposals;
        public Action? BeforeDispose;
        public Action? BeforeStart;

        public void Start(Func<DateTime> timestamp) { BeforeStart?.Invoke(); _timestamp = timestamp; }
        public void Stop() => _timestamp = null;
        public void Dispose() { BeforeDispose?.Invoke(); Disposals++; _samples.Clear(); }
        public void Publish()
        {
            var sample = new MetricSample(_timestamp!(), 42, 50, null, null, null);
            _samples.Add(sample);
            Sampled?.Invoke(sample);
        }
    }

    private sealed class Monitor : ILiveHudFpsMonitor
    {
        public int Starts, Stops, Disposals;
        public Task Drained { get; set; } = Task.CompletedTask;
        public bool Running;
        public LiveFpsSource Source => Running ? LiveFpsSource.DesktopPresent : LiveFpsSource.None;
        public string? TargetName => null;
        public string? UnavailableReasonKey => null;
        public event Action<double>? FrameObserved;
        public event Action? SourceReset;
        public event Action? StateChanged;
        public void Start() { Starts++; Running = true; }
        public void Stop() { Stops++; Running = false; }
        public LiveFpsSnapshot? ReadLive() => Running ? new(60, 0.5, 120, 0, false) : null;
        public void Dispose() { Disposals++; Stop(); }
        public bool HasSubscribers => FrameObserved is not null || SourceReset is not null || StateChanged is not null;
    }

    private static SessionFpsRecorder NoFps() => new(findPresentMon: () => null);

    [Fact]
    public async Task Changing_other_game_selections_preserves_the_owned_recording_and_baselines_new_targets()
    {
        var game = Path.Combine(_directory.FullName, "Game.exe");
        var other = Path.Combine(_directory.FullName, "Other.exe");
        var settings = new AppSettings
        {
            GameTimerBoostEnabled = true,
            AutoRecordEnabled = true, AutoRecordGames = [game],
            AutoProfileEnabled = true, AutoProfileBindings = [new() { ExePath = game }]
        };
        var clock = new Clock();
        var feed = new Feed();
        using var session = new PerformanceSessionService((_, _) => feed, NoFps, null, false, clock);
        var extraProbes = 0;
        using var automatic = new AutoPerformanceSessionService(session,
            () => (settings.AutoRecordEnabled, settings.AutoRecordGames),
            _ => { extraProbes++; return new(null); }, () => false);
        var run = new GameProcessRun(123, 456);
        async Task Cycle(GameProcessObservation observation)
        {
            int gameProbes = 0;
            var frame = new SessionFrame(settings, false,
                () => [new("fixture", game, "Game", DateTime.UnixEpoch)],
                path =>
                {
                    if (path == other) return new(new(321, 654)); // already running when selected
                    gameProbes++;
                    return observation;
                });
            await automatic.RetireAsync(frame);
            await automatic.PollAsync(frame);
            Assert.Equal(1, gameProbes);
            Assert.Equal(0, extraProbes);
        }

        await Cycle(new(null));
        await Cycle(new(run));
        Assert.Equal(game, automatic.RecordingPath);
        feed.Publish();
        var owned = session.RunId;
        settings.AutoRecordGames.Add(other);
        await Cycle(new(null, Reliable: false));
        Assert.True(session.IsRunning);
        Assert.Equal(owned, session.RunId);
        Assert.Empty(PerformanceSessionStore.LoadHistory());
        clock.Ticks = TimeSpan.FromSeconds(5);
        await Cycle(new(run));
        feed.Publish();
        await Cycle(new(null));
        Assert.False(session.IsRunning);
        Assert.Equal(2, Assert.Single(PerformanceSessionStore.LoadHistory()).Summary.SampleCount);
        settings.AutoRecordGames.Remove(game);
        await Cycle(new(null));
        Assert.False(session.IsRunning);
    }

    [Fact]
    public async Task A_busy_launch_survives_an_unrelated_setting_change_and_pause_never_stops_manual_work()
    {
        var game = Path.Combine(_directory.FullName, "Game.exe");
        var options = new AppSettings { AutoRecordEnabled = true, AutoRecordGames = [game] };
        var busy = false;
        using var session = new PerformanceSessionService((_, _) => new Feed(), NoFps);
        using var automatic = new AutoPerformanceSessionService(session,
            () => (true, options.AutoRecordGames), busy: () => busy);
        SessionFrame Frame(GameProcessRun? run) => new(options, false, probe: path => new(path == game ? run : null));
        await automatic.PollAsync(Frame(null));
        var instance = new GameProcessRun(23, 123);
        busy = true;
        await automatic.PollAsync(Frame(instance));
        Assert.False(session.IsRunning);
        options.AutoRecordGames.Add(Path.Combine(_directory.FullName, "Other.exe"));
        busy = false;
        await automatic.PollAsync(Frame(instance));
        Assert.Equal(game, automatic.RecordingPath);
        await session.StopAsync(save: false);
        Assert.True(session.Start("manual"));
        var manual = session.RunId;
        await automatic.RetireAsync(new SessionFrame(options, true));
        Assert.True(session.IsRunning);
        Assert.Equal(manual, session.RunId);
        Assert.Null(automatic.RecordingPath);
        await session.StopAsync(save: false);
        await automatic.PollAsync(Frame(instance));
        Assert.False(session.IsRunning);
    }

    [Fact]
    public async Task Broken_preview_observers_do_not_interrupt_guard_status_or_the_recorders_frame_stream()
    {
        var game = Path.Combine(_directory.FullName, "Game.exe");
        using var session = new PerformanceSessionService((_, _) => new Feed(), NoFps);
        using var automatic = new AutoPerformanceSessionService(session,
            () => (true, new[] { game }), probe: _ => new(null));
        var observed = 0;
        automatic.Changed += () => throw new InvalidOperationException("closed observer");
        automatic.Changed += () => observed++;
        await automatic.PollAsync();
        Assert.Equal(1, observed);

        var recorder = NoFps();
        var frames = new List<double>();
        recorder.FrameObserved += _ => throw new InvalidOperationException("closed preview");
        recorder.FrameObserved += frames.Add;
        recorder.ObserveFrame(8);
        recorder.ObserveFrame(12);
        Assert.Equal(new double[] { 8, 12 }, frames);
    }

    [Fact]
    public async Task Live_reader_drains_before_new_session_capture_and_attach_time_follows_the_session_clock()
    {
        var complete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var monitor = new Monitor { Drained = complete.Task };
        var clock = new Clock();
        var feed = new Feed();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var launches = 0;
        using var service = new PerformanceSessionService((_, _) => feed, () =>
            new SessionFpsRecorder(() => "fixture", _ => Process.GetCurrentProcess(),
                _ => { Interlocked.Increment(ref launches); return new Process(); },
                _ => Task.FromResult<string[]>(["FrameTime", .. Enumerable.Repeat("8", 40)]), _ => { }),
            () => monitor, false, clock);
        service.RequestLiveFps(true);
        service.StateChanged += () =>
        {
            if (service.ReadObservation().Source == LiveFpsSource.SessionRender) started.TrySetResult();
        };
        Assert.True(service.Start("handoff"));
        try
        {
            Assert.False(monitor.Running);
            Assert.Equal(0, launches);
            Assert.Equal("none", service.ResolveEvidenceAttribution().Source);
            clock.Ticks = TimeSpan.FromSeconds(3);
            clock.Wall = clock.Wall.AddDays(-1);
            feed.Publish();
        }
        finally { complete.TrySetResult(); }
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, launches);
        clock.Ticks = TimeSpan.FromSeconds(4);
        var saved = await service.StopAsync();
        Assert.Equal(saved!.StartedAt.AddSeconds(3), saved.FpsStartedAt);
        Assert.Equal(40, saved.Fps!.Samples);
        Assert.Single(saved.Samples);
    }

    [Fact]
    public async Task Cancel_while_hud_is_draining_cannot_attach_a_late_process()
    {
        var complete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var monitor = new Monitor { Drained = complete.Task };
        var probes = 0;
        using var service = new PerformanceSessionService((_, _) => new Feed(), () =>
            new SessionFpsRecorder(() => { Interlocked.Increment(ref probes); return null; }),
            () => monitor, false);
        service.RequestLiveFps(true);
        Assert.True(service.Start("interrupt"));
        try { await service.StopAsync(false).WaitAsync(TimeSpan.FromSeconds(5)); }
        finally { complete.TrySetResult(); }
        Assert.Equal(0, probes);
        Assert.True(monitor.Running);
        Assert.Empty(PerformanceSessionStore.LoadAll());
        Assert.False(PerformanceSessionStore.HasActiveSessionOwnership);
    }

    [Fact]
    public async Task Cancelling_a_slow_attach_does_not_hold_the_ui_lock_or_launch_presentmon_after_discovery()
    {
        var handoff = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var monitor = new Monitor { Drained = handoff.Task };
        var probing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var launches = 0;
        using var service = new PerformanceSessionService((_, _) => new Feed(), () =>
            new SessionFpsRecorder(() => "fixture", _ =>
            {
                probing.TrySetResult();
                if (!release.Wait(TimeSpan.FromSeconds(8))) return null;
                return Process.GetCurrentProcess();
            }, _ => { Interlocked.Increment(ref launches); return new Process(); },
                _ => Task.FromResult<string[]>([]), _ => { }), () => monitor, false);
        service.RequestLiveFps(true);
        Assert.True(service.Start("probe"));
        handoff.SetResult();
        await probing.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Task<PerformanceSession?> stop;
        try
        {
            stop = service.StopAsync(save: false);
            Assert.True(service.IsStopping);
            Assert.False(stop.IsCompleted);
            Assert.Same(stop, service.StopAsync());
            Assert.True(PerformanceSessionStore.HasActiveSessionOwnership);
        }
        finally { release.Set(); }
        Assert.Null(await stop.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(0, launches);
        Assert.False(PerformanceSessionStore.HasActiveSessionOwnership);
        Assert.True(monitor.Running);
    }

    [Fact]
    public void Unattached_recording_does_not_claim_game_render_frames_or_a_target_process()
    {
        using var service = new PerformanceSessionService((_, _) => new Feed(), NoFps);
        Assert.True(service.Start("personal note"));
        var observation = service.ResolveEvidenceAttribution();
        Assert.Equal("none", observation.Source);
        Assert.Null(observation.TargetProcess);
        Assert.False(observation.HasPerFrameStutter);
        Assert.DoesNotContain("personal note", observation.GameName);
        service.Cancel();
    }

    [Fact]
    public void Subscription_changes_stop_only_the_last_standalone_consumer()
    {
        var monitor = new Monitor();
        using var service = new PerformanceSessionService((_, _) => new Feed(), NoFps, () => monitor, false);
        service.RequestLiveFps(true);
        service.RequestLiveFps(true);
        service.SetLiveFpsSubscription("preview", true, true);
        service.RequestLiveFps(false);
        Assert.True(monitor.Running);
        Assert.Equal(1, monitor.Starts);
        Assert.Equal(0, monitor.Stops);
        service.SetLiveFpsSubscription("preview", true, false);
        Assert.False(monitor.Running);
        service.SetLiveFpsSubscription("preview", false, false);
        Assert.Equal(1, monitor.Stops);
        Assert.True(service.Start("start-stop"));
        service.Cancel();
        Assert.Equal(1, monitor.Starts);
    }

    [Fact]
    public void Failed_start_disposes_feed_releases_ownership_and_restores_standalone_monitor()
    {
        var monitor = new Monitor();
        var feed = new Feed { BeforeStart = () => throw new IOException("timer") };
        using var service = new PerformanceSessionService((_, _) => feed, NoFps, () => monitor, false);
        service.RequestLiveFps(true);
        Assert.Throws<IOException>(() => service.Start("timer failed"));
        Assert.False(service.IsRunning);
        Assert.False(service.IsStopping);
        Assert.Equal(1, feed.Disposals);
        Assert.Equal(2, monitor.Starts);
        Assert.True(monitor.Running);
        Assert.False(PerformanceSessionStore.HasActiveSessionOwnership);
        Assert.Empty(PerformanceSessionStore.LoadAll());
    }

    [Fact]
    public async Task Automatic_stop_freezes_time_before_drain_and_ignores_broken_preview()
    {
        var clock = new Clock();
        var feed = new Feed();
        var output = new TaskCompletionSource<string[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var service = new PerformanceSessionService((_, _) => feed, () =>
            new SessionFpsRecorder(() => "fixture", _ => Process.GetCurrentProcess(), _ => new Process(),
                _ => output.Task, _ => { }), null, false, clock);
        var samples = 0;
        service.Sampled += _ => throw new IOException("preview");
        service.Sampled += _ => samples++;
        Assert.True(service.Start("timer", new(TargetSeconds: 3)));
        var start = service.StartedAt;
        try
        {
            clock.Wall = clock.Wall.AddDays(1);
            clock.Ticks = TimeSpan.FromSeconds(2);
            feed.Publish();
            Assert.False(service.IsStopping);
            clock.Ticks = TimeSpan.FromSeconds(3);
            feed.Publish();
            Assert.True(service.IsStopping);
            Assert.Equal(2, samples);
            clock.Ticks = TimeSpan.FromSeconds(13);
            Assert.Equal(TimeSpan.FromSeconds(3), service.Elapsed);
            var pending = service.StopAsync();
            output.SetResult(["FrameTime", .. Enumerable.Repeat("10", 40)]);
            var saved = await pending.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(start.AddSeconds(3), saved!.EndedAt);
            Assert.Equal(2, saved.Samples.Count);
            Assert.False(service.IsRunning);
        }
        finally { output.TrySetResult([]); }
    }

    [Fact]
    public void Clock_changes_cannot_reorder_samples_or_bend_the_recording_duration()
    {
        var clock = new Clock();
        var feed = new Feed();
        using var service = new PerformanceSessionService((_, _) => feed, NoFps, null, false, clock);
        Assert.True(service.Start("clock"));
        var start = service.StartedAt;
        clock.Ticks = TimeSpan.FromSeconds(1);
        feed.Publish();
        clock.Wall = clock.Wall.AddHours(-1);
        clock.Ticks = TimeSpan.FromSeconds(7);
        feed.Publish();
        Assert.Equal(clock.Ticks, service.Elapsed);
        var saved = service.Stop()!;
        Assert.Equal(start.AddSeconds(7), saved.EndedAt);
        Assert.Equal(new[] { start.AddSeconds(1), start.AddSeconds(7) }, saved.Samples.Select(p => p.T));
        Assert.Equal(saved.EndedAt, Assert.Single(PerformanceSessionStore.LoadAll()).EndedAt);
        Assert.Equal(1, feed.Disposals);
    }

    [Fact]
    public async Task Stop_closes_frame_admission_before_disposing_metrics_or_notifying_saving_observers()
    {
        var feed = new Feed();
        var clock = new Clock();
        var rows = new List<string> { "FrameTime" };
        var output = new TaskCompletionSource<string[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var recorder = new SessionFpsRecorder(() => "fixture", _ => Process.GetCurrentProcess(), _ => new Process(),
            _ => output.Task, _ => output.TrySetResult(rows.ToArray()));
        recorder.FrameObserved += ms => rows.Add(ms.ToString(System.Globalization.CultureInfo.InvariantCulture));
        using var service = new PerformanceSessionService((_, _) => feed, () => recorder, null, false, clock);
        Assert.True(service.Start("cutoff"));
        feed.Publish();
        for (int i = 0; i < 40; i++) recorder.ObserveFrame(8);
        clock.Ticks = TimeSpan.FromSeconds(1);
        feed.BeforeDispose = () => recorder.ObserveFrame(120);
        service.StateChanged += () =>
        {
            if (!service.IsStopping) return;
            clock.Ticks += TimeSpan.FromSeconds(5);
            recorder.ObserveFrame(180);
        };
        var saved = await service.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotNull(saved);
        Assert.Equal(saved.StartedAt.AddSeconds(1), saved.EndedAt);
        Assert.Equal(40, saved.Fps!.Samples);
        Assert.Equal(125, saved.Fps.AvgFps);
        Assert.Equal(0, saved.Fps.Stutters);
    }

    [Fact]
    public async Task Stop_is_joinable_before_teardown_and_dispose_during_drain_cannot_leak_the_monitor()
    {
        var feed = new Feed();
        var monitor = new Monitor();
        var output = new TaskCompletionSource<string[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var service = new PerformanceSessionService((_, _) => feed, () =>
            new SessionFpsRecorder(() => "fixture", _ => Process.GetCurrentProcess(), _ => new Process(),
                _ => output.Task, _ => { }), () => monitor, false);
        service.RequestLiveFps(true);
        Assert.True(service.Start("save"));
        feed.Publish();
        Task<PerformanceSession?>? joined = null;
        feed.BeforeDispose = () => joined = service.StopAsync(save: false);
        var pending = service.StopAsync();
        try
        {
            Assert.False(pending.IsCompleted);
            Assert.True(service.IsStopping);
            Assert.Same(pending, service.StopAsync());
            service.Dispose();
            Assert.True(PerformanceSessionStore.HasActiveSessionOwnership);
        }
        finally { output.TrySetResult(["FrameTime", .. Enumerable.Repeat("10", 40)]); }
        var saved = await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(40, saved!.Fps!.Samples);
        Assert.Single(saved.Samples);
        Assert.Equal(1, monitor.Disposals);
        Assert.Equal(1, monitor.Starts);
        Assert.False(monitor.HasSubscribers);
        Assert.Same(pending, joined);
        Assert.False(PerformanceSessionStore.HasActiveSessionOwnership);
        Assert.Single(PerformanceSessionStore.LoadAll());
    }

    [Fact]
    public void Stopped_observers_can_start_the_next_recording_after_the_old_lease_is_released()
    {
        using var first = new PerformanceSessionService((_, _) => new Feed(), NoFps);
        using var second = new PerformanceSessionService((_, _) => new Feed(), NoFps);
        Assert.True(first.Start("first"));
        var acquired = false;
        first.StateChanged += () => { if (!first.IsRunning) acquired = second.Start("next"); };
        first.Cancel();
        Assert.True(acquired);
        Assert.True(PerformanceSessionStore.HasActiveSessionOwnership);
        second.Cancel();
        Assert.False(PerformanceSessionStore.HasActiveSessionOwnership);
    }

    [Fact]
    public void Failing_observer_cannot_cancel_a_session_or_starve_the_next_observer()
    {
        var feed = new Feed();
        using var service = new PerformanceSessionService((_, _) => feed, NoFps);
        var states = 0;
        service.StateChanged += () => throw new InvalidOperationException("disconnected page");
        service.StateChanged += () => states++;
        Assert.True(service.Start("observers"));
        feed.Publish();
        Assert.NotNull(service.Stop());
        Assert.Equal(2, states);
        Assert.Single(PerformanceSessionStore.LoadAll());
        Assert.False(PerformanceSessionStore.HasActiveSessionOwnership);
    }

    [Theory]
    [InlineData(true, "handled\n")]
    [InlineData(false, "cancelled\n")]
    public async Task Autosave_and_durable_marker_prevent_recovery_after_cleanup_failure(bool save, string expected)
    {
        var feed = new Feed();
        using var service = new PerformanceSessionService((_, _) => feed, NoFps);
        Assert.True(service.Start("receipt"));
        for (var i = 0; i < PerformanceSessionService.AutosaveEverySamples; i++) feed.Publish();
        Assert.True(PerformanceSessionStore.HasActiveSnapshot);
        PerformanceSessionStore.DeleteFileOverride = _ => throw new IOException("held");
        try { await service.StopAsync(save).WaitAsync(TimeSpan.FromSeconds(5)); }
        finally { PerformanceSessionStore.DeleteFileOverride = null; }
        Assert.Equal(expected, File.ReadAllText(PerformanceSessionStore.ActiveCancellationPath));
        Assert.Null(PerformanceSessionStore.RecoverInterruptedSession());
        Assert.Equal(save ? 1 : 0, PerformanceSessionStore.LoadAll().Count);
        Assert.False(PerformanceSessionStore.HasActiveSessionOwnership);
    }

    [Fact]
    public async Task History_committed_before_marker_failure_is_not_promoted_a_second_time()
    {
        var feed = new Feed();
        using var service = new PerformanceSessionService((_, _) => feed, () =>
            new SessionFpsRecorder(() => "fixture", _ => Process.GetCurrentProcess(), _ => new Process(),
                _ => Task.FromResult<string[]>(["FrameTime", .. Enumerable.Repeat("10", 40)]), _ => { }));
        Assert.True(service.Start("already saved"));
        for (var i = 0; i < 8; i++) feed.Publish();
        PerformanceSessionStore.WriteActiveTombstoneOverride = _ => throw new IOException("read-only");
        try { await Assert.ThrowsAsync<IOException>(() => service.StopAsync()); }
        finally { PerformanceSessionStore.WriteActiveTombstoneOverride = null; }
        Assert.False(PerformanceSessionStore.HasActiveSessionOwnership);
        Assert.True(PerformanceSessionStore.HasActiveSnapshot);
        Assert.False(File.Exists(PerformanceSessionStore.ActiveCancellationPath));
        var original = Assert.Single(PerformanceSessionStore.LoadAll());
        Assert.Equal(40, original.Fps!.Samples);
        PerformanceSessionStore.DeleteFileOverride = _ => throw new IOException("still locked");
        try { Assert.Null(PerformanceSessionStore.RecoverInterruptedSession()); }
        finally { PerformanceSessionStore.DeleteFileOverride = null; }
        Assert.True(PerformanceSessionStore.HasActiveSnapshot);
        Assert.Null(PerformanceSessionStore.RecoverInterruptedSession());
        Assert.False(PerformanceSessionStore.HasActiveSnapshot);
        var only = Assert.Single(PerformanceSessionStore.LoadAll());
        Assert.Equal(original.Id, only.Id);
        Assert.Equal(original.Fps, only.Fps);
        Assert.Equal(8, only.Samples.Count);
    }

    [Fact]
    public void A_second_unknown_marker_does_not_replace_the_previous_quarantine()
    {
        var marker = PerformanceSessionStore.ActiveCancellationPath;
        File.WriteAllText(marker, "first");
        Assert.Null(PerformanceSessionStore.RecoverInterruptedSession());
        Assert.Equal("first", File.ReadAllText(marker + ".corrupt"));
        File.WriteAllText(marker, "second");
        using var owner = PerformanceSessionStore.TryAcquireActiveSessionOwnership();
        Assert.NotNull(owner);
        Assert.True(owner.PrepareForNewSession());
        Assert.False(File.Exists(marker));
        Assert.Equal("first", File.ReadAllText(marker + ".corrupt"));
        Assert.Equal("second", File.ReadAllText(Assert.Single(_directory.EnumerateFiles("_active.cancelled.*.corrupt")).FullName));
    }

    [Fact]
    public void A_temporarily_locked_marker_is_not_a_corrupt_marker_or_permission_to_start()
    {
        var marker = PerformanceSessionStore.ActiveCancellationPath;
        Assert.True(PerformanceSessionStore.MarkActiveSnapshotCancelled());
        using (File.Open(marker, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.Null(PerformanceSessionStore.RecoverInterruptedSession());
            using var owner = PerformanceSessionStore.TryAcquireActiveSessionOwnership();
            Assert.NotNull(owner);
            Assert.False(owner.PrepareForNewSession());
            Assert.True(File.Exists(marker));
            Assert.Empty(_directory.EnumerateFiles("*.corrupt"));
        }
        Assert.Equal("cancelled\n", File.ReadAllText(marker));
        Assert.Null(PerformanceSessionStore.RecoverInterruptedSession());
        Assert.False(File.Exists(marker));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Occupied_session_paths_are_not_proof_of_cleanup(bool active)
    {
        var path = active ? PerformanceSessionStore.ActiveSessionPath : PerformanceSessionStore.ActiveCancellationPath;
        Directory.CreateDirectory(path);
        if (active) Assert.True(PerformanceSessionStore.MarkActiveSnapshotCancelled());
        Assert.Null(PerformanceSessionStore.RecoverInterruptedSession());
        using var owner = PerformanceSessionStore.TryAcquireActiveSessionOwnership();
        Assert.NotNull(owner);
        Assert.False(owner.PrepareForNewSession());
        Assert.True(Directory.Exists(path));
        if (active) Assert.True(PerformanceSessionStore.HasActiveCancellation);
    }

    [Theory]
    [InlineData("handled")]
    [InlineData("cancelled")]
    public void New_session_requires_explicit_archive_for_damaged_active_data_even_after_cleanup_was_requested(string marker)
    {
        var active = PerformanceSessionStore.ActiveSessionPath;
        var receipt = PerformanceSessionStore.ActiveCancellationPath;
        File.WriteAllText(active, "{ truncated");
        File.WriteAllText(receipt, marker);
        Assert.Null(PerformanceSessionStore.RecoverInterruptedSession());
        using (var owner = PerformanceSessionStore.TryAcquireActiveSessionOwnership())
        {
            Assert.NotNull(owner);
            Assert.False(owner.PrepareForNewSession());
        }
        Assert.Equal("{ truncated", File.ReadAllText(active));
        Assert.Equal(marker, File.ReadAllText(receipt));
        Assert.True(PerformanceSessionStore.TryArchiveUnreadableActiveSnapshot(out var archived, out var error), error);
        Assert.Equal("{ truncated", File.ReadAllText(archived!));
        Assert.False(File.Exists(receipt));
        using var ready = PerformanceSessionStore.TryAcquireActiveSessionOwnership();
        Assert.NotNull(ready);
        Assert.True(ready.PrepareForNewSession());
    }

    [Fact]
    public void Create_only_history_publication_refuses_a_late_collision_and_removes_only_its_temporary_file()
    {
        var path = Path.Combine(_directory.FullName, "history.json");
        File.WriteAllText(path, "saved");
        Assert.Throws<IOException>(() =>
            AtomicFile.WriteAllTextDurable(path, "incoming", System.Text.Encoding.UTF8, overwrite: false));
        Assert.Equal("saved", File.ReadAllText(path));
        Assert.Equal(path, Assert.Single(_directory.EnumerateFiles()).FullName);
    }

    [Fact]
    public void Temporarily_unreadable_history_preserves_the_snapshot_without_importing_a_duplicate()
    {
        var feed = new Feed();
        using var service = new PerformanceSessionService((_, _) => feed, NoFps);
        Assert.True(service.Start("pending cleanup"));
        for (var i = 0; i < 8; i++) feed.Publish();
        var history = service.Stop()!;
        PerformanceSessionStore.SaveActiveSnapshot(history);
        var source = PerformanceSessionStore.ActiveSessionPath;
        var before = File.ReadAllBytes(source);
        var path = Path.Combine(_directory.FullName, PerformanceSessionStore.FileNameFor(history.Id));
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.Null(PerformanceSessionStore.RecoverInterruptedSession());
            Assert.Equal(before, File.ReadAllBytes(source));
            Assert.Empty(_directory.EnumerateFiles("*.corrupt*"));
        }
        Assert.Null(PerformanceSessionStore.RecoverInterruptedSession());
        Assert.False(File.Exists(source));
        Assert.Equal(history.Id, Assert.Single(PerformanceSessionStore.LoadAll()).Id);
    }

    [Theory]
    [InlineData("{")]
    [InlineData("null")]
    [InlineData("{}")]
    public void Damaged_original_history_preserves_both_files_and_does_not_block_new_sessions(string damaged)
    {
        var feed = new Feed();
        using var service = new PerformanceSessionService((_, _) => feed, NoFps);
        Assert.True(service.Start("recover once"));
        for (var i = 0; i < 8; i++) feed.Publish();
        var history = service.Stop()!;
        PerformanceSessionStore.SaveActiveSnapshot(history);
        var path = Path.Combine(_directory.FullName, PerformanceSessionStore.FileNameFor(history.Id));
        File.WriteAllText(path, damaged);

        var recovered = PerformanceSessionStore.RecoverInterruptedSession();
        Assert.NotNull(recovered);
        Assert.NotEqual(history.Id, recovered.Id);
        Assert.Null(PerformanceSessionStore.RecoverInterruptedSession());
        var promoted = Path.Combine(_directory.FullName, PerformanceSessionStore.FileNameFor(recovered.Id));
        Assert.True(PerformanceSessionStore.TryLoadFile(promoted, out var saved, out _));
        Assert.Equal(history.Samples, saved!.Samples);
        Assert.Equal(damaged, File.ReadAllText(path));
        Assert.Empty(_directory.EnumerateFiles("*.corrupt*"));
        using var ready = PerformanceSessionStore.TryAcquireActiveSessionOwnership();
        Assert.NotNull(ready);
        Assert.True(ready.PrepareForNewSession());
    }

    [Theory]
    [InlineData("""{"SchemaVersion":999}""")]
    [InlineData("""{"SchemaVersion":999,"Samples":{}}""")]
    public void Incompatible_future_history_cannot_be_treated_as_damaged(string future)
    {
        var feed = new Feed();
        using var service = new PerformanceSessionService((_, _) => feed, NoFps);
        Assert.True(service.Start("newer format"));
        for (var i = 0; i < 8; i++) feed.Publish();
        var history = service.Stop()!;
        PerformanceSessionStore.SaveActiveSnapshot(history);
        var path = Path.Combine(_directory.FullName, PerformanceSessionStore.FileNameFor(history.Id));
        File.WriteAllText(path, future);
        Assert.Null(PerformanceSessionStore.RecoverInterruptedSession());
        Assert.Equal(future, File.ReadAllText(path));
        Assert.Equal(history.Id, PerformanceSessionStore.LoadActiveSnapshot()!.Id);
    }

    [Theory]
    [InlineData("other-content")]
    [InlineData("invalid")]
    [InlineData("future")]
    public void A_conflicting_recovery_destination_is_neither_overwritten_nor_proof_of_promotion(string conflict)
    {
        var feed = new Feed();
        using var service = new PerformanceSessionService((_, _) => feed, NoFps);
        Assert.True(service.Start("keep both"));
        for (var i = 0; i < 8; i++) feed.Publish();
        var snapshot = service.Stop()! with { Id = "active-snapshot" };
        PerformanceSessionStore.SaveActiveSnapshot(snapshot);
        var source = PerformanceSessionStore.ActiveSessionPath;
        var before = File.ReadAllBytes(source);
        PerformanceSessionStore.DeleteFileOverride = _ => throw new IOException("locked");
        PerformanceSession? recovered;
        try { recovered = PerformanceSessionStore.RecoverInterruptedSession(); }
        finally { PerformanceSessionStore.DeleteFileOverride = null; }
        Assert.NotNull(recovered);
        var path = Path.Combine(_directory.FullName, PerformanceSessionStore.FileNameFor(recovered.Id));
        if (conflict == "other-content")
            PerformanceSessionStore.Save(recovered with { Name = "different history" });
        else
            File.WriteAllText(path, conflict == "invalid" ? "{" : """{"SchemaVersion":999}""");
        var destination = File.ReadAllBytes(path);

        Assert.Null(PerformanceSessionStore.RecoverInterruptedSession());
        Assert.Equal(before, File.ReadAllBytes(source));
        Assert.Equal(destination, File.ReadAllBytes(path));
        Assert.Empty(_directory.EnumerateFiles("*.corrupt*"));
        Assert.False(PerformanceSessionStore.HasActiveSessionOwnership);
    }

    [Fact]
    public void Matching_id_without_matching_sample_data_does_not_authorize_discard()
    {
        var feed = new Feed();
        using var service = new PerformanceSessionService((_, _) => feed, NoFps);
        Assert.True(service.Start("id collision"));
        for (var i = 0; i < 8; i++) feed.Publish();
        var history = service.Stop()!;
        var samples = history.Samples.ToArray();
        samples[1] = samples[1] with { CpuPct = 7 };
        PerformanceSessionStore.SaveActiveSnapshot(history with { Samples = samples });
        var recovered = PerformanceSessionStore.RecoverInterruptedSession();
        Assert.NotNull(recovered);
        Assert.NotEqual(history.Id, recovered.Id);
        Assert.Equal(7, recovered.Samples[1].CpuPct);
        var sessions = PerformanceSessionStore.LoadAll();
        Assert.Equal(2, sessions.Count);
        Assert.Equal(42, sessions.Single(s => s.Id == history.Id).Samples[1].CpuPct);
    }

    [Fact]
    public async Task Failed_cancellation_keeps_the_snapshot_and_propagates_the_error_to_every_caller()
    {
        var feed = new Feed();
        using var service = new PerformanceSessionService((_, _) => feed, NoFps);
        Assert.True(service.Start("recovery"));
        for (var i = 0; i < PerformanceSessionService.AutosaveEverySamples; i++) feed.Publish();
        PerformanceSessionStore.WriteActiveTombstoneOverride = _ => throw new IOException("read-only");
        try { await Assert.ThrowsAsync<IOException>(() => service.StopAsync(false)); }
        finally { PerformanceSessionStore.WriteActiveTombstoneOverride = null; }
        Assert.False(PerformanceSessionStore.HasActiveSessionOwnership);
        Assert.True(PerformanceSessionStore.HasActiveSnapshot);
        Assert.False(File.Exists(PerformanceSessionStore.ActiveCancellationPath));
        Assert.NotNull(PerformanceSessionStore.RecoverInterruptedSession());
        Assert.Equal(PerformanceSessionService.AutosaveEverySamples, Assert.Single(PerformanceSessionStore.LoadAll()).Samples.Count);
    }
}
