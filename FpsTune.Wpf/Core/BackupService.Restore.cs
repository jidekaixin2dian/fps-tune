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
    /// <summary>还原系统备份；可按项目或备份文件筛选。省略筛选时遍历全部系统备份。</summary>
    public static RestoreAllResult RestoreSystemBackups(
        IReadOnlyCollection<string>? ids = null, string? onlyBackupFile = null)
        => ids is { Count: 0 } ? new RestoreAllResult() : RestoreBackups(ids, onlyBackupFile);

    /// <summary>只还原一次操作自己的备份和确实改动的项目。</summary>
    internal static RestoreAllResult RestoreOperationBackup(string backupFile, IReadOnlyCollection<string> changedIds)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(backupFile);
        ArgumentNullException.ThrowIfNull(changedIds);
        if (changedIds.Count == 0)
            return new RestoreAllResult();
        return RestoreBackups(changedIds, backupFile);
    }

    private static RestoreAllResult RestoreBackups(IReadOnlyCollection<string>? ids, string? onlyBackupFile,
        RebootComparison? comparison = null)
    {
        Mutex? mutex = null;
        var acquired = false;
        var abandoned = false;
        RestoreAllResult? result = null;
        try
        {
            mutex = new Mutex(initiallyOwned: false, name: RestoreMutexName);
            try
            {
                acquired = mutex.WaitOne(RestoreMutexWaitTimeoutOverride ?? RestoreMutexWaitTimeout);
            }
            catch (AbandonedMutexException)
            {
                // WaitOne 发生 AbandonedMutexException 时所有权已经交给当前调用；
                // 继续由 journal 守卫接管，但把异常退出事实报告给调用方。
                acquired = true;
                abandoned = true;
            }

            if (!acquired)
            {
                result = new RestoreAllResult();
                result.Failures.Add("等待还原互斥超时，未执行任何还原；请稍后重试。");
                return result;
            }

            if (RebootComparison.Pending)
            {
                var pending = RebootComparison.Load();
                if ((ids is null || ids.Contains(pending.ItemId)) && (pending.OperationId != comparison?.OperationId
                    || pending.BackupName != comparison.BackupName || pending.ItemId != comparison.ItemId))
                {
                    result = new RestoreAllResult();
                    result.Failures.Add(Str.T("Str.RebootAlreadyPending"));
                    return result;
                }
            }
            result = RestoreAllCore(ids, onlyBackupFile, comparison);
            if (abandoned)
                result.Failures.Insert(0, "检测到上次还原进程异常退出，已接管互斥；请核对还原结果与未决标记。");
            return result;
        }
        catch (AbandonedMutexException)
        {
            // 某些运行时可能在外层传播遗弃异常；此时同样不应继续无锁写入。
            result ??= new RestoreAllResult();
            result.Failures.Add("还原互斥被遗弃且无法安全接管，未执行还原；请人工核实。");
            return result;
        }
        catch (Exception ex)
        {
            result ??= new RestoreAllResult();
            result.Failures.Add("还原互斥初始化失败，未执行还原：" + PrivacyScrub.Sanitize(ex.Message));
            return result;
        }
        finally
        {
            if (acquired && mutex is not null)
            {
                try
                {
                    mutex.ReleaseMutex();
                }
                catch (Exception ex)
                {
                    result?.Failures.Add("还原互斥释放失败：" + PrivacyScrub.Sanitize(ex.Message));
                }
            }
            mutex?.Dispose();
        }
    }

    private static RestoreAllResult RestoreAllCore(
        IReadOnlyCollection<string>? ids, string? onlyBackupFile, RebootComparison? comparison)
    {
        HashSet<string>? selection = null;
        if (ids is not null)
            selection = new HashSet<string>(ids, StringComparer.Ordinal);

        Directory.CreateDirectory(BackupDir);
        var result = new RestoreAllResult();
        RestoreInFlight? inFlight;
        if (!TryLoadRestoreJournal(out inFlight, out var journalError))
        {
            result.Failures.Add("还原未决标记读取失败：" + journalError + "；需人工核实，已跳过自动还原。");
            return result;
        }

        var allFiles = Directory.GetFiles(BackupDir, "*.json")
            .Where(IsCSharpBackupFile)
            .OrderByDescending(File.GetLastWriteTime)
            .ToList();

        // 定向锚定：只允许还原调用方明确指定的那一份备份，且必须位于本机备份目录内。
        // 用户可写目录里的任意路径都不能成为还原目标。
        string? anchoredFile = null;
        if (onlyBackupFile is not null)
        {
            if (string.IsNullOrWhiteSpace(onlyBackupFile)
                || !Path.IsPathFullyQualified(onlyBackupFile)
                || !IsSafeBackupFilePath(onlyBackupFile))
            {
                result.Failures.Add("指定的备份文件不合法（必须是本机备份目录内的备份文件），未执行任何还原。");
                return result;
            }

            anchoredFile = Path.GetFullPath(onlyBackupFile);
            if (!File.Exists(anchoredFile))
            {
                result.Failures.Add(
                    $"指定的备份文件不存在（可能已被还原或改名）：{Path.GetFileName(anchoredFile)}");
                return result;
            }

            if (!allFiles.Any(file => SameBackupPath(file, anchoredFile)))
            {
                result.Failures.Add(
                    $"指定的文件不是可还原的 FpsTune 备份（命名或内容不匹配）：{Path.GetFileName(anchoredFile)}");
                return result;
            }
        }

        if (inFlight is { } marker)
        {
            var markerPath = Path.Combine(BackupDir, marker.BackupFile);
            var markerFile = allFiles.FirstOrDefault(file => string.Equals(
                Path.GetFileName(file), marker.BackupFile, StringComparison.OrdinalIgnoreCase));
            if (!IsSafeBackupFilePath(markerPath) || markerFile is null)
            {
                result.Failures.Add(
                    $"还原未决标记指向未知或不存在的备份文件「{marker.BackupFile}」；需人工核实，已跳过自动还原。");
                return result;
            }

            List<BackupRecord>? markerRecords;
            try
            {
                markerRecords = ReadRecords(markerFile, requireLocalOrigin: true);
            }
            catch (Exception ex)
            {
                result.Failures.Add(
                    $"{marker.BackupFile}: 未决还原标记无法核对（{ex.Message}）；需人工核实，已跳过自动还原。");
                return result;
            }

            if (markerRecords is null
                || marker.RecordIndex < 0
                || marker.RecordIndex >= markerRecords.Count)
            {
                result.Failures.Add(
                    $"{marker.BackupFile} / {marker.RecordId}: 未决还原标记与备份记录不一致；需人工核实，已跳过自动还原。");
                return result;
            }

            var markedRecord = markerRecords[marker.RecordIndex];
            if (markedRecord is null
                || !string.Equals(markedRecord.Id, marker.RecordId, StringComparison.Ordinal)
                || !string.Equals(RecordFingerprint(markedRecord), marker.RecordFingerprint, StringComparison.OrdinalIgnoreCase))
            {
                result.Failures.Add(
                    $"{marker.BackupFile} / {marker.RecordId}: 未决还原标记与备份记录不一致；需人工核实，已跳过自动还原。");
                return result;
            }

            if (!markedRecord.Restored)
            {
                // 这是系统写入结果不确定的 durable marker；必须在读取/写入任何其他备份记录前停止，
                // 且绝不能让其他文件的成功项清掉它，否则下一次会重复覆盖用户后续修改。
                result.Failures.Add(
                    $"{marker.BackupFile} / {marker.RecordId}: 检测到上次未决还原，系统写入结果不确定；需人工核实，已跳过且绝不重复还原。");
                return result;
            }

            try
            {
                // 只有 marker 指向的记录已经成功持久化 Restored，才允许清除 marker。
                ClearRestoreJournal(marker.Original);
                inFlight = null;
            }
            catch (Exception ex)
            {
                result.Failures.Add(
                    $"{marker.BackupFile} / {marker.RecordId}: 还原已持久化但未决标记清理失败（{ex.Message}）；需人工核实，已跳过自动还原。");
                return result;
            }
        }

        var files = anchoredFile is null
            ? allFiles
            : allFiles.Where(file => SameBackupPath(file, anchoredFile)).ToList();

        var consumed = new List<string>();

        foreach (var file in files)
        {
            var fileName = Path.GetFileName(file);
            List<BackupRecord>? records;
            try
            {
                records = ReadRecords(file, requireLocalOrigin: true);
            }
            catch (BackupCompatibilityException ex)
            {
                result.Failures.Add($"{fileName}: {ex.Message}");
                continue;
            }
            catch (Exception ex)
            {
                // 解析失败的文件不可能再被本版本还原，永久报失败只会堵死汇总；
                // 改名 .stale 归档（保留原始字节供人工检查）并一次性告知。
                ArchiveStale(file, $"备份文件无法解析（{ex.Message}）", result);
                continue;
            }

            if (records is null || records.Count == 0)
            {
                ArchiveStale(file, "备份内容为空", result);
                continue;
            }

            var fileFailed = false;
            var incompatible = new HashSet<BackupRecord>();

            // 先校验尚未还原的记录，避免后面的篡改记录导致前面的记录先写入系统。
            foreach (var record in records)
            {
                if (record is null)
                {
                    fileFailed = true;
                    result.Failures.Add($"{Path.GetFileName(file)}: 备份包含空记录");
                    continue;
                }
                if (record.Restored)
                    continue;

                try
                {
                    ValidateRecord(record);
                    // 压缩项在下方即将还原时读回。此时同批的 SysMain 已先恢复，
                    // 即使系统接口不可用也只保留这一项待重试，不阻断其他有效记录。
                    if (record.Kind != MemoryCompression.Kind && (selection is null || selection.Contains(record.Id)))
                        VerifyRestorableState(record);
                }
                catch (BackupCompatibilityException ex)
                {
                    incompatible.Add(record);
                    if (selection is null || selection.Contains(record.Id)) result.Failures.Add($"{fileName} / {record.Id}: {ex.Message}");
                }
                catch (Exception ex)
                {
                    fileFailed = true;
                    result.Failures.Add($"{Path.GetFileName(file)} / {record.Id}: {ex.Message}");
                }
            }

            if (fileFailed)
                continue;

            if (anchoredFile is not null && selection is not null)
            {
                result.PreviouslyRestored.AddRange(records.Where(record => record.Restored && selection.Contains(record.Id))
                    .Select(record => (file, record.Id)));
            }

            // 按选择过滤：已还原的记录不再执行，文件里还有未选中的待还原记录时不消费。
            var (targets, _) = FilterRecords(records, selection);
            if (targets.Count == 0)
            {
                // 兼容早期部分还原留下的全已还原 JSON：补做审计归档。
                if (records.All(r => r.Restored))
                    consumed.Add(file);
                continue;
            }

            foreach (var record in targets.Reverse().Where(r => !incompatible.Contains(r)))
            {
                try
                {
                    // 逆序执行到此处时，同批的电源细项已经还原。指纹不符时尚未写系统，不留未决标记。
                    if (record.Kind == "power-plan" && record.CreatedPlanGuid is { } plan &&
                        (record.CreatedPlanFingerprint is null || NativePowerSettings.Fingerprint(plan) != record.CreatedPlanFingerprint))
                        throw new BackupCompatibilityException(Str.T("Str.BackupTargetChanged"));
                    VerifyRestorableState(record);
                }
                catch (Exception ex) { result.Failures.Add($"{fileName} / {record.Id}: {ex.Message}"); continue; }
                var recordIndex = records.IndexOf(record);
                byte[] journal;
                try
                {
                    journal = WriteRestoreJournal(file, recordIndex, record);
                }
                catch (Exception ex)
                {
                    fileFailed = true;
                    result.Failures.Add(
                        $"{fileName} / {record.Id}: 还原前进度标记无法保存（{ex.Message}），未写入系统。");
                    return result;
                }

                try
                {
                    try { RestoreAndMark(record, verifyOriginal: comparison is not null); }
                    catch (NativeOptimizationEngine.BeforeWriteConflict ex) when (RestoreRecordOverride is null &&
                        record.Kind is "power-setting" or "power-plan" or "power-tuning" or "power-aspm")
                    {
                        // The last probe rejected the target before this row dispatched
                        // any command. A previous field write must never enter this path.
                        ClearRestoreJournal(journal);
                        result.Failures.Add($"{fileName} / {record.Id}: {ex.Message}");
                        continue;
                    }
                    result.Restored.Add((file, record.Id));

                    // 每项都先持久化 Restored，再清理未决标记；任一步失败都留下标记，
                    // 下次只报告人工核实，绝不再次覆盖系统值。
                    var json = SerializeRecords(file, records);
                    PersistRestoreProgress(file, json);
                    ClearRestoreJournal(journal);
                }
                catch (Exception ex)
                {
                    fileFailed = true;
                    result.Failures.Add(
                        $"{fileName} / {record.Id}: 还原后状态无法确定（{ex.Message}）；需人工核实，未再次尝试。");
                    // journal 仍指向本记录；本批次必须立即停止，避免后续文件清掉 marker。
                    return result;
                }
            }

            // 只有全部待还原记录成功后才消费为 .restored；部分成功保留 JSON 及逐条状态。
            if (!fileFailed && !records.Any(r => !r.Restored))
                consumed.Add(file);
        }

        // 消费备份：重命名为 .restored（保留文件供审计，不删除）；重名时加时间戳后缀。
        foreach (var file in consumed)
        {
            try
            {
                var renamed = file + ".restored";
                if (File.Exists(renamed))
                {
                    result.Failures.Add($"{Path.GetFileName(file)}: 目标 .restored 文件已存在，未覆盖");
                    continue;
                }
                File.Move(file, renamed);
            }
            catch (Exception ex)
            {
                result.Failures.Add($"{Path.GetFileName(file)}: 还原后备份文件改名失败（{ex.Message}）");
            }
        }

        return result;
    }

    /// <summary>
    /// 把永远不可能产生还原的备份（空内容/无法解析）改名 .stale 归档：
    /// 退出备份清单、保留下原始字节供人工检查，避免每次一键还原都重复报失败。
    /// </summary>
    private static void ArchiveStale(string file, string reason, RestoreAllResult result)
    {
        try
        {
            var renamed = file + ".stale";
            if (File.Exists(renamed))
            {
                result.Failures.Add($"{Path.GetFileName(file)}: {reason}；目标 .stale 文件已存在，未覆盖");
                return;
            }
            File.Move(file, renamed);
            result.ArchivedStale.Add($"{Path.GetFileName(file)}（{reason}）");
        }
        catch (Exception ex)
        {
            result.Failures.Add($"{Path.GetFileName(file)}: {reason}；归档改名失败（{ex.Message}）");
        }
    }

    private static void RestoreAndMark(BackupRecord record, bool verifyOriginal)
    {
        if (RestoreRecordOverride is not null)
            RestoreRecordOverride(record);
        else
            RestoreOne(record);
        if (verifyOriginal) VerifyRestorableState(record, RequiredState.Original);
        record.Restored = true;
    }

    private static void RestoreOne(BackupRecord r)
    {
        ValidateRecord(r);
        switch (r.Kind)
        {
            case "registry":
                RestoreRegistry(r);
                break;
            case "service":
                RestoreService(r);
                break;
            case "power-plan":
                RestorePowerPlan(r);
                break;
            case "power-setting":
                PowerOption.For(r.Id).Set(r.TargetPlanGuid!, r.OldPowerValue!.Value,
                    r.MutationState == "legacy" ? null : r.PostPowerValue ?? r.OldPowerValue);
                break;
            case "power-overlay":
                RestorePowerOverlay(r);
                break;
            case "power-tuning":
                RestorePowerTuning(r);
                break;
            case "power-aspm":
                RestorePowerAspm(r);
                break;
            case MemoryCompression.Kind:
                MemoryCompression.Restore(r);
                break;
            case "hibernate":
                RestoreHibernate(r);
                break;
            case "bcdedit":
                RestoreBcdedit(r);
                break;
            default:
                throw new InvalidOperationException("不支持的备份记录类型: " + r.Kind);
        }
    }

    private static void RestoreRegistry(BackupRecord r)
    {
        var hive = Enum.Parse<RegistryHive>(r.Hive);
        var kind = Enum.Parse<RegistryValueKind>(r.ValueKind);
        var fixedTarget = SimpleRegistryTweak.For(r.Id);
        if (r.Existed)
        {
            var old = ConvertValue(r.OldValue ?? throw new InvalidDataException(Str.T("Str.BackupFormatInvalid")), kind);
            if (fixedTarget?.KeyMustExist == true || r.Id is "gpu-pstate-lock" or "net-nagle-off" or "nic-power-save-off")
                RegistryHelper.SetExisting(hive, r.Path, r.Name, (int)old, fixedTarget?.ExistingMax.HasValue == true);
            else RegistryHelper.SetValue(hive, r.Path, r.Name, old, kind);
        }
        else RegistryHelper.DeleteValue(hive, r.Path, r.Name);
        if (fixedTarget is not null || r.Id == "gpu-pstate-lock")
        {
            var check = RegistryHelper.ReadSnapshot(hive, r.Path, r.Name);
            if (check.Existed != r.Existed || r.Existed && (check.Kind != kind || !SameValue(check.Value, r.OldValue)))
                throw new NativeOptimizationEngine.ReadbackFailure();
        }

        // 第二个关联值（AllowAutoGameMode / AllowGameDVR 策略）按原值恢复；
        // 旧版本备份没有 SecondaryExisted 字段时保持不动，避免覆盖或误删用户原有设置。
        if (r.SecondaryExisted.HasValue && !string.IsNullOrEmpty(r.SecondaryHive))
        {
            var secHive = Enum.Parse<RegistryHive>(r.SecondaryHive);
            if (r.SecondaryExisted.Value && r.Id == "net-nagle-off")
                RegistryHelper.SetExisting(secHive, r.SecondaryPath!, r.SecondaryName!,
                    (int)ConvertValue(r.SecondaryValue!, RegistryValueKind.DWord), false);
            else if (r.SecondaryExisted.Value)
                // EnsureSecondary 已拒绝「存在却无值」（那只可能来自导入的构造备份）；
                // 这里不再兜底 0——那会把「恢复原值」变成改写注册表。
                RegistryHelper.SetValue(secHive, r.SecondaryPath!, r.SecondaryName!,
                    ConvertValue(r.SecondaryValue!, RegistryValueKind.DWord), RegistryValueKind.DWord);
            else
                RegistryHelper.DeleteValue(secHive, r.SecondaryPath!, r.SecondaryName!);
        }
    }

    private static void RestoreService(BackupRecord r)
    {
        if (string.IsNullOrWhiteSpace(r.ServiceName))
            throw new InvalidOperationException("备份缺少服务名称");

        var mode = r.OldStartMode;
        if (string.IsNullOrWhiteSpace(mode))
        {
            mode = r.OldStartValue switch
            {
                0 => "boot",
                1 => "system",
                2 => "auto",
                3 => "demand",
                4 => "disabled",
                _ => throw new InvalidDataException(Str.T("Str.BackupFormatInvalid"))
            };
        }

        // sc.exe 的参数中间必须保留空格，例如 "start= demand"。
        EnsureNativeSuccess(
            NativeSystem.Run("sc.exe", "config", r.ServiceName, "start=", mode),
            $"还原 {r.ServiceName} 启动类型");
        if (r.OldDelayedExisted.HasValue)
        {
            var path = @"SYSTEM\CurrentControlSet\Services\" + r.ServiceName;
            if (r.OldDelayedExisted.Value)
                RegistryHelper.SetValue(RegistryHive.LocalMachine, path, "DelayedAutostart", r.OldDelayedValue!.Value, RegistryValueKind.DWord);
            else RegistryHelper.DeleteValue(RegistryHive.LocalMachine, path, "DelayedAutostart");
        }

        // 备份时若服务在运行，还原启动类型后把它拉回运行状态。
        // 旧版本备份没有 OldState（null）时保持不动；服务已在运行也不重复 start。
        if (string.Equals(r.OldState, "RUNNING", StringComparison.OrdinalIgnoreCase))
        {
            var state = NativeSystem.GetServiceState(r.ServiceName);
            if (!string.Equals(state, "RUNNING", StringComparison.OrdinalIgnoreCase))
                EnsureNativeSuccess(
                    NativeSystem.Run("sc.exe", "start", r.ServiceName),
                    $"还原 {r.ServiceName} 运行状态");
        }
    }

    private static void RestorePowerPlan(BackupRecord r)
    {
        if (string.IsNullOrWhiteSpace(r.OldActiveGuid))
            throw new InvalidOperationException("备份缺少原电源计划 GUID");

        // A switch may already have taken effect even if its reply was lost.
        // Check again after publishing the journal and do not repeat that write.
        var active = NativePowerSettings.RequireActiveGuid();
        var switched = !active.Equals(r.OldActiveGuid, StringComparison.OrdinalIgnoreCase);
        if (switched)
        {
            if (r.CreatedPlanGuid is not null &&
                (!active.Equals(r.CreatedPlanGuid, StringComparison.OrdinalIgnoreCase) ||
                 !active.Equals(r.PostActiveGuid, StringComparison.OrdinalIgnoreCase)))
                throw new NativeOptimizationEngine.BeforeWriteConflict();
            EnsureNativeSuccess(
                NativeSystem.Run("powercfg.exe", "-setactive", r.OldActiveGuid),
                "还原原电源计划");
        }
        if (!string.Equals(NativePowerSettings.RequireActiveGuid(), r.OldActiveGuid, StringComparison.OrdinalIgnoreCase))
            throw PowerRestoreConflict(switched);
        if (r.CreatedPlanGuid is not null)
        {
            if (NativePowerSettings.Fingerprint(r.CreatedPlanGuid) != r.CreatedPlanFingerprint ||
                !NativePowerSettings.RequireActiveGuid().Equals(r.OldActiveGuid, StringComparison.OrdinalIgnoreCase))
                throw PowerRestoreConflict(switched);
            EnsureNativeSuccess(NativeSystem.Run("powercfg.exe", "-delete", r.CreatedPlanGuid), Str.T("Str.PowerRestoreSetting"));
        }
    }

    private static void RestorePowerOverlay(BackupRecord r)
    {
        // 备份记录的是接电 overlay；用电池时的偏差已在该项副作用中说明。
        if (!Guid.TryParse(r.OldAcOverlayGuid, out var target))
            throw new InvalidOperationException(Str.T("Str.PowerOverlayBackupMissing"));
        var error = NativePowerOverlay.Write(target);
        if (error != 0)
            throw new InvalidOperationException(Str.T("Str.PowerOverlayWriteFailed", error));
        if (!NativePowerOverlay.VerifyApplied(target))
            throw new InvalidOperationException(Str.T("Str.PowerOverlayReadbackMismatch"));
    }

    private static void RestorePowerTuning(BackupRecord r)
    {
        RequirePowerTarget(r);
        var wroteUsb = RestoreAcValue(r, "2a737441-1930-4402-8d77-b2bebba308a3", "48e6b7a6-50f5-4782-a5d4-53bb8f07e226", r.OldUsbValue!.Value, r.PostUsbValue);
        RestoreAcValue(r, "54533251-82be-4824-96c1-47b60b740d00", "be337238-0d82-4146-a960-4f3749d470c7", r.OldBoostValue!.Value, r.PostBoostValue, wroteUsb);
        VerifyRestorableState(r, RequiredState.Original);
        ReapplyIfActive(r.TargetPlanGuid!);
    }

    private static void RestorePowerAspm(BackupRecord r)
    {
        RequirePowerTarget(r);
        RestoreAcValue(r, "501a4d13-42af-4429-9fd1-a8218c268e20", "ee12f906-d277-404b-b6da-e5fa1a576df5", r.OldAspmValue!.Value, r.PostAspmValue);
        VerifyRestorableState(r, RequiredState.Original);
        ReapplyIfActive(r.TargetPlanGuid!);
    }

    private static IOException PowerRestoreConflict(bool priorWrite) => priorWrite
        ? new BackupCompatibilityException(Str.T("Str.BackupTargetChanged"))
        : new NativeOptimizationEngine.BeforeWriteConflict();

    private static bool RestoreAcValue(BackupRecord row, string group, string setting, int original, int? target,
        bool priorWrite = false)
    {
        var plan = row.TargetPlanGuid!;
        var current = NativePowerSettings.ReadAc(plan, group, setting);
        if (current == original) return false;
        if (row.MutationState != "legacy" && current != target)
            throw PowerRestoreConflict(priorWrite);
        SetAcValue(plan, group, setting, original);
        return true;
    }

    private static void ReapplyIfActive(string plan)
    {
        if (string.Equals(NativePowerSettings.RequireActiveGuid(), plan, StringComparison.OrdinalIgnoreCase))
            EnsureNativeSuccess(NativeSystem.Run("powercfg.exe", "-setactive", plan), Str.T("Str.ReapplyPowerPlan"));
    }

    private static void SetAcValue(string plan, string subgroup, string setting, int value)
        => EnsureNativeSuccess(NativeSystem.Run("powercfg.exe", "-setacvalueindex", plan, subgroup, setting,
            value.ToString(System.Globalization.CultureInfo.InvariantCulture)), Str.T("Str.PowerRestoreSetting"));

    private static void RestoreHibernate(BackupRecord r)
    {
        switch (r.OldState?.ToLowerInvariant())
        {
            case "on":
                EnsureNativeSuccess(NativeSystem.Run("powercfg.exe", "/h", "on"), "重新开启休眠");
                break;
            case "off":
                break;
            default:
                throw new InvalidOperationException("备份缺少有效的休眠状态");
        }
    }

    private static void RestoreBcdedit(BackupRecord r)
    {
        switch (r.OldState?.ToLowerInvariant())
        {
            case "yes":
                EnsureNativeSuccess(
                    NativeSystem.Run("bcdedit.exe", "/set", "{current}", "disabledynamictick", "yes"),
                    "还原 disabledynamictick=yes");
                break;
            case "no":
                EnsureNativeSuccess(
                    NativeSystem.Run("bcdedit.exe", "/set", "{current}", "disabledynamictick", "no"),
                    "还原 disabledynamictick=no");
                break;
            case "absent":
                EnsureNativeSuccess(
                    NativeSystem.Run("bcdedit.exe", "/deletevalue", "{current}", "disabledynamictick"),
                    "删除 disabledynamictick");
                break;
            default:
                throw new InvalidOperationException("备份缺少有效的 disabledynamictick 状态");
        }
    }

    private static void EnsureNativeSuccess(NativeResult result, string operation)
    {
        if (!result.Success)
        {
            var detail = string.IsNullOrWhiteSpace(result.Error) ? $"退出码 {result.ExitCode}" : result.Error.Trim();
            throw new InvalidOperationException($"{operation}失败：{detail}");
        }
    }

    internal static object ConvertValue(object value, RegistryValueKind kind)
    {
        if (value is JsonElement element)
        {
            if (kind == RegistryValueKind.DWord)
            {
                if (element.TryGetInt32(out var intValue))
                    return intValue;
                if (element.TryGetInt64(out var longValue))
                    return (int)longValue;
                if (element.TryGetUInt64(out var ulongValue))
                    return unchecked((int)ulongValue);
            }
            if (kind == RegistryValueKind.QWord)
            {
                if (element.TryGetInt64(out var longValue))
                    return longValue;
                if (element.TryGetUInt64(out var ulongValue))
                    return unchecked((long)ulongValue);
            }
            return element.GetString() ?? "";
        }

        if (kind == RegistryValueKind.DWord)
            return Convert.ToInt32(value);
        if (kind == RegistryValueKind.QWord)
            return Convert.ToInt64(value);
        return value.ToString() ?? "";
    }

    private static (RegistryHive, string, string, RegistryValueKind)? GetRegistrySpec(string id)
    {
        if (SimpleRegistryTweak.For(id) is { } tweak)
            return (tweak.Hive, tweak.Path, tweak.Name, RegistryValueKind.DWord);
        return id switch
        {
            "mem-compress-off" => (RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management", "EnableCompression", RegistryValueKind.DWord),
            "windowed-games-opt" => (RegistryHive.CurrentUser, @"Software\Microsoft\DirectX\UserGpuPreferences", "DirectXUserGlobalSettings", RegistryValueKind.String),
            "filter-keys-off" => (RegistryHive.CurrentUser, @"Control Panel\Accessibility\Keyboard Response", "Flags", RegistryValueKind.String),
            _ => null
        };
    }
}
