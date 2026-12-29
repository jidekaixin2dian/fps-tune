using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using FpsTune.Wpf.Services;
using Microsoft.Win32;

namespace FpsTune.Wpf.Core;

public sealed record OptimizationApplyResult(string Id, string Name, bool Ok, bool Changed, bool Skipped, string Message, bool StateUncertain = false, string? Detail = null)
{
    internal OperationIssue? Issue { get; init; }
    internal WriteState Write => StateUncertain ? WriteState.Uncertain : Changed ? WriteState.Confirmed : WriteState.None;
    internal bool NeedsRestart => (Changed || StateUncertain) && OptimizationCatalog.MetadataFor(Id)?.Reboot == true;
}

public static partial class NativeOptimizationEngine
{
    private const string UltimatePowerGuid = "e9a42b02-d5df-448d-aa00-03f14749eb61";

    /// <summary>目标值与现值已经一致时的统一回执（键鼠缓冲与通用注册表写入共用）。</summary>
    private static string AlreadyDoneMessage => Str.T("Str.TweakAlreadyDone");

    // Check the entire selection before capture. A mixed preset must not leave
    // unrelated items applied if the user's driver queue settings were lost.
    internal static void EnsureInputQueueSettings(IEnumerable<string> ids)
    {
        if ((SettingsService.SettingsFileUnreadable || SettingsService.UsingFallbackSettings ||
                SettingsService.Current.InputQueueNeedsConfirmation) &&
            ids.Any(id => InputQueueWriter.ItemIds.Contains(id, StringComparer.OrdinalIgnoreCase)))
            throw new InvalidDataException(Str.T("Str.InputQueueSettingsUnreadable"));
    }

    public static IReadOnlyList<OptimizationApplyResult> ApplyAll(IEnumerable<string> ids, string? gamePath,
        Func<string, IReadOnlyList<BackupRecord>>? beforeApply = null,
        Action<OptimizationApplyResult>? afterApply = null)
    {
        BundledAssets.CheckWritableCatalog();
        var results = new List<OptimizationApplyResult>();
        // 部分 Windows 版本停止 SysMain 后会改变压缩状态。先保存并设置压缩，逆序还原时先恢复服务。
        var ordered = ids.ToList();
        EnsureInputQueueSettings(ordered);
        var service = ordered.IndexOf("sysmain-off");
        var compression = ordered.IndexOf(MemoryCompression.Id);
        if (service >= 0 && compression > service)
        {
            ordered.RemoveAt(compression);
            ordered.Insert(service, MemoryCompression.Id);
        }
        // CPU options can precede the plan switch in catalog order. Apply the
        // switch first so reverse recovery restores every index before deletion.
        var switchIndex = ordered.IndexOf("power-ultimate");
        var firstOption = ordered.FindIndex(PowerOption.TargetsPlan);
        if (firstOption >= 0 && switchIndex > firstOption)
        {
            ordered.RemoveAt(switchIndex);
            ordered.Insert(firstOption, "power-ultimate");
        }
        string? batchPlan = null;
        foreach (var id in ordered)
        {
            var def = OptimizationCatalog.Items.FirstOrDefault(x => x.Id == id);
            if (def is null)
            {
                results.Add(new OptimizationApplyResult(id, id, false, false, false, "未知优化项"));
                continue;
            }

            if (!def.Available)
            {
                results.Add(new(id, def.Name, true, false, true,
                    Str.T("Str.OptItemUnavailable")));
                continue;
            }

            var planOption = PowerOption.TargetsPlan(id);
            if (planOption && switchIndex >= 0 && batchPlan is null)
            {
                results.Add(new(id, def.Name, false, false, true, Str.T("Str.PowerPlanSwitchRequired")));
                continue;
            }
            var stage = "precheck";
            string? createdPlan = null;
            OptimizationApplyResult result;
            try
            {
                var skip = SimpleRegistryTweak.For(id)?.SkipReason();
                if (id == "gpu-pstate-lock" && GpuIdentityService.UniqueNvidiaDriver() is null)
                    skip = Str.T("Str.NoUniqueGpu");
                if (skip is not null)
                {
                    results.Add(new(id, def.Name, false, false, true, skip));
                    continue;
                }
                stage = "capture";
                var records = beforeApply?.Invoke(id);
                stage = "apply";
                if (id == "power-ultimate") createdPlan = records?.FirstOrDefault()?.CreatedPlanGuid;
                if (planOption && records?.FirstOrDefault() is { } option)
                {
                    if (option.Id != id || option.TargetPlanGuid is null ||
                        batchPlan is not null && !batchPlan.Equals(option.TargetPlanGuid, StringComparison.OrdinalIgnoreCase))
                        throw new BeforeWriteConflict();
                    batchPlan ??= option.TargetPlanGuid;
                }
                var (ok, changed, skipped, message) = ApplyOne(def, gamePath, records);
                result = new(id, def.Name, ok, changed, skipped,
                    RecoveryValueGuard.ContainsCredential(message) ? Str.T("Str.OptFailUnknown") : message);
                if (!ok && !skipped)
                    result = result with { Issue = new(stage, FailureKind.Unknown, result.Write) };
            }
            catch (Exception ex)
            {
                result = Failure(def, ex, stage, stage == "apply");
            }
            if (stage == "apply" && afterApply is not null)
            {
                try { afterApply(result); }
                catch (Exception ex)
                {
                    // The pre-write record is durable. Never re-run capture on a failed finalization.
                    result = Failure(def, ex, "finalize", result.Write != WriteState.None);
                }
            }
            // Do not let dependent items re-capture an unrelated plan after
            // a failed, uncertain or unfinalized activation.
            if (id == "power-ultimate")
                batchPlan = result.Ok && !result.Skipped ? (result.Changed ? createdPlan : UltimatePowerGuid) : null;
            results.Add(result);
        }

        return results;
    }

    private static OptimizationApplyResult Failure(OptimizationItemDefinition item, Exception error, string stage, bool started)
    {
        var issue = OperationIssue.From(error, stage, started);
        var hidden = RecoveryValueGuard.ContainsCredential(error.Message);
        var message = hidden ? Str.T("Str.OptFailUnknown") : issue.Cause switch
        {
            FailureKind.Sensitive or FailureKind.TargetChanged or FailureKind.Readback or FailureKind.Integrity => error.Message,
            FailureKind.Backup => Str.T("Str.ActionBackup"),
            _ => OptimizationFailureText.Describe(error)
        };
        var detail = hidden ? error.GetType().Name : OperationDiagnostics.Scrub(error.GetType().Name + ": " + error.Message);
        return new(item.Id, item.Name, false, false, false, message, issue.Write == WriteState.Uncertain, detail)
            { Issue = issue };
    }

    private static (bool Ok, bool Changed, bool Skipped, string Message) ApplyHkcuStringTweaks(
        string path, (string Name, string Value)[] specs, Func<bool, string?> message)
    {
        var changed = false;
        foreach (var (name, value) in specs)
        {
            var cur = RegistryHelper.ReadValue(RegistryHive.CurrentUser, path, name)?.ToString();
            if (cur == value)
                continue;
            RegistryHelper.SetValue(RegistryHive.CurrentUser, path, name, value, RegistryValueKind.String);
            changed = true;
        }
        var msg = message(changed);
        return msg is null
            ? (true, changed, false, "")
            : (true, changed, false, msg);
    }

    private static (bool Ok, bool Changed, bool Skipped, string Message) ApplyStickyKeys()
    {
        var r = ApplyHkcuStringTweaks(@"Control Panel\Accessibility\StickyKeys",
            new[] { ("Flags", "510") }, _ => null);
        var r2 = ApplyHkcuStringTweaks(@"Control Panel\Accessibility\ToggleKeys",
            new[] { ("Flags", "58") }, _ => null);
        var changed = r.Changed || r2.Changed;
        return (true, changed, false, changed ? "粘滞键/切换键弹窗已关闭" : "粘滞键/切换键本已关闭");
    }

    private static (bool Ok, bool Changed, bool Skipped, string Message) ApplyWindowedGamesOpt()
    {
        const string path = @"Software\Microsoft\DirectX\UserGpuPreferences";
        const string name = "DirectXUserGlobalSettings";
        var raw = RegistryHelper.ReadValue(RegistryHive.CurrentUser, path, name)?.ToString();
        var settings = DirectXUserSettings.Parse(raw);
        if (settings.TryGetValue("SwapEffectUpgradeEnable", out var current) && current == "1")
            return (true, false, false, Str.T("Str.WindowedGamesAlreadyOn"));
        settings["SwapEffectUpgradeEnable"] = "1";
        RegistryHelper.SetValue(RegistryHive.CurrentUser, path, name,
            DirectXUserSettings.Merge(settings), RegistryValueKind.String);
        var readback = RegistryHelper.ReadValue(RegistryHive.CurrentUser, path, name)?.ToString();
        if (DirectXUserSettings.TryGet(readback, "SwapEffectUpgradeEnable", out var after) && after == "1")
            return (true, true, false, Str.T("Str.WindowedGamesApplied"));
        throw new ReadbackFailure();
    }

    private static (bool Ok, bool Changed, bool Skipped, string Message) ApplyCapturedNetwork(
        string id, IReadOnlyList<BackupRecord>? records)
    {
        if (records is not { Count: > 0 })
            return (true, false, true, Str.T("Str.NoCapturedNetwork"));
        var writes = new List<(BackupRecord Row, string Name, object? Old, int Target)>();
        foreach (var row in records)
        {
            if (row.Id != id || row.Id == "nic-power-save-off" && row.DeviceFingerprint is null)
                throw new BeforeWriteConflict();
            BackupService.ValidateRecord(row);
            BackupService.VerifyNetworkTarget(row);
            if (id == "nic-power-save-off")
                writes.Add((row, row.Name, row.OldValue, (row.OldValue is int value ? value : 0) | 0x18));
            else
            {
                if (!row.SecondaryExisted.HasValue) throw new BeforeWriteConflict();
                writes.Add((row, row.Name, row.OldValue, 1));
                writes.Add((row, row.SecondaryName!, row.SecondaryValue, 1));
            }
        }
        static bool Matches(BackupRecord row, string name, object? expected)
        {
            var snapshot = RegistryHelper.ReadSnapshot(RegistryHive.LocalMachine, row.Path, name);
            return expected is null ? !snapshot.Existed :
                snapshot.Existed && snapshot.Kind == RegistryValueKind.DWord && Equals(expected, snapshot.Value);
        }
        if (writes.Any(w => !Matches(w.Row, w.Name, w.Old))) throw new BeforeWriteConflict();
        var changed = false;
        foreach (var (row, name, old, target) in writes)
        {
            if (Equals(old, target)) continue;
            BackupService.VerifyNetworkTarget(row);
            if (!Matches(row, name, old)) throw new ReadbackFailure();
            RegistryHelper.SetExisting(RegistryHive.LocalMachine, row.Path, name, target, old is not null);
            changed = true;
            if (!Matches(row, name, target)) throw new ReadbackFailure();
        }
        return (true, changed, false, !changed ? AlreadyDoneMessage :
            Str.T(id == "nic-power-save-off" ? "Str.NicOffDone" : "Str.NagleOffDone", records.Count));
    }

    private static (bool Ok, bool Changed, bool Skipped, string Message) ApplyMouseAccelOff()
    {
        const string path = @"Control Panel\Mouse";
        var changed = false;
        foreach (var name in new[] { "MouseSpeed", "MouseThreshold1", "MouseThreshold2" })
        {
            var cur = RegistryHelper.ReadValue(RegistryHive.CurrentUser, path, name)?.ToString();
            if (cur == "0")
                continue;
            RegistryHelper.SetValue(RegistryHive.CurrentUser, path, name, "0", RegistryValueKind.String);
            changed = true;
        }
        return changed
            ? (true, true, false, "已关闭鼠标加速（注销/重启后完全生效）")
            : (true, false, false, "鼠标加速本已关闭");
    }

    /// <summary>测试用：跑单项应用而不经过 ApplyAll（不建备份、不弹窗、不落收据）。</summary>
    internal static (bool Ok, bool Changed, bool Skipped, string Message) ApplyOneForTest(
        OptimizationItemDefinition item, string? gamePath = null) => ApplyOne(item, gamePath);

    private static (bool Ok, bool Changed, bool Skipped, string Message) ApplyOne(
        OptimizationItemDefinition item, string? gamePath, IReadOnlyList<BackupRecord>? records = null)
    {
        var backup = records?.FirstOrDefault();
        if (SimpleRegistryTweak.For(item.Id) is { } tweak)
        {
            if (tweak.SkipReason() is { } skip)
            {
                if (backup is not null) throw new BeforeWriteConflict();
                return (false, false, true, skip);
            }
            return ApplyFixed(tweak, backup);
        }

        switch (item.Id)
        {
            case "game-mode":
                var gameModeCurrent = RegistryHelper.ReadValue(RegistryHive.CurrentUser, @"Software\Microsoft\GameBar", "AutoGameModeEnabled");
                var allowGameMode = RegistryHelper.ReadValue(RegistryHive.CurrentUser, @"Software\Microsoft\GameBar", "AllowAutoGameMode");
                if (gameModeCurrent?.ToString() == "1" && allowGameMode?.ToString() == "1")
                    return (true, false, false, "游戏模式本就开启");
                if (gameModeCurrent?.ToString() != "1")
                    RegistryHelper.SetValue(RegistryHive.CurrentUser, @"Software\Microsoft\GameBar", "AutoGameModeEnabled", 1, RegistryValueKind.DWord);
                if (allowGameMode?.ToString() != "1")
                    RegistryHelper.SetValue(RegistryHive.CurrentUser, @"Software\Microsoft\GameBar", "AllowAutoGameMode", 1, RegistryValueKind.DWord);
                if (RegistryHelper.ReadValue(RegistryHive.CurrentUser, @"Software\Microsoft\GameBar", "AutoGameModeEnabled")?.ToString() != "1"
                    || RegistryHelper.ReadValue(RegistryHive.CurrentUser, @"Software\Microsoft\GameBar", "AllowAutoGameMode")?.ToString() != "1")
                    throw new IOException("游戏模式写入后读回不一致，已保留还原备份。");
                return (true, true, false, "已开启游戏模式");
            case "dvr-off":
                return ApplyDvrOff();
            case "mouse-accel-off":
                return ApplyMouseAccelOff();
            // 深度不再写死：值来自设置（维护页「键鼠缓冲区深度」），这里只负责夹区间、写、读回。
            case "keyboard-latency":
                return ApplyInputQueueDepth(@"SYSTEM\CurrentControlSet\Services\kbdclass\Parameters",
                    "KeyboardDataQueueSize", SettingsService.Current.KeyboardQueueDepth, backup);
            case "mouse-latency":
                return ApplyInputQueueDepth(@"SYSTEM\CurrentControlSet\Services\mouclass\Parameters",
                    "MouseDataQueueSize", SettingsService.Current.MouseQueueDepth, backup);
            case "keyboard-repeat":
                return ApplyHkcuStringTweaks(@"Control Panel\Keyboard",
                    new[] { ("KeyboardDelay", "0"), ("KeyboardSpeed", "31") },
                    changed => changed ? "键盘重复已提速" : "键盘重复本已最快");
            case "sticky-keys-off":
                return ApplyStickyKeys();
            case "windowed-games-opt":
                return ApplyWindowedGamesOpt();
            case "menu-delay-off":
                return ApplyHkcuStringTweaks(@"Control Panel\Desktop", new[] { ("MenuShowDelay", "0") },
                    changed => changed ? "菜单延迟已归零" : "菜单延迟本已为 0");
            case "net-nagle-off":
            case "nic-power-save-off":
                return ApplyCapturedNetwork(item.Id, records);
            case "mmcss-games":
                return ApplyMmcssGames();
            case "mem-compress-off":
                return MemoryCompression.Disable(backup);
            case "fso-off":
                return ApplyFsoOff(gamePath);
            case "gpu-pref":
                return ApplyGpuPref(gamePath);
            case "sysmain-off":
            case "wsearch-off":
                return DisableService(item.Id == "sysmain-off" ? "SysMain" : "WSearch");
            case "hibernate-off":
                return ApplyHibernateOff();
            case "dyntick-off":
                return ApplyDynamicTickOff();
            case "power-ultimate":
                return ApplyPowerUltimate(backup);
            case "power-overlay-perf":
                return ApplyPowerOverlayPerf(backup);
            case "filter-keys-off":
                return ApplyFilterKeysOff();
            case "cpu-epp-ac":
            case "cpu-max-ac":
            case "cpu-freq-unlock":
            case "cpu-pcore-sched":
            case "wifi-performance-ac":
            case "disk-awake-ac":
                var power = PowerOption.For(item.Id);
                if (backup?.TargetPlanGuid is null || backup.OldPowerValue is null)
                    throw new InvalidOperationException(Str.T("Str.PowerBackupTargetInvalid"));
                return (true, power.Set(backup.TargetPlanGuid, power.Target, backup.OldPowerValue, backup.SavePowerIntent), false, "");
            case "power-tuning":
                return ApplyPowerTuning(backup);
            case "pcie-aspm-off":
                return ApplyPcieAspmOff(backup);
            case "game-priority":
                return ApplyGamePriority(gamePath);
            case "gpu-pstate-lock":
                return ApplyGpuPstateLock(backup);
            default:
                return (false, false, false, "暂未移植：" + item.Id);
        }
    }

    private static (bool Ok, bool Changed, bool Skipped, string Message) ApplyDvrOff()
    {
        var changed = false;

        var hkcu = RegistryHelper.ReadValue(RegistryHive.CurrentUser, @"System\GameConfigStore", "GameDVR_Enabled");
        if (hkcu?.ToString() != "0")
        {
            RegistryHelper.SetValue(RegistryHive.CurrentUser, @"System\GameConfigStore", "GameDVR_Enabled", 0, RegistryValueKind.DWord);
            changed = true;
        }

        var hklm = RegistryHelper.ReadValue(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\GameDVR", "AllowGameDVR");
        if (hklm?.ToString() != "0")
        {
            RegistryHelper.SetValue(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\GameDVR", "AllowGameDVR", 0, RegistryValueKind.DWord);
            changed = true;
        }

        return (true, changed, false, changed ? "已关闭 Xbox 后台录制" : "Xbox 后台录制本就关闭");
    }

    // MMCSS 游戏档位：与 PowerShell 引擎一致，写入游戏任务四项；另外在系统档级别关掉懒模式并常驻，
    // 否则游戏一空闲就被降档，切回画面时又要重新抬优先级。
    private static (bool Ok, bool Changed, bool Skipped, string Message) ApplyMmcssGames()
    {
        const string gamesPath = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\Tasks\Games";
        const string profilePath = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile";
        var targets = new (string Path, string Name, object Value, RegistryValueKind Kind)[]
        {
            (gamesPath, "GPU Priority", 8, RegistryValueKind.DWord),
            (gamesPath, "Priority", 6, RegistryValueKind.DWord),
            (gamesPath, "Scheduling Category", "High", RegistryValueKind.String),
            (gamesPath, "SFIO Priority", "High", RegistryValueKind.String),
            (profilePath, "NoLazyMode", 1, RegistryValueKind.DWord),
            (profilePath, "AlwaysOn", 1, RegistryValueKind.DWord),
        };

        var changed = false;
        foreach (var t in targets)
        {
            var current = RegistryHelper.ReadValue(RegistryHive.LocalMachine, t.Path, t.Name);
            var matches = t.Kind == RegistryValueKind.DWord
                ? current is not null && Convert.ToInt64(current) == Convert.ToInt64(t.Value)
                : string.Equals(current?.ToString(), (string)t.Value, StringComparison.OrdinalIgnoreCase);
            if (matches)
                continue;

            RegistryHelper.SetValue(RegistryHive.LocalMachine, t.Path, t.Name, t.Value, t.Kind);
            changed = true;
        }

        return (true, changed, false, changed ? "MMCSS 游戏档位已拉满" : "本就达标，未改动");
    }

    private static (bool Ok, bool Changed, bool Skipped, string Message) ApplyFsoOff(string? gamePath)
    {
        if (string.IsNullOrWhiteSpace(gamePath))
            return (false, false, true, "缺少游戏路径，已跳过");
        if (!BackupService.IsValidExecutablePath(gamePath))
            return (false, false, true, Str.T("Str.GamePathInvalid"));

        const string flag = "DISABLEDXMAXIMIZEDWINDOWEDMODE";
        const string layersPath = @"Software\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Layers";
        var current = RegistryHelper.ReadValue(RegistryHive.CurrentUser, layersPath, gamePath)?.ToString() ?? "";
        if (current.Contains(flag, StringComparison.OrdinalIgnoreCase))
            return (true, false, false, "本就禁用全屏优化");

        var newValue = (current.TrimEnd() + " " + flag).Trim();
        RegistryHelper.SetValue(RegistryHive.CurrentUser, layersPath, gamePath, newValue, RegistryValueKind.String);
        return (true, true, false, "已禁用全屏优化");
    }

    private static (bool Ok, bool Changed, bool Skipped, string Message) ApplyGpuPref(string? gamePath)
    {
        if (string.IsNullOrWhiteSpace(gamePath))
            return (false, false, true, "缺少游戏路径，已跳过");
        if (!BackupService.IsValidExecutablePath(gamePath))
            return (false, false, true, Str.T("Str.GamePathInvalid"));

        const string prefPath = @"Software\Microsoft\DirectX\UserGpuPreferences";
        var current = RegistryHelper.ReadValue(RegistryHive.CurrentUser, prefPath, gamePath)?.ToString() ?? "";
        if (current.Contains("GpuPreference=2", StringComparison.OrdinalIgnoreCase))
            return (true, false, false, "本就指定高性能 GPU");

        string newValue;
        if (Regex.IsMatch(current, @"GpuPreference=\d"))
            newValue = Regex.Replace(current, @"GpuPreference=\d", "GpuPreference=2");
        else
            newValue = (current.Trim() + ";GpuPreference=2;").TrimStart(';');

        RegistryHelper.SetValue(RegistryHive.CurrentUser, prefPath, gamePath, newValue, RegistryValueKind.String);
        return (true, true, false, "已指定高性能 GPU");
    }

    private static (bool Ok, bool Changed, bool Skipped, string Message) ApplyGamePriority(string? gamePath)
    {
        if (string.IsNullOrWhiteSpace(gamePath))
            return (false, false, true, "缺少游戏路径，已跳过");
        if (!BackupService.IsValidExecutablePath(gamePath))
            return (false, false, true, Str.T("Str.GamePathInvalid"));

        var gameName = Path.GetFileName(gamePath);
        var perfPath = $@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options\{gameName}\PerfOptions";
        return RegistrySetIfDifferent(RegistryHive.LocalMachine, perfPath, "CpuPriorityClass", 3, RegistryValueKind.DWord, "已提高游戏进程优先级");
    }

    private static (bool Ok, bool Changed, bool Skipped, string Message) DisableService(string serviceName)
    {
        var startValue = NativeSystem.GetServiceStartValue(serviceName);
        if (startValue == 4)
            return (true, false, false, $"{serviceName} 本就禁用");

        var r = NativeSystem.Run("sc.exe", "config", serviceName, "start=", "disabled");
        if (!r.Success)
            throw new NativeExecutionException(r);

        // 只改 Start 值不停止运行中的服务，会出现"已禁用但服务仍在跑"；
        // 停止失败不回滚配置，但如实报告完全生效需要重启。
        var state = NativeSystem.GetServiceState(serviceName);
        if (string.Equals(state, "RUNNING", StringComparison.OrdinalIgnoreCase))
        {
            var stop = NativeSystem.Run("sc.exe", "stop", serviceName);
            return stop.Success
                ? (true, true, false, $"已禁用并停止 {serviceName}")
                : (true, true, false, $"已禁用 {serviceName}，但停止运行中的服务失败（{stop.Error.Trim()}）；完全生效需重启");
        }

        return (true, true, false, $"已禁用 {serviceName}");
    }

    private static (bool Ok, bool Changed, bool Skipped, string Message) ApplyHibernateOff()
    {
        if (!NativeSystem.IsHibernateEnabled())
            return (true, false, false, "休眠本就关闭");

        var r = NativeSystem.Run("powercfg.exe", "/h", "off");
        if (!r.Success)
            throw new NativeExecutionException(r);

        return (true, true, false, "已关闭休眠");
    }

    private static (bool Ok, bool Changed, bool Skipped, string Message) ApplyDynamicTickOff()
    {
        DynamicTickState state;
        try
        {
            state = NativeSystem.GetDynamicTickState();
        }
        catch (Exception ex)
        {
            return (false, false, false, ex.Message);
        }

        if (state == DynamicTickState.Yes)
            return (true, false, false, "动态计时器本就禁用");

        var r = NativeSystem.Run("bcdedit.exe", "/set", "{current}", "disabledynamictick", "yes");
        if (!r.Success)
            throw new NativeExecutionException(r);

        return (true, true, false, "已禁用动态计时器");
    }

    private static (bool Ok, bool Changed, bool Skipped, string Message) ApplyPowerUltimate(BackupRecord? backup)
    {
        var active = NativeSystem.GetActivePowerSchemeGuid();
        if (backup is not null && (active is null || !active.Equals(backup.OldActiveGuid, StringComparison.OrdinalIgnoreCase)))
            throw new BeforeWriteConflict();
        if (string.Equals(active, UltimatePowerGuid, StringComparison.OrdinalIgnoreCase))
            return (true, false, false, "本就使用卓越性能电源计划");

        if (backup?.CreatedPlanGuid is not { } newGuid || backup.SaveCreatedPlanFingerprint is not { } saveIdentity)
            throw new BeforeWriteConflict();
        BackupService.ValidateRecord(backup);
        var dup = NativeSystem.Run("powercfg.exe", "-duplicatescheme", UltimatePowerGuid, newGuid);
        if (!dup.Success)
            throw new NativeExecutionException(dup);

        var rename = NativeSystem.Run("powercfg.exe", "-changename", newGuid, "FPS 帧律 · 卓越性能");
        // Persist the exact plan we created before requesting a switch. A later
        // timeout must never grant permission to delete whatever now has this GUID.
        saveIdentity(NativePowerSettings.Fingerprint(newGuid));
        if (!NativePowerSettings.RequireActiveGuid().Equals(active, StringComparison.OrdinalIgnoreCase))
            throw new ReadbackFailure();
        var activate = NativeSystem.Run("powercfg.exe", "-setactive", newGuid);
        if (!activate.Success)
            throw new NativeExecutionException(activate, previousWrite: true);

        var nameNote = rename.Success ? "" : $"；计划命名失败（{NativeDetail(rename)}）";
        return (true, true, false, "已切换到卓越性能（自动创建）" + nameNote);
    }

    private static (bool Ok, bool Changed, bool Skipped, string Message) ApplyPowerOverlayPerf(BackupRecord? backup)
    {
        _ = backup; // 备份在 Capture 阶段完成（原始接电 overlay GUID）
        if (!NativePowerOverlay.IsSupported())
            return (true, false, true, Str.T("Str.PowerOverlayUnsupported"));
        if (NativePowerOverlay.VerifyApplied(NativePowerOverlay.BestPerformance))
            return (true, false, false, Str.T("Str.PowerOverlayAlreadyBest"));
        var error = NativePowerOverlay.Write(NativePowerOverlay.BestPerformance);
        if (error != 0)
            throw new InvalidOperationException(Str.T("Str.PowerOverlayWriteFailed", error));
        if (!NativePowerOverlay.VerifyApplied(NativePowerOverlay.BestPerformance))
            throw new IOException(Str.T("Str.PowerOverlayReadbackMismatch"));
        return (true, true, false, Str.T("Str.PowerOverlayApplied"));
    }

    private static (bool Ok, bool Changed, bool Skipped, string Message) ApplyFilterKeysOff()
    {
        var flags = NativeAccessibility.ReadFlags();
        if (flags is not { } current)
            return (true, false, true, Str.T("Str.FilterKeysUnavailable"));
        if ((current & NativeAccessibility.FkfHotkeyActive) == 0)
            return (true, false, false, Str.T("Str.FilterKeysAlreadyOff"));
        NativeAccessibility.WriteFlags(current & ~(NativeAccessibility.FkfHotkeyActive | NativeAccessibility.FkfConfirmHotkey));
        return (true, true, false, Str.T("Str.FilterKeysApplied"));
    }

    private static (bool Ok, bool Changed, bool Skipped, string Message) ApplyPowerTuning(BackupRecord? backup)
    {
        var plan = backup?.TargetPlanGuid ?? throw new InvalidOperationException("A durable target plan is required.");
        // SUB_USB\USB 选择性暂停=0 + SUB_PROCESSOR\PERFBOOSTMODE=2（激进）。
        // 历史版本的 idle 一对 GUID 无效（powercfg 拒绝，靠忽略退出码掩盖），已移除。
        const string subUsb = "2a737441-1930-4402-8d77-b2bebba308a3";
        const string usbSelectiveSuspend = "48e6b7a6-50f5-4782-a5d4-53bb8f07e226";
        const string subProcessor = "54533251-82be-4824-96c1-47b60b740d00";
        const string perfBoostMode = "be337238-0d82-4146-a960-4f3749d470c7";

        if (backup.OldUsbValue is not int usb || backup.OldBoostValue is not int boost)
            throw new BeforeWriteConflict();
        return ApplyPowerIndices(plan, backup, [
            new(subUsb, usbSelectiveSuspend, usb, 0, "USB3 链路省电"),
            new(subProcessor, perfBoostMode, boost, 2, "处理器性能提升")
        ]);
    }

    private static (bool Ok, bool Changed, bool Skipped, string Message) ApplyPcieAspmOff(BackupRecord? backup)
    {
        if (backup?.TargetPlanGuid is not { } plan || backup.OldAspmValue is not int aspm)
            throw new BeforeWriteConflict();
        return ApplyPowerIndices(plan, backup, [
            new("501a4d13-42af-4429-9fd1-a8218c268e20", "ee12f906-d277-404b-b6da-e5fa1a576df5", aspm, 0, "PCIe")
        ]);
    }

    private sealed record PowerIndex(string Group, string Setting, int Original, int Target, string Label);

    private static (bool Ok, bool Changed, bool Skipped, string Message) ApplyPowerIndices(
        string plan, BackupRecord backup, PowerIndex[] settings)
    {
        var saveIntent = backup.SavePowerIntent ?? throw new BeforeWriteConflict();
        var expected = settings.Select(s => s.Original).ToArray();
        var applied = new List<string>();
        var skipped = new List<string>();
        void CheckSnapshot()
        {
            // Before the first command, an unreadable or changed snapshot is a zero-write
            // conflict. Later failures must keep the partial operation recoverable.
            try
            {
                for (var i = 0; i < settings.Length; i++)
                    if (NativePowerSettings.ReadAc(plan, settings[i].Group, settings[i].Setting) != expected[i])
                        throw new ReadbackFailure();
                if (!string.Equals(NativeSystem.GetActivePowerSchemeGuid(), plan, StringComparison.OrdinalIgnoreCase))
                    throw new ReadbackFailure();
            }
            catch (Exception) when (applied.Count == 0) { throw new BeforeWriteConflict(); }
        }

        CheckSnapshot();
        for (var i = 0; i < settings.Length; i++)
        {
            var setting = settings[i];
            if (setting.Original == setting.Target) continue;
            if (i > 0) CheckSnapshot();
            saveIntent(i, setting.Target);
            try { CheckSnapshot(); }
            catch
            {
                // No command was dispatched. Drop this field even if the new external
                // value happens to equal the planned target.
                saveIntent(i, setting.Original);
                throw;
            }
            var result = NativeSystem.Run("powercfg.exe", "-setacvalueindex", plan, setting.Group,
                setting.Setting, setting.Target.ToString(System.Globalization.CultureInfo.InvariantCulture));
            if (!result.Success)
            {
                var unsupported = IsPowerSettingUnsupported(result);
                if (!result.Started || unsupported) saveIntent(i, setting.Original);
                if (!unsupported) throw new NativeExecutionException(result, previousWrite: applied.Count != 0);
                skipped.Add(setting.Label);
                CheckSnapshot();
                continue;
            }
            applied.Add(setting.Label);
            expected[i] = setting.Target;
            CheckSnapshot();
        }
        var skippedMessage = Str.T("Str.PowerSkippedUnsupported", string.Join("、", skipped));
        if (applied.Count == 0) return skipped.Count == 0
            ? (true, false, false, AlreadyDoneMessage) : (true, false, true, skippedMessage);
        CheckSnapshot();
        var activate = NativeSystem.Run("powercfg.exe", "-setactive", plan);
        if (!activate.Success) throw new NativeExecutionException(activate, previousWrite: true);
        CheckSnapshot();
        var message = backup.Kind == "power-aspm" ? Str.T("Str.PcieAspmOffDone") : $"已调整：{string.Join("、", applied)}";
        return (true, true, false, skipped.Count == 0 ? message : message + " · " + skippedMessage);
    }

    internal static bool IsPowerSettingUnsupported(NativeResult result)
    {
        // NativeSystem 用负退出码表示进程无法启动；即使错误文字包含“找不到”，也不能当成平台不支持。
        if (result.Success || result.ExitCode < 0)
            return false;

        var detail = result.Error + "\n" + result.Output;
        return detail.Contains("not supported", StringComparison.OrdinalIgnoreCase)
               || detail.Contains("not found", StringComparison.OrdinalIgnoreCase)
               || detail.Contains("does not exist", StringComparison.OrdinalIgnoreCase)
               || detail.Contains("不支持", StringComparison.Ordinal)
               || detail.Contains("不存在", StringComparison.Ordinal)
               || detail.Contains("未找到", StringComparison.Ordinal)
               || detail.Contains("找不到", StringComparison.Ordinal);
    }

    internal static string NativeDetail(NativeResult r)
        => string.IsNullOrWhiteSpace(r.Error) ? $"退出码 {r.ExitCode}" : r.Error.Trim();

    internal sealed class BeforeWriteConflict() : IOException(Str.T("Str.BackupTargetChanged"));

    private static (bool Ok, bool Changed, bool Skipped, string Message) ApplyGpuPstateLock(BackupRecord? backup)
    {
        if (backup is null || GpuIdentityService.UniqueNvidiaDriver() is not { } target ||
            backup.DeviceFingerprint != target.Fingerprint || !target.Path.Equals(backup.Path, StringComparison.OrdinalIgnoreCase))
            throw new BeforeWriteConflict();
        return ApplyFixed(new("HKLM", target.Path, "DisableDynamicPstate", "DWord", 1, "Str.PstateApplied", true), backup);
    }

    private static (bool Ok, bool Changed, bool Skipped, string Message) ApplyFixed(SimpleRegistryTweak target, BackupRecord? backup)
    {
        var snapshot = RegistryHelper.ReadSnapshot(target.Hive, target.Path, target.Name);
        if (snapshot.Existed && (snapshot.Kind != RegistryValueKind.DWord || snapshot.Value is not int) ||
            target.ExistingMax is int max && (snapshot.Value is not int old || old < 0 || old > max) ||
            backup is not null && (backup.Path != target.Path || backup.Name != target.Name ||
                backup.Hive != target.Hive.ToString() || backup.Existed != snapshot.Existed || !Equals(backup.OldValue, snapshot.Value)))
            throw new BeforeWriteConflict();
        if (Equals(snapshot.Value, target.Value)) return (true, false, false, AlreadyDoneMessage);
        if (target.KeyMustExist)
            RegistryHelper.SetExisting(target.Hive, target.Path, target.Name, target.Value, target.ExistingMax.HasValue);
        else
            RegistryHelper.SetValue(target.Hive, target.Path, target.Name, target.Value, RegistryValueKind.DWord);
        var actual = RegistryHelper.ReadSnapshot(target.Hive, target.Path, target.Name);
        if (!actual.Existed || actual.Kind != RegistryValueKind.DWord || !Equals(actual.Value, target.Value))
            throw new ReadbackFailure();
        return (true, true, false, Str.T(target.AppliedMessageKey));
    }

    internal sealed class ReadbackFailure() : IOException(Str.T("Str.FixedReadFailed"));

    private static (bool Ok, bool Changed, bool Skipped, string Message) RegistrySetIfDifferent(
        RegistryHive hive, string path, string name, object value, RegistryValueKind kind, string successMessageKey)
    {
        var current = RegistryHelper.ReadValue(hive, path, name);
        if (current is not null && string.Equals(current.ToString(), value.ToString(), StringComparison.OrdinalIgnoreCase))
            return (true, false, false, AlreadyDoneMessage);

        RegistryHelper.SetValue(hive, path, name, value, kind);
        return (true, true, false, Str.T(successMessageKey));
    }

    /// <summary>
    /// 写键鼠缓冲深度：先按 InputQueuePolicy 夹区间并对齐步长，写后读回复核。
    /// 注册表被组策略或驱动安装程序改写时，读回不一致必须报出来，不能当成功。
    /// </summary>
    private static (bool Ok, bool Changed, bool Skipped, string Message) ApplyInputQueueDepth(
        string path, string name, int depth, BackupRecord? backup)
    {
        var value = InputQueuePolicy.Normalize(backup?.PostValue is int locked ? locked : depth);
        var snapshot = RegistryHelper.ReadSnapshot(RegistryHive.LocalMachine, path, name);
        if (snapshot.Existed && (snapshot.Kind != RegistryValueKind.DWord || snapshot.Value is not int) ||
            backup is not null && (backup.Path != path || backup.Name != name ||
                backup.Existed != snapshot.Existed || !Equals(backup.OldValue, snapshot.Value)))
            throw new BeforeWriteConflict();
        var current = snapshot.Value;
        if (current is not null && string.Equals(current.ToString(), value.ToString(), StringComparison.Ordinal))
            return (true, false, false, AlreadyDoneMessage);

        RegistryHelper.SetValue(RegistryHive.LocalMachine, path, name, value, RegistryValueKind.DWord);
        var readback = RegistryHelper.ReadValue(RegistryHive.LocalMachine, path, name)?.ToString();
        if (readback != value.ToString())
            throw new IOException(Str.T("Str.InputQueueReadbackMismatch", value, readback ?? ""));
        return (true, true, false, Str.T("Str.InputQueueDepthApplied", value));
    }

    private static bool TryExtractGuid(string text, out string guid)
    {
        var match = Regex.Match(text,
            @"([0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})");
        if (match.Success)
        {
            guid = match.Groups[1].Value;
            return true;
        }

        guid = "";
        return false;
    }
}
