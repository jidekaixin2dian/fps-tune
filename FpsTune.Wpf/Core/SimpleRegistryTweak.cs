using Microsoft.Win32;

namespace FpsTune.Wpf.Core;

/// <summary>由单个注册表 DWORD 表示的优化项。检测、备份和写入共用此目标。</summary>
/// <param name="AppliedMessageKey">写入成功后的提示文案资源键，由调用方经 <c>Str.T</c> 解析。</param>
internal sealed record SimpleRegistryTweak(RegistryHive Hive, string Path, string Name, int Value, string AppliedMessageKey,
    bool KeyMustExist = false)
{
    internal static SimpleRegistryTweak? For(string id) => id switch
    {
        "hags" => new(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Control\GraphicsDrivers", "HwSchMode", 2, "Str.TweakHagsApplied"),
        "mpo-off" => new(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\Dwm", "OverlayTestMode", 5, "Str.TweakMpoOffApplied"),
        "prio-separation" => new(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Control\PriorityControl", "Win32PrioritySeparation", 0x28, "Str.TweakPrioSeparationApplied"),
        "wer-off" => new(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\Windows Error Reporting", "Disabled", 1, "Str.TweakWerOffApplied"),
        "transparency-off" => new(RegistryHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "EnableTransparency", 0, "Str.TweakTransparencyOffApplied"),
        "net-throttling-off" => new(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile", "NetworkThrottlingIndex", -1, "Str.TweakNetThrottlingOffApplied"),
        "sys-responsiveness" => new(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile", "SystemResponsiveness", 10, "Str.TweakSysResponsivenessApplied"),
        "paging-exec" => new(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management", "DisablePagingExecutive", 1, "Str.TweakPagingExecApplied"),
        // DirectX 侧的 VRR 优化开关：只影响支持可变刷新率的显示器，不支持时系统自己忽略。
        "dx-vrr-optimize" => new(RegistryHive.CurrentUser, @"Software\Microsoft\DirectX\GraphicsSettings", "VRROptimizeEnable", 1, "Str.TweakDxVrrApplied"),
        // 大系统缓存：把更多空闲内存留给文件系统缓存，内存充裕的机器才有收益。
        "large-system-cache" => new(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management", "LargeSystemCache", 1, "Str.TweakLargeSystemCacheApplied"),
        // 显卡命令抢占实验项：写进去容易，出问题只影响视觉，所以给的是「请还原并重启」这种明确后果。
        "gpu-preemption-off" => new(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Control\GraphicsDrivers\Scheduler", "EnablePreemption", 0, "Str.TweakGpuPreemptionOffApplied"),
        "startup-delay-off" => new(RegistryHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Explorer\Serialize", "StartupDelayInMSec", 0, "Str.TweakStartupDelayOffApplied"),
        "svchost-merge" => new(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Control", "SvcHostSplitThresholdInKB", -1, "Str.TweakSvchostMergeApplied"),
        // NVMe 空闲省电：只有装了 stornvme 的机器才有这个键，没装就跳过，别凭空造键。
        "nvme-idle-power-off" => new(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Services\stornvme\Parameters\Device",
            "IdlePowerMode", 0, "Str.TweakNvmeIdleOffApplied", KeyMustExist: true),
        _ => null
    };
}
