using FpsTune.Wpf.Services;
using Xunit;

namespace FpsTune.Wpf.Tests;

public sealed class LiveFrameWindowTests
{
    [Fact]
    public void Repeated_reads_reuse_only_the_current_unexpired_frame_window()
    {
        long now = 1;
        var window = new LiveFrameWindow(() => now);
        window.SetEnabled(true);
        for (var i = 0; i < 32; ++i) window.Add(10);
        var first = window.Read();
        Assert.NotNull(first);
        Assert.Same(first, window.Read());
        window.Add(40);
        Assert.Equal(33, window.Read()!.Samples);
        Assert.Equal(25, window.Read()!.P1Low);
        now += 3001;
        Assert.Null(window.Read());
        window.Clear();
        now = 1;
        Assert.Null(window.Read());
    }

    [Fact]
    public async Task A_transient_first_surface_must_never_leak_into_the_hud_or_the_session()
    {
        var csv = "SwapChainAddress,MsBetweenPresents,Dropped\n"
            + "0x20,75,0\n0x10,10,0\n0x20,90,0\n"
            + string.Concat(Enumerable.Repeat("0x10,10,0\n", 39));
        var hud = new List<double>();
        await LiveHudFpsMonitor.StreamSingleSwapChainAsync(new StringReader(csv), hud.Add,
            () => Assert.Fail("Transient surface is not a second active stream."));
        Assert.Equal(40, hud.Count);
        Assert.All(hud, ms => Assert.Equal(10, ms));

        using var storage = new MemoryStream();
        var session = new List<double>();
        await SessionFpsRecorder.CaptureOutputAsync(new StringReader(csv), storage, 4096, 100,
            () => Assert.Fail("Unexpected limit."), session.Add);
        Assert.Equal(hud, session);
        var recorded = FrameTimeStats.Parse(System.Text.Encoding.UTF8.GetString(storage.ToArray()).Split('\n')).Frame;
        Assert.Equal(new FrameSummary(40, 100, 100, 10, 0), recorded);
    }

    [Fact]
    public async Task A_second_active_surface_invalidates_the_whole_recording_even_after_many_valid_frames()
    {
        var csv = "SwapChainAddress,FPS,Dropped\n" + string.Concat(Enumerable.Repeat("A,100,0\n", 64))
            + "B,20,0\nB,20,0\nB,20,0";
        using var output = new MemoryStream();
        var samples = new List<double>();
        await Assert.ThrowsAsync<InvalidDataException>(() => SessionFpsRecorder.CaptureOutputAsync(
            new StringReader(csv), output, 8192, 100, () => Assert.Fail("Not a capacity error."), samples.Add));
        Assert.Equal(64, samples.Count);
        Assert.All(samples, ms => Assert.Equal(10, ms));
    }

    [Fact]
    public async Task Dropped_surfaces_and_missing_chain_ids_cannot_activate_or_pollute_a_named_stream()
    {
        var csv = "\uFEFFApplication,SwapChainAddress,FPS,Dropped\r\n"
            + string.Concat(Enumerable.Repeat("\"a,b\",0xB,20,1\r\n", 35))
            + "game,,10,0\r\n" + string.Concat(Enumerable.Repeat("game,0xA,100,0\r\n", 39))
            + "game,0xa,100,1";
        var observed = new List<double>();
        await LiveHudFpsMonitor.StreamSingleSwapChainAsync(new StringReader(csv), observed.Add,
            () => Assert.Fail("Only one active chain."));
        Assert.Equal(40, observed.Count);
        Assert.All(observed, ms => Assert.Equal(10, ms));
        using var output = new MemoryStream();
        var recorded = new List<double>();
        await SessionFpsRecorder.CaptureOutputAsync(new StringReader(csv), output, 4096, 41,
            () => Assert.Fail("Only selected frames should reach disk."), recorded.Add);
        Assert.Equal(observed, recorded);
    }

    [Fact]
    public async Task Excessive_surface_churn_is_bounded_and_never_promotes_a_random_candidate()
    {
        var csv = "SwapChainAddress,FrameTime\n" + string.Concat(Enumerable.Range(0, 1000).Select(i => $"{i},9\n"));
        var invalid = 0;
        await LiveHudFpsMonitor.StreamSingleSwapChainAsync(new StringReader(csv),
            _ => Assert.Fail("No stable stream."), () => invalid++);
        Assert.Equal(1, invalid);
    }

    [Fact]
    public async Task Pid_and_display_evidence_are_checked_before_either_consumer_sees_the_frame()
    {
        const string header = "ProcessID,SwapChainAddress,FrameTime,DisplayedTime\n";
        var csv = header + string.Concat(Enumerable.Repeat("99,A,80,80\n42,B,60,0\n42,A,10,10\n", 40));
        var hud = new List<double>();
        await LiveHudFpsMonitor.StreamSingleSwapChainAsync(new StringReader(csv), hud.Add,
            () => Assert.Fail("Unrelated processes and undisplayed surfaces are ineligible."), targetPid: 42);
        Assert.Equal(40, hud.Count);
        Assert.All(hud, ms => Assert.Equal(10, ms));
        using var output = new MemoryStream();
        var recorded = new List<double>();
        await SessionFpsRecorder.CaptureOutputAsync(new StringReader(csv), output, 4096, 41,
            () => Assert.Fail("Unexpected limit."), recorded.Add, targetPid: 42);
        Assert.Equal(hud, recorded);
    }

    [Fact]
    public async Task Recorder_signals_ambiguity_instead_of_the_output_limit()
    {
        var csv = "SwapChainAddress,FrameTime\nA,8\nA,8\nA,8\nB,20\nB,20\nB,20\nA,8";
        var aborted = 0;
        var recorded = new List<double>();
        using var storage = new MemoryStream();
        await SessionFpsRecorder.CaptureOutputAsync(new StringReader(csv), storage, 4096, 100,
            () => Assert.Fail("Not an output limit."), recorded.Add, () => aborted++);
        Assert.Equal(1, aborted);
        Assert.Equal(new double[] { 8, 8, 8 }, recorded);
    }

    [Theory]
    [InlineData(120, 0)]
    [InlineData(2049, 120)]
    public async Task Single_surface_with_missing_display_times_keeps_all_render_times(int unknown, int displayed)
    {
        var csv = "SwapChainAddress,FrameTime,DisplayedTime\n"
            + string.Concat(Enumerable.Repeat("A,10,NA\n", unknown))
            + string.Concat(Enumerable.Repeat("A,10,10\n", displayed));
        using var storage = new MemoryStream();
        var frames = new List<double>();
        await SessionFpsRecorder.CaptureOutputAsync(new StringReader(csv), storage, 65536, 4096,
            () => Assert.Fail("Unexpected limit"), frames.Add);
        Assert.Equal(unknown + displayed, frames.Count);
        Assert.Equal(FrameTimeStats.Parse(csv.Split('\n')).Frame,
            FrameTimeStats.Parse(System.Text.Encoding.UTF8.GetString(storage.ToArray()).Split('\n')).Frame);
        Assert.All(frames, ms => Assert.Equal(10, ms));
    }

    [Fact]
    public async Task Render_fallback_cannot_mix_a_later_surface_or_promote_only_dropped_frames()
    {
        var csv = "SwapChainAddress,FrameTime,DisplayedTime\n"
            + string.Concat(Enumerable.Repeat("A,10,NA\n", 2049)) + "B,30,30\nB,30,30\nB,30,30";
        Assert.Equal(FrameParseError.AmbiguousSwapChain,
            await LiveFrameStream.ReadAsync(new StringReader(csv), ms => { Assert.Equal(10, ms); return true; }));
        var dropped = "SwapChainAddress,FrameTime,Dropped\n" + string.Concat(Enumerable.Repeat("A,10,1\n", 2049));
        using var storage = new MemoryStream();
        var rejected = 0;
        await SessionFpsRecorder.CaptureOutputAsync(new StringReader(dropped), storage, 65536, 4096,
            () => Assert.Fail("Unexpected limit"), _ => Assert.Fail("Dropped surface"), noDisplay: () => rejected++);
        Assert.Equal(1, rejected);
    }

    [Fact]
    public async Task Live_frames_share_the_recording_parser_and_remain_bounded_to_five_seconds()
    {
        var live = new LiveFrameWindow(() => 1000); live.SetEnabled(true);
        using var output = new MemoryStream();
        var csv = "Application,msBetweenPresents\n" + string.Concat(Enumerable.Repeat("game,8\n", 1000)) + "game,NaN\ngame,0\n";
        await SessionFpsRecorder.CaptureOutputAsync(new StringReader(csv), output, 65536, 2000,
            () => Assert.Fail("Unexpected output limit"), live.Add);
        var sample = live.Read()!;
        Assert.Equal(625, sample.Samples); Assert.Equal(5, sample.WindowSeconds);
        Assert.Equal(125, sample.Fps); Assert.Equal(125, sample.P1Low);
        Assert.Equal(1000, FrameTimeStats.Parse(System.Text.Encoding.UTF8.GetString(output.ToArray()).Split('\n')).Frame!.Samples);
    }
    [Fact]
    public void Disabled_insufficient_stale_and_restarted_streams_never_reuse_old_values()
    {
        long now = 1000; var live = new LiveFrameWindow(() => now);
        for (var i = 0; i < 100; i++) live.Add(10);
        Assert.Null(live.Read()); live.SetEnabled(true);
        for (var i = 0; i < 29; i++) live.Add(10);
        Assert.Null(live.Read()); live.Add(10); Assert.Equal(100, live.Read()!.Fps);
        now += 3001; Assert.Null(live.Read()); live.Add(20); Assert.Null(live.Read());
        for (var i = 0; i < 29; i++) live.Add(20);
        Assert.Equal(50, live.Read()!.Fps);
        live.SetEnabled(false); live.SetEnabled(true); Assert.Null(live.Read());
    }
    [Fact]
    public void Extremely_high_frame_rate_has_a_fixed_capacity_and_matches_recording_percentile_rule()
    {
        var live = new LiveFrameWindow(() => 0); live.SetEnabled(true);
        for (var i = 0; i < 100000; i++) live.Add(.001);
        Assert.Equal(32768, live.Read()!.Samples);
        live.SetEnabled(false); live.SetEnabled(true);
        for (var i = 0; i < 99; i++) live.Add(8);
        live.Add(60);
        var samples = Enumerable.Repeat(8d, 99).Append(60d).ToArray();
        var expected = FrameTimeStats.Summarize(samples).P1Low;
        Assert.Equal(125, expected);
        Assert.Equal(expected, live.Read()!.P1Low);
        Assert.Equal(expected, HudFrameTimeline.Analyze(samples)!.P1Low);
    }
}
