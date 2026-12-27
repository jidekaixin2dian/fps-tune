using System.Globalization;
using System.IO;
using FpsTune.Wpf.Core;

namespace FpsTune.Wpf.Services;

internal sealed record NvidiaAdapterMatch(string Uuid, int Count);

internal interface INvidiaReader
{
    bool TryRead(string? adapter, out GpuReading? reading);
    bool TryGraphicsAdapter(int pid, out NvidiaAdapterMatch? adapter);
    bool TryPcie(out string? link);
}

/// <summary>只有原生查询失败才启动一次受限的驱动工具。空命中和多命中都是有效查询结果。</summary>
internal sealed class NvidiaTelemetry(INvidiaReader native, Func<string[], NativeResult> command, Func<int, bool> inventoryComplete)
{
    private static readonly NvidiaTelemetry Default = new(new NvmlReader(), RunSmi, HardwareInfoService.NvidiaCoversSystem);
    internal static NvidiaTelemetry? Override { get; set; }
    internal static NvidiaTelemetry Shared => Override ?? Default;

    private static NativeResult RunSmi(string[] args)
    {
        var path = NativeSystem.ResolveExecutable("nvidia-smi.exe");
        return Path.IsPathFullyQualified(path) && (NativeSystem.RunOverride is not null || File.Exists(path))
            ? NativeSystem.RunWithTimeout("nvidia-smi.exe", 3000, args) : new NativeResult(-1, "", "");
    }

    internal static string? NormalizeUuid(string? value) =>
        value is { Length: 40 } && value.StartsWith("GPU-", StringComparison.Ordinal)
        && Guid.TryParseExact(value.AsSpan(4), "D", out var uuid) && uuid != Guid.Empty
            ? "GPU-" + uuid.ToString("D") : null;

    internal static string? Link(uint generation, uint width) =>
        generation is > 0 and <= 8 && width is 1 or 2 or 4 or 8 or 12 or 16 or 32
            ? FormattableString.Invariant($"PCIe {generation}.0 x{width}") : null;

    internal string? GraphicsAdapter(int pid)
    {
        if (pid <= 0) return null;
        try
        {
            if (native.TryGraphicsAdapter(pid, out var adapter))
                return Confirm(adapter);
        }
        catch (Exception ex) when (DriverFailure(ex)) { }
        var xml = Query("-q", "-x");
        return xml is null ? null : Confirm(GpuTelemetryService.ParseGraphicsMatch(xml, pid));

        string? Confirm(NvidiaAdapterMatch? match) =>
            match is { Count: > 0 and <= 64 } && NormalizeUuid(match.Uuid) is { } uuid && inventoryComplete(match.Count)
                ? uuid : null;
    }

    internal string? Pcie()
    {
        try
        {
            if (native.TryPcie(out var text)) return text is not null && SingleDevice() ? text : null;
        }
        catch (Exception ex) when (DriverFailure(ex)) { }
        var line = Query("--query-gpu=pcie.link.gen.current,pcie.link.width.current", "--format=csv,noheader,nounits");
        var parts = line?.Split(',');
        return parts is { Length: 2 } &&
            uint.TryParse(parts[0].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var gen) &&
            uint.TryParse(parts[1].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var width)
            && SingleDevice() ? Link(gen, width) : null;
    }

    // The live panel and one-off snapshots have no verified process. Cache only this
    // display hint. Ownership checks above always use a fresh physical inventory.
    private readonly object _inventoryGate = new();
    private long? _checkedAt;
    private bool _singleDevice;

    private bool SingleDevice()
    {
        lock (_inventoryGate)
        {
            if (_checkedAt is null || Environment.TickCount64 - _checkedAt.Value >= 10_000)
            {
                _singleDevice = inventoryComplete(1);
                _checkedAt = Environment.TickCount64;
            }
            return _singleDevice;
        }
    }

    internal GpuReading? Read(string? adapter)
    {
        if (adapter is not null && NormalizeUuid(adapter) != adapter) return null;
        try
        {
            if (native.TryRead(adapter, out var reading))
                return reading is null || adapter is not null || SingleDevice() ? reading : null;
        }
        catch (Exception ex) when (DriverFailure(ex)) { }

        const string format = "--format=csv,noheader,nounits";
        const string query = GpuTelemetry.Query + ",uuid";
        var line = adapter is null ? Query(query, format) : Query("--id=" + adapter, query, format);
        if (line is null || line.Contains('\n') || line.Contains('\r')) return null;
        var index = line.LastIndexOf(',');
        if (index < 0 || NormalizeUuid(line[(index + 1)..].Trim()) is not { } actual
            || (adapter is not null ? actual != adapter : !SingleDevice())) return null;
        var parsed = GpuTelemetry.Parse(line[..index]);
        return parsed is { UtilizationPercent: not null } or { MemoryUsedMb: not null } ? parsed : null;
    }

    private string? Query(params string[] args)
    {
        try
        {
            var result = command(args);
            return result.Success && !string.IsNullOrWhiteSpace(result.Output) ? result.Output.Trim() : null;
        }
        catch (Exception ex)
        {
            FailureLog.Record("gpu.query", ex);
            return null;
        }
    }

    private static bool DriverFailure(Exception ex) => ex is DllNotFoundException or EntryPointNotFoundException
        or BadImageFormatException or System.Runtime.InteropServices.ExternalException
        or System.Runtime.InteropServices.MarshalDirectiveException or InvalidOperationException;
}
