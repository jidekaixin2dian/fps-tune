using FpsTune.Wpf.Core;
using FpsTune.Wpf.Services;
using Xunit;

namespace FpsTune.Wpf.Tests;

/// <summary>HUD 帧时间折线的数据缓冲与判定：窗口滚动、中位数、卡顿阈值、1% Low 口径。</summary>
public sealed class HudFrameTimelineTests
{
    private const double SixtyFps = 1000.0 / 60;

    [Fact]
    public void Analyze_returns_null_below_minimum_samples()
    {
        var timeline = new HudFrameTimeline();
        for (var i = 0; i < 29; i++) timeline.Append(SixtyFps);

        Assert.Null(timeline.Analyze());

        timeline.Append(SixtyFps);
        Assert.NotNull(timeline.Analyze());
    }

    [Fact]
    public void Timeline_expires_with_the_live_rate_and_does_not_bridge_a_pause()
    {
        long now = 12;
        var timeline = new HudFrameTimeline(() => now);
        for (var i = 1; i <= 89; i++) timeline.Append(i);
        Assert.Equal(Enumerable.Range(30, 60).Select(i => (double)i), timeline.Analyze()!.Frames);
        now += 3000;
        Assert.NotNull(timeline.Analyze());
        now++;
        Assert.Null(timeline.Analyze());
        for (var i = 0; i < 29; i++) timeline.Append(6);
        Assert.Null(timeline.Analyze());
        timeline.Append(6);
        Assert.All(timeline.Analyze()!.Frames, frame => Assert.Equal(6, frame));
    }

    [Fact]
    public void Render_evidence_keeps_a_chronological_tail_from_the_same_window_even_after_reset()
    {
        var live = new LiveFrameWindow(() => 1);
        live.SetEnabled(true);
        for (var i = 0; i < 33000; i++) live.Add(5);
        live.Add(12);
        live.Add(15);
        var cached = live.Read();
        var observation = LiveFpsObservation.Render(LiveFpsSource.SessionRender, "display label", "actual-game", live, true);
        live.Clear();
        Assert.Same(cached, observation.Rate);
        var evidence = observation.Evidence();
        Assert.Equal("session-render", evidence.Source);
        Assert.Equal("actual-game", evidence.TargetProcess);
        Assert.Equal("display label", evidence.GameName);
        Assert.Equal(new double[] { 12, 15 }, evidence.StutterFramesMs);
        Assert.Equal(5, evidence.MedianMs);
        Assert.Equal(cached!.Fps, evidence.Fps);
        Assert.Equal(cached.P1Low, evidence.P1Low);
        Assert.Equal(cached.Samples, evidence.SampleCount);
        Assert.Equal(cached.WindowSeconds, evidence.WindowSeconds);
        Assert.Equal(60, evidence.TimelineSampleCount);
        Assert.Null(live.Read(60, out var recent));
        Assert.Null(recent);
    }

    [Fact]
    public void Timeline_keeps_the_visible_sixty_frames_across_a_rate_eviction_and_ring_wrap()
    {
        long now = 1;
        var frames = new LiveFrameWindow(() => now);
        frames.SetEnabled(true);
        for (var i = 0; i < 32761; ++i) frames.Add(10);
        frames.Add(250);
        for (var i = 1; i < 60; ++i) frames.Add(100);

        var observation = LiveFpsObservation.Render(LiveFpsSource.SessionRender, "Game", "pid", frames, true);
        var evidence = observation.Evidence();
        Assert.Equal(50, evidence.SampleCount);
        Assert.Equal(5, evidence.WindowSeconds);
        Assert.Equal(10, evidence.Fps);
        Assert.Equal(10, evidence.P1Low);
        Assert.Equal(60, evidence.TimelineSampleCount);
        Assert.Equal(new double[] { 250 }, evidence.StutterFramesMs);
        Assert.Equal(250, observation.RecentFrames![0]);
        Assert.Null(LiveFpsObservation.Render(LiveFpsSource.SessionRender, "Game", "pid", frames, false).RecentFrames);

        now += 3001;
        Assert.Null(frames.Read(60, out var stale));
        Assert.Null(stale);
        for (var i = 0; i < 29; ++i) frames.Add(50);
        Assert.Null(LiveFpsObservation.Render(LiveFpsSource.LiveRender, "Next", null, frames, true).Evidence().TimelineSampleCount);
        frames.SetEnabled(false);
        frames.SetEnabled(true);
        frames.Add(500);
        Assert.Null(LiveFpsObservation.Render(LiveFpsSource.LiveRender, "Third", null, frames, true).Evidence().TimelineSampleCount);
    }

    [Fact]
    public void Desktop_evidence_has_no_process_or_synthetic_low_or_spikes()
    {
        var desktop = new LiveFpsObservation(LiveFpsSource.DesktopPresent, "previous",
            new(60, 1, 60, 5), ProcessName: "previous", RecentFrames: [.. Enumerable.Repeat(10d, 50), 90]);
        var evidence = desktop.Evidence();
        Assert.Equal("desktop-present", evidence.Source);
        Assert.Null(evidence.TargetProcess);
        Assert.Equal(60, evidence.Fps);
        Assert.Equal(0, evidence.P1Low);
        Assert.Empty(evidence.StutterFramesMs);
        Assert.Equal(0, evidence.MedianMs);
        Assert.Null(evidence.TimelineSampleCount);
    }

    [Fact]
    public void Append_rolls_window_beyond_sixty_frames()
    {
        var timeline = new HudFrameTimeline();
        // 先铺 60 帧慢帧（16.7ms），再灌 60 帧快帧（8.3ms）：窗口应只剩快帧。
        for (var i = 0; i < 60; i++) timeline.Append(SixtyFps);
        for (var i = 0; i < 60; i++) timeline.Append(SixtyFps / 2);

        var snapshot = timeline.Analyze()!;

        Assert.Equal(60, snapshot.Frames.Count);
        Assert.All(snapshot.Frames, f => Assert.Equal(SixtyFps / 2, f, 3));
    }

    [Fact]
    public void Append_ignores_non_positive_and_non_finite()
    {
        var timeline = new HudFrameTimeline();
        timeline.Append(0);
        timeline.Append(-5);
        timeline.Append(double.NaN);
        timeline.Append(SixtyFps);

        Assert.Null(timeline.Analyze()); // 只有 1 帧有效，不足 30
    }

    [Fact]
    public void Clear_resets_window()
    {
        var timeline = new HudFrameTimeline();
        for (var i = 0; i < 60; i++) timeline.Append(SixtyFps);
        timeline.Clear();

        Assert.Null(timeline.Analyze());
    }

    [Fact]
    public void Median_and_stutter_detection_match_threshold()
    {
        var timeline = new HudFrameTimeline();
        for (var i = 0; i < 59; i++) timeline.Append(SixtyFps);
        timeline.Append(SixtyFps * 4); // 一帧 66.7ms 卡顿（> 2× 中位数 16.7ms）

        var snapshot = timeline.Analyze()!;

        Assert.Equal(SixtyFps, snapshot.MedianMs, 2);
        var stutter = Assert.Single(snapshot.StutterIndices);
        Assert.Equal(59, stutter); // 卡顿帧在窗口末尾
        Assert.Equal(4.0, snapshot.Frames[59] / SixtyFps, 1);
    }

    [Fact]
    public void Borderline_double_median_is_marked_stutter()
    {
        var timeline = new HudFrameTimeline();
        for (var i = 0; i < 59; i++) timeline.Append(SixtyFps);
        timeline.Append(SixtyFps * 2.01); // 恰好越过 2× 阈值

        Assert.Single(timeline.Analyze()!.StutterIndices);
    }

    [Fact]
    public void Exactly_double_median_is_not_stutter()
    {
        var timeline = new HudFrameTimeline();
        for (var i = 0; i < 59; i++) timeline.Append(SixtyFps);
        timeline.Append(SixtyFps * 2); // 等于 2× 阈值不算卡顿

        Assert.Empty(timeline.Analyze()!.StutterIndices);
    }

    [Fact]
    public void P1Low_uses_frame_time_stats_percentile()
    {
        var timeline = new HudFrameTimeline();
        for (var i = 0; i < 59; i++) timeline.Append(SixtyFps);
        timeline.Append(SixtyFps * 4); // p99 帧时间 = 66.7ms（nearest-rank）

        var snapshot = timeline.Analyze()!;

        Assert.Equal(1000 / (SixtyFps * 4), snapshot.P1Low, 1);
    }
}

/// <summary>卡顿取证快照：采集落盘与 HAGS/MPO 注册表读取。</summary>
[Collection("BackupService serial")]
public sealed class StutterEvidenceTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "fpstune-stutter-tests-" + Guid.NewGuid().ToString("N"));

    private readonly StutterEvidence.Sources _sources;

    public StutterEvidenceTests()
    {
        Directory.CreateDirectory(_root);
        UserDataPaths.RootOverride = _root;
        _sources = new(StutterEvidence.EvidenceRoot, TimeProvider.System,
            () => new GpuTelemetrySnapshot(
                new GpuReading("Test GPU", 88, 4096, 8192, 65, 180, 240, 1800, 5000, 60, 0),
                GpuVerdict.GpuBusy, DateTimeOffset.Now, null),
            () => Task.FromResult(new StutterEvidence.BackgroundWindow(
                ["chrome.exe 12%", "steam.exe 5%", "discord.exe 3%"], 3)),
            StutterEvidence.ReadHags, StutterEvidence.ReadMpo);
    }

    public void Dispose()
    {
        UserDataPaths.RootOverride = null;
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private static StutterEvidenceContext Context() => new(
        "UiTestGame", [66.7, 66.7], SixtyFpsOf(16.7), 60, 59.5);

    private static double SixtyFpsOf(double ms) => ms;

    [Fact]
    public async Task Capture_writes_snapshot_with_readings_and_states()
    {
        var path = await StutterEvidence.CaptureAsync(Context(), _sources);

        Assert.NotNull(path);
        Assert.StartsWith(Path.Combine(_root, "stutter"), path);
        Assert.True(File.Exists(path));
        var json = File.ReadAllText(path);
        Assert.Contains("\"gameName\": \"UiTestGame\"", json);
        Assert.Contains("Test GPU", json);
        Assert.Contains("chrome.exe", json);
        Assert.Contains("66.7", json);
        // HAGS/MPO 读不到时如实为 null（测试环境无对应键值时两者都是注册表实际值）。
        Assert.True(json.Contains("\"hagsState\"") && json.Contains("\"mpoState\""));
    }

    [Fact]
    public async Task Evidence_freezes_frames_before_readers_and_survives_unavailable_sensors()
    {
        var frames = new List<double> { 30, 60 };
        var sensors = _sources with
        {
            ReadGpu = () => { frames.Clear(); throw new IOException("GPU offline"); },
            ReadBackground = () => throw new IOException("process list unavailable")
        };
        var path = await StutterEvidence.CaptureAsync(Context() with { StutterFramesMs = frames }, sensors);
        Assert.NotNull(path);
        var record = Assert.Single(StutterEvidence.ReadHistory().Records);
        Assert.Equal(new double[] { 30, 60 }, record.StutterFramesMs);
        Assert.Null(record.GpuName);
        Assert.Empty(record.BackgroundTop);
        Assert.False(record.BackgroundAvailable);
        Assert.Null(record.GpuSampledAt);
        Assert.Null(record.BackgroundStartedAt);
    }

    private sealed class Clock(DateTimeOffset click) : TimeProvider
    {
        private int _reads;
        public override DateTimeOffset GetUtcNow() => click.AddSeconds(Interlocked.Increment(ref _reads) - 1);
    }

    [Fact]
    public async Task Evidence_distinguishes_click_cached_gpu_and_following_background_window()
    {
        var click = new DateTimeOffset(2026, 3, 12, 10, 0, 0, TimeSpan.Zero);
        var backgroundStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gpuReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sensors = _sources with
        {
            Clock = new Clock(click),
            ReadGpu = () =>
            {
                gpuReady.SetResult();
                if (!backgroundStarted.Task.Wait(TimeSpan.FromSeconds(4))) throw new TimeoutException();
                return _sources.ReadGpu() with { At = click.AddSeconds(-2) };
            },
            ReadBackground = async () =>
            {
                backgroundStarted.SetResult();
                await gpuReady.Task.WaitAsync(TimeSpan.FromSeconds(4));
                return new(["fixture 10%"], 3.25);
            }
        };
        var path = await StutterEvidence.CaptureAsync(Context() with { SampleCount = 120, WindowSeconds = 2 }, sensors);
        Assert.NotNull(path);
        var record = Assert.Single(StutterEvidence.ReadHistory().Records);
        Assert.Equal(click, record.At);
        Assert.Equal(click.AddSeconds(-2), record.GpuSampledAt);
        Assert.Equal(click.AddSeconds(1), record.BackgroundStartedAt);
        Assert.Equal(3.25, record.BackgroundSampleSeconds);
        Assert.True(record.BackgroundAvailable);
        Assert.True(record.FrameRateAvailable);
        Assert.True(record.PerFrameAvailable);
        Assert.Equal(120, record.SampleCount);
        Assert.Equal(2, record.WindowSeconds);
    }

    [Fact]
    public async Task Slow_frame_evidence_keeps_the_visible_spike_even_when_no_rate_can_be_computed()
    {
        var live = new LiveFrameWindow(() => 1);
        live.SetEnabled(true);
        for (var i = 0; i < 30; i++) live.Add(200);
        live.Add(500);
        var observation = LiveFpsObservation.Render(LiveFpsSource.LiveRender, "Game", "actual-game", live, true);
        Assert.Null(observation.Rate);
        Assert.NotNull(await StutterEvidence.CaptureAsync(observation.Evidence(), _sources));
        var record = Assert.Single(StutterEvidence.ReadHistory().Records);
        Assert.Equal(new double[] { 500 }, record.StutterFramesMs);
        Assert.True(record.PerFrameAvailable);
        Assert.Equal(200, record.MedianMs);
        Assert.Equal(31, record.TimelineSampleCount);
        Assert.False(record.FrameRateAvailable);
        Assert.Null(record.WindowSeconds);
        Assert.Null(record.SampleCount);
        Assert.Equal(0, record.P1Low);
        Assert.Equal(0, record.Fps);
    }

    [Fact]
    public async Task Capture_repeated_writes_distinct_files()
    {
        var first = await StutterEvidence.CaptureAsync(Context(), _sources);
        var second = await StutterEvidence.CaptureAsync(Context(), _sources);

        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.NotEqual(first, second);
        Assert.True(File.Exists(first));
        Assert.True(File.Exists(second));
    }

    [Fact]
    public async Task History_reads_old_and_new_snapshots_without_touching_unreadable_files()
    {
        Assert.False(StutterEvidence.ReadHistory().Unavailable);
        Assert.Empty(StutterEvidence.ReadHistory().Records);
        var current = await StutterEvidence.CaptureAsync(Context(), _sources);
        Assert.NotNull(current);
        var legacy = Path.Combine(StutterEvidence.EvidenceRoot, "stutter-20260101-010203.json");
        var legacyJson = """
            {"gameName":"Earlier game","at":"2026-01-01T01:02:03+08:00","stutterFramesMs":[],"medianMs":0,"fps":0,"p1Low":0,"backgroundTop":[]}
            """;
        File.WriteAllText(legacy, legacyJson);
        var broken = Path.Combine(StutterEvidence.EvidenceRoot, "stutter-broken.json");
        File.WriteAllText(broken, "{");
        File.WriteAllText(Path.Combine(StutterEvidence.EvidenceRoot, "unmanaged.json"), legacyJson);

        var history = StutterEvidence.ReadHistory();

        Assert.False(history.Unavailable);
        Assert.Equal(1, history.Skipped);
        Assert.Equal(new[] { "UiTestGame", "Earlier game" }, history.Records.Select(record => record.GameName));
        Assert.Null(history.Records[1].FrameRateAvailable);
        Assert.Null(history.Records[1].BackgroundSampleSeconds);
        Assert.Null(history.Records[1].GpuSampledAt);
        Assert.Equal(legacyJson, File.ReadAllText(legacy));
        Assert.Equal("{", File.ReadAllText(broken));
    }

    [Fact]
    public async Task Independent_evidence_requests_do_not_share_directories_readers_or_availability()
    {
        var root = Path.Combine(_root, "second");
        var other = _sources with
        {
            Root = root,
            ReadGpu = () => GpuTelemetrySnapshot.Unavailable("offline"),
            ReadBackground = () => Task.FromResult(new StutterEvidence.BackgroundWindow([], 3, false)),
        };
        var paths = await Task.WhenAll(
            StutterEvidence.CaptureAsync(Context(), _sources),
            StutterEvidence.CaptureAsync(default(LiveFpsObservation).Evidence(), other));
        Assert.All(paths, path => Assert.NotNull(path));
        var first = Assert.Single(StutterEvidence.ReadHistory().Records);
        var second = Assert.Single(StutterEvidence.ReadHistory(directory: root).Records);
        Assert.True(first.FrameRateAvailable);
        Assert.True(first.BackgroundAvailable);
        Assert.NotNull(first.GpuSampledAt);
        Assert.Equal("none", second.Source);
        Assert.False(second.FrameRateAvailable);
        Assert.False(second.PerFrameAvailable);
        Assert.False(second.BackgroundAvailable);
        Assert.Null(second.GpuSampledAt);
        Assert.Empty(second.StutterFramesMs);
        Assert.Null(second.TargetProcess);
    }

    [Fact]
    public async Task History_uses_capture_time_across_older_files_and_keeps_the_limit()
    {
        var current = await StutterEvidence.CaptureAsync(Context(), _sources);
        Assert.NotNull(current);
        File.SetLastWriteTimeUtc(current, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        for (var i = 0; i < 130; i++)
        {
            var at = new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero).AddMinutes(i);
            File.WriteAllText(Path.Combine(StutterEvidence.EvidenceRoot, $"stutter-{i}.json"),
                $$"""{"gameName":"past-{{i}}","at":"{{at:O}}","stutterFramesMs":[],"backgroundTop":[]}""");
        }

        var records = StutterEvidence.ReadHistory().Records;
        Assert.Equal(StutterEvidence.HistoryLimit, records.Count);
        Assert.Equal("UiTestGame", records[0].GameName);
        Assert.Equal("past-129", records[1].GameName);
    }

    [Fact]
    public async Task Capture_failure_returns_null_without_throwing()
    {
        var blocked = Path.Combine(_root, "blocked-file");
        File.WriteAllText(blocked, "not a directory");

        var path = await StutterEvidence.CaptureAsync(Context(), _sources with { Root = blocked });

        Assert.True(StutterEvidence.ReadHistory(directory: blocked).Unavailable);
        Assert.Null(path); // 目录被文件占位：写入失败如实返回 null，不抛
    }

    [Fact]
    public void Hags_and_mpo_readers_do_not_throw_offline()
    {
        // 读不到键/值时返回 null（测试环境值不定，但绝不抛）。
        var hags = StutterEvidence.ReadHags();
        var mpo = StutterEvidence.ReadMpo();
        Assert.True(hags is null or "on" or "off");
        Assert.True(mpo is null or "off");
    }
}
