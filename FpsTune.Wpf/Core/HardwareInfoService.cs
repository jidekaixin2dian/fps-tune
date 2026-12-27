using System.Globalization;
using System.Text.RegularExpressions;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using FpsTune.Wpf.Services;

namespace FpsTune.Wpf.Core;

public sealed record HardwareInfo(string Cpu, string Gpu, double RamGB, string Os, bool IsLaptop, bool IsAdmin);

public sealed record MemoryTopology(int StickCount, string? DdrType, int? RunningMHz, int? NominalMHz)
{
    public string FormatShort(double? totalGiB = null)
    {
        var parts = new List<string>(3);
        if (totalGiB is { } g && g > 0) parts.Add($"{g:0.#} GB");
        if (!string.IsNullOrWhiteSpace(DdrType))
            parts.Add(RunningMHz is > 0 ? $"{DdrType}-{RunningMHz}" : DdrType);
        else if (RunningMHz is > 0)
            parts.Add($"{RunningMHz} MHz");
        return parts.Count > 0 ? string.Join(" ", parts) : "RAM";
    }
}

public static class HardwareInfoService
{
    private static HardwareInfo? _cached;
    private static MemoryTopology? _cachedMemoryTopology;
    private static int? _cachedPhysicalCores;

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEM_POWER_STATUS
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public uint BatteryLifeTime;
        public uint BatteryFullLifeTime;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    [DllImport("kernel32.dll")]
    private static extern bool GetSystemPowerStatus(ref SYSTEM_POWER_STATUS lpSystemPowerStatus);

    public static HardwareInfo Get()
    {
        if (_cached is not null)
            return _cached;

        var cpu = GetCpuName();
        var gpu = GetGpuName();
        var ram = GetRamGB();
        var os = GetOsName();
        _cached = new HardwareInfo(cpu, gpu, ram, os, IsLaptop(), AdminHelper.IsAdministrator());
        return _cached;
    }

    /// <summary>是否桌面机（非笔记本）。笔电散热/功耗墙不适合 4x 透明度超级采样。</summary>
    public static bool IsDesktop => !Get().IsLaptop;

    /// <summary>
    /// 是否桌面高端 N 卡（如 5070 Ti / 5080 / 5090 / 4080 / 4090 / 3090）。
    /// 仅用于「透明度 4x」这类重开销推荐；笔电一律不升档。
    /// </summary>
    public static bool IsHighEndNvidia
    {
        get
        {
            if (!IsDesktop)
                return false;
            var gpu = Get().Gpu;
            if (!gpu.Contains("GeForce", StringComparison.OrdinalIgnoreCase)
                && !gpu.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)
                && !gpu.Contains("RTX", StringComparison.OrdinalIgnoreCase))
                return false;
            return gpu.Contains("5090", StringComparison.OrdinalIgnoreCase)
                || gpu.Contains("5080", StringComparison.OrdinalIgnoreCase)
                || gpu.Contains("5070", StringComparison.OrdinalIgnoreCase)
                || gpu.Contains("4090", StringComparison.OrdinalIgnoreCase)
                || gpu.Contains("4080", StringComparison.OrdinalIgnoreCase)
                || gpu.Contains("3090", StringComparison.OrdinalIgnoreCase)
                || gpu.Contains("3080", StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// 内存频率体检：直接走 WMI 查询（不再启动 powershell.exe 子进程），
    /// 对比每条内存的 Speed 与 ConfiguredClockSpeed。
    /// </summary>
    public static (string Status, string Message) GetMemoryCheck()
    {
        try
        {
            var clocks = QueryMemoryClocks();
            var topo = GetMemoryTopology();
            var singlePrefix = topo.StickCount == 1
                ? Str.T("Str.DiagMemorySinglePrefix", topo.FormatShort(Get().RamGB)) + " "
                : string.Empty;

            var check = EvaluateMemoryClocks(clocks);
            return (check.Status, singlePrefix + check.Message);
        }
        catch
        {
            return ("attention", Str.T("Str.DiagMemoryUnknown"));
        }
    }

    internal static (string Status, string Message) EvaluateMemoryClocks(
        IReadOnlyList<(int Speed, int Configured)> clocks)
    {
        foreach (var (speed, configured) in clocks)
            if (speed > 0 && configured > 0 && speed != configured)
                return ("attention", Str.T("Str.DiagMemoryMismatch", configured, speed));
        if (clocks.Count == 0 || clocks.Any(c => c.Speed <= 0 || c.Configured <= 0))
            return ("attention", Str.T("Str.DiagMemoryUnknown"));
        return ("ok", Str.T("Str.DiagMemoryMatch", string.Join("/", clocks.Select(c => c.Speed).Distinct().Order())));
    }

    public static MemoryTopology GetMemoryTopology()
    {
        if (_cachedMemoryTopology is not null) return _cachedMemoryTopology;
        try { _cachedMemoryTopology = QueryMemoryTopology(); }
        catch { _cachedMemoryTopology = new MemoryTopology(0, null, null, null); }
        return _cachedMemoryTopology;
    }

    public static int GetPhysicalCoreCount()
    {
        if (_cachedPhysicalCores.HasValue) return _cachedPhysicalCores.Value;
        try { _cachedPhysicalCores = QueryPhysicalCores(); }
        catch { _cachedPhysicalCores = 0; }
        return _cachedPhysicalCores.Value;
    }

    public static (double TotalGiB, double FreeGiB, double UsedPercent)? GetMemoryPressure()
    {
        try
        {
            var status = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
            if (!GlobalMemoryStatusEx(ref status) || status.ullTotalPhys == 0) return null;
            var total = status.ullTotalPhys / (1024.0 * 1024.0 * 1024.0);
            var free = status.ullAvailPhys / (1024.0 * 1024.0 * 1024.0);
            var usedPct = (1.0 - (double)status.ullAvailPhys / status.ullTotalPhys) * 100.0;
            return (total, free, usedPct);
        }
        catch { return null; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static MemoryTopology QueryMemoryTopology()
    {
        var count = 0;
        var speeds = new List<int>();
        var configured = new List<int>();
        string? ddr = null;
        using var searcher = new System.Management.ManagementObjectSearcher(
            "SELECT Speed, ConfiguredClockSpeed, SMBIOSMemoryType FROM Win32_PhysicalMemory");
        using var results = searcher.Get();
        foreach (System.Management.ManagementObject mo in results)
        {
            try
            {
                count++;
                if (int.TryParse(mo["Speed"]?.ToString(), out var s) && s > 0) speeds.Add(s);
                if (int.TryParse(mo["ConfiguredClockSpeed"]?.ToString(), out var c) && c > 0) configured.Add(c);
                if (ddr is null && int.TryParse(mo["SMBIOSMemoryType"]?.ToString(), out var t))
                {
                    ddr = t switch
                    {
                        34 => "DDR5",
                        35 => "LPDDR5",
                        26 => "DDR4",
                        30 => "LPDDR4",
                        24 => "DDR3",
                        _ => null
                    };
                }
            }
            finally { mo.Dispose(); }
        }
        return new MemoryTopology(
            count,
            ddr,
            configured.Count > 0 ? configured.Max() : null,
            speeds.Count > 0 ? speeds.Max() : null);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int QueryPhysicalCores()
    {
        var cores = 0;
        using var searcher = new System.Management.ManagementObjectSearcher("SELECT NumberOfCores FROM Win32_Processor");
        using var results = searcher.Get();
        foreach (System.Management.ManagementObject mo in results)
        {
            try
            {
                if (int.TryParse(mo["NumberOfCores"]?.ToString(), out var c) && c > 0) cores += c;
            }
            finally { mo.Dispose(); }
        }
        return cores;
    }

    /// <summary>
    /// WMI 查询单独成方法并禁止内联。System.Management 程序集缺失/加载失败时，JIT 会在**方法入栈阶段**
    /// 就抛 FileNotFoundException，调用方方法体里的 try/catch 根本来不及执行（错误日志里
    /// `HardwareInfoService.GetGpuName → FileNotFoundException: System.Management` 就是这个原因，
    /// 后果是整块硬件信息刷不出来）。拆成独立方法后，加载失败会落进调用方的 catch，
    /// 只剩「读不到」而不是「页面挂掉」。
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static List<(int Speed, int Configured)> QueryMemoryClocks()
    {
        var clocks = new List<(int, int)>();
        // WMI 的 searcher/集合/对象都是 COM 资源，必须显式释放（对照 DetectionService 的写法）
        using var searcher = new System.Management.ManagementObjectSearcher(
            "SELECT Speed, ConfiguredClockSpeed FROM Win32_PhysicalMemory");
        using var results = searcher.Get();
        foreach (System.Management.ManagementObject mo in results)
        {
            try
            {
                int.TryParse(mo["Speed"]?.ToString(), out var speed);
                int.TryParse(mo["ConfiguredClockSpeed"]?.ToString(), out var configured);
                clocks.Add((speed, configured));
            }
            finally
            {
                mo.Dispose();
            }
        }
        return clocks;
    }

    public static string GetPcieLinkText()
    {
        try
        {
            return NvidiaTelemetry.Shared.Pcie() ?? Str.T("Str.Unknown");
        }
        catch
        {
            return Str.T("Str.Unknown");
        }
    }

    private static string GetCpuName()
    {
        try
        {
            using var key = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64)
                .OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            return key?.GetValue("ProcessorNameString")?.ToString()?.Trim() ?? Str.T("Str.CpuUnknown");
        }
        catch (Exception ex)
        {
            Services.FailureLog.Record("hardware.cpu-name", ex);
            return Str.T("Str.CpuUnknown");
        }
    }

    /// <summary>
    /// 不能当成"用户实际在用的显卡"的适配器关键词。
    /// "Basic Display"/"基本显示适配器" 必须在这里：装不上显卡驱动、远程会话或虚拟机里，
    /// Win32_VideoController 会多出一条 Microsoft 基本显示适配器，它的 PNPDeviceID 同样以 PCI 开头，
    /// 旧实现按 PCI 优先排序就会把这条假适配器当成主卡上报（诊断报告里出现过
    /// "GPU：Microsoft 基本显示适配器 (+1)"，真实型号反而被折叠进 (+1)）。
    /// </summary>
    internal static readonly string[] VirtualOrBasicGpuKeywords =
    [
        "Basic Render", "Basic Display", "基本显示适配器", "标准 VGA", "Standard VGA",
        "Hyper-V", "Virtual", "RemoteFX", "Indirect"
    ];

    internal static bool IsVirtualOrBasicGpu(string name)
    {
        foreach (var kw in VirtualOrBasicGpuKeywords)
            if (name.Contains(kw, StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    /// <summary>
    /// WMI 的 Name 可能是陈旧友好名（新显卡配旧驱动时常见），注册表 Class 键的
    /// DriverDesc 才是当前驱动写入的准确名称；用 MatchingDeviceId 对齐后以注册表为准。
    /// </summary>
    private static string GetGpuName()
    {
        // Class 驱动键: MatchingDeviceId -> (准确名称, 显存)
        var regMap = new Dictionary<string, (string Desc, long Mem)>(StringComparer.OrdinalIgnoreCase);
        try
        {
            const string classPath = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";
            using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = baseKey.OpenSubKey(classPath);
            if (key is not null)
            {
                foreach (var sub in key.GetSubKeyNames())
                {
                    if (!Regex.IsMatch(sub, @"^00\d\d$"))
                        continue;
                    using var sk = key.OpenSubKey(sub);
                    if (sk is null)
                        continue;
                    var desc = sk.GetValue("DriverDesc")?.ToString();
                    var matchId = sk.GetValue("MatchingDeviceId")?.ToString();
                    if (string.IsNullOrWhiteSpace(desc) || string.IsNullOrWhiteSpace(matchId))
                        continue;
                    var mem = sk.GetValue("HardwareInformation.qwMemorySize");
                    long bytes = mem switch
                    {
                        long l when l > 0 => l,
                        int i when i > 0 => i,
                        _ => 0
                    };
                    regMap[matchId] = (desc.Trim(), bytes);
                }
            }
        }
        catch (Exception ex)
        {
            // 显存信息读不到不影响显卡型号识别；记一条，免得用户报「显存显示不对」时无从查起。
            Services.FailureLog.Record("hardware.gpu-registry", ex);
        }

        // WMI 提供在线设备列表（PNPDeviceID 对齐注册表），过滤虚拟适配器
        try
        {
            var cands = new List<(string Name, bool Pci, string Pnp)>();
            foreach (var (rawName, rawPnp, _) in QueryVideoControllers())
            {
                var name = rawName;
                if (name.Length == 0 || IsVirtualOrBasicGpu(name))
                    continue;
                var pnp = rawPnp;
                // MatchingDeviceId 不含 REV 与实例号，先把 WMI 的 PNP ID 截齐再比对
                var revIdx = pnp.IndexOf("&rev_", StringComparison.OrdinalIgnoreCase);
                if (revIdx > 0)
                    pnp = pnp.Substring(0, revIdx);
                if (regMap.TryGetValue(pnp, out var hit))
                    name = hit.Desc;
                if (IsVirtualOrBasicGpu(name))
                    continue;
                cands.Add((name, pnp.StartsWith("PCI", StringComparison.OrdinalIgnoreCase), pnp));
            }
            if (cands.Count > 0)
            {
                var ordered = cands.OrderByDescending(c => c.Pci).ToList();
                var main = ordered[0].Name;
                if (regMap.TryGetValue(ordered[0].Pnp, out var hit) && hit.Mem > 0)
                    main += $" · {Math.Round(hit.Mem / 1024.0 / 1024.0 / 1024.0)} GB";
                return ordered.Count > 1 ? $"{main} (+{ordered.Count - 1})" : main;
            }
        }
        catch
        {
        }

        // 注册表兜底
        try
        {
            string? basicOnly = null;
            foreach (var hit in regMap.Values)
            {
                if (IsVirtualOrBasicGpu(hit.Desc)) { basicOnly ??= hit.Desc; continue; }
                return hit.Mem > 0 ? $"{hit.Desc} · {Math.Round(hit.Mem / 1024.0 / 1024.0 / 1024.0)} GB" : hit.Desc;
            }
            // 只剩基础显示适配器：如实说明没有显卡驱动，不把系统兜底名当型号。
            if (basicOnly is not null)
                return Str.T("Str.GpuBasicOnly", basicOnly);
        }
        catch
        {
        }
        return Str.T("Str.GpuUnknown");
    }

    /// <summary>
    /// 同 <see cref="QueryMemoryClocks"/>：WMI 访问独立成方法并禁止内联，
    /// 让 System.Management 加载失败落进调用方的 catch，而不是在 GetGpuName 入栈时直接抛出去。
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static List<(string Name, string Pnp, string Driver)> QueryVideoControllers()
    {
        var devices = new List<(string Name, string Pnp, string Driver)>();
        using var searcher = new System.Management.ManagementObjectSearcher(
            "SELECT Name, PNPDeviceID, DriverVersion FROM Win32_VideoController");
        using var results = searcher.Get();
        foreach (System.Management.ManagementObject mo in results)
        {
            try
            {
                devices.Add(((mo["Name"]?.ToString() ?? "").Trim(), (mo["PNPDeviceID"]?.ToString() ?? "").Trim(),
                    (mo["DriverVersion"]?.ToString() ?? "").Trim()));
            }
            finally
            {
                mo.Dispose();
            }
        }
        return devices;
    }

    // NVML 和命令行都只枚举同一厂商的设备。跨厂商或清单缺失时，独占归属无法核实。
    internal static bool NvidiaCoversSystem(int count)
    {
        try { return NvidiaCovers(QueryVideoControllers().Select(d => d.Pnp), count); }
        catch { return false; }
    }

    internal static bool NvidiaCovers(IEnumerable<string> ids, int? count = null)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in ids)
        {
            if (string.IsNullOrWhiteSpace(id) || !id.StartsWith(@"PCI\VEN_10DE&", StringComparison.OrdinalIgnoreCase)
                || !seen.Add(id)) return false;
        }
        return seen.Count is > 0 and <= 64 && (!count.HasValue || seen.Count == count);
    }

    private static double GetRamGB()
    {
        try
        {
            var status = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
            if (GlobalMemoryStatusEx(ref status))
                return Math.Round(status.ullTotalPhys / 1024.0 / 1024.0 / 1024.0, 1);
        }
        catch (Exception ex)
        {
            Services.FailureLog.Record("hardware.ram", ex);
        }
        return 0;
    }

    private static string GetOsName()
    {
        try
        {
            var os = Environment.OSVersion;
            var build = os.Version.Build;
            var productName = "Windows";
            string? currentBuild = null;
            string? currentBuildNumber = null;

            try
            {
                using var key = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64)
                    .OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
                productName = key?.GetValue("ProductName")?.ToString()?.Trim() ?? "Windows";
                currentBuild = key?.GetValue("CurrentBuild")?.ToString();
                currentBuildNumber = key?.GetValue("CurrentBuildNumber")?.ToString();
            }
            catch
            {
            }

            if (WindowsVersionHelper.IsWindows11Build(currentBuild, currentBuildNumber) == true)
                productName = productName.Replace("Windows 10", "Windows 11", StringComparison.OrdinalIgnoreCase);

            return $"{productName} (Build {build})";
        }
        catch
        {
            return "未知系统";
        }
    }

    internal static bool? OnAcPower()
    {
        try
        {
            var status = new SYSTEM_POWER_STATUS();
            return GetSystemPowerStatus(ref status) ? status.ACLineStatus switch
            {
                1 => true, 0 => false, _ => null
            } : null;
        }
        catch { return null; }
    }

    private static bool IsLaptop()
    {
        try
        {
            var status = new SYSTEM_POWER_STATUS();
            if (GetSystemPowerStatus(ref status))
            {
                // BatteryFlag=128 表示无电池；255 表示未知。
                if (status.BatteryFlag != 128 && status.BatteryFlag != 255)
                    return true;
            }
        }
        catch
        {
        }

        try
        {
            // 部分笔记本电池信息不可用时，再通过 PlatformAoAc（现代待机）辅助判断。
            using var key = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64)
                .OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Power");
            return key?.GetValue("PlatformAoAc") is int i && i == 1;
        }
        catch
        {
            return false;
        }
    }
}
