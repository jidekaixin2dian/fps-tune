using System.Diagnostics;
using System.Text.Json;
using FpsTune.Wpf.Services;
using Xunit;

namespace FpsTune.Wpf.Tests;

/// <summary>Deterministic, synthetic traces. No recorded process names, user identifiers or hardware calls.</summary>
[Collection("BackupService serial")]
public sealed class OfflineFrameReplayTests
{
    private const string Header =
        "\uFEFFApplication,ProcessID,SwapChainAddress,CPUStartQPCTimeInMs,FrameTime,FrameType,DisplayedTime,Dropped,MsCPUBusy,MsGPUBusy";

    private static IEnumerable<string> Replay(int pid, string variant)
    {
        yield return Header;
        var t = 900000;
        for (var i = 1; i <= 6000; ++i)
        {
            t += 10;
            var target = variant == "wrong-pid" ? pid + 1 : pid;
            var stamp = variant == "clock-reset" && i >= 3000 ? t - 30000 : t;
            var type = variant == "generated" && i % 2 == 0 ? "Generated" : "Application";
            if (variant == "short" && i == 30) yield break;
            yield return $"\"app,local.exe\",{target},A,{stamp},10,{type},10,0,2,7";
            if (variant == "two-chains" || i <= 2)
                yield return $"app.exe,{target},B,{stamp},1,Application,1,0,1,1";
            if (i % 120 == 0)
            {
                yield return $"other.exe,{pid + 2},C,{t},99,Application,99,0,80,80";
                yield return $"app.exe,{pid},A,{t},NaN,Application,10,0,NA,NA";
                yield return "incomplete,";
            }
        }
    }

    [Theory]
    [InlineData("steady", 6000, 100d, 100d)]
    [InlineData("generated", 3000, 50d, 100d)]
    [InlineData("clock-reset", 6000, null, null)]
    public void Same_window_keeps_render_and_display_evidence_separate(string variant, int apps,
        double? rendered, double? displayed)
    {
        var read = FrameTimeStats.ReadCaptureSeries(Replay(42, variant), default, 10000, 42);
        var series = Assert.IsType<FrameCaptureSeries>(read.Series);
        Assert.Equal(60000, series.SpanMs);
        Assert.Equal(apps, series.AppFrames.Count());
        Assert.Equal(rendered, series.RenderedFps);
        Assert.Equal(displayed, series.VerifiedDisplayOnlyFps(42, 60000));
        Assert.Null(series.VerifiedDisplayOnlyFps(43, 60000));
        Assert.Null(series.VerifiedDisplayOnlyFps(42, 54999));
        Assert.Null(series.VerifiedDisplayOnlyFps(42, 65001));
        Assert.Equal(rendered == null, series.TimeEstimated);
        Assert.Equal(rendered == null ? null : (double?)900000, series.QpcOriginMs);
        Assert.Equal(7, series.Frames[^1].GpuBusyMs);
    }

    [Theory]
    [InlineData("steady", 6000)]
    [InlineData("generated", 3000)]
    [InlineData("short", 0)]
    [InlineData("wrong-pid", 0)]
    [InlineData("two-chains", 0)]
    public async Task Capture_writes_an_auditable_result_or_rejects_the_entire_trace(string variant, int expected)
    {
        var root = Directory.CreateTempSubdirectory("fpstune-replay-");
        try
        {
            var sources = new CaptureOrchestrator.Sources(root.FullName)
            {
                LocateSampler = () => "offline",
                FindTarget = _ => (Process.GetCurrentProcess(), ""),
                ReadInstance = pid => pid == Environment.ProcessId ? ("app.exe", 42L, 1u) : null,
                CaptureFrames = (_, pid, _, seconds, path, _) =>
                {
                    Assert.Equal(60, seconds);
                    File.WriteAllLines(path, Replay(pid!.Value, variant));
                    return Task.FromResult(new PresentMonSampler.CaptureOutcome(true) { SampleElapsedMs = 60000 });
                }
            };
            var run = await CaptureOrchestrator.CaptureAsync(new("app", IncludeGpu: false,
                IncludeBackground: false, TrackFrameTypes: true), default, sources);
            Assert.Equal(expected, run.Frames);
            if (expected == 0)
            {
                Assert.Equal(CaptureGuidance.ParseFailed, run.ReasonCode);
                Assert.NotNull(run.Error);
                return;
            }
            Assert.Null(run.Error);
            var saved = JsonSerializer.Deserialize<CaptureRun>(File.ReadAllText(run.JsonPath), CaptureOrchestrator.JsonOpts)!;
            Assert.Equal(60000, saved.SampleElapsedMs);
            Assert.Equal(expected, saved.Frames);
            Assert.Equal(10, saved.P99Ms);
            Assert.Equal(0, saved.Stutters);
            Assert.Null(saved.Gpu);
            Assert.Null(saved.Background);
        }
        finally { root.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("msBetweenPresents", "10")]
    [InlineData("frame_time", "10")]
    [InlineData("FPS", "100")]
    public void Legacy_rows_nearest_rank_and_strict_fifty_ms_boundary(string column, string normal)
    {
        string Row(string value) => $"\"app,local.exe\",\"{value}\"";
        string[] lines = [$"\uFEFFApplication, {column}", Row("0"), Row("NaN"), Row("-1"), Row("Infinity"),
            .. Enumerable.Repeat(Row(normal), 98), Row(column == "FPS" ? "20" : "50"),
            Row(column == "FPS" ? "10" : "100")];
        var result = FrameTimeStats.Parse(lines, default, 100);
        Assert.Equal(new FrameSummary(100, 88.5, 20, 50, 1), result.Frame);
        Assert.Equal(FrameParseError.TooManyFrames, FrameTimeStats.Parse(lines, default, 99).Error);
    }

    [Fact]
    public void Aborted_or_over_limit_trace_never_produces_a_partial_conclusion()
    {
        var over = FrameTimeStats.ReadCaptureSeries(Replay(42, "steady"), default, 32, 42);
        Assert.Null(over.Series);
        Assert.Equal(FrameParseError.TooManyFrames, over.Error);
        using var stop = new CancellationTokenSource();
        IEnumerable<string> Interrupt()
        {
            var count = 0;
            foreach (var line in Replay(42, "steady"))
            {
                if (++count == 100) stop.Cancel();
                yield return line;
            }
        }
        Assert.Throws<OperationCanceledException>(() =>
            FrameTimeStats.ReadCaptureSeries(Interrupt(), stop.Token, 10000, 42));
    }
}
