using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Text;
using FpsTune.Wpf.Services;
using Microsoft.Win32;


namespace FpsTune.Wpf.Core;

public static partial class BackupService
{
    internal static (IReadOnlyList<BackupRecord> Targets, bool HasUnselected) FilterRecords(
        IReadOnlyList<BackupRecord> records, HashSet<string>? selection)
    {
        var pending = records.Where(r => !r.Restored).ToList();
        if (selection is null)
            return (pending, false);

        var targets = pending.Where(r => selection.Contains(r.Id)).ToList();
        return (targets, targets.Count != pending.Count);
    }

    // 备份文件位于用户可写目录，还原前必须验证其目标。
    internal static void ValidateRecord(BackupRecord record)
    {
        if (record is null)
            throw new InvalidOperationException("备份记录为空");

        if (record.Id == AutostartBackupId)
        {
            EnsureKind(record, "registry");
            EnsureRegistryFields(record);
            Reject(!string.Equals(record.Hive, RegistryHive.CurrentUser.ToString(), StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(record.Path, AutostartRunKeyPath, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(record.Name, AutostartRunValueName, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(record.ValueKind, RegistryValueKind.String.ToString(), StringComparison.Ordinal),
                "开机自启备份目标字段不匹配");
            EnsureNoSecondary(record);
            return;
        }

        if (record.Id == GpuIdentityService.BackupId)
        {
            EnsureKind(record, "registry");
            EnsureRegistryFields(record);
            EnsureRegistryShape(record, RegistryHive.LocalMachine, "DeviceDesc", RegistryValueKind.String);
            Reject(!GpuIdentityService.IsDevicePath(record.Path) || record.Existed != true
                || record.DeviceFingerprint is null || !Regex.IsMatch(record.DeviceFingerprint, "^[A-F0-9]{64}$"),
                Str.T("Str.GpuIdentityUnavailable"));
            EnsureNoSecondary(record);
            return;
        }

        Reject(!OptimizationCatalog.ItemOrder.Contains(record.Id, StringComparer.Ordinal),
            $"未知优化项: {record.Id}");

        switch (record.Id)
        {
            case "cpu-epp-ac":
            case "cpu-max-ac":
            case "cpu-freq-unlock":
            case "cpu-pcore-sched":
            case "wifi-performance-ac":
            case "disk-awake-ac":
                EnsureNonRegistry(record, "power-setting", allowPower: true);
                RequirePowerTarget(record);
                Reject(record.OldPowerValue is null or < 0 || record.OldPowerValue > PowerOption.For(record.Id).Maximum || record.PostPowerValue is < 0 || record.PostPowerValue > PowerOption.For(record.Id).Maximum,
                    Str.T("Str.PowerBackupTargetInvalid"));
                break;
            case "power-ultimate":
                EnsureNonRegistry(record, "power-plan", allowGuid: true);
                Reject(!Guid.TryParse(record.OldActiveGuid, out var original) || original == Guid.Empty, "原电源计划 GUID 不合法");
                if (record.CreatedPlanGuid is { } created)
                {
                    Reject(!Guid.TryParseExact(created, "D", out var target) || target == Guid.Empty || target == original
                        || IsBuiltInScheme(target), Str.T("Str.PowerBackupTargetInvalid"));
                    Reject(record.PostActiveGuid is { } current && (!Guid.TryParse(current, out var post)
                        || (post != original && post != target)), Str.T("Str.BackupTargetChanged"));
                }
                break;
            case "power-overlay-perf":
                EnsureNonRegistry(record, "power-overlay", allowOverlay: true);
                Reject(!Guid.TryParse(record.OldAcOverlayGuid, out _), Str.T("Str.PowerOverlayBackupInvalid"));
                Reject(record.OldDcOverlayGuid is not null && !Guid.TryParse(record.OldDcOverlayGuid, out _), Str.T("Str.PowerOverlayBackupInvalid"));
                break;
            case "power-tuning":
                EnsureNonRegistry(record, "power-tuning", allowPower: true);
                RequirePowerTarget(record);
                break;
            case "pcie-aspm-off":
                EnsureNonRegistry(record, "power-aspm", allowPower: true);
                RequirePowerTarget(record);
                break;
            case "sysmain-off":
            case "wsearch-off":
                EnsureNonRegistry(record, "service", allowService: true, allowState: true, allowedStates: ["RUNNING", "STOPPED"]);
                var service = record.Id == "sysmain-off" ? "SysMain" : "WSearch";
                Reject(!string.Equals(record.ServiceName, service, StringComparison.Ordinal) ||
                    record.OldStartValue is < 0 or > 4 ||
                    (record.OldStartMode is not null &&
                     record.OldStartMode is not ("boot" or "system" or "auto" or "demand" or "disabled")),
                    "服务还原目标字段不匹配");
                Reject(record.OldDelayedValue is < 0 or > 1 ||
                    record.OldDelayedExisted == true && record.OldDelayedValue is null ||
                    record.PostDelayedValue is < 0 or > 1, Str.T("Str.BackupFormatInvalid"));
                break;
            // Older registry backups keep their original, narrowly scoped restore target.
            case MemoryCompression.Id when record.Kind != "registry":
                EnsureNonRegistry(record, MemoryCompression.Kind, allowState: true, allowedStates: ["on", "off"]);
                Reject(record.PostState is not (null or "on" or "off"), Str.T("Str.BackupFormatInvalid"));
                break;
            case "hibernate-off":
                EnsureNonRegistry(record, "hibernate", allowState: true, allowedStates: new[] { "on", "off" });
                break;
            case "dyntick-off":
                EnsureNonRegistry(record, "bcdedit", allowState: true, allowedStates: new[] { "absent", "no", "yes" });
                break;
            default:
                EnsureKind(record, "registry");
                ValidateRegistryRecord(record);
                break;
        }
    }

    private static void ValidateRegistryRecord(BackupRecord record)
    {
        EnsureRegistryFields(record);
        if (record.Id == MemoryCompression.Id)
        {
            var (hive, path, name, kind) = GetRegistrySpec(record.Id)!.Value;
            EnsureRegistryShape(record, hive, name, kind);
            Reject(!string.Equals(record.Path, path, StringComparison.OrdinalIgnoreCase), Str.T("Str.BackupFormatInvalid"));
            EnsureNoSecondary(record);
            return;
        }
        if (SimpleRegistryTweak.For(record.Id) is { } tweak)
        {
            EnsureRegistryShape(record, tweak.Hive, tweak.Name, RegistryValueKind.DWord);
            EnsureNoSecondary(record);
            Reject(!string.Equals(record.Path, tweak.Path, StringComparison.OrdinalIgnoreCase) ||
                record.Existed && !IsDword(record.OldValue) ||
                record.PostExisted == true && !IsDword(record.PostValue) ||
                tweak.ExistingMax is int max && (!record.Existed || record.MutationState == "legacy" ||
                    ConvertValue(record.OldValue!, RegistryValueKind.DWord) is not int n || n < 0 || n > max),
                Str.T("Str.BackupFormatInvalid"));
            return;
        }
        if (record.Id == "nic-power-save-off")
        {
            EnsureRegistryShape(record, RegistryHive.LocalMachine, "PnPCapabilities", RegistryValueKind.DWord);
            Reject(!Regex.IsMatch(record.Path,
                @"^SYSTEM\\CurrentControlSet\\Control\\Class\\\{4d36e972-e325-11ce-bfc1-08002be10318\}\\\d{4}$",
                RegexOptions.IgnoreCase), Str.T("Str.NicBackupTargetInvalid"));
            EnsureNoSecondary(record);
            return;
        }
        if (record.Id == "gpu-pstate-lock")
        {
            EnsureRegistryShape(record, RegistryHive.LocalMachine, "DisableDynamicPstate", RegistryValueKind.DWord);
            Reject(!Regex.IsMatch(record.Path,
                @"^SYSTEM\\CurrentControlSet\\Control\\Class\\\{4d36e968-e325-11ce-bfc1-08002be10318\}\\[0-9]{4}$",
                RegexOptions.IgnoreCase), "GPU 驱动注册表目标不匹配");
            EnsureNoSecondary(record);
            return;
        }

        if (record.Id == "net-nagle-off")
        {
            EnsureRegistryShape(record, RegistryHive.LocalMachine, "TcpAckFrequency", RegistryValueKind.DWord);
            const string prefix = @"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces\";
            var name = record.Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                ? record.Path[prefix.Length..] : "";
            Reject(!name.StartsWith("{", StringComparison.Ordinal) || !name.EndsWith("}", StringComparison.Ordinal) ||
                !Guid.TryParse(name[1..^1], out _), "网卡接口注册表目标不匹配");
            EnsureSecondary(record, RegistryHive.LocalMachine, record.Path, "TCPNoDelay");
            return;
        }

        string? gamePath = null;
        if (record.Id is "fso-off" or "gpu-pref")
        {
            EnsureExecutablePath(record.Name);
            gamePath = record.Name;
        }
        else if (record.Id == "game-priority")
        {
            const string prefix = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options\";
            const string suffix = @"\PerfOptions";
            Reject(!record.Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
                !record.Path.EndsWith(suffix, StringComparison.OrdinalIgnoreCase),
                "游戏优先级注册表目标不匹配");
            var name = record.Path[prefix.Length..^suffix.Length];
            EnsureExecutableFileName(name);
            gamePath = @"C:\" + name;
        }

        Reject(!CreateBackupRecords(record.Id, gamePath).Any(candidate => SameTarget(record, candidate)),
            "备份注册表目标不在 Capture 白名单中");
    }

    // No built-in plan can be the private GUID allocated for a copied Ultimate plan.
    private static bool IsBuiltInScheme(Guid id) => id.ToString("D") is
        "381b4222-f694-41f0-9685-ff5bb260df2e" or "8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c"
        or "a1841308-3541-4fab-bc81-f71556f20b4a" or "e9a42b02-d5df-448d-aa00-03f14749eb61";

    private static void RequirePowerTarget(BackupRecord record)
    {
        if (record.TargetPlanGuid is null)
            throw new BackupCompatibilityException(Str.T("Str.PowerLegacyTargetUnknown"));
        Reject(!Guid.TryParse(record.TargetPlanGuid, out _), Str.T("Str.PowerBackupTargetInvalid"));
        Reject(record.Kind == "power-tuning" && (!record.OldUsbValue.HasValue || !record.OldBoostValue.HasValue)
            || record.Kind == "power-aspm" && !record.OldAspmValue.HasValue, Str.T("Str.PowerBackupTargetInvalid"));
    }

    private static bool SameTarget(BackupRecord actual, BackupRecord expected)
        => string.Equals(actual.Id, expected.Id, StringComparison.Ordinal) &&
           string.Equals(actual.Kind, expected.Kind, StringComparison.Ordinal) &&
           string.Equals(actual.Hive, expected.Hive, StringComparison.OrdinalIgnoreCase) &&
           string.Equals(actual.Path, expected.Path, StringComparison.OrdinalIgnoreCase) &&
           string.Equals(actual.Name, expected.Name, StringComparison.OrdinalIgnoreCase) &&
           string.Equals(actual.ValueKind, expected.ValueKind, StringComparison.Ordinal) &&
           actual.SecondaryExisted.HasValue == expected.SecondaryExisted.HasValue &&
           string.Equals(actual.SecondaryHive, expected.SecondaryHive, StringComparison.OrdinalIgnoreCase) &&
           string.Equals(actual.SecondaryPath, expected.SecondaryPath, StringComparison.OrdinalIgnoreCase) &&
           string.Equals(actual.SecondaryName, expected.SecondaryName, StringComparison.OrdinalIgnoreCase) &&
           (actual.SecondaryValue is null || (actual.SecondaryExisted == true && actual.SecondaryValue is not null));

    private static void EnsureKind(BackupRecord record, string expected)
        => Reject(!string.Equals(record.Kind, expected, StringComparison.Ordinal),
            $"备份类型与优化项不匹配: {record.Kind}");

    private static void EnsureNonRegistry(BackupRecord record, string kind, bool allowPower = false,
        bool allowService = false, bool allowGuid = false, bool allowState = false,
        bool allowOverlay = false,
        params string[] allowedStates)
    {
        EnsureKind(record, kind);
        Reject(!string.IsNullOrEmpty(record.Hive) || !string.IsNullOrEmpty(record.Path) ||
            !string.IsNullOrEmpty(record.Name) || record.OldValue is not null || record.Existed ||
            record.SecondaryExisted.HasValue || !string.IsNullOrEmpty(record.SecondaryHive) ||
            !string.IsNullOrEmpty(record.SecondaryPath) || !string.IsNullOrEmpty(record.SecondaryName) ||
            record.SecondaryValue is not null ||
            (!allowPower && (record.OldPowerValue.HasValue || record.PostPowerValue.HasValue || record.OldUsbValue.HasValue || record.OldBoostValue.HasValue ||
                             record.OldIdleValue.HasValue || record.OldAspmValue.HasValue)) ||
            (!allowService && (!string.IsNullOrEmpty(record.ServiceName) || record.OldStartValue.HasValue ||
                               !string.IsNullOrEmpty(record.OldStartMode))) ||
            (!allowGuid && !string.IsNullOrEmpty(record.OldActiveGuid)) ||
            (!allowOverlay && (record.OldAcOverlayGuid is not null || record.OldDcOverlayGuid is not null || record.PostAcOverlayGuid is not null)) ||
            (!allowState && !string.IsNullOrEmpty(record.OldState)) ||
            (allowState && (record.OldState is null || !allowedStates.Contains(record.OldState, StringComparer.Ordinal))),
            "非注册表备份包含不匹配的目标字段");
    }

    private static bool IsDword(object? value) => value is int or uint ||
        value is JsonElement { ValueKind: JsonValueKind.Number } e && (e.TryGetInt32(out _) || e.TryGetUInt32(out _));

    private static void EnsureRegistryFields(BackupRecord record)
        => Reject(record.Existed != (record.OldValue is not null) || record.OldPowerValue.HasValue || record.PostPowerValue.HasValue || record.OldUsbValue.HasValue || record.OldBoostValue.HasValue || record.OldIdleValue.HasValue ||
            record.OldAspmValue.HasValue ||
            record.OldAcOverlayGuid is not null || record.OldDcOverlayGuid is not null || record.PostAcOverlayGuid is not null ||
            !string.IsNullOrEmpty(record.ServiceName) || record.OldStartValue.HasValue ||
            !string.IsNullOrEmpty(record.OldStartMode) || !string.IsNullOrEmpty(record.OldActiveGuid) ||
            !string.IsNullOrEmpty(record.OldState), "注册表备份包含其他类型字段");

    private static void EnsureRegistryShape(BackupRecord record, RegistryHive hive, string name, RegistryValueKind kind)
        => Reject(!string.Equals(record.Hive, hive.ToString(), StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(record.Name, name, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(record.ValueKind, kind.ToString(), StringComparison.Ordinal),
            "注册表目标字段不匹配");

    private static void EnsureSecondary(BackupRecord record, RegistryHive hive, string path, string name)
        => Reject(!string.Equals(record.SecondaryHive, hive.ToString(), StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(record.SecondaryPath, path, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(record.SecondaryName, name, StringComparison.OrdinalIgnoreCase) ||
            !record.SecondaryExisted.HasValue ||
            // 「存在却无值」同样非法：还原端会把 null 兜底成 0 写进注册表（如 TCPNoDelay/AllowGameDVR），
            // 这不是「恢复原值」而是改写。本机 Capture 产生不了该形态，只可能来自导入的构造备份。
            (record.SecondaryExisted.Value && record.SecondaryValue is null) ||
            (!record.SecondaryExisted.Value && record.SecondaryValue is not null), "关联注册表目标字段不匹配");

    private static void EnsureNoSecondary(BackupRecord record)
        => Reject(record.SecondaryExisted.HasValue || !string.IsNullOrEmpty(record.SecondaryHive) ||
            !string.IsNullOrEmpty(record.SecondaryPath) || !string.IsNullOrEmpty(record.SecondaryName) ||
            record.SecondaryValue is not null, "备份包含不匹配的关联字段");

    // 还原端与写入端共用同一套游戏可执行文件校验：写入端若比还原端宽松，
    // 会产生还原端拒绝、永远残留的注册表目标（fso-off/gpu-pref/game-priority）。
    internal static void EnsureExecutablePath(string path)
    {
        Reject(!Path.IsPathFullyQualified(path) || path.Contains('\0'), "游戏可执行文件目标不合法");
        EnsureExecutableFileName(Path.GetFileName(path));
    }

    internal static void EnsureExecutableFileName(string name)
        => Reject(string.IsNullOrWhiteSpace(name) || name.Contains('\\') || name.Contains('/') ||
            !string.Equals(Path.GetExtension(name), ".exe", StringComparison.OrdinalIgnoreCase) || name.Contains('\0'),
            "游戏可执行文件目标不合法");

    internal static bool IsValidExecutablePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;
        try { EnsureExecutablePath(path); return true; }
        catch (InvalidOperationException) { return false; }
    }

    private static void Reject(bool invalid, string message)
    {
        if (invalid)
            throw new InvalidOperationException(message);
    }

}
