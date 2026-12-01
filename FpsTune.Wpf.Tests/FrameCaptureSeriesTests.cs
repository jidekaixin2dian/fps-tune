using System.Globalization;
using FpsTune.Wpf.Services;
using Xunit;

namespace FpsTune.Wpf.Tests;

public sealed class FrameCaptureSeriesTests
{
    [Fact]
    public void Uses_target_pid_and_physically_displayed_chain_with_real_251_columns()
    {
        var rows = new List<string>
        {
            "Application,ProcessID,SwapChainAddress,TimeInMs,MsBetweenPresents,CPUStartTimeInMs,MsCPUBusy,MsGPUBusy,DisplayedTime,FrameType"
        };
        for (var frame = 1; frame <= 120; frame++)
        {
            rows.Add($"game.exe,42,main,{frame * 10 + 2},10,{frame * 10},3,7,10,Application");
            rows.Add($"other.exe,83,other,{frame * 8},8,{frame * 8},2,5,8,Application");
            rows.Add($"game.exe,42,background,{frame * 10},10,{frame * 10},4,5,NA,Application");
            rows.Add($"game.exe,42,background,{frame * 10 + 1},10,{frame * 10 + 1},4,5,NA,Application");
        }

        var result = Read(rows, pid: 42);
        Assert.Null(result.Error);
        var series = Assert.IsType<FrameCaptureSeries>(result.Series);
        Assert.Equal(42, series.ProcessId);
        Assert.Equal("main", series.SwapChainAddress);
        Assert.Null(series.QpcOriginMs);
        Assert.Equal(120, series.Frames.Count);
        Assert.False(series.TimeEstimated);
        Assert.Equal(1200, series.SpanMs);
        Assert.Equal(3, series.Frames[0].CpuBusyMs);
        Assert.Equal(7, series.Frames[0].GpuBusyMs);
        Assert.Equal(100, series.RenderedFps);
        Assert.Equal(100, series.DisplayedFps);
    }

    [Theory]
    [InlineData("CPUStartQPCTimeInMs")]
    [InlineData("CPUStartQPCTime")]
    public void Keeps_absolute_qpc_origin_and_uses_it_over_relative_present_time(string column)
    {
        var rows = new[] { $"ProcessID,SwapChainAddress,{column},TimeInMs,FrameTime,DisplayedTime" }
            .Concat(Enumerable.Range(1, 60).Select(i => $"42,0x1,{500_000 + 10 * i},123,10,10"));
        var series = Assert.IsType<FrameCaptureSeries>(Read(rows, pid: 42).Series);
        Assert.False(series.TimeEstimated);
        Assert.Equal(500_000, series.QpcOriginMs);
        Assert.Equal(600, series.SpanMs);
    }

    [Fact]
    public void Time_in_seconds_is_scaled_and_present_api_duration_is_not_cpu_busy()
    {
        var rows = new[] { "ProcessID,SwapChainAddress,TimeInSeconds,MsBetweenPresents,msInPresentAPI,msGPUActive" }
            .Concat(Enumerable.Range(1, 100).Select(t =>
                string.Create(CultureInfo.InvariantCulture, $"42,0x3,{t / 100d:0.00},10,1,6")));
        var series = Assert.IsType<FrameCaptureSeries>(Read(rows, 42).Series);

        Assert.Equal(1000, series.SpanMs, 5);
        Assert.False(series.TimeEstimated);
        Assert.Null(series.Frames[0].CpuBusyMs);
        Assert.Equal(6, series.Frames[0].GpuBusyMs);
        Assert.Null(series.RenderedFps);
        Assert.Null(series.DisplayedFps);
    }

    [Fact]
    public void Legacy_without_timestamps_is_explicitly_estimated()
    {
        var rows = new[] { "FrameTime,CPUBusy,GPUBusy" }
            .Concat(Enumerable.Repeat("20,9,10", 80));
        var series = Assert.IsType<FrameCaptureSeries>(Read(rows).Series);

        Assert.True(series.TimeEstimated);
        Assert.Equal(1600, series.SpanMs);
        Assert.Equal(20, series.Frames[0].OffsetMs);
        Assert.Equal(1600, series.Frames[^1].OffsetMs);
    }

    [Fact]
    public void Mismatched_pid_and_equally_active_chains_are_not_silently_mixed()
    {
        var rows = new[] { "ProcessID,SwapChainAddress,FrameTime" }
            .Concat(Enumerable.Repeat("42,first,16", 99))
            .Concat(Enumerable.Repeat("42,second,16", 95)).ToArray();

        Assert.Equal(FrameParseError.TargetMismatch, Read(rows, 43).Error);
        Assert.Equal(FrameParseError.AmbiguousSwapChain, Read(rows, 42).Error);
    }

    [Fact]
    public void Distinguishes_rendered_and_displayed_only_with_classified_frames()
    {
        var rows = new[] { "TimeInMs,FrameTime,FrameType,DisplayedTime,Dropped" }
            .Concat(Enumerable.Range(0, 40).Select(index =>
                $"{(index + 1) * 10}," + ((index % 4) switch
                {
                    0 => "10,Application,10,0",
                    1 => "10,Intel_XeFG,10,0",
                    2 => "10,Application,10,1",
                    _ => "10,AMD_AFMF,10,0",
                }))).ToArray();
        var series = Assert.IsType<FrameCaptureSeries>(Read(rows).Series);

        Assert.Equal(20, series.AppFrames.Count());
        Assert.Equal(50, series.RenderedFps);
        Assert.Equal(75, series.DisplayedFps);
        rows[1] = "10,10,Unrecognized,10,0";
        var unclassified = Assert.IsType<FrameCaptureSeries>(Read(rows).Series);
        Assert.Null(unclassified.RenderedFps);
        Assert.Null(unclassified.DisplayedFps);
        Assert.Equal(20, unclassified.AppFrames.Count());
        Assert.True(unclassified.GeneratedFrameObserved);
    }

    [Fact]
    public void Two_displayed_chains_are_ambiguous_even_with_unequal_present_counts()
    {
        var rows = new[] { "ProcessID,SwapChainAddress,FrameTime,DisplayedTime" }
            .Concat(Enumerable.Repeat("42,0x1,16,16", 120))
            .Concat(Enumerable.Repeat("42,0x2,16,16", 30));

        Assert.Equal(FrameParseError.AmbiguousSwapChain, Read(rows, 42).Error);
    }

    [Fact]
    public void Repeated_and_zero_interval_generated_rows_do_not_leak_into_the_app_series()
    {
        var rows = new[] { "ProcessID,SwapChainAddress,TimeInMs,FrameTime,FrameType,DisplayedTime" }
            .Concat(Enumerable.Range(1, 50).SelectMany(index => new[]
            {
                $"42,0x1,{index * 10},10,Unknown,10",
                $"42,0x1,{index * 10 + 1},0,Generated,NA",
                $"42,0x1,{index * 10 + 2},10,Repeated,10",
            }));
        var series = Assert.IsType<FrameCaptureSeries>(Read(rows, 42).Series);
        Assert.Equal(50, series.AppFrames.Count());
        Assert.True(series.GeneratedFrameObserved);
        Assert.False(series.CanSeparateGeneratedFrames);
    }

    [Fact]
    public void Timed_rounds_use_ten_seconds_even_when_frame_counts_differ()
    {
        var source = new[] { "FrameTime" }
            .Concat(Enumerable.Repeat("10", 1000))
            .Concat(Enumerable.Repeat("20", 500))
            .Concat(Enumerable.Repeat("25", 416));
        var series = Assert.IsType<FrameCaptureSeries>(Read(source).Series);

        var rounds = GainVerdict.BuildTimedRounds(series, series.SpanMs);
        Assert.Collection(rounds, a => Assert.Equal(1000, a!.Frames),
            b => Assert.Equal(500, b!.Frames), c => Assert.Equal(400, c!.Frames));
    }

    [Fact]
    public void Equal_average_fps_with_fewer_long_frames_keeps_stability_benefit()
    {
        var header = new[] { "FrameTime" };
        var before = header.Concat(Enumerable.Range(0, 6000).Select(frame => frame % 50 == 0
            ? "60" : (440d / 49).ToString("R", CultureInfo.InvariantCulture)));
        var after = header.Concat(Enumerable.Repeat("10", 6000));
        var a = Assert.IsType<FrameCaptureSeries>(Read(before).Series);
        var b = Assert.IsType<FrameCaptureSeries>(Read(after).Series);

        var verdict = GainVerdict.EvaluateTimed(a, b, 60, "delta", "range", null);
        Assert.True(verdict.Decision == GainDecision.Keep,
            verdict.ReasonKey + ": " + string.Join(", ", verdict.Analysis.InsufficientReasons));
        Assert.Equal("Str.GainVerdictSteadier", verdict.ReasonKey);
        Assert.Equal(100, verdict.FrameEvidence!.After.AvgFps);
        Assert.True(verdict.FrameEvidence.LongFramesPerMinuteBefore > 100);
        Assert.Equal(0, verdict.FrameEvidence.LongFramesPerMinuteAfter);
    }

    [Fact]
    public void Known_comparability_issue_removes_keep_decision_but_keeps_observed_numbers()
    {
        var rows = new[] { "FrameTime" }.Concat(Enumerable.Repeat("10", 6000));
        var a = Assert.IsType<FrameCaptureSeries>(Read(rows).Series);

        var verdict = GainVerdict.EvaluateTimed(a, a, 60, "delta", "range", "Str.ComparisonEventsLost");
        Assert.Equal(GainDecision.Insufficient, verdict.Decision);
        Assert.Equal("Str.ComparisonEventsLost", verdict.ReasonKey);
        Assert.Null(verdict.Analysis.AvgDiffLowerPct);
        Assert.NotNull(verdict.FrameEvidence);
    }

    private static FrameCaptureParseResult Read(IEnumerable<string> lines, int? pid = null) =>
        FrameTimeStats.ReadCaptureSeries(lines, CancellationToken.None, 10_000, pid);
}
