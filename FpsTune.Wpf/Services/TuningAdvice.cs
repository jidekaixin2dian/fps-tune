using System.Globalization;
using System.IO;
using System.Text.Json;

namespace FpsTune.Wpf.Services;

internal enum TuningAdviceKind { Limit, Thermal, Power, Vram, Memory, Gpu, Cpu, OtherCpu }
internal sealed record TuningAdviceFinding(TuningAdviceKind Kind, string Title, string Evidence, string Action);
internal sealed record TuningAdviceResult(CaptureRun Run, string? EvidenceNote, IReadOnlyList<TuningAdviceFinding> Findings,
    double? RenderedFps = null, double? DisplayedFps = null);

internal sealed record TuningLimitSnapshot(string GameCap, string GameSync, string DriverCap, string DriverSync,
    double? KnownGameFps, double? KnownDriverFps)
{
    internal bool SyncConflict { get; init; }
    internal bool PossibleConflict => KnownGameFps is > 0 && KnownDriverFps is > 0
        && Math.Abs(KnownGameFps.Value - KnownDriverFps.Value) >= 1;

    internal static TuningLimitSnapshot Read(GameVideoConfig? game, DisplayQualityService.DrsAdvancedSnapshot? driver)
    {
        var savedLimit = ParseFps(game?.Values.GetValueOrDefault("fps"));
        var driverLimit = Setting(DisplayQualityService.FrameRateLimitId);
        var driverFps = driverLimit is { State: not NvdrsSettingState.Missing, Value: <= 1000 } cap ? (double?)cap.Value : null;
        var driverVsync = Setting(DisplayQualityService.VSyncModeId);
        var syncKnown = driverVsync is { State: not NvdrsSettingState.Missing } sync ? sync.Value switch
        {
            DisplayQualityService.VSyncForceOff => Str.T("Str.Off"),
            0x47814940u => Str.T("Str.TuningEnabled"),
            0u or 0x60925292u => Str.T("Str.TuningAdviceFollowGame"),
            _ => null
        } : null;
        string Annotate(string? text, DisplayQualityService.DrsAdvancedSetting? value) =>
            driver is { ProfileFound: false } ? Str.T("Str.TuningAdviceInherited")
            : text is null ? Str.T("Str.TuningUnknown")
            : value?.State == NvdrsSettingState.Inherited ? Str.T("Str.TuningAdviceInheritedValue", text) : text;
        return new(DisplayFps(savedLimit), game?.DisplayValue("vsync") ?? Str.T("Str.TuningUnknown"),
            Annotate(driverFps.HasValue ? DisplayFps(driverFps) : null, driverLimit), Annotate(syncKnown, driverVsync),
            savedLimit, driverFps)
        {
            SyncConflict = driverVsync is { State: not NvdrsSettingState.Missing } value &&
                (game?.Values.GetValueOrDefault("vsync"), value.Value) is ("1", DisplayQualityService.VSyncForceOff) or ("0", 0x47814940u)
        };

        DisplayQualityService.DrsAdvancedSetting? Setting(uint id) => driver?.Items.FirstOrDefault(entry => entry.SettingId == id);
    }

    private static double? ParseFps(string? value) => double.TryParse(value, NumberStyles.AllowDecimalPoint,
        CultureInfo.InvariantCulture, out var fps) && double.IsFinite(fps) && fps is >= 0 and <= 1000 ? fps : null;

    private static string DisplayFps(double? fps) => fps switch
    {
        null => Str.T("Str.TuningUnknown"),
        0 => Str.T("Str.FrameOff"),
        { } value => Str.T("Str.TuningAdviceFps", value),
    };
}

/// <summary>Only evaluates one verified sample. Saved settings may describe a later state and are rendered separately.</summary>
internal static class TuningAdvice
{
    private const double MinEvidenceSpanMs = 45_000;
    private const double MinBusySpanMs = 30_000;
    private const int MinPairedSamples = 2;
    private const double MiB = 1024 * 1024;

    internal static TuningAdviceResult FromCapture(CaptureRun run, string gameKey, CancellationToken ct)
    {
        if ((run.Error is not null && !run.IsDisplayOnly) || run.TargetProcessId is not > 0 || run.GameKey != gameKey)
            return new(run, Str.T("Str.TuningAdviceNoEvidence"), []);
        try
        {
            var parsed = FrameTimeStats.ReadCaptureSeries(File.ReadLines(run.CsvPath), ct,
                FrameTimeStats.MaxFrameCount, run.TargetProcessId);
            return Evaluate(run, parsed);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new(run, Str.T("Str.TuningAdviceNoEvidence"), []);
        }
    }

    internal static TuningAdviceResult Evaluate(CaptureRun run, FrameCaptureParseResult parsed)
    {
        var series = parsed.Series;
        if (run.EventsLost is > 0)
            return new(run, Str.T("Str.TuningAdviceLost", run.EventsLost.Value), []);
        if (run.ForegroundInterrupted is true)
            return new(run, Str.T("Str.TuningAdviceInterrupted"), []);
        if (series is null || run.TargetProcessId is not > 0 || series.ProcessId != run.TargetProcessId ||
            string.IsNullOrWhiteSpace(series.SwapChainAddress) ||
            !parsed.Header.Any(column => column.Equals("ProcessID", StringComparison.OrdinalIgnoreCase)))
            return new(run, Str.T("Str.TuningAdviceNoEvidence"), []);
        if (series.TimeEstimated || series.SpanMs < MinEvidenceSpanMs)
            return new(run, Str.T("Str.TuningAdviceShort"), []);
        var appFrames = series.AppFrames.ToArray();
        if (appFrames.Length < 100 || run.IsDisplayOnly)
        {
            var verified = appFrames.Length < 100 && run.DurationSec == 60 && run.ForegroundInterrupted == false
                ? series.VerifiedDisplayOnlyFps(run.TargetProcessId.Value, run.SampleElapsedMs) : null;
            var reason = run.Conditions?.Setup?.FrameGeneration == ComparisonFrameGeneration.Off && series.GeneratedFrameObserved
                ? "Str.ComparisonUnexpectedGeneratedFrames" : "Str.TuneTooFewRendered";
            return new(run, Str.T(reason), [], null, verified);
        }
        if (run.Conditions?.Setup?.FrameGeneration == ComparisonFrameGeneration.On && !series.CanSeparateGeneratedFrames)
            return new(run, Str.T("Str.ComparisonGeneratedFramesUnverified"), []);
        if (run.Conditions?.Setup?.FrameGeneration == ComparisonFrameGeneration.Off && series.GeneratedFrameObserved)
            return new(run, Str.T("Str.ComparisonUnexpectedGeneratedFrames"), []);

        var findings = new List<TuningAdviceFinding>();
        var longFrames = appFrames.Where(frame => frame.FrameTimeMs > 50)
            .Select(frame => frame.OffsetMs).ToArray();

        // Side readings must share the application-frame clock. Similar durations alone cannot align them.
        if (run.ResourceTimelineAligned is true && series.QpcOriginMs.HasValue && longFrames.Length > 0)
        {
            var resource = (run.ResourceTimeline ?? [])
                .Where(sample => Nearby(longFrames, sample.OffsetMs)).ToArray();
            if (run.GpuTelemetryMatchesTarget is true)
            {
                var gpu = (run.GpuTimeline ?? []).Where(sample => Nearby(longFrames, sample.OffsetMs)).ToArray();
                var thermalReasons = new[] { Str.T("Str.GpuThrottleThermal"), Str.T("Str.GpuThrottleThermalHw") };
                var thermal = gpu.Count(sample => sample.ThrottleReasons.Any(reason => thermalReasons.Contains(reason)));
                var powerReason = Str.T("Str.GpuThrottlePowerCap");
                var power = gpu.Count(sample => sample.ThrottleReasons.Contains(powerReason));
                var vram = gpu.Count(sample => sample.MemoryPercent is >= 92 and <= 100);
                AddNearby(findings, TuningAdviceKind.Thermal, thermal);
                AddNearby(findings, TuningAdviceKind.Power, power);
                AddNearby(findings, TuningAdviceKind.Vram, vram);
            }
            var memory = resource.Count(sample => sample.AvailableMemoryBytes is >= 0 and < 1024 * MiB
                && sample.PageReadsPerSec is >= 10);
            AddNearby(findings, TuningAdviceKind.Memory, memory);
            var otherCpu = resource.Count(sample => sample.OtherCpuPercent is >= 15 and <= 100);
            AddNearby(findings, TuningAdviceKind.OtherCpu, otherCpu);
        }

        // Only real application frames contribute when type was recorded. With no type evidence,
        // busy time for any identifiable generated/repeated frame is still excluded.
        var gpuFrames = appFrames.Where(frame => frame.Kind is not (CapturedFrameKind.Generated or CapturedFrameKind.Repeated)
            && frame.GpuBusyMs is >= 0).ToArray();
        if (HasCoverage(gpuFrames, appFrames.Length))
        {
            var gpuRatio = gpuFrames.Count(frame => frame.GpuBusyMs!.Value >= frame.FrameTimeMs * 0.85) / (double)gpuFrames.Length;
            if (gpuRatio >= 0.7)
                findings.Add(Finding(TuningAdviceKind.Gpu, gpuRatio));
            else
            {
                var cpuFrames = gpuFrames.Where(frame => frame.CpuBusyMs is >= 0).ToArray();
                if (HasCoverage(cpuFrames, appFrames.Length))
                {
                    var cpuRatio = cpuFrames.Count(frame => frame.CpuBusyMs!.Value >= frame.FrameTimeMs * 0.8
                        && frame.GpuBusyMs!.Value < frame.FrameTimeMs * 0.65) / (double)cpuFrames.Length;
                    if (cpuRatio >= 0.7) findings.Add(Finding(TuningAdviceKind.Cpu, cpuRatio));
                }
            }
        }
        return series.CanSeparateGeneratedFrames
            ? new(run, null, findings, series.RenderedFps, series.DisplayedFps)
            : new(run, null, findings);
    }

    internal static TuningAdviceFinding CapConflict(TuningLimitSnapshot setting) =>
        Finding(TuningAdviceKind.Limit, setting.KnownGameFps ?? 0, setting.KnownDriverFps ?? 0);

    internal static TuningAdviceResult? FindLatestResult(string expectedGameKey, CancellationToken ct,
        string? configKey = null, bool allowUnscoped = true, CaptureRun? before = null, bool ignoreConfigScope = false)
    {
        var root = CaptureOrchestrator.CapturesRoot;
        TuningAdviceResult? fallback = null;
        try
        {
            if (!Directory.Exists(root)) return null;
            foreach (var directory in Directory.EnumerateDirectories(root, "capture-*")
                .OrderByDescending(path => path, StringComparer.Ordinal).Take(32))
            {
                ct.ThrowIfCancellationRequested();
                var json = new FileInfo(Path.Combine(directory, "run.json"));
                var csv = new FileInfo(Path.Combine(directory, "frames.csv"));
                try
                {
                    if (!json.Exists || json.Length is <= 0 or > 262_144 || !csv.Exists)
                        continue;
                    using var stream = json.OpenRead();
                    if (JsonSerializer.Deserialize<CaptureRun>(stream, CaptureOrchestrator.JsonOpts) is
                        { TargetProcessId: > 0, ForegroundInterrupted: false } run
                        && (run is { Error: null, Frames: > 0 } || run.IsDisplayOnly)
                        && run.GameKey == expectedGameKey
                        && (ignoreConfigScope || (run.Conditions?.ConfigKey is { } key ? key == configKey : allowUnscoped))
                        && (before is null || run.StartedAt < before.StartedAt && run.Id != before.Id))
                    {
                        var local = run with { CsvPath = csv.FullName, JsonPath = json.FullName };
                        var evaluation = FromCapture(local, expectedGameKey, ct);
                        if (evaluation.EvidenceNote is null) return evaluation;
                        fallback ??= evaluation;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
                {
                    // Older, damaged, or unreadable records remain untouched.
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The tuning screen can still start a new sample.
        }
        return fallback;
    }

    private static bool HasCoverage(CapturedFrame[] valid, int total) =>
        valid.Length >= 100 && valid.Length >= total * 0.7
        && valid[^1].OffsetMs - valid[0].OffsetMs >= MinBusySpanMs;

    private static bool Nearby(double[] orderedTimes, double offset)
    {
        if (!double.IsFinite(offset) || offset < 0) return false;
        var index = Array.BinarySearch(orderedTimes, offset);
        if (index >= 0) return true;
        index = ~index;
        return (index > 0 && offset - orderedTimes[index - 1] <= 1800)
            || (index < orderedTimes.Length && orderedTimes[index] - offset <= 1800);
    }

    private static void AddNearby(List<TuningAdviceFinding> findings, TuningAdviceKind kind, int samples)
    {
        if (samples >= MinPairedSamples) findings.Add(Finding(kind, samples));
    }

    private static TuningAdviceFinding Finding(TuningAdviceKind kind, params object[] values)
    {
        var (title, evidence, action) = kind switch
        {
            TuningAdviceKind.Limit => ("Str.TuningAdviceLimitTitle", "Str.TuningAdviceLimitEvidence", "Str.TuningAdviceLimitAction"),
            TuningAdviceKind.Thermal => ("Str.TuningAdviceThermalTitle", "Str.TuningAdviceThermalEvidence", "Str.TuningAdviceThermalAction"),
            TuningAdviceKind.Power => ("Str.TuningAdvicePowerTitle", "Str.TuningAdvicePowerEvidence", "Str.TuningAdvicePowerAction"),
            TuningAdviceKind.Vram => ("Str.TuningAdviceVramTitle", "Str.TuningAdviceVramEvidence", "Str.TuningAdviceVramAction"),
            TuningAdviceKind.Memory => ("Str.TuningAdviceMemoryTitle", "Str.TuningAdviceMemoryEvidence", "Str.TuningAdviceMemoryAction"),
            TuningAdviceKind.OtherCpu => ("Str.TuningAdviceOtherCpuTitle", "Str.TuningAdviceOtherCpuEvidence", "Str.TuningAdviceOtherCpuAction"),
            TuningAdviceKind.Gpu => ("Str.TuningAdviceGpuTitle", "Str.TuningAdviceGpuEvidence", "Str.TuningAdviceGpuAction"),
            TuningAdviceKind.Cpu => ("Str.TuningAdviceCpuTitle", "Str.TuningAdviceCpuEvidence", "Str.TuningAdviceCpuAction"),
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
        return new(kind, Str.T(title), Str.T(evidence, values), Str.T(action));
    }
}
