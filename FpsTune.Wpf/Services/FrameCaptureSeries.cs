using System.Globalization;

namespace FpsTune.Wpf.Services;

internal enum CapturedFrameKind { Unknown, Application, Generated, Repeated }

internal readonly record struct CapturedFrame(
    double OffsetMs, double FrameTimeMs, double? CpuBusyMs, double? GpuBusyMs,
    double? DisplayedTimeMs, CapturedFrameKind Kind, bool? Displayed = null);

internal sealed record FrameCaptureSeries(
    IReadOnlyList<CapturedFrame> Frames, bool TimeEstimated, double SpanMs,
    int? ProcessId, string? SwapChainAddress)
{
    internal double? QpcOriginMs { get; init; }

    internal bool HasFrameKinds => Frames.All(frame => frame.Kind != CapturedFrameKind.Unknown);
    internal bool GeneratedFrameObserved { get; init; }
    internal bool CanSeparateGeneratedFrames =>
        Frames.Any(frame => frame.Kind == CapturedFrameKind.Generated) && RenderedFps is > 0 && DisplayedFps is > 0;
    internal double? RenderedFps => HasFrameKinds && !TimeEstimated && SpanMs > 0
        ? Frames.Count(frame => frame.Kind == CapturedFrameKind.Application) * 1000d / SpanMs : null;

    private int DisplayedFrameCount => Frames.Count(frame => frame.Kind != CapturedFrameKind.Repeated
        && (frame.Displayed ?? (frame.DisplayedTimeMs is > 0)));

    internal double? DisplayedFps => HasFrameKinds && !TimeEstimated && SpanMs > 0 && DisplayedFrameCount is > 0 and var count
        ? count * 1000d / SpanMs : null;

    // 只报告可核验的屏幕显示次数，重复帧和丢弃帧不计入。
    internal double? VerifiedDisplayOnlyFps(int pid, double? elapsedMs)
        => pid > 0 && ProcessId == pid && !string.IsNullOrWhiteSpace(SwapChainAddress) &&
           elapsedMs is >= 55_000 and <= 65_000 && SpanMs is >= 45_000 and <= 65_000 &&
           SpanMs <= elapsedMs + 1000 && DisplayedFrameCount >= 100 ? DisplayedFps : null;

    internal IEnumerable<CapturedFrame> AppFrames =>
        Frames.Where(frame => frame.Kind is CapturedFrameKind.Application or CapturedFrameKind.Unknown);
}

internal sealed record FrameCaptureParseResult(
    FrameCaptureSeries? Series, FrameParseError? Error, int FrameCount, IReadOnlyList<string> Header);

internal static class FrameCaptureSeriesReader
{
    private readonly record struct Row(double? Time, double Frame, double? Cpu, double? Gpu,
        double? DisplayedTime, CapturedFrameKind Kind, bool? IsDisplayed);
    private readonly record struct Chain(int? Pid, string? Address);
    private const int MinFrames = 30;
    // Ignore a one-off surface lifetime or compositor transition.
    private const int MinActiveDisplayFrames = 3;
    // The real bundled 2.5.1 export uses the InMs suffix. Legacy v1 names the unit explicitly.
    private static readonly (string Name, double Scale, bool AbsoluteQpc)[] TimeColumns =
        [("CPUStartQPCTimeInMs", 1, true), ("CPUStartQPCTime", 1, true), ("CPUStartTimeInMs", 1, false),
            ("CPUStartTime", 1, false), ("TimeInMs", 1, false), ("TimeInSeconds", 1000, false)];

    internal static FrameCaptureParseResult Read(IEnumerable<string> lines, CancellationToken token, int maxFrames, int? targetPid)
    {
        token.ThrowIfCancellationRequested();
        using var rows = lines.GetEnumerator();
        if (!rows.MoveNext()) return new(null, FrameParseError.TooFewLines, 0, []);
        var header = FrameTimeStats.ReadHeader(rows.Current);
        if (!rows.MoveNext()) return new(null, FrameParseError.TooFewLines, 0, header);

        var frameColumn = FrameTimeStats.FindColumn(header);
        if (frameColumn < 0) frameColumn = Find(header, "MsBetweenAppStart");
        if (frameColumn < 0) return new(null, FrameParseError.UnknownColumns, 0, header);
        var fps = header[frameColumn].Equals("FPS", StringComparison.OrdinalIgnoreCase);
        var time = TimeColumns.Select(column => (Index: Find(header, column.Name), column.Scale, column.AbsoluteQpc))
            .FirstOrDefault(column => column.Index >= 0, (Index: -1, Scale: 1d, AbsoluteQpc: false));
        var pidColumn = Find(header, "ProcessID");
        var chainColumn = Find(header, "SwapChainAddress");
        // MsInPresentAPI is how long Present itself took and is not a v1 CPU busy measurement.
        var cpuColumn = Find(header, "MsCPUBusy", "CPUBusy");
        var gpuColumn = Find(header, "MsGPUBusy", "GPUBusy", "msGPUActive");
        var displayedColumn = Find(header, "DisplayedTime", "MsBetweenDisplayChange");
        var kindColumn = Find(header, "FrameType");
        var dropColumn = Find(header, "Dropped");

        var chains = new Dictionary<Chain, List<Row>>();
        var generatedChains = new HashSet<Chain>();
        var count = 0;
        do
        {
            token.ThrowIfCancellationRequested();
            var line = rows.Current;
            if (line.Length > FrameTimeStats.MaxCsvLineChars) continue;
            var position = 0;
            double? frame = null, timestamp = null, cpu = null, gpu = null, displayed = null;
            int? pid = null;
            string? chain = null;
            var kind = CapturedFrameKind.Unknown;
            bool? dropped = null;
            for (var i = 0; FrameTimeStats.NextField(line, ref position, out var field); i++)
            {
                if (i == frameColumn)
                {
                    var number = Number(field, positive: true);
                    frame = fps && number is { } f ? 1000d / f : number;
                }
                if (i == time.Index) timestamp = Number(field) * time.Scale;
                if (i == cpuColumn) cpu = Number(field);
                if (i == gpuColumn) gpu = Number(field);
                if (i == displayedColumn) displayed = Number(field, positive: true);
                if (i == pidColumn && int.TryParse(field, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0)
                    pid = id;
                if (i == chainColumn && !field.IsEmpty) chain = field.ToString();
                if (i == kindColumn) kind = GetKind(field);
                if (i == dropColumn)
                {
                    if (field.SequenceEqual("1") || field.Equals("true", StringComparison.OrdinalIgnoreCase)) dropped = true;
                    if (field.SequenceEqual("0") || field.Equals("false", StringComparison.OrdinalIgnoreCase)) dropped = false;
                }
            }
            if (targetPid is { } expected && pidColumn >= 0 && pid != expected) continue;
            var key = new Chain(pid, chain);
            if (kind == CapturedFrameKind.Generated) generatedChains.Add(key);
            if (frame is null && kind is (CapturedFrameKind.Generated or CapturedFrameKind.Repeated)
                && timestamp is not null)
                frame = displayed;
            if (frame is not { } ms || !double.IsFinite(ms)) continue;
            if (++count > maxFrames) return new(null, FrameParseError.TooManyFrames, count, header);
            if (!chains.TryGetValue(key, out var frames)) chains[key] = frames = [];
            bool? isDisplayed = dropped.HasValue ? !dropped : displayed is > 0 ? true : null;
            frames.Add(new(timestamp, ms, cpu, gpu, dropped == true ? null : displayed, kind, isDisplayed));
        } while (rows.MoveNext());

        var displayedChains = chains.Where(chain => chain.Value.Count(row =>
            row.IsDisplayed == true && row.Kind != CapturedFrameKind.Repeated) >= MinActiveDisplayFrames).Take(2).ToArray();
        var candidates = displayedChains.Length > 0
            ? displayedChains
            : chains.Where(chain => chain.Value.Count >= MinFrames
                && chain.Value.Any(row => row.IsDisplayed != false)).Take(2).ToArray();
        if (candidates.Length > 1)
            return new(null, FrameParseError.AmbiguousSwapChain, count, header);
        if (candidates.Length == 0 || candidates[0].Value.Count < MinFrames)
            return new(null, count == 0 && targetPid.HasValue && pidColumn >= 0
                ? FrameParseError.TargetMismatch : FrameParseError.TooFewFrames, count, header);

        var chosen = candidates[0];
        var selected = chosen.Value;
        var estimated = !HasMonotonicTime(selected);
        var origin = estimated ? 0 : selected[0].Time!.Value - selected[0].Frame;
        var result = new List<CapturedFrame>(selected.Count);
        var elapsed = 0d;
        foreach (var row in selected)
        {
            elapsed = estimated ? elapsed + row.Frame : row.Time!.Value - origin;
            if (!double.IsFinite(elapsed)) return new(null, FrameParseError.TooFewFrames, result.Count, header);
            result.Add(new(elapsed, row.Frame, row.Cpu, row.Gpu, row.DisplayedTime, row.Kind, row.IsDisplayed));
        }
        var series = new FrameCaptureSeries(result, estimated, elapsed, chosen.Key.Pid, chosen.Key.Address)
        {
            GeneratedFrameObserved = generatedChains.Contains(chosen.Key),
            QpcOriginMs = !estimated && time.AbsoluteQpc ? origin : null,
        };
        return new(series, null, result.Count, header);
    }

    private static bool HasMonotonicTime(List<Row> frames)
    {
        var earlier = -1d;
        foreach (var frame in frames)
        {
            if (frame.Time is not { } time || !double.IsFinite(time) || time < earlier) return false;
            earlier = time;
        }
        return frames[^1].Time > frames[0].Time;
    }

    private static int Find(string[] header, params string[] names)
    {
        foreach (var name in names)
        {
            var index = Array.FindIndex(header, value => value.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (index >= 0) return index;
        }
        return -1;
    }

    private static double? Number(ReadOnlySpan<char> value, bool positive = false) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && double.IsFinite(number)
        && number >= 0 && (!positive || number > 0) ? number : null;

    private static CapturedFrameKind GetKind(ReadOnlySpan<char> field)
    {
        if (field.Equals("Application", StringComparison.OrdinalIgnoreCase)) return CapturedFrameKind.Application;
        if (field.Equals("Repeated", StringComparison.OrdinalIgnoreCase)) return CapturedFrameKind.Repeated;
        if (field.Equals("Generated", StringComparison.OrdinalIgnoreCase)
            || field.Contains("Frame Generation", StringComparison.OrdinalIgnoreCase)
            || field.Equals("Intel XeSS-FG", StringComparison.OrdinalIgnoreCase)
            || field.Equals("Intel_XeFG", StringComparison.OrdinalIgnoreCase)
            || field.Equals("AMD AFMF", StringComparison.OrdinalIgnoreCase)
            || field.Equals("AMD_AFMF", StringComparison.OrdinalIgnoreCase))
            return CapturedFrameKind.Generated;
        return CapturedFrameKind.Unknown;
    }
}
