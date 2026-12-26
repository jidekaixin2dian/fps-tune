using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using FpsTune.Wpf.Services;

namespace FpsTune.Wpf.Core;

internal sealed record BottleneckSnapshot(
    int? MaxFreqCapMHz,
    bool? HypervisorPresent,
    int? VbsStatus,
    bool IsLaptop,
    bool? HybridCpu,
    int? ProcThrottleMinAc,
    int? HeteroSchedPolicyAc,
    MemoryTopology MemoryTopology,
    double? TotalRamGiB,
    double? FreeRamGiB,
    double? UsedRamPercent,
    bool ThrottleStopAndXtuConflict,
    int? ThrottleStopRingCapMHz,
    bool DualAntiCheatActive);

/// <summary>
/// 第一性原理性能瓶颈只读体检：检查隐藏频率上限、VBS/Hypervisor、大小核最小状态/调度、
/// 单通道内存与换页压力、以及外部调校/反作弊冲突。
/// 所有探测均有异常兜底，不抛异常、不修改外部软件。
/// </summary>
internal static class BottleneckDiagnostics
{
    internal const string SubProcessorGuid = "54533251-82be-4824-96c1-47b60b740d00";
    internal const string ProcFreqMaxGuid = "75b0ae3f-bce0-45a7-8c89-c9611c25e100";
    internal const string ProcThrottleMinGuid = "893dee8e-2bef-41e0-89c6-b55d0929964c";
    internal const string HeteroSchedPolicyGuid = "93b8b6dc-0698-4d1c-9ee4-0644e900c85d";

    internal static Func<(DisplayMode Current, IReadOnlyList<DisplayMode> Modes)>? DisplayOverride;
    internal static Func<string, double?>? FreePercentOverride;
    internal static Func<string, int?>? MediaTypeOverride;

    internal static IReadOnlyList<DetectionService.Check> BuildChecks(string? gamePath = null)
        => [.. Evaluate(CaptureSnapshot()), RefreshCheck(), .. GameDiskChecks(gamePath)];

    private static (DisplayMode Current, IReadOnlyList<DisplayMode> Modes) ReadPrimaryDisplay()
    {
        var display = DisplayTopology.Require(null);
        var api = new WindowsDisplayModeApi();
        return (api.Read(display), api.Modes(display));
    }

    internal static DetectionService.Check RefreshCheck()
    {
        var name = Str.T("Str.DiagRefreshName");
        try
        {
            var (current, modes) = (DisplayOverride ?? ReadPrimaryDisplay)();
            current.Validate();
            var highest = modes.Where(m => m.Width == current.Width && m.Height == current.Height
                    && m.Bits == current.Bits && m.Orientation == current.Orientation && (m.Flags & 2) == 0
                    && m.Hz is >= 24 and <= 1000)
                .Max(m => (int?)m.Hz);
            if (highest >= current.Hz)
                return highest == current.Hz
                    ? new(name, "ok", Str.T("Str.DiagRefreshMax", current.Width, current.Height, current.Hz))
                    : new(name, "attention", Str.T("Str.DiagRefreshLow", current.Width, current.Height, current.Hz, highest));
        }
        catch { }
        return new(name, "attention", Str.T("Str.DiagRefreshUnknown"));
    }

    internal static IReadOnlyList<DetectionService.Check> GameDiskChecks(string? gamePath)
    {
        if (string.IsNullOrWhiteSpace(gamePath) || !Path.IsPathFullyQualified(gamePath)
            || ResolveVolumeRoot(gamePath) is not { Length: > 0 } root) return [];

        double? free = null;
        int? media = null;
        try { free = (FreePercentOverride ?? ReadFreePercent)(root); }
        catch { }
        try { media = (MediaTypeOverride ?? QueryMediaType)(root); }
        catch { }

        var spaceName = Str.T("Str.DiagGameSpaceName");
        var mediaName = Str.T("Str.DiagGameMediaName");
        return [
            free switch
            {
                >= 0 and < 10 => new(spaceName, "attention", Str.T("Str.DiagGameSpaceLow", Math.Floor(free.Value * 100) / 100)),
                >= 10 and <= 100 => new(spaceName, "ok", Str.T("Str.DiagGameSpaceOk", free)),
                _ => new(spaceName, "attention", Str.T("Str.DiagGameSpaceUnknown"))
            },
            media switch
            {
                3 => new(mediaName, "attention", Str.T("Str.DiagGameHdd")),
                4 => new(mediaName, "ok", Str.T("Str.DiagGameSsd")),
                _ => new(mediaName, "attention", Str.T("Str.DiagGameMediaUnknown"))
            }
        ];
    }

    private static string? ResolveVolumeRoot(string gamePath)
    {
        try
        {
            var buffer = new char[1024];
            if (GetVolumePathNameW(gamePath, buffer, (uint)buffer.Length))
            {
                var len = Array.IndexOf(buffer, '\0');
                var mounted = len >= 0 ? new string(buffer, 0, len) : new string(buffer);
                if (!string.IsNullOrWhiteSpace(mounted)) return mounted;
            }
        }
        catch { }
        return Path.GetPathRoot(gamePath);
    }

    private static double? ReadFreePercent(string root)
    {
        if (GetDiskFreeSpaceExW(root, out var avail, out var total, out _) && total > 0)
            return 100d * avail / total;
        var drive = new DriveInfo(root);
        var driveTotal = drive.TotalSize;
        return driveTotal > 0 ? 100d * drive.AvailableFreeSpace / driveTotal : null;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int? QueryMediaType(string root)
    {
        var normalized = root.Trim();
        var isDriveRoot = normalized.Length == 3 && char.IsAsciiLetter(normalized[0]) && normalized[1] == ':';
        var mountPath = normalized.EndsWith('\\') ? normalized : normalized + "\\";
        const string scope = @"root\Microsoft\Windows\Storage";
        // Disk numbers and physical device IDs need not coincide. Require a unique ID match.
        var letter = isDriveRoot ? char.ToUpperInvariant(normalized[0]).ToString() : null;
        using var partitions = new System.Management.ManagementObjectSearcher(scope,
            "SELECT DiskNumber, DriveLetter, AccessPaths FROM MSFT_Partition");
        using var volumes = partitions.Get();
        uint? number = null;
        foreach (System.Management.ManagementObject partition in volumes)
        {
            using (partition)
            {
                var matched = letter is not null
                    ? partition["DriveLetter"]?.ToString() == letter
                    : partition["AccessPaths"] is string[] paths && paths.Any(p => string.Equals(p, mountPath, StringComparison.OrdinalIgnoreCase));
                if (!matched) continue;
                if (number.HasValue || partition["DiskNumber"] is not uint index) return null;
                number = index;
            }
        }
        if (!number.HasValue) return null;
        using var disks = new System.Management.ManagementObjectSearcher(scope,
            $"SELECT UniqueId FROM MSFT_Disk WHERE Number = {number.Value}");
        using var matches = disks.Get();
        if (matches.Count != 1) return null;
        using var disk = matches.Cast<System.Management.ManagementObject>().Single();
        if (disk["UniqueId"] is not string id || string.IsNullOrWhiteSpace(id)) return null;
        using var physical = new System.Management.ManagementObjectSearcher(scope,
            "SELECT UniqueId, MediaType FROM MSFT_PhysicalDisk");
        using var devices = physical.Get();
        var candidates = new List<(string? Id, int? MediaType)>();
        foreach (System.Management.ManagementObject device in devices)
        {
            using (device)
            {
                candidates.Add((device["UniqueId"] as string,
                    int.TryParse(device["MediaType"]?.ToString(), out var type) ? type : null));
            }
        }
        return ResolveMediaType(id, candidates);
    }

    internal static int? ResolveMediaType(string diskId, IEnumerable<(string? Id, int? MediaType)> devices)
    {
        if (string.IsNullOrWhiteSpace(diskId)) return null;
        var matches = devices.Where(d => diskId.Equals(d.Id, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        return matches.Length == 1 ? matches[0].MediaType : null;
    }

    internal static int CountAttention(IReadOnlyList<DetectionService.Check> checks)
        => checks.Count(c => string.Equals(c.Status, "attention", StringComparison.OrdinalIgnoreCase));

    internal static IReadOnlyList<DetectionService.Check> Evaluate(BottleneckSnapshot s)
    {
        var checks = new List<DetectionService.Check>(5);

        // 1. CPU 隐藏频率上限
        if (s.MaxFreqCapMHz is { } cap && cap > 0)
            checks.Add(new(Str.T("Str.DiagCpuFreqName"), "attention", Str.T("Str.DiagCpuFreqCapped", cap)));
        else if (s.MaxFreqCapMHz == 0)
            checks.Add(new(Str.T("Str.DiagCpuFreqName"), "ok", Str.T("Str.DiagCpuFreqOk")));
        else
            checks.Add(new(Str.T("Str.DiagCpuFreqName"), "attention", Str.T("Str.DiagCpuFreqUnreadable")));

        // 2. VBS / Hypervisor
        var vbsLabel = s.VbsStatus switch
        {
            2 => Str.T("Str.DiagVbsRunning"),
            1 => Str.T("Str.DiagVbsConfigured"),
            0 => Str.T("Str.DiagVbsOff"),
            _ => Str.T("Str.DiagVbsUnreadable")
        };
        if (s.VbsStatus != 2 && s.HypervisorPresent == true)
            vbsLabel += Str.T("Str.DiagHypervisorPresent");
        checks.Add(new(Str.T("Str.DiagVbsName"), s.VbsStatus == 0 && s.HypervisorPresent == false ? "ok" : "attention", vbsLabel));

        // 3. 大小核电源策略（重点针对混合架构笔记本）
        var (hybridStatus, hybridKey) = s switch
        {
            { HybridCpu: false } => ("ok", "Str.DiagHybridNotApplicable"),
            { HybridCpu: null } => ("attention", "Str.DiagHybridUnreadable"),
            { IsLaptop: true, ProcThrottleMinAc: 100 } => ("attention", "Str.DiagHybridMin100"),
            { HeteroSchedPolicyAc: null } => ("attention", "Str.DiagHybridUnreadable"),
            { HeteroSchedPolicyAc: 5 } => ("attention", "Str.DiagHybridSchedAuto"),
            _ => ("ok", "Str.DiagHybridOk")
        };
        checks.Add(new(Str.T("Str.DiagHybridName"), hybridStatus, Str.T(hybridKey)));

        // 4. 内存通道与换页压力
        var oneModule = s.MemoryTopology.StickCount == 1
            ? Str.T("Str.DiagMemorySinglePrefix", s.MemoryTopology.FormatShort(s.TotalRamGiB)) + " "
            : "";
        var (pressureStatus, pressureMessage) = s switch
        {
            { FreeRamGiB: { } free, UsedRamPercent: { } used } when free < 2.5 && used >= 85
                => ("attention", Str.T("Str.DiagPagingHighPressure", free, used)),
            { FreeRamGiB: { } free, TotalRamGiB: { } total, UsedRamPercent: not null }
                => ("ok", Str.T("Str.DiagPagingOk", free, total)),
            _ => ("attention", Str.T("Str.DiagPagingUnreadable"))
        };
        checks.Add(new(Str.T("Str.DiagPagingName"), pressureStatus, oneModule + pressureMessage));

        // 5. 外部调校与反作弊冲突雷达
        var conflicts = new List<string>();
        if (s.ThrottleStopAndXtuConflict)
            conflicts.Add(Str.T("Str.DiagConflictXtuTs"));
        if (s.ThrottleStopRingCapMHz is { } ringCap && ringCap > 0)
            conflicts.Add(Str.T("Str.DiagConflictRingLock", ringCap));
        if (s.DualAntiCheatActive)
            conflicts.Add(Str.T("Str.DiagConflictDualAc"));

        checks.Add(conflicts.Count > 0
            ? new(Str.T("Str.DiagConflictName"), "attention", string.Join("\uFF1B", conflicts) + "\u3002")
            : new(Str.T("Str.DiagConflictName"), "ok", Str.T("Str.DiagConflictOk")));

        return checks;
    }

    internal static BottleneckSnapshot CaptureSnapshot()
    {
        var hw = HardwareInfoService.Get();
        var memTopo = HardwareInfoService.GetMemoryTopology();
        var pressure = HardwareInfoService.GetMemoryPressure();
        var maxFreq = TryReadActiveAc(ProcFreqMaxGuid);
        var (hypervisor, vbs) = ReadVirtualizationState();
        var minAc = TryReadActiveAc(ProcThrottleMinGuid);
        var schedAc = TryReadActiveAc(HeteroSchedPolicyGuid);
        var (tsXtuConflict, ringCap, dualAc) = ReadExternalConflicts();

        return new BottleneckSnapshot(
            MaxFreqCapMHz: maxFreq,
            HypervisorPresent: hypervisor,
            VbsStatus: vbs,
            IsLaptop: hw.IsLaptop,
            HybridCpu: CpuTopology.HasHybridCores(),
            ProcThrottleMinAc: minAc,
            HeteroSchedPolicyAc: schedAc,
            MemoryTopology: memTopo,
            TotalRamGiB: pressure?.TotalGiB ?? hw.RamGB,
            FreeRamGiB: pressure?.FreeGiB,
            UsedRamPercent: pressure?.UsedPercent,
            ThrottleStopAndXtuConflict: tsXtuConflict,
            ThrottleStopRingCapMHz: ringCap,
            DualAntiCheatActive: dualAc);
    }

    /// <summary>解析 ThrottleStop.ini 当前档位是否把 Ring/L3 缓存上限锁在 36x（3.6 GHz）及以下。</summary>
    internal static int? ParseThrottleStopRingCapMHz(string iniContent)
    {
        if (string.IsNullOrWhiteSpace(iniContent)) return null;
        var profileMatch = Regex.Match(iniContent, @"(?m)^Profile\s*=\s*(\d+)");
        var profile = profileMatch.Success && int.TryParse(profileMatch.Groups[1].Value, out var p) ? p : 0;
        var cacheMatch = Regex.Match(iniContent, $@"(?m)^CacheMinMax{profile}\s*=\s*0x([0-9A-Fa-f]+)");
        if (!cacheMatch.Success) return null;
        if (!int.TryParse(cacheMatch.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var raw))
            return null;
        var maxRatio = raw & 0xFF;
        // Intel MSR 0x620 低字节为 Ring 最大倍频；<=36x（3.6 GHz）在现代桌面/HX 处理器上明显偏低
        return maxRatio is >= 8 and <= 36 ? maxRatio * 100 : null;
    }

    // Read only processor policy for tuning. No process, service or virtualization probes.
    internal static (int? MaxPercent, int? MaxMhz, bool? Hybrid, int? Policy, string? Plan) ReadGameCpu()
    {
        var hybrid = CpuTopology.HasHybridCores();
        try
        {
            var plan = NativePowerSettings.RequireActiveGuid();
            int? Read(string id)
            {
                try { return PowerOption.For(id).Read(plan); }
                catch { return null; }
            }
            var percent = Read("cpu-max-ac");
            var max = Read("cpu-freq-unlock");
            var policy = hybrid == true ? Read("cpu-pcore-sched") : null;
            if (string.Equals(plan, NativePowerSettings.RequireActiveGuid(), StringComparison.OrdinalIgnoreCase))
                return (percent, max, hybrid, policy, plan);
        }
        catch { }
        return (null, null, hybrid, null, null);
    }

    private static int? TryReadActiveAc(string settingGuid)
    {
        try
        {
            var plan = NativePowerSettings.RequireActiveGuid();
            return NativePowerSettings.ReadAc(plan, SubProcessorGuid, settingGuid);
        }
        catch { return null; }
    }

    private static (bool? Hypervisor, int? Vbs) ReadVirtualizationState()
    {
        try { return QueryVirtualizationWmi(); }
        catch { return (null, null); }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (bool? Hypervisor, int? Vbs) QueryVirtualizationWmi()
    {
        bool? hypervisor = null;
        int? vbs = null;
        try
        {
            using var cs = new System.Management.ManagementObjectSearcher("SELECT HypervisorPresent FROM Win32_ComputerSystem");
            using var results = cs.Get();
            foreach (System.Management.ManagementObject mo in results)
            {
                try
                {
                    if (mo["HypervisorPresent"] is bool b) hypervisor = b;
                }
                finally { mo.Dispose(); }
            }
        }
        catch { }

        try
        {
            using var dg = new System.Management.ManagementObjectSearcher(
                @"root\Microsoft\Windows\DeviceGuard",
                "SELECT VirtualizationBasedSecurityStatus FROM Win32_DeviceGuard");
            using var results = dg.Get();
            foreach (System.Management.ManagementObject mo in results)
            {
                try
                {
                    if (int.TryParse(mo["VirtualizationBasedSecurityStatus"]?.ToString(), out var status))
                        vbs = status;
                }
                finally { mo.Dispose(); }
            }
        }
        catch { }

        return (hypervisor, vbs);
    }

    private static (bool TsXtuConflict, int? RingCapMHz, bool DualAntiCheat) ReadExternalConflicts()
    {
        var tsRunning = false;
        var vanguardActive = false;
        var aceActive = false;
        string? tsDir = null;

        try
        {
            foreach (var proc in Process.GetProcesses())
            {
                try
                {
                    var name = proc.ProcessName;
                    if (string.Equals(name, "ThrottleStop", StringComparison.OrdinalIgnoreCase))
                    {
                        tsRunning = true;
                        try { tsDir ??= Path.GetDirectoryName(proc.MainModule?.FileName); } catch { }
                    }
                    else if (string.Equals(name, "vgtray", StringComparison.OrdinalIgnoreCase))
                        vanguardActive = true;
                    else if (string.Equals(name, "SGuard64", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(name, "SGuardSvc64", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(name, "ACE-Tray", StringComparison.OrdinalIgnoreCase))
                        aceActive = true;
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                finally { proc.Dispose(); }
            }
        }
        catch { }

        if (!vanguardActive)
        {
            try
            {
                var vgc = NativeSystem.GetServiceState("vgc");
                if (string.Equals(vgc, "RUNNING", StringComparison.OrdinalIgnoreCase)) vanguardActive = true;
            }
            catch { }
        }

        var xtuRunning = false;
        try
        {
            xtuRunning = string.Equals(NativeSystem.GetServiceState("XTU3SERVICE"), "RUNNING", StringComparison.OrdinalIgnoreCase);
        }
        catch { }

        int? ringCap = null;
        if (tsRunning)
        {
            var candidates = new List<string>();
            if (!string.IsNullOrWhiteSpace(tsDir)) candidates.Add(Path.Combine(tsDir, "ThrottleStop.ini"));
            candidates.Add(@"C:\Tools\ThrottleStop\ThrottleStop.ini");
            foreach (var ini in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    if (!File.Exists(ini)) continue;
                    ringCap = ParseThrottleStopRingCapMHz(File.ReadAllText(ini));
                    if (ringCap is not null) break;
                }
                catch { }
            }
        }

        return (tsRunning && xtuRunning, ringCap, vanguardActive && aceActive);
    }

    [System.Runtime.InteropServices.DefaultDllImportSearchPaths(System.Runtime.InteropServices.DllImportSearchPath.System32)]
    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool GetVolumePathNameW(string lpszFileName, [System.Runtime.InteropServices.Out] char[] lpszVolumePathName, uint cchBufferLength);

    [System.Runtime.InteropServices.DefaultDllImportSearchPaths(System.Runtime.InteropServices.DllImportSearchPath.System32)]
    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceExW(string lpDirectoryName, out ulong lpFreeBytesAvailableToCaller, out ulong lpTotalNumberOfBytes, out ulong lpTotalNumberOfFreeBytes);
}
