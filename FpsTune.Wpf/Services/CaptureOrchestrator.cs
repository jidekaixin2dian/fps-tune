using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using FpsTune.Wpf.Core;

namespace FpsTune.Wpf.Services;

/// <summary>一次定量采样请求。进程给名字（dwm / 浏览器 / 游戏），可选 PID 与完整路径身份锚。</summary>
public sealed record CaptureRequest(
    string ProcessName,
    int? ProcessId = null,
    string? GamePath = null,
    int DurationSec = 60,
    string? Label = null,
    bool IncludeGpu = true,
    bool IncludeBackground = true,
    bool IncludeResourceTimeline = false,
    bool TrackFrameTypes = false,
    bool RequireForeground = false,
    ComparisonCaptureConditions? Conditions = null)
{
    internal bool KeepDisplayOnly { get; init; }
}

/// <summary>采样期显卡读数汇总。整机计数器只有负载和专用显存用量。</summary>
public sealed record CaptureGpuSummary(
    string? Name,
    double? UtilizationPercent,
    double? MemoryPercent,
    double? TemperatureC,
    double? PowerW,
    double? ClockSmMhz,
    IReadOnlyList<string> ThrottleReasons,
    int Samples)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? MemoryUsedMb { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool SystemWide { get; init; }
}

/// <summary>采样期整机后台负载（整机 CPU 均值）。对照期间用于标注外部负载波动。</summary>
public sealed record CaptureBackgroundSummary(double? AvgCpuPercent, int Samples);

public sealed record CaptureResourceSample(double OffsetMs, double? CpuPercent, double? MemoryPercent,
    double? GpuPercent, double? VramUsedBytes, double? VramTotalBytes, double? AvailableMemoryBytes,
    double? PageReadsPerSec, double? OtherCpuPercent = null);

public sealed record CaptureGpuSample(double OffsetMs, double? UtilizationPercent, double? MemoryPercent,
    double? TemperatureC, double? PowerW, double? ClockSmMhz, IReadOnlyList<string> ThrottleReasons);

/// <summary>一次定量采样的产物。失败时 Frames=0 且 Error/ReasonCode 说明原因；JSON 随 run.json 落盘。</summary>
public sealed record CaptureRun(
    string Id,
    DateTimeOffset StartedAt,
    int DurationSec,
    string? Label,
    int Frames,
    double AvgFps,
    double P1Low,
    double P99Ms,
    int Stutters,
    CaptureGpuSummary? Gpu,
    CaptureBackgroundSummary? Background,
    string CsvPath,
    string JsonPath,
    string? Error,
    string? ReasonCode)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? GameKey { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? TargetProcessId { get; init; }
    // Used only to compare two windows in the same live process. Never persisted.
    [JsonIgnore] internal long? TargetStartedUtcTicks { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? SampleStartedAt { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? SampleElapsedMs { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? EventsLost { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? ForegroundInterrupted { get; init; }

    // A display driver reading is not attributed to the game without an adapter identity match.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? GpuTelemetryMatchesTarget { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? ResourceTimelineAligned { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<CaptureResourceSample>? ResourceTimeline { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<CaptureGpuSample>? GpuTimeline { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ComparisonCaptureConditions? Conditions { get; init; }

    internal bool IsDisplayOnly => ReasonCode == CaptureGuidance.DisplayOnly && Error is not null && Frames == 0;

    internal static CaptureRun Fail(CaptureRequest request, string directory, string id, string error, string reasonCode)
        => new(id, DateTimeOffset.Now, request.DurationSec, request.Label, 0, 0, 0, 0, 0,
            null, null, Path.Combine(directory, "frames.csv"), Path.Combine(directory, "run.json"), error, reasonCode);
}

/// <summary>
/// 定量采样的唯一编排入口（0.5.0）：帧时间（PresentMon）+ 显卡遥测（2 s）+ 整机后台负载
/// 共用同一起止窗口，产出 <see cref="CaptureRun"/> 并落盘（run.json + frames.csv）。
/// 操作回执写入 OperationDiagnostics（operation=capture，阶段 prepare → sample → finalize）。
/// 供前后对照（0.5.0 M2）、延迟预算（M5）与 CLI -Capture 使用；A/B 实验管线沿用既有入口。
/// </summary>
public static class CaptureOrchestrator
{
    private static readonly SemaphoreSlim RunGate = new(1, 1);

    /// <summary>CaptureRun 的 JSON 形态（run.json 与 CLI -Out/-Json 输出共用，字段小驼峰）。</summary>
    internal static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    // All readers and the data root belong to one capture. Only the PresentMon exclusion gate
    // is process-wide. A replay runs through the same identity checks and output path as a live run.
    internal sealed record Sources(string Root)
    {
        internal Func<string?> LocateSampler { get; init; } = () => PresentMonLocator.Find();
        internal Func<CaptureRequest, (Process? Process, string Failure)> FindTarget { get; init; } = FindTargetProcess;
        internal Func<int, (string Path, long Started, uint Session)?> ReadInstance { get; init; } = ProcessIdentity.ReadInstance;
        internal Func<int, bool> IsForeground { get; init; } = pid => Win32ForegroundProbe.ForegroundProcessId() == pid;
        internal Func<string, int?, CaptureRequest, int, string, CancellationToken, Task<PresentMonSampler.CaptureOutcome>>
            CaptureFrames { get; init; } = (path, pid, request, seconds, csv, ct) =>
                PresentMonSampler.CaptureAsync(path, pid, request.ProcessName, seconds, csv, ct,
                    requirePid: !string.IsNullOrWhiteSpace(request.GamePath) || request.ProcessId.HasValue,
                    trackFrameTypes: request.TrackFrameTypes, useQpcTime: request.IncludeResourceTimeline);
        internal Func<MetricsSampler> OpenMetrics { get; init; } = () => new(TimeSpan.FromSeconds(2), capacity: 1);
        internal Func<int, string?> FindAdapter { get; init; } = GpuTelemetryService.FindGraphicsAdapter;
        internal Func<GpuTelemetrySnapshot>? UnboundGpu { get; init; }
        internal double? GpuDurationSeconds { get; init; }
        internal string CapturesRoot => Path.Combine(Root, "captures");
    }

    /// <summary>采样的统一输出目录（run.json + frames.csv 的父目录）。</summary>
    internal static string CapturesRoot => Path.Combine(UserDataPaths.Root, "captures");

    public static Task<CaptureRun> CaptureAsync(CaptureRequest request, CancellationToken ct) =>
        CaptureAsync(request, ct, new Sources(UserDataPaths.Root));

    internal static async Task<CaptureRun> CaptureAsync(CaptureRequest request, CancellationToken ct, Sources sources)
    {
        var id = "capture-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)
            + "-" + Guid.NewGuid().ToString("N")[..6];
        var directory = Path.Combine(sources.CapturesRoot, id);
        var csvPath = Path.Combine(directory, "frames.csv");
        var jsonPath = Path.Combine(directory, "run.json");

        if (!await RunGate.WaitAsync(0, ct).ConfigureAwait(false))
            return CaptureRun.Fail(request, directory, id, CaptureGuidance.Describe(CaptureGuidance.Busy), CaptureGuidance.Busy);
        try
        {
            using var trace = OperationDiagnostics.Begin("capture",
                string.IsNullOrWhiteSpace(request.GamePath)
                    ? $"{request.ProcessName} · {request.DurationSec}s"
                    : $"{request.ProcessName} · {request.DurationSec}s · {Path.GetFileName(request.GamePath)}",
                sources.Root);
            try
            {
                var run = await RunAsync(sources, request, id, directory, csvPath, jsonPath, trace, ct).ConfigureAwait(false);
                trace.Settle(run.Error is null ? "succeeded" : "failed");
                return run;
            }
            catch (OperationCanceledException ex)
            {
                trace.Fail(ex);
                throw;
            }
            catch (Exception ex)
            {
                trace.Fail(ex);
                return CaptureRun.Fail(request, directory, id, ex.Message, CaptureGuidance.Unexpected);
            }
        }
        finally { RunGate.Release(); }
    }

    private static async Task<CaptureRun> RunAsync(Sources sources, CaptureRequest request, string id, string directory,
        string csvPath, string jsonPath, OperationDiagnostics.Trace trace, CancellationToken ct)
    {
        // ---- prepare ----
        trace.Stage("prepare");
        Directory.CreateDirectory(directory);

        var presentMon = sources.LocateSampler();
        if (presentMon is null)
        {
            trace.Item("presentmon", "failed", "内置与已装采样器都不可用");
            return CaptureRun.Fail(request, directory, id,
                CaptureGuidance.Describe(CaptureGuidance.NoSampler),
                CaptureGuidance.NoSampler);
        }
        trace.Item("presentmon", "succeeded", null);

        var (target, findFailure) = sources.FindTarget(request);
        if (target is null)
        {
            trace.Item("process", "failed", "no-target");
            return CaptureRun.Fail(request, directory, id, findFailure, CaptureGuidance.NoProcess);
        }
        using (target)
        {
            var targetPid = target.Id;
            var readInstance = sources.ReadInstance;
            var identity = readInstance(targetPid);
            bool StillSameTarget() => identity.HasValue && identity == readInstance(targetPid);
            CaptureRun LostTarget() => CaptureRun.Fail(request, directory, id,
                Str.T("Str.ComparisonProcessChanged"), "process-changed");
            if (identity is null && (request.GamePath is { Length: > 0 } || request.RequireForeground || request.ProcessId.HasValue))
                return LostTarget();
            if (identity is { } actual)
            {
                if (!string.IsNullOrWhiteSpace(request.GamePath) &&
                    !actual.Path.Equals(Path.GetFullPath(request.GamePath), StringComparison.OrdinalIgnoreCase))
                    return LostTarget();
                if (!request.ProcessId.HasValue && string.IsNullOrWhiteSpace(request.GamePath) &&
                    !Path.GetFileNameWithoutExtension(actual.Path).Equals(request.ProcessName, StringComparison.OrdinalIgnoreCase))
                    return LostTarget();
            }
            if (request.RequireForeground && !await WaitForForegroundAsync(sources.IsForeground, targetPid, ct).ConfigureAwait(false))
            {
                trace.Item("foreground", "failed", "target-not-foreground");
                return CaptureRun.Fail(request, directory, id, Str.T("Str.ComparisonForegroundMissing"),
                    "target-not-foreground");
            }

            string? adapter = null;
            if (request.IncludeGpu && identity is not null && sources.UnboundGpu is null)
            {
                try { adapter = await Task.Run(() => sources.FindAdapter(targetPid), ct).ConfigureAwait(false); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception) { trace.Item("adapter", "skipped", "probe-failed"); }
            }
            if (identity is not null && !StillSameTarget()) return LostTarget();

            // ---- sample ----
            trace.Stage("sample");
            var seconds = Math.Clamp(request.DurationSec, 1, 600);
            var launchAt = DateTimeOffset.UtcNow;
            var sw = Stopwatch.StartNew();
            using var probes = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var traceFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var foreground = request.RequireForeground ? CancellationTokenSource.CreateLinkedTokenSource(ct) : null;
            var foregroundTask = foreground is null ? null : TrackForegroundAsync(sources.IsForeground, targetPid, foreground.Token);
            await using var background = StartBackground(sources, request, target);
            var useSystemCounters = adapter is null && sources.UnboundGpu is null;
            Task<GpuCapture>? telemetryTask = request.IncludeGpu && !(useSystemCounters && background is not null)
                ? Task.Run(() => CollectGpuAsync(sources, seconds, targetPid, adapter, traceFinished.Task, probes.Token), probes.Token)
                : null;
            try
            {
                var traceStartMs = QpcMilliseconds;
                var outcome = await sources.CaptureFrames(presentMon, targetPid, request, seconds, csvPath, ct)
                    .ConfigureAwait(false);
                var traceEndMs = QpcMilliseconds;
                traceFinished.TrySetResult();
                background?.Stop();
                sw.Stop();
                foreground?.Cancel();
                ct.ThrowIfCancellationRequested();
                bool? foregroundInterrupted = null;
                if (foregroundTask is not null)
                {
                    var lostFocus = !sources.IsForeground(targetPid);
                    foregroundInterrupted = (await foregroundTask.ConfigureAwait(false)) || lostFocus;
                }
                var sampleStarted = outcome.SampleStartedAt ?? launchAt;
                var sampleElapsed = outcome.SampleElapsedMs ?? seconds * 1000d;
                if (!outcome.Sampled)
                {
                    // 原因由采样器判定（见 CaptureGuidance）：权限被拒、事件被拦、纯粹没数据是三种不同的处境。
                    var reason = outcome.FailureReason ?? CaptureGuidance.SampleFailed;
                    var error = reason == CaptureGuidance.EventsLost
                        ? CaptureGuidance.EventsLostText(outcome.LostEvents)
                        : CaptureGuidance.Describe(reason);
                    trace.Item("frames", "failed", reason);
                    return CaptureRun.Fail(request, directory, id, error, reason);
                }
                if (identity is not null && !StillSameTarget()) return LostTarget();
                trace.Item("frames", "succeeded", $"{sw.Elapsed.TotalSeconds:0}s");

                // ---- finalize ----
                trace.Stage("finalize");
                var strict = !string.IsNullOrWhiteSpace(request.GamePath) || request.ProcessId.HasValue
                    || request.RequireForeground || request.IncludeResourceTimeline || request.TrackFrameTypes;
                var (frame, parseError, frameCount, series) = await Task.Run(
                    () => ReadCapture(csvPath, target.Id, strict, ct), ct).ConfigureAwait(false);
                // 专项采样保留可验证的显示帧。仍标记渲染帧不足，不能作为成功样本参与对照。
                if (request.KeepDisplayOnly && request.TrackFrameTypes && request.GamePath is { Length: > 0 } game &&
                    seconds == 60 && foregroundInterrupted == false && outcome.LostEvents == 0 &&
                    frameCount < 100 && series?.VerifiedDisplayOnlyFps(targetPid, sampleElapsed) is > 0)
                {
                    const string reason = CaptureGuidance.DisplayOnly;
                    trace.Item("parse", "failed", reason);
                    var partial = CaptureRun.Fail(request, directory, id, CaptureGuidance.Describe(reason), reason) with
                    {
                        StartedAt = sampleStarted, SampleStartedAt = sampleStarted, SampleElapsedMs = sampleElapsed,
                        GameKey = SessionConditionRules.CaptureGame(game, null).GameKey,
                        TargetProcessId = targetPid, Conditions = request.Conditions, ForegroundInterrupted = false
                    };
                    ct.ThrowIfCancellationRequested();
                    AtomicFile.WriteAllTextDurable(jsonPath, JsonSerializer.Serialize(partial, JsonOpts), new UTF8Encoding(false));
                    return partial;
                }
                if (frame is null)
                {
                    var (error, reason) = parseError switch
                    {
                        FrameParseError.UnknownColumns =>
                            (CaptureGuidance.Describe(CaptureGuidance.IncompatibleSampler), CaptureGuidance.IncompatibleSampler),
                        FrameParseError.TooFewFrames or FrameParseError.TooFewLines =>
                            ($"有效帧样本不足（{frameCount} 帧），采样窗口内目标可能没有在渲染。", CaptureGuidance.ParseFailed),
                        FrameParseError.TooManyFrames =>
                            ("采样数据超出解析容量。", CaptureGuidance.ParseFailed),
                        FrameParseError.TargetMismatch =>
                            (CaptureGuidance.Resource("Str.CaptureTargetMismatch", CaptureGuidance.ParseFailed), CaptureGuidance.ParseFailed),
                        FrameParseError.AmbiguousSwapChain =>
                            (CaptureGuidance.Resource("Str.CaptureAmbiguousSwapChain", CaptureGuidance.ParseFailed), CaptureGuidance.ParseFailed),
                        _ => (CaptureGuidance.Describe(CaptureGuidance.ParseFailed), CaptureGuidance.ParseFailed),
                    };
                    trace.Item("parse", "failed", reason);
                    return CaptureRun.Fail(request, directory, id, error, reason);
                }
                trace.Item("parse", "succeeded", $"{frame.Samples} 帧");

                // Windows Stopwatch and PresentMon's CPUStartQPCTime use the same system clock.
                // Relative CSV timestamps and older traces can still carry raw context, without a matched timeline.
                // A shorter successful attempt must not admit context from after its actual end.
                // The successful attempt can follow earlier failed launches. Its monotonic clock is a
                // fallback for relative CSVs. Only a validated CSV origin proves frame alignment.
                var window = new ProbeWindow(sampleStarted, Math.Min(sampleElapsed, seconds * 1000d),
                    outcome.AttemptStartQpcMs);
                if (request.IncludeResourceTimeline && series is { QpcOriginMs: { } origin, SpanMs: var span }
                    && origin >= (outcome.AttemptStartQpcMs ?? traceStartMs) - 1000 && origin + span <= traceEndMs + 50)
                    window = new(sampleStarted, span, origin, FrameAligned: true,
                        AttemptStartedMs: outcome.AttemptStartQpcMs, AttemptElapsedMs: sampleElapsed);
                var gpuCapture = telemetryTask is null ? null : await telemetryTask.ConfigureAwait(false);
                if (background is not null) await background.FinishAsync().ConfigureAwait(false);
                if (gpuCapture is { MatchesTarget: true } && !StillSameTarget()) return LostTarget();
                var gpuReadings = gpuCapture?.Readings.Select(entry => (Offset: window.Offset(entry.Time), entry.Reading))
                    .Where(entry => entry.Offset.HasValue).Select(entry => (OffsetMs: entry.Offset!.Value, entry.Reading))
                    .ToArray() ?? [];
                var resources = background?.ReadWindow(window) ?? [];
                // 归属不明或专用读数不足时只使用同窗整机样本，禁止混合两种来源求均值。
                var gpu = SummarizeGpu(gpuReadings, seconds);
                var gpuMatched = gpu is { SystemWide: false } && gpuCapture is { MatchesTarget: true };
                if (request.IncludeGpu && !gpuMatched && sources.UnboundGpu is null
                    && background is not null)
                {
                    gpuReadings = SystemReadings(resources);
                    gpu = SummarizeGpu(gpuReadings, seconds);
                }
                trace.Item("gpu", gpu is null ? "skipped" : "succeeded",
                    gpu is not null ? $"{gpu.Samples} 次读数" : gpuCapture?.Failed == true ? "probe-failed" : null);
                var cpu = resources.Where(sample => sample.CpuPercent.HasValue)
                    .Select(sample => sample.CpuPercent!.Value).ToArray();
                var backgroundSummary = background is null ? null : new CaptureBackgroundSummary(
                    cpu.Length == 0 ? null : Math.Round(cpu.Average(), 1), resources.Length);
                trace.Item("background", resources.Length > 0 ? "succeeded" : "skipped",
                    resources.Length > 0 ? $"{resources.Length} 次读数" : null);

                var run = new CaptureRun(id, sampleStarted, seconds, request.Label,
                    frame.Samples, frame.AvgFps, frame.P1Low, frame.P99Ms, frame.Stutters,
                    gpu, backgroundSummary, csvPath, jsonPath, null, null)
                {
                    GameKey = string.IsNullOrWhiteSpace(request.GamePath)
                        ? null : SessionConditionRules.CaptureGame(request.GamePath, null).GameKey,
                    TargetProcessId = targetPid,
                    TargetStartedUtcTicks = identity?.Started,
                    Conditions = request.Conditions,
                    SampleStartedAt = sampleStarted,
                    SampleElapsedMs = sampleElapsed,
                    EventsLost = outcome.LostEvents > 0 ? outcome.LostEvents : null,
                    ForegroundInterrupted = foregroundInterrupted,
                    GpuTelemetryMatchesTarget = gpuMatched ? true : null,
                    ResourceTimelineAligned = window.FrameAligned && (resources.Length > 0 || gpuReadings.Length > 0)
                        ? true : null,
                    ResourceTimeline = request.IncludeResourceTimeline && resources.Length > 0 ? resources : null,
                    GpuTimeline = request.IncludeResourceTimeline && gpuReadings.Length > 0
                        ? gpuReadings.Select(entry => ToGpuSample(entry.OffsetMs, entry.Reading)).ToArray() : null
                };
                ct.ThrowIfCancellationRequested();
                AtomicFile.WriteAllTextDurable(jsonPath, JsonSerializer.Serialize(run, JsonOpts), new UTF8Encoding(false));
                return run;
            }
            finally
            {
                foreground?.Cancel();
                probes.Cancel();
                if (foregroundTask is not null) await foregroundTask.ConfigureAwait(false);
                if (telemetryTask is not null)
                {
                    try { await telemetryTask.ConfigureAwait(false); }
                    catch (OperationCanceledException) when (probes.IsCancellationRequested) { }
                }
            }
        }
    }

    private static (FrameSummary? Frame, FrameParseError? Error, int FrameCount, FrameCaptureSeries? Series) ReadCapture(
        string csvPath, int pid, bool strict, CancellationToken ct)
    {
        var lines = File.ReadLines(csvPath);
        if (!strict)
        {
            var raw = FrameTimeStats.Parse(lines, ct, FrameTimeStats.MaxFrameCount);
            return (raw.Frame, raw.Error, raw.FrameCount, null);
        }

        var parsed = FrameTimeStats.ReadCaptureSeries(lines, ct, FrameTimeStats.MaxFrameCount, pid);
        if (parsed.Series is not { } series) return (null, parsed.Error, parsed.FrameCount, null);
        var appFrames = series.AppFrames.Select(row => row.FrameTimeMs).ToArray();
        return appFrames.Length < 30
            ? (null, FrameParseError.TooFewFrames, appFrames.Length, series)
            : (FrameTimeStats.Summarize(appFrames), null, appFrames.Length, series);
    }

    /// <summary>按 PID 或进程名定位目标；绑定游戏路径的采样还要求完整路径匹配。</summary>
    private static (Process? Process, string Failure) FindTargetProcess(CaptureRequest request)
    {
        try
        {
            if (request.ProcessId is { } pid)
            {
                var byPid = Process.GetProcessById(pid);
                if (string.IsNullOrWhiteSpace(request.GamePath) || ProcessIdentity.MatchesPath(byPid, Path.GetFullPath(request.GamePath)))
                    return (byPid, "");
                byPid.Dispose();
                return (null, CaptureGuidance.Resource("Str.CaptureTargetMismatch", CaptureGuidance.NoProcess));
            }
            var expected = string.IsNullOrWhiteSpace(request.GamePath) ? null : Path.GetFullPath(request.GamePath);
            var candidates = Process.GetProcessesByName(request.ProcessName);
            if (candidates.Length == 0)
                return (null, CaptureGuidance.Resource("Str.CaptureTargetAbsent", CaptureGuidance.NoProcess, request.ProcessName));

            var matching = candidates.Where(candidate =>
                expected is null || ProcessIdentity.MatchesPath(candidate, expected)).ToArray();
            var selected = matching.Length == 1 ? matching[0] : null;
            foreach (var candidate in candidates)
                if (!ReferenceEquals(candidate, selected)) candidate.Dispose();
            if (selected is not null) return (selected, "");
            return (null, matching.Length == 0
                ? CaptureGuidance.Resource("Str.CaptureTargetMismatch", CaptureGuidance.NoProcess)
                : CaptureGuidance.Resource("Str.CaptureTargetMultiple", CaptureGuidance.NoProcess, matching.Length, request.ProcessName));
        }
        catch (Exception ex)
        {
            return (null, "定位采样目标失败：" + ex.Message);
        }
    }

    internal const int ForegroundPollIntervalMs = 200;

    private static async Task<bool> WaitForForegroundAsync(Func<int, bool> isForeground, int pid, CancellationToken ct)
    {
        var wait = Stopwatch.StartNew();
        while (wait.Elapsed < TimeSpan.FromSeconds(20))
        {
            if (isForeground(pid)) return true;
            await Task.Delay(ForegroundPollIntervalMs, ct).ConfigureAwait(false);
        }
        return false;
    }

    private static async Task<bool> TrackForegroundAsync(Func<int, bool> isForeground, int pid, CancellationToken ct)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(ForegroundPollIntervalMs));
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
                if (!isForeground(pid)) return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        return false;
    }

    private static double QpcMilliseconds => Stopwatch.GetTimestamp() * (1000d / Stopwatch.Frequency);

    private readonly record struct ProbeTime(DateTimeOffset At, double? QpcMs)
    {
        public static ProbeTime ReadCompleted(DateTimeOffset at, double startedAtMs)
        {
            var elapsed = QpcMilliseconds - startedAtMs;
            return new(at, elapsed is >= 0 and <= 1000 ? startedAtMs + elapsed / 2 : null);
        }
    }

    private readonly record struct ProbeWindow(DateTimeOffset StartedAt, double SpanMs, double? QpcOriginMs,
        bool FrameAligned = false, double? AttemptStartedMs = null, double AttemptElapsedMs = 0)
    {
        public double? Offset(ProbeTime reading)
        {
            // A CSV origin can precede the launch by the duration of its first frame.
            // Its validation tolerance must never import probes from an earlier attempt.
            if (AttemptStartedMs is { } start &&
                !(reading.QpcMs >= start && reading.QpcMs <= start + AttemptElapsedMs)) return null;
            var offset = QpcOriginMs is { } origin ? reading.QpcMs - origin : (reading.At - StartedAt).TotalMilliseconds;
            return offset is >= 0 && offset <= SpanMs ? offset : null;
        }
    }

    private readonly record struct TimedGpuReading(ProbeTime Time, GpuReading Reading);

    private sealed record GpuCapture(IReadOnlyList<TimedGpuReading> Readings, bool MatchesTarget, bool Failed = false);

    private static async Task<GpuCapture> CollectGpuAsync(Sources sources, int seconds, int targetPid,
        string? adapter, Task traceFinished, CancellationToken ct)
    {
        try
        {
            return await ProbeGpuAsync(sources, seconds, targetPid, adapter, traceFinished, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception)
        {
            // A failed adapter read invalidates its attribution, not the independently captured frames.
            return new([], false, Failed: true);
        }
    }

    private static async Task<GpuCapture> ProbeGpuAsync(Sources sources, int seconds, int targetPid,
        string? adapter, Task traceFinished, CancellationToken ct)
    {
        // The requested duration starts again on retry. Follow traceFinished up to
        // the same total budget as PresentMon, then keep only the successful attempt.
        var windowSeconds = sources.GpuDurationSeconds ?? PresentMonSampler.CaptureBudget(seconds).TotalSeconds;
        var readings = new List<TimedGpuReading>();
        var sw = Stopwatch.StartNew();
        do
        {
            ct.ThrowIfCancellationRequested();
            var startedAtMs = QpcMilliseconds;
            var snapshot = sources.UnboundGpu?.Invoke() ?? (adapter is null
                ? GpuTelemetryService.ReadCounters() : GpuTelemetryService.Read(allowCache: false, adapter: adapter));
            if (snapshot.Reading is { } reading)
                readings.Add(new(ProbeTime.ReadCompleted(snapshot.At, startedAtMs), reading));
            // A fractional final delay can truncate to zero and spin on the sensor.
            // There is no next reading unless a full polling interval fits.
            const int intervalSeconds = 2;
            if (traceFinished.IsCompleted || sw.Elapsed.TotalSeconds + intervalSeconds >= windowSeconds) break;
            await Task.WhenAny(Task.Delay(TimeSpan.FromSeconds(intervalSeconds), ct), traceFinished).ConfigureAwait(false);
        } while (!traceFinished.IsCompleted && sw.Elapsed.TotalSeconds < windowSeconds);

        // The sampler may take longer than its requested window. The last probe belongs
        // after the real end of the trace, including captures without a resource timeline.
        if (adapter is null) return new(readings, false);
        await traceFinished.WaitAsync(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return adapter.Equals(sources.FindAdapter(targetPid), StringComparison.Ordinal)
            ? new(readings, true) : new([], false);
    }

    internal static (double OffsetMs, GpuReading Reading)[] SystemReadings(IEnumerable<CaptureResourceSample> resources)
    {
        var result = new List<(double, GpuReading)>();
        foreach (var sample in resources)
        {
            var snapshot = GpuTelemetryService.FromCounters(
                new(default, null, null, sample.GpuPercent, sample.VramUsedBytes, null));
            if (snapshot.Reading is { } reading) result.Add((sample.OffsetMs, reading));
        }
        return result.ToArray();
    }

    private static CaptureGpuSample ToGpuSample(double offsetMs, GpuReading reading) =>
        new(offsetMs, reading.UtilizationPercent, reading.MemoryPercent,
            reading.TemperatureC, reading.PowerW, reading.ClockSmMhz, GpuTelemetryService.ThrottleReasons(reading));

    private static CaptureGpuSummary? SummarizeGpu(IReadOnlyList<(double OffsetMs, GpuReading Reading)> readings, int seconds)
    {
        if (readings.Count < Math.Max(1, seconds / 8))
            return null;
        double? Avg(Func<GpuReading, double?> pick)
        {
            var values = readings.Select(entry => pick(entry.Reading)).OfType<double>().ToArray();
            return values.Length == 0 ? null : values.Average();
        }
        return new CaptureGpuSummary(
            readings.Select(entry => entry.Reading.Name).FirstOrDefault(name => name.Length > 0),
            Avg(reading => reading.UtilizationPercent), Avg(reading => reading.MemoryPercent),
            Avg(reading => reading.TemperatureC), Avg(reading => reading.PowerW), Avg(reading => reading.ClockSmMhz),
            readings.SelectMany(entry => GpuTelemetryService.ThrottleReasons(entry.Reading)).Distinct().ToArray(),
            readings.Count)
        {
            MemoryUsedMb = Avg(reading => reading.MemoryUsedMb),
            SystemWide = readings.All(entry => entry.Reading.SystemWide)
        };
    }

    private sealed class BackgroundLoop : IAsyncDisposable
    {
        private const int MaxSamples = 324;
        private readonly CancellationTokenSource _cts = new();
        private readonly ConcurrentQueue<(ProbeTime Time, CaptureResourceSample Sample)> _readings = new();
        private readonly Task _loop;

        private Task? _finish;

        public BackgroundLoop(MetricsSampler sampler, bool includeDetails, bool includeGpu, Process target)
        {
            _loop = Task.Run(async () =>
            {
                using var ownedSampler = sampler;
                var memory = includeDetails ? new MemoryCleanupService() : null;
                PerformanceCounter? pages = null;
                try
                {
                    var sampleClock = Stopwatch.StartNew();
                    TimeSpan? lastProcessTime = null;
                    var lastTick = TimeSpan.Zero;
                    for (var i = 0; i < MaxSamples && !_cts.IsCancellationRequested; i++)
                    {
                        try
                        {
                            var startedAtMs = QpcMilliseconds;
                            var sample = sampler.ReadContext(includeGpu);
                            var readAt = DateTimeOffset.UtcNow;
                            var available = ReadAvailable(memory);
                            var rate = i > 0 ? ReadPages(pages, i) : null;
                            var tick = sampleClock.Elapsed;
                            var processTime = includeDetails && !_cts.IsCancellationRequested ? ReadProcessCpu(target) : null;
                            var otherCpu = EstimateOtherCpu(sample.CpuPercent, lastProcessTime, processTime,
                                tick - lastTick, Environment.ProcessorCount);
                            _readings.Enqueue((ProbeTime.ReadCompleted(readAt, startedAtMs), new(0, sample.CpuPercent, sample.MemoryPercent, sample.GpuPercent,
                                sample.VramUsedBytes, sample.VramTotalBytes, available, rate, otherCpu)));
                            lastProcessTime = processTime;
                            lastTick = tick;
                            // Prime PerformanceCounter after enqueueing sample 0 (which always has rate=null) so cold-start perf counter init never delays t=0.
                            if (i == 0 && includeDetails && !_cts.IsCancellationRequested)
                            {
                                pages = OpenPageCounter();
                                _ = ReadPages(pages, 0);
                            }
                        }
                        catch { /* The optional context can be unavailable independently of the frame trace. */ }
                        try { await Task.Delay(TimeSpan.FromSeconds(2), _cts.Token).ConfigureAwait(false); }
                        catch (OperationCanceledException) { break; }
                    }
                }
                finally
                {
                    pages?.Dispose();
                }
            }, CancellationToken.None);
        }

        public CaptureResourceSample[] ReadWindow(ProbeWindow window) =>
            _readings.Select(entry => (Offset: window.Offset(entry.Time), entry.Sample))
                .Where(entry => entry.Offset.HasValue)
                .Select(entry => entry.Sample with { OffsetMs = entry.Offset!.Value }).ToArray();

        public void Stop() => _cts.Cancel();

        public Task FinishAsync() => _finish ??= FinishCoreAsync();

        private async Task FinishCoreAsync()
        {
            Stop();
            try { await _loop.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
            catch (TimeoutException) { /* A slow native provider retains ownership until it returns. */ }
            catch (Exception) { /* Optional context must not mask a successful trace. */ }
        }

        public async ValueTask DisposeAsync()
        {
            await FinishAsync().ConfigureAwait(false);
            if (_loop.IsCompleted) _cts.Dispose();
            else _ = DisposeAfterReadAsync();
        }

        private async Task DisposeAfterReadAsync()
        {
            try { await _loop.ConfigureAwait(false); }
            catch (Exception) { /* Observe a late provider failure. */ }
            finally { _cts.Dispose(); }
        }

        private static PerformanceCounter? OpenPageCounter()
        {
            try { return new("Memory", "Page Reads/sec", readOnly: true); }
            catch { return null; }
        }

        private static TimeSpan? ReadProcessCpu(Process process)
        {
            try { return process.HasExited ? null : process.TotalProcessorTime; }
            catch { return null; }
        }

        private static double? ReadAvailable(MemoryCleanupService? memory)
        {
            try { return memory?.Read().Available; }
            catch { return null; }
        }

        private static double? ReadPages(PerformanceCounter? counter, int index)
        {
            try
            {
                var value = counter?.NextValue();
                return index > 0 && value is { } v && float.IsFinite(v) && v >= 0 ? v : null;
            }
            catch { return null; }
        }
    }

    internal static double? EstimateOtherCpu(double? totalPercent, TimeSpan? previousProcessCpu,
        TimeSpan? processCpu, TimeSpan interval, int logicalProcessors)
    {
        if (totalPercent is not { } total || !double.IsFinite(total) || total is < 0 or > 100
            || previousProcessCpu is not { } previous || processCpu is not { } current || current < previous
            || interval <= TimeSpan.Zero || logicalProcessors <= 0)
            return null;
        var gamePercent = (current - previous).TotalSeconds / interval.TotalSeconds / logicalProcessors * 100d;
        return Math.Clamp(total - gamePercent, 0, 100);
    }

    private static BackgroundLoop? StartBackground(Sources sources, CaptureRequest request, Process target)
    {
        if (!request.IncludeBackground) return null;
        try
        {
            var sampler = sources.OpenMetrics();
            return new BackgroundLoop(sampler, request.IncludeResourceTimeline, request.IncludeGpu, target);
        }
        catch { return null; }
    }
}
