using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using FpsTune.Wpf.Core;
using Microsoft.Win32;

namespace FpsTune.Wpf.Services;

/// <summary>一次卡顿现场取证快照。At 记录触发时间，GPU 读数和后续后台采样窗口各有独立时间。</summary>
public sealed record StutterEvidenceSnapshot(
    string GameName,
    DateTimeOffset At,
    IReadOnlyList<double> StutterFramesMs,
    double MedianMs,
    double Fps,
    double P1Low,
    string? GpuName,
    double? GpuUtilizationPercent,
    double? GpuMemoryPercent,
    double? GpuTemperatureC,
    double? GpuPowerW,
    IReadOnlyList<string> BackgroundTop,
    string? HagsState,
    string? MpoState,
    string? Source = null,
    string? TargetProcess = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? GpuMemoryUsedMb { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool GpuSystemWide { get; init; }

    // Additive metadata. Legacy files lack availability flags and use zero as a missing rate.
    public bool? FrameRateAvailable { get; init; }
    public bool? PerFrameAvailable { get; init; }
    public int? SampleCount { get; init; }
    public double? WindowSeconds { get; init; }
    public int? TimelineSampleCount { get; init; }
    public DateTimeOffset? GpuSampledAt { get; init; }
    public DateTimeOffset? BackgroundStartedAt { get; init; }
    public double? BackgroundSampleSeconds { get; init; }
    public bool? BackgroundAvailable { get; init; }
}

internal sealed record StutterEvidenceHistory(IReadOnlyList<StutterEvidenceSnapshot> Records, int Skipped, bool Unavailable);

/// <summary>
/// 卡顿现场取证（0.5.0 M4）：把卡顿点附近的帧时间、当时的显卡读数、后台占用 Top3 与
/// HAGS/MPO 状态写进用户数据目录，供回看。只读采集，不触碰系统设置。
/// </summary>
public static class StutterEvidence
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>取证 JSON 的输出目录。</summary>
    public static string EvidenceRoot => Path.Combine(UserDataPaths.Root, "stutter");

    internal sealed record BackgroundWindow(IReadOnlyList<string> Top, double Seconds, bool Available = true);
    internal sealed record Sources(string Root, TimeProvider Clock, Func<GpuTelemetrySnapshot> ReadGpu,
        Func<Task<BackgroundWindow>> ReadBackground, Func<string?> ReadHags, Func<string?> ReadMpo);

    /// <summary>拍下现场：采集并落盘，返回 JSON 路径；失败返回 null（调用方给文案）。</summary>
    public static Task<string?> CaptureAsync(StutterEvidenceContext context) => CaptureAsync(context, null);

    internal static async Task<string?> CaptureAsync(StutterEvidenceContext context, Sources? sources)
    {
        try
        {
            sources ??= new(EvidenceRoot, TimeProvider.System, () => GpuTelemetryService.Read(),
                CollectBackgroundAsync, ReadHags, ReadMpo);
            var at = sources.Clock.GetLocalNow();
            var frames = context.StutterFramesMs.ToArray();
            // Start both optional probes immediately. A slow driver must not move the process
            // window several seconds away from the click, or discard the captured frame tail.
            var gpuTask = Task.Run(() => TryRead("gpu", sources.ReadGpu));
            var background = await Task.Run(async () =>
            {
                var start = sources.Clock.GetLocalNow();
                try { return (Started: start, Window: await sources.ReadBackground().ConfigureAwait(false)); }
                catch (Exception ex)
                {
                    ErrorLog.Write("stutter-background", ex);
                    return (Started: start, Window: (BackgroundWindow?)null);
                }
            }).ConfigureAwait(false);
            var gpu = await gpuTask.ConfigureAwait(false);
            var reading = gpu?.Reading;
            var snapshot = new StutterEvidenceSnapshot(
                context.GameName, at, frames, context.MedianMs, context.Fps, context.P1Low,
                reading?.Name, reading?.UtilizationPercent, reading?.MemoryPercent, reading?.TemperatureC,
                reading?.PowerW, background.Window?.Top ?? [],
                TryRead("hags", sources.ReadHags), TryRead("mpo", sources.ReadMpo),
                context.Source, context.TargetProcess)
            {
                GpuMemoryUsedMb = reading?.MemoryUsedMb,
                GpuSystemWide = reading?.SystemWide == true,
                GpuSampledAt = reading is not null && gpu!.At != default ? gpu.At : null,
                BackgroundStartedAt = background.Window is null ? null : background.Started,
                BackgroundSampleSeconds = background.Window?.Seconds,
                BackgroundAvailable = background.Window?.Available == true,
                FrameRateAvailable = context.Fps > 0,
                PerFrameAvailable = (context.P1Low > 0 || context.TimelineSampleCount >= LiveFrameWindow.MinFrames)
                    && context.Source is not ("desktop-present" or "none"),
                SampleCount = context.SampleCount,
                WindowSeconds = context.WindowSeconds,
                TimelineSampleCount = context.TimelineSampleCount,
            };
            Directory.CreateDirectory(sources.Root);
            var stamp = snapshot.At.ToLocalTime().ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            var path = Path.Combine(sources.Root, $"stutter-{stamp}-{Guid.NewGuid():N}.json");
            AtomicFile.WriteAllTextDurable(path, JsonSerializer.Serialize(snapshot, JsonOpts), new UTF8Encoding(false));
            return path;
        }
        catch (Exception ex)
        {
            ErrorLog.Write("stutter-evidence", ex);
            return null;
        }
    }

    private static T? TryRead<T>(string name, Func<T?> read) where T : class
    {
        try { return read(); }
        catch (Exception ex)
        {
            ErrorLog.Write("stutter-" + name, ex);
            return null;
        }
    }

    internal const int HistoryLimit = 30;
    private const int MaxSnapshotBytes = 64 * 1024;

    internal static StutterEvidenceHistory ReadHistory(CancellationToken cancellation = default, string? directory = null)
    {
        directory ??= EvidenceRoot;
        try
        {
            var root = new DirectoryInfo(directory);
            if (!File.GetAttributes(directory).HasFlag(FileAttributes.Directory))
                return new([], 0, true);

            var recent = new PriorityQueue<StutterEvidenceSnapshot, DateTimeOffset>();
            var skipped = 0;
            foreach (var file in root.EnumerateFiles("stutter-*.json"))
            {
                cancellation.ThrowIfCancellationRequested();
                if (ReadSnapshot(file.FullName) is { } record)
                {
                    recent.Enqueue(record, record.At);
                    if (recent.Count > HistoryLimit) recent.Dequeue();
                }
                else
                    skipped++;
            }
            return new(recent.UnorderedItems.OrderByDescending(item => item.Priority)
                .Select(item => item.Element).ToArray(), skipped, false);
        }
        catch (Exception ex) when (ex is DirectoryNotFoundException or FileNotFoundException) { return new([], 0, false); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new([], 0, true);
        }
    }

    private static StutterEvidenceSnapshot? ReadSnapshot(string path)
    {
        try
        {
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (input.Length is <= 0 or > MaxSnapshotBytes)
                return null;
            var snapshot = JsonSerializer.Deserialize<StutterEvidenceSnapshot>(input, JsonOpts);
            return snapshot is { StutterFramesMs: not null, BackgroundTop: not null }
                && snapshot.At != default ? snapshot : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private static async Task<BackgroundWindow> CollectBackgroundAsync()
    {
        var result = await BackgroundResourceCheck.RunAsync(CancellationToken.None).ConfigureAwait(false);
        var top = result.TopCpu.Take(3)
            .Select(s => $"{s.Name} {s.CpuPercent.ToString("0", CultureInfo.InvariantCulture)}%")
            .ToArray();
        return new(top, result.SampleSeconds, result.ComparableProcessCount > 0);
    }

    /// <summary>HAGS：HKLM GraphicsDrivers\HwSchMode；1=关、2=开、读不到为 null。</summary>
    internal static string? ReadHags() => ReadState(
        @"SYSTEM\CurrentControlSet\Control\GraphicsDrivers", "HwSchMode",
        value => value switch { 2 => "on", 1 => "off", _ => null });

    /// <summary>MPO：HKLM DWM\OverlayTestMode；5=已关闭覆盖、读不到/其他为 null（默认行为）。</summary>
    internal static string? ReadMpo() => ReadState(
        @"SOFTWARE\Microsoft\Windows\Dwm", "OverlayTestMode",
        value => value == 5 ? "off" : null);

    private static string? ReadState(string keyPath, string valueName, Func<uint, string?> describe)
    {
        try
        {
            var value = RegistryHelper.ReadValue(RegistryHive.LocalMachine, keyPath, valueName);
            if (value is uint numeric) return describe(numeric);
            if (value is int signed && signed >= 0) return describe((uint)signed);
            return null;
        }
        catch { return null; }
    }
}

/// <summary>取证上下文：HUD 在点击「拍下现场」时从帧时间线取的当前窗口数据。</summary>
public sealed record StutterEvidenceContext(
    string GameName,
    IReadOnlyList<double> StutterFramesMs,
    double MedianMs,
    double Fps,
    double P1Low,
    string? Source = null,
    string? TargetProcess = null)
{
    public int? SampleCount { get; init; }
    public double? WindowSeconds { get; init; }
    public int? TimelineSampleCount { get; init; }
}
