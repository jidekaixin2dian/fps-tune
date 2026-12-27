using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Serialization;
using Microsoft.Win32.SafeHandles;
using FpsTune.Wpf.Services;

namespace FpsTune.Wpf.Core;

[method: JsonConstructor]
internal readonly record struct SchedulingState(ulong Affinity, uint Priority, EcoPolicy? Eco);
[method: JsonConstructor]
internal readonly record struct EcoPolicy(bool Controlled, bool Enabled);

/// <summary>身份核对和后续调度读写共用同一个进程句柄，防止核对后 PID 被复用。</summary>
internal sealed class NativeProcessScheduling : IDisposable
{
    internal const uint PriorityBelowNormal = 0x4000;
    private const int ProcessPowerThrottling = 4;
    private const uint ExecutionSpeed = 1;
    private readonly SafeProcessHandle? _handle;
    private readonly int _pid;
    internal long StartedUtcTicks { get; }

    internal static Func<int, (nuint Affinity, uint Priority)?>? ReadOverride { get; set; }
    internal static Func<int, nuint, bool>? WriteAffinityOverride { get; set; }
    internal static Func<int, uint, bool>? WritePriorityOverride { get; set; }
    internal static Func<int, EcoPolicy?>? ReadEcoOverride { get; set; }
    internal static Func<int, EcoPolicy, bool>? WriteEcoOverride { get; set; }

    private NativeProcessScheduling(int pid, long started, SafeProcessHandle? handle)
        => (_pid, StartedUtcTicks, _handle) = (pid, started, handle);

    // gone 只表示可以确定旧身份消失。拒绝访问或读不到身份时保留凭证重试。
    internal static NativeProcessScheduling? Open(int pid, string path, Func<int, DateTime?>? testStart, out bool gone)
    {
        gone = false;
        if (pid <= 0 || pid == Environment.ProcessId) { gone = true; return null; }
        if (ReadOverride is not null || testStart is not null)
        {
            if (testStart?.Invoke(pid) is not { } started || started == DateTime.MinValue) return null;
            return new(pid, started.ToUniversalTime().Ticks, null);
        }

        const uint query = 0x0400, setInformation = 0x0200;
        var handle = OpenProcess(query | setInformation, false, pid);
        if (handle.IsInvalid)
        {
            gone = Marshal.GetLastWin32Error() == 87; // ERROR_INVALID_PARAMETER
            handle.Dispose();
            return null;
        }
        try
        {
            var buffer = new StringBuilder(32768);
            var size = buffer.Capacity;
            if (!WindowsBackgroundMemoryApi.EligibleHandle(handle)
                || !ProcessIdToSessionId(pid, out var session)
                || !ProcessIdToSessionId(Environment.ProcessId, out var own) || session != own
                || !GetProcessTimes(handle, out var creation, out _, out _, out _)
                || !QueryFullProcessImageNameW(handle, 0, buffer, ref size)) return null;
            if (!string.Equals(path, buffer.ToString(), StringComparison.OrdinalIgnoreCase))
            {
                gone = true;
                return null;
            }
            var result = new NativeProcessScheduling(pid, DateTime.FromFileTimeUtc(creation).Ticks, handle);
            handle = null;
            return result;
        }
        finally { handle?.Dispose(); }
    }

    internal SchedulingState? Read()
    {
        if (_handle is null)
            return ReadOverride?.Invoke(_pid) is { } data
                ? new(data.Affinity, data.Priority, ReadEcoOverride?.Invoke(_pid)) : null;
        if (!GetProcessAffinityMask(_handle, out var mask, out _) || mask == 0) return null;
        var priority = GetPriorityClass(_handle);
        if (priority == 0) return null;
        EcoPolicy? eco = ReadPower() is { } power
            ? new((power.ControlMask & ExecutionSpeed) != 0, (power.StateMask & ExecutionSpeed) != 0)
            : null;
        return new(mask, priority, eco);
    }

    internal bool WriteAffinity(ulong mask) => _handle is null
        ? WriteAffinityOverride?.Invoke(_pid, checked((nuint)mask)) == true
        : SetProcessAffinityMask(_handle, checked((nuint)mask));

    internal bool WritePriority(uint priority) => _handle is null
        ? WritePriorityOverride?.Invoke(_pid, priority) == true : SetPriorityClass(_handle, priority);

    private PowerThrottlingState? ReadPower()
    {
        if (_handle is null || !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)) return null;
        var power = new PowerThrottlingState { Version = 1 };
        return GetProcessInformation(_handle, ProcessPowerThrottling, ref power, Marshal.SizeOf<PowerThrottlingState>())
            && power.Version == 1 ? power : null;
    }

    internal bool WriteEco(EcoPolicy eco)
    {
        if (_handle is null) return WriteEcoOverride?.Invoke(_pid, eco) == true;
        if (ReadPower() is not { } power) return false;
        // 仅控制执行速度，保留计时器分辨率等其他标志。原先由系统管理时撤销显式控制。
        power.ControlMask = (power.ControlMask & ~ExecutionSpeed) | (eco.Controlled ? ExecutionSpeed : 0);
        power.StateMask = (power.StateMask & ~ExecutionSpeed) | (eco.Enabled && eco.Controlled ? ExecutionSpeed : 0);
        return SetProcessInformation(_handle, ProcessPowerThrottling, ref power, Marshal.SizeOf<PowerThrottlingState>());
    }

    public void Dispose() => _handle?.Dispose();

    [StructLayout(LayoutKind.Sequential)]
    private struct PowerThrottlingState { internal uint Version, ControlMask, StateMask; }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint desiredAccess, bool inheritHandle, int processId);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll")]
    private static extern bool ProcessIdToSessionId(int processId, out uint sessionId);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageNameW(SafeProcessHandle process, int flags, StringBuilder path, ref int size);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll")]
    private static extern bool GetProcessTimes(SafeProcessHandle process, out long created, out long exited, out long kernel, out long user);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll")]
    private static extern bool GetProcessAffinityMask(SafeProcessHandle process, out nuint processAffinity, out nuint systemAffinity);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll")]
    private static extern bool SetProcessAffinityMask(SafeProcessHandle process, nuint processAffinity);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll")]
    private static extern uint GetPriorityClass(SafeProcessHandle process);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll")]
    private static extern bool SetPriorityClass(SafeProcessHandle process, uint priorityClass);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll")]
    private static extern bool GetProcessInformation(SafeProcessHandle process, int infoClass, ref PowerThrottlingState data, int size);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll")]
    private static extern bool SetProcessInformation(SafeProcessHandle process, int infoClass, ref PowerThrottlingState data, int size);
}
