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
/// 显卡实时状态：一次 nvidia-smi 查询拿到利用率、显存、温度、功耗、频率、风扇与降频原因。
/// 全程只读；没有 nvidia-smi（A 卡/Intel、精简驱动）时如实说明读不到。
/// </summary>
internal static class GpuTelemetryService
{
    /// <summary>测试注入：直接给一份快照，避免用例依赖真实显卡。</summary>
    internal static Func<GpuTelemetrySnapshot>? ReadOverride { get; set; }

    internal static readonly TimeSpan CacheWindow = TimeSpan.FromSeconds(2);

    private static GpuTelemetrySnapshot? _cached;

    internal static GpuTelemetrySnapshot Read(bool allowCache = true, string? adapter = null)
    {
        if (ReadOverride is { } injected) return injected();
        if (adapter is null && allowCache && _cached is { } cached && DateTimeOffset.Now - cached.At < CacheWindow) return cached;

        GpuTelemetrySnapshot snapshot;
        try
        {
                        string[] arguments = adapter is null
                ? [GpuTelemetry.Query, "--format=csv,noheader,nounits"]
                : ["--id=" + adapter, GpuTelemetry.Query, "--format=csv,noheader,nounits"];
            var result = NativeSystem.RunWithTimeout("nvidia-smi.exe", 3000, arguments);
            if (!result.Success || string.IsNullOrWhiteSpace(result.Output))
            {
                snapshot = GpuTelemetrySnapshot.Unavailable(Str.T("Str.GpuUnavailableNoSmi",
                    PrivacyScrub.Sanitize(result.Error.Trim())));
            }
            else
            {
                var reading = GpuTelemetry.Parse(result.Output.Split('\n')[0]);
                snapshot = reading is null
                    ? GpuTelemetrySnapshot.Unavailable(Str.T("Str.GpuUnavailableParse"))
                    : new GpuTelemetrySnapshot(reading, GpuTelemetry.Evaluate(reading), DateTimeOffset.Now, null);
            }
        }
        catch (Exception ex)
        {
            ErrorLog.Write("gpu-telemetry", ex);
            snapshot = GpuTelemetrySnapshot.Unavailable(PrivacyScrub.Sanitize(ex.Message));
        }

        if (adapter is null) _cached = snapshot;
        return snapshot;
    }

    // Use the selected process's graphics context rather than assuming the first NVIDIA adapter.
    internal static string? FindGraphicsAdapter(int pid)
    {
        if (ReadOverride is not null) return null;
        var result = NativeSystem.RunWithTimeout("nvidia-smi.exe", 2500, "-q", "-x");
        return result.Success ? FindGraphicsAdapter(result.Output, pid) : null;
    }

    internal static string? FindGraphicsAdapter(string xml, int pid)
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
            string? match = null;
            foreach (var gpu in root.Elements("gpu"))
            {
                var processes = gpu.Element("processes")?.Elements("process_info");
                if (processes is null || !processes.Any(item =>
                    int.TryParse(item.Element("pid")?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var id)
                    && id == pid && item.Element("type")?.Value.Trim().Split('+').Contains("G") == true))
                    continue;
                var uuid = gpu.Element("uuid")?.Value;
                if (match is not null || uuid?.StartsWith("GPU-", StringComparison.Ordinal) != true
                    || !Guid.TryParseExact(uuid.AsSpan(4), "D", out var guid))
                    return null;
                match = "GPU-" + guid.ToString("D");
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
            : "—";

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
