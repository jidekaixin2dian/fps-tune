using System.Runtime.InteropServices;
using System.Text;
using FpsTune.Wpf.Core;

namespace FpsTune.Wpf.Services;

/// <summary>
/// 仅绑定系统目录中的只读驱动接口。共用一个 NVML 引用，查询时重新获取句柄，避免设备重置后复用旧句柄。
/// 查询成功但归属不唯一时返回 true + null，禁止再用另一份进程快照猜测归属。
/// </summary>
internal sealed class NvmlReader : INvidiaReader
{
    private const int Success = 0;
    private const int InsufficientSize = 7;
    private readonly object _gate = new();
    private bool _initialized;

    internal NvmlReader() => AppDomain.CurrentDomain.ProcessExit += (_, _) =>
    {
        lock (_gate) Release();
    };

    private void Release()
    {
        if (!_initialized) return;
        _initialized = false;
        try { _ = nvmlShutdown(); }
        catch (EntryPointNotFoundException) { }
    }

    private delegate bool Query<T>(uint count, out T? result) where T : class;

    private bool Run<T>(Query<T> query, out T? result) where T : class
    {
        lock (_gate)
        {
            result = null;
            if (!_initialized)
            {
                if (!Environment.Is64BitProcess || nvmlInit_v2() != Success) return false;
                _initialized = true;
            }
            if (nvmlDeviceGetCount_v2(out var count) == Success && count is > 0 and <= 64
                && query(count, out result)) return true;
            Release();
            return false;
        }
    }

    public bool TryRead(string? adapter, out GpuReading? reading) =>
        Run((uint count, out GpuReading? value) =>
        {
            value = null;
            if (adapter is null && count != 1) return true;
            nint device;
            if (adapter is null)
            {
                if (nvmlDeviceGetHandleByIndex_v2(0, out device) != Success) return false;
            }
            else if (nvmlDeviceGetHandleByUUID(adapter, out device) != Success || ReadUuid(device) != adapter)
                return false;

            var name = new byte[128];
            if (nvmlDeviceGetName(device, name, (uint)name.Length) != Success) return false;
            var label = Decode(name);
            if (label.Length == 0) return false;

            var hasMemory = nvmlDeviceGetMemoryInfo(device, out var memory) == Success
                && memory.Total is > 0 and < ulong.MaxValue && memory.Used <= memory.Total;
            var hasUtil = nvmlDeviceGetUtilizationRates(device, out var util) == Success && util.Gpu <= 100;
            if (!hasMemory && !hasUtil) return false;
            var hasMask = TryReadReasons(device, out var reasons);
            value = new GpuReading(label,
                hasUtil ? util.Gpu : null,
                hasMemory ? memory.Used / 1048576d : null,
                hasMemory ? memory.Total / 1048576d : null,
                nvmlDeviceGetTemperature(device, 0, out var temp) == Success && temp <= 255 ? temp : null,
                nvmlDeviceGetPowerUsage(device, out var power) == Success ? power / 1000d : null,
                nvmlDeviceGetPowerManagementLimit(device, out var limit) == Success ? limit / 1000d : null,
                nvmlDeviceGetClockInfo(device, 1, out var sm) == Success ? sm : null,
                nvmlDeviceGetClockInfo(device, 2, out var memClock) == Success ? memClock : null,
                nvmlDeviceGetFanSpeed(device, out var fan) == Success ? fan : null,
                hasMask ? reasons : 0) { HasThrottleData = hasMask };
            return true;
        }, out reading);

    private static bool TryReadReasons(nint device, out ulong reasons)
    {
        try { return nvmlDeviceGetCurrentClocksEventReasons(device, out reasons) == Success; }
        catch (EntryPointNotFoundException)
        {
            try { return nvmlDeviceGetCurrentClocksThrottleReasons(device, out reasons) == Success; }
            catch (EntryPointNotFoundException) { reasons = 0; return false; }
        }
    }

    public bool TryGraphicsAdapter(int pid, out NvidiaAdapterMatch? adapter) =>
        Run((uint count, out NvidiaAdapterMatch? match) =>
        {
            match = null;
            var devices = new HashSet<string>(StringComparer.Ordinal);
            for (uint index = 0; index < count; index++)
            {
                if (nvmlDeviceGetHandleByIndex_v2(index, out var device) != Success
                    || ReadUuid(device) is not { } uuid
                    || !TryHasGraphicsProcess(device, pid, out var found)) return false;
                if (!devices.Add(uuid) || found && match is not null)
                {
                    match = null;
                    return true;
                }
                if (found) match = new(uuid, (int)count);
            }
            return true;
        }, out adapter);

    private static bool TryHasGraphicsProcess(nint device, int pid, out bool found)
    {
        found = false;
        // v3 在调用间允许列表增长；返回长度未核实前绝不遍历数组。
        uint length = 32;
        for (var attempt = 0; attempt < 3 && length <= 4096; attempt++)
        {
            var processes = new ProcessInfo[length];
            var status = nvmlDeviceGetGraphicsRunningProcesses_v3(device, ref length, processes);
            if (status == InsufficientSize && length > processes.Length) continue;
            if (status != Success || length > processes.Length) return false;
            for (var i = 0; i < length; i++)
                if (processes[i].Pid == pid) { found = true; break; }
            return true;
        }
        return false;
    }

    private static string? ReadUuid(nint device)
    {
        var buffer = new byte[96];
        return nvmlDeviceGetUUID(device, buffer, (uint)buffer.Length) == Success
            ? NvidiaTelemetry.NormalizeUuid(Decode(buffer)) : null;
    }

    private static string Decode(byte[] buffer)
    {
        var end = Array.IndexOf(buffer, (byte)0);
        return end > 0 ? Encoding.UTF8.GetString(buffer, 0, end).Trim() : "";
    }

    public bool TryPcie(out string? link) => Run((uint count, out string? value) =>
    {
        value = null;
        if (count != 1) return true;
        if (nvmlDeviceGetHandleByIndex_v2(0, out var device) != Success
            || nvmlDeviceGetCurrPcieLinkGeneration(device, out var generation) != Success
            || nvmlDeviceGetCurrPcieLinkWidth(device, out var width) != Success) return false;
        value = NvidiaTelemetry.Link(generation, width);
        return value is not null;
    }, out link);

    [StructLayout(LayoutKind.Sequential)]
    private struct Utilization { public uint Gpu, Memory; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Memory { public ulong Total, Free, Used; }

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    internal struct ProcessInfo
    {
        public uint Pid;
        public ulong UsedGpuMemory;
        public uint GpuInstanceId, ComputeInstanceId;
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("nvml.dll", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlInit_v2();

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("nvml.dll", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlShutdown();

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("nvml.dll", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetCount_v2(out uint count);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("nvml.dll", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetHandleByIndex_v2(uint index, out nint device);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("nvml.dll", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetHandleByUUID([MarshalAs(UnmanagedType.LPStr)] string uuid, out nint device);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("nvml.dll", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetUUID(nint device, [Out] byte[] text, uint length);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("nvml.dll", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetName(nint device, [Out] byte[] text, uint length);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("nvml.dll", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetGraphicsRunningProcesses_v3(nint device, ref uint count, [Out] ProcessInfo[] processes);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("nvml.dll", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetUtilizationRates(nint device, out Utilization value);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("nvml.dll", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetMemoryInfo(nint device, out Memory value);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("nvml.dll", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetTemperature(nint device, uint sensor, out uint value);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("nvml.dll", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetPowerUsage(nint device, out uint value);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("nvml.dll", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetPowerManagementLimit(nint device, out uint value);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("nvml.dll", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetClockInfo(nint device, uint clock, out uint value);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("nvml.dll", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetFanSpeed(nint device, out uint value);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("nvml.dll", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetCurrentClocksThrottleReasons(nint device, out ulong value);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("nvml.dll", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetCurrentClocksEventReasons(nint device, out ulong value);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("nvml.dll", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetCurrPcieLinkGeneration(nint device, out uint generation);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("nvml.dll", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetCurrPcieLinkWidth(nint device, out uint width);
}
