using FpsTune.Wpf.Services;
using Xunit;

namespace FpsTune.Wpf.Tests;

public sealed class LatencyBudgetCaptureTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("fpstune-budget-");
    private const string Header = "ProcessID,SwapChainAddress,FrameTime,GPUBusy,DisplayLatency,FrameType,Dropped";
    private const string Success = """{"frames":40,"targetProcessId":7,"error":null}""";
    private const string Good = "7,0x1,8,6,5,Application,0";

    private string Write(string name, string receipt, IEnumerable<string> lines, int minutes = 0)
    {
        var dir = _root.CreateSubdirectory(name);
        var path = Path.Combine(dir.FullName, "frames.csv");
        File.WriteAllLines(path, lines);
        File.WriteAllText(Path.Combine(dir.FullName, "run.json"), receipt);
        File.SetLastWriteTimeUtc(path, DateTime.UnixEpoch.AddDays(20000).AddMinutes(minutes));
        return path;
    }

    public void Dispose() => _root.Delete(true);

    [Fact]
    public void Only_one_targets_application_frames_and_real_display_waits_contribute()
    {
        Write("mixed", Success, [Header,
            .. Enumerable.Repeat("3,0x1,99,98,97,Application,0", 80),
            .. Enumerable.Repeat("7,0x2,99,98,97,Application,0", 2),
            .. Enumerable.Repeat("7,0x1,1,1,1,Generated,0", 40),
            .. Enumerable.Repeat("7,0x1,2,1,2,Repeated,0", 40),
            "7,0x1,8,6,88,Application,1", .. Enumerable.Repeat(Good, 39)]);
        var series = Assert.IsType<FpsTune.Wpf.Core.FrameColumnSeries>(LatencyBudgetCapture.LoadLatest(_root.FullName));
        Assert.Equal(Enumerable.Repeat(8d, 40), series.FrameTimesMs);
        Assert.Equal(Enumerable.Repeat(6d, 40), series.GpuBusyMs);
        Assert.Equal(Enumerable.Repeat(5d, 39), series.DisplayLatencyMs);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"frames":"40"}""")]
    [InlineData("""{"frames":40,"targetProcessId":1}""")]
    [InlineData("""{"frames":40,"targetProcessId":-2}""")]
    [InlineData("""{"frames":40,"eventsLost":3}""")]
    [InlineData("""{"frames":40,"foregroundInterrupted":true}""")]
    [InlineData("""{"frames":40,"reasonCode":"events-lost"}""")]
    [InlineData("""{"frames":40,"error":true}""")]
    [InlineData("""{"frames":70,"error":null}""")]
    public void Incomplete_or_contradictory_receipts_cannot_mask_an_older_valid_capture(string receipt)
    {
        Write("legacy", """{"id":"previous","frames":40,"error":null}""",
            ["msBetweenPresents,msGPUActive,msUntilDisplayed", .. Enumerable.Repeat("16,10,4", 40)]);
        Write("new", receipt, [Header, .. Enumerable.Repeat(Good, 40)], 1);
        var series = LatencyBudgetCapture.LoadLatest(_root.FullName);
        Assert.NotNull(series);
        Assert.Equal(Enumerable.Repeat(16d, 40), series.FrameTimesMs);
        Assert.Equal(Enumerable.Repeat(10d, 40), series.GpuBusyMs);
        Assert.Equal(Enumerable.Repeat(4d, 40), series.DisplayLatencyMs);
    }

    [Fact]
    public void Two_active_chains_are_ambiguous_and_an_empty_parse_is_not_a_capture()
    {
        Write("two", """{"frames":80,"targetProcessId":7}""", [Header,
            .. Enumerable.Repeat(Good, 40), .. Enumerable.Repeat("7,0x2,16,12,10,Application,0", 40)]);
        Assert.Null(LatencyBudgetCapture.LoadLatest(_root.FullName));
        Write("empty", Success, ["FrameTime", "NA"], 1);
        Assert.Null(LatencyBudgetCapture.LoadLatest(_root.FullName));
    }

    [Fact]
    public void Receipt_time_wins_over_copied_file_time_and_the_CLI_uses_the_same_frame_filter()
    {
        var start = DateTimeOffset.Parse("2026-12-12T00:00:00Z");
        var csv = Write("first", """{"frames":40,"targetProcessId":7,"sampleStartedAt":"2026-12-12T00:00:00Z","csvPath":"elsewhere.csv"}""",
            [Header, .. Enumerable.Repeat(Good, 40), .. Enumerable.Repeat("7,0x1,22,20,19,Generated,0", 40)]);
        Write("copied", """{"frames":40,"startedAt":"2026-12-11T00:00:00Z"}""",
            ["FrameTime,DisplayedTime", .. Enumerable.Repeat("16,14", 40)], 100);
        var history = LatencyBudgetCapture.FindLatest(_root.FullName, default);
        Assert.NotNull(history);
        Assert.Equal(start, history.SampleStartedAt);
        Assert.Equal(Enumerable.Repeat(8d, 40), history.Columns.FrameTimesMs);
        var run = new CaptureRun("first", start, 1, null, 40, 125, 125, 8, 0,
            null, null, csv, "run.json", null, null) { TargetProcessId = 7, SampleStartedAt = start };
        var cli = LatencyBudgetCapture.FromRun(run);
        Assert.NotNull(cli);
        Assert.Equal(history.Columns.FrameTimesMs, cli.Columns.FrameTimesMs);
        Assert.Equal(history.Columns.DisplayLatencyMs, cli.Columns.DisplayLatencyMs);
        Assert.Null(LatencyBudgetCapture.FromRun(run with { TargetProcessId = 8 }));
        Assert.Null(LatencyBudgetCapture.FromRun(run with { EventsLost = 1 }));
        Assert.Null(LatencyBudgetCapture.FromRun(run with { ForegroundInterrupted = true }));
    }

    [Fact]
    public void Oversized_records_and_on_screen_duration_cannot_supply_missing_display_latency()
    {
        Write("valid", Success, ["FrameTime,DisplayedTime", .. Enumerable.Repeat("8,9", 40)]);
        Write("malformed", Success, [Header, new string('x', FrameTimeStats.MaxCsvLineChars + 1), .. Enumerable.Repeat(Good, 40)], 1);
        var series = LatencyBudgetCapture.LoadLatest(_root.FullName);
        Assert.NotNull(series);
        Assert.Empty(series.DisplayLatencyMs);
        Assert.Empty(series.GpuBusyMs);
    }

    [Fact]
    public void Budget_uses_current_configured_depth_and_keeps_missing_input_unknown()
    {
        var settings = new AppSettings { MousePollingRate = 2000, MouseQueueDepth = 64 };
        var input = BudgetInput.From(settings);
        settings.MouseQueueDepth = 128;
        var budget = LatencyBudget.Evaluate(null, input, 144);
        Assert.Equal(32d, budget.InputQueue.ValueMs);
        Assert.Equal("derived", budget.InputQueue.Source);
        Assert.Contains("Str.BudgetAdviceQueueDepth", budget.AdviceKeys);
        settings.MouseQueueDepth = -1;
        var badDepth = LatencyBudget.Evaluate(null, BudgetInput.From(settings), double.NaN);
        Assert.Null(badDepth.InputQueue.ValueMs);
        Assert.Equal(0.5, badDepth.InputInterval.ValueMs);
        Assert.Null(badDepth.RefreshHz);
        Assert.DoesNotContain("Str.BudgetAdviceQueueDepth", badDepth.AdviceKeys);
        var missing = LatencyBudget.Evaluate(null, BudgetInput.From(null), null);
        Assert.Equal("unavailable", missing.InputInterval.Source);
        Assert.Equal("unavailable", missing.InputQueue.Source);
        Assert.Empty(missing.AdviceKeys);
    }

    [Fact]
    public void Cancellation_also_works_on_empty_history()
    {
        Assert.Throws<OperationCanceledException>(() =>
            LatencyBudgetCapture.LoadLatest(_root.FullName, new CancellationToken(true)));
    }
}
