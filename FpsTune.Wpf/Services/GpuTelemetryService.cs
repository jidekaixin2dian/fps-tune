using System.Globalization;
using System.IO;
using System.Xml;
using System.Xml.Linq;
using FpsTune.Wpf.Core;

namespace FpsTune.Wpf.Services;

/// <summary>一次采样结果：读数 + 判读结论；读不到时 Reading 为 null 且带原因。</summary>
internal sealed record GpuTelemetrySnapshot(
    GpuReading? Reading,
    GpuVerdict Verdict,
    DateTimeOffset At,
    string? UnavailableMessage)
{
    internal static GpuTelemetrySnapshot Unavailable(string message) =>
        new(null, GpuVerdict.Unavailable, DateTimeOffset.Now, message);
}

/// <summary>
/// 实时面板、取证和定量采样共用的只读入口。整机读数不能代替指定适配器的读数。
/// </summary>
internal static class GpuTelemetryService
{
    /// <summary>测试注入：直接给一份快照，避免用例依赖真实显卡。</summary>
    internal static Func<GpuTelemetrySnapshot>? ReadOverride { get; set; }

    internal static readonly TimeSpan CacheWindow = TimeSpan.FromSeconds(2);

    private static readonly PreviewCache Preview = new(() => ReadDevice(null), TimeProvider.System);
    private static readonly object CounterGate = new();
    private static readonly Lazy<MetricsSampler> Counters = new(() => new MetricsSampler(capacity: 1));
    private static long? _lastCounterRead;

    internal static GpuTelemetrySnapshot Read(bool allowCache = true, string? adapter = null)
    {
        if (ReadOverride is { } injected) return injected();
        // Target-bound measurements must never join or populate the unbound preview cache.
        if (adapter is not null || NvidiaTelemetry.Override is not null) return ReadDevice(adapter);
        return Preview.Read(allowCache);
    }

    internal sealed class PreviewCache(Func<GpuTelemetrySnapshot> read, TimeProvider clock)
    {
        private readonly object _gate = new();
        private GpuTelemetrySnapshot? _cached;
        private long _completed;

        internal GpuTelemetrySnapshot Read(bool allowCache)
        {
            // Serialize only unbound reads. The panel and evidence requests can share one
            // in-flight query. Use elapsed time, never the wall clock printed in the report.
            lock (_gate)
            {
                if (allowCache && _cached is { } cached && clock.GetElapsedTime(_completed) < CacheWindow)
                    return cached;
                var snapshot = read();
                _completed = clock.GetTimestamp();
                return _cached = snapshot;
            }
        }
    }

    private static GpuTelemetrySnapshot ReadDevice(string? adapter)
    {
        try
        {
            return NvidiaTelemetry.Shared.Read(adapter) is { } reading
                ? new GpuTelemetrySnapshot(reading, GpuTelemetry.Evaluate(reading), DateTimeOffset.Now, null)
                : adapter is null ? ReadCounters() : GpuTelemetrySnapshot.Unavailable(Str.T("Str.GpuSourcesMissing"));
        }
        catch (Exception ex)
        {
            ErrorLog.Write("gpu-telemetry", ex);
            return GpuTelemetrySnapshot.Unavailable(PrivacyScrub.Sanitize(ex.Message));
        }
    }

    internal static GpuTelemetrySnapshot ReadCounters()
    {
        lock (CounterGate)
        {
            var sample = Counters.Value.ReadGpuOnly();
            if (_lastCounterRead is null || Environment.TickCount64 - _lastCounterRead.Value > 5000)
            {
                // 利用率需要两个时间点，首次和长时间暂停后重新建立基线。
                Thread.Sleep(180);
                sample = Counters.Value.ReadGpuOnly();
            }
            _lastCounterRead = Environment.TickCount64;
            return FromCounters(sample);
        }
    }

    internal static GpuTelemetrySnapshot FromCounters(MetricSample sample)
    {
        var util = sample.GpuPercent is >= 0 and <= 100 ? sample.GpuPercent : null;
        double? used = sample.VramUsedBytes is >= 0 and < double.PositiveInfinity
            ? sample.VramUsedBytes / 1048576d : null;
        if (util is null && used is null) return GpuTelemetrySnapshot.Unavailable(Str.T("Str.GpuSourcesMissing"));
        var reading = new GpuReading(Str.T("Str.GpuSystemName"), util, used, null, null, null, null,
            null, null, null, 0) { SystemWide = true, HasThrottleData = false };
        // Default timestamps come from offset-only trace replay and have no wall-clock meaning.
        return new(reading, GpuVerdict.SystemWide,
            sample.Timestamp == default ? default : new DateTimeOffset(sample.Timestamp), null);
    }

    internal static string? FindGraphicsAdapter(int pid)
    {
        if (ReadOverride is not null) return null;
        return NvidiaTelemetry.Shared.GraphicsAdapter(pid);
    }

    internal static string? FindGraphicsAdapter(string xml, int pid) => ParseGraphicsMatch(xml, pid)?.Uuid;

    internal static NvidiaAdapterMatch? ParseGraphicsMatch(string xml, int pid)
    {
        if (pid <= 0 || xml.Length is 0 or > 2_000_000) return null;
        try
        {
            using var input = new StringReader(xml);
            using var reader = XmlReader.Create(input, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Ignore, XmlResolver = null, MaxCharactersInDocument = 2_000_000
            });
            var root = XDocument.Load(reader).Root;
            if (root?.Name != "nvidia_smi_log") return null;
            var gpus = root.Elements("gpu").ToArray();
            if (gpus.Length is 0 or > 64 || root.Elements("attached_gpus").Skip(1).Any()) return null;
            if (root.Element("attached_gpus") is { } count && (count.HasElements ||
                !int.TryParse(count.Value.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var total)
                || gpus.Length != total)) return null;

            NvidiaAdapterMatch? match = null;
            var devices = new HashSet<string>(StringComparer.Ordinal);
            foreach (var gpu in gpus)
            {
                if (gpu.Elements("uuid").ToArray() is not [{ HasElements: false } device]
                    || NvidiaTelemetry.NormalizeUuid(device.Value.Trim()) is not { } uuid || !devices.Add(uuid)
                    || gpu.Elements("processes").ToArray() is not [var list]
                    || list.Nodes().OfType<XText>().Any(t => !string.IsNullOrWhiteSpace(t.Value))) return null;
                var found = false;
                foreach (var item in list.Elements())
                {
                    if (item.Name != "process_info" || item.Elements("pid").ToArray() is not [{ HasElements: false } process]
                        || !int.TryParse(process.Value.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var id)
                        || id <= 0) return null;
                    if (id != pid) continue;
                    if (item.Elements("type").ToArray() is not [{ HasElements: false } type]) return null;
                    var tokens = type.Value.Split('+', StringSplitOptions.TrimEntries);
                    if (tokens.Any(token => token is not ("C" or "G"))) return null;
                    found |= tokens.Contains("G");
                }
                if (!found) continue;
                if (match is not null) return null;
                match = new(uuid, gpus.Length);
            }
            return match;
        }
        catch (XmlException) { return null; }
    }


    /// <summary>格式：显存 "3.6 / 11.9 GB"；读不到写"—"。</summary>
    internal static string FormatMemory(GpuReading reading)
        => reading is { MemoryUsedMb: { } used, MemoryTotalMb: { } total }
            ? Str.T("Str.GpuMemoryFormat", (used / 1024d).ToString("0.0", CultureInfo.InvariantCulture),
                (total / 1024d).ToString("0.0", CultureInfo.InvariantCulture))
            : reading.MemoryUsedMb is { } only ? only.ToString("0", CultureInfo.InvariantCulture) + " MiB" : "—";

    internal static string FormatPercent(double? value) => value is { } number
        ? number.ToString("0", CultureInfo.InvariantCulture) + "%"
        : "—";

    internal static string FormatNumber(double? value, string unit) => value is { } number
        ? number.ToString("0", CultureInfo.InvariantCulture) + unit
        : "—";

    /// <summary>降频原因按位展开成人类可读的短词；没有降频返回空数组。</summary>
    internal static IReadOnlyList<string> ThrottleReasons(GpuReading reading)
    {
        var reasons = new List<string>();
        if ((reading.ThrottleMask & GpuReading.PowerCap) != 0) reasons.Add(Str.T("Str.GpuThrottlePowerCap"));
        if ((reading.ThrottleMask & GpuReading.ThermalSw) != 0) reasons.Add(Str.T("Str.GpuThrottleThermal"));
        if ((reading.ThrottleMask & GpuReading.ThermalHw) != 0) reasons.Add(Str.T("Str.GpuThrottleThermalHw"));
        if ((reading.ThrottleMask & GpuReading.HwSlowdown) != 0) reasons.Add(Str.T("Str.GpuThrottleSlowdown"));
        if ((reading.ThrottleMask & GpuReading.PowerBrake) != 0) reasons.Add(Str.T("Str.GpuThrottleBrake"));
        return reasons;
    }
}
