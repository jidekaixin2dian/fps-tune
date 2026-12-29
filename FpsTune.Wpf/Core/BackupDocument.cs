using System.IO;
using System.Text;
using System.Text.Json;
using FpsTune.Wpf.Services;

namespace FpsTune.Wpf.Core;

internal sealed class BackupDocument
{
    public int SchemaVersion { get; set; } = 2;
    public string OperationId { get; set; } = Guid.NewGuid().ToString("N");
    public string OriginId { get; set; } = "";
    public string? ImportedOriginId { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public List<BackupRecord> Records { get; set; } = new();
}

internal sealed class BackupCompatibilityException : IOException
{
    internal BackupCompatibilityException(string message) : base(message) { }
}

public static partial class BackupService
{
    private const string V2BackupPrefix = "v2-backup-";
    private static readonly JsonSerializerOptions BackupJsonOptions = new() { WriteIndented = true, MaxDepth = 64 };

    // A missing existence flag cannot be interpreted as permission to delete a value.
    private static bool ValidateRecordEnvelope(string json)
    {
        using var parsed = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 64, AllowDuplicateProperties = false });
        var root = parsed.RootElement;
        RecoveryValueGuard.Check(root);
        var array = root.ValueKind == JsonValueKind.Array;
        var rows = array ? root : root.ValueKind == JsonValueKind.Object && root.TryGetProperty("Records", out var records)
            ? records : default;
        if (rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() > 10000)
            throw new InvalidDataException(Str.T("Str.BackupFormatInvalid"));
        foreach (var row in rows.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException(Str.T("Str.BackupFormatInvalid"));
            if (row.TryGetProperty("Kind", out var kind) && kind.ValueKind == JsonValueKind.String && kind.GetString() != "registry") continue;
            if (!row.TryGetProperty("Existed", out var existed) || existed.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new InvalidDataException(Str.T("Str.BackupFormatInvalid"));
        }
        return array;
    }

    internal static List<BackupRecord> DecodeRecords(string json)
    {
        var records = ValidateRecordEnvelope(json)
            ? JsonSerializer.Deserialize<List<BackupRecord>>(json, BackupJsonOptions)
            : DecodeDocument(json, checkedValues: true).Records;
        if (records is null || records.Count > 10000) throw new InvalidDataException(Str.T("Str.BackupFormatInvalid"));
        return records;
    }

    private static BackupDocument DecodeDocument(string json, bool checkedValues = false)
    {
        if (!checkedValues) ValidateRecordEnvelope(json);
        var document = JsonSerializer.Deserialize<BackupDocument>(json, BackupJsonOptions);
        if (document is not null && document.SchemaVersion != 2)
            throw new BackupCompatibilityException(Str.T("Str.BackupFormatInvalid"));
        if (document is null || document.Records is null ||
            !Guid.TryParse(document.OperationId, out _) || !Guid.TryParse(document.OriginId, out _))
            throw new InvalidDataException(Str.T("Str.BackupFormatInvalid"));
        return document;
    }

    internal static List<BackupRecord> ReadRecords(string file, bool requireLocalOrigin = false)
        => ReadSnapshotRecords(file, requireLocalOrigin, out _);

    private static List<BackupRecord> ReadSnapshotRecords(string file, bool requireLocalOrigin, out DateTime? createdAt)
    {
        CheckSnapshotSize(file);
        var records = DecodeSnapshotRecords(file, File.ReadAllText(file, Encoding.UTF8), requireLocalOrigin, out var document);
        createdAt = document?.CreatedAt.LocalDateTime;
        return records;
    }

    private static void CheckSnapshotSize(string file)
    {
        if (new FileInfo(file).Length > 10 * 1024 * 1024) throw new InvalidDataException(Str.T("Str.BackupImportLimit"));
    }

    private static List<BackupRecord> DecodeSnapshotRecords(string file, string json, bool requireLocalOrigin,
        out BackupDocument? document)
    {
        document = null;
        if (!Path.GetFileName(file).StartsWith(V2BackupPrefix, StringComparison.OrdinalIgnoreCase))
            return DecodeRecords(json);

        document = DecodeDocument(json);
        if (requireLocalOrigin && document.OriginId != GetOriginId())
            throw new BackupCompatibilityException(Str.T("Str.BackupOtherOrigin"));
        if (document.Records.Count > 10000) throw new InvalidDataException(Str.T("Str.BackupFormatInvalid"));
        return document.Records;
    }

    private static string GetOriginId()
    {
        Directory.CreateDirectory(BackupDir);
        var path = Path.Combine(BackupDir, ".origin-id");
        if (!File.Exists(path))
        {
            try
            {
                using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
                var bytes = Encoding.UTF8.GetBytes(Guid.NewGuid().ToString("N")); stream.Write(bytes); stream.Flush(true);
            }
            catch (IOException) when (File.Exists(path)) { }
        }
        var id = File.ReadAllText(path).Trim();
        if (!Guid.TryParse(id, out _)) throw new InvalidDataException(Str.T("Str.BackupFormatInvalid"));
        return id;
    }

    private static string SerializeRecords(string file, IReadOnlyList<BackupRecord> records)
    {
        BackupDocument? document = null;
        if (Path.GetFileName(file).StartsWith(V2BackupPrefix, StringComparison.OrdinalIgnoreCase))
            document = File.Exists(file) ? DecodeDocument(File.ReadAllText(file)) : new BackupDocument { OriginId = GetOriginId() };
        return SerializeSnapshotRecords(document, records);
    }

    private static string SerializeSnapshotRecords(BackupDocument? document, IReadOnlyList<BackupRecord> records)
    {
        if (document is null) return RecoveryValueGuard.Check(JsonSerializer.Serialize(records, BackupJsonOptions));
        document.Records = records.ToList();
        return RecoveryValueGuard.Check(JsonSerializer.Serialize(document, BackupJsonOptions));
    }

    internal static IReadOnlyList<BackupRecord> AppendCapture(string file, string id, string? gamePath)
    {
        var records = ReadRecords(file, requireLocalOrigin: true);
        var captured = CreateBackupRecords(id, gamePath);
        string? published = null;
        void PersistIntent()
        {
            if (File.ReadAllText(file) != published)
                throw new BackupCompatibilityException(Str.T("Str.BackupTargetChanged"));
            var next = SerializeRecords(file, records);
            AtomicFile.WriteAllTextDurable(file, next, new UTF8Encoding(false));
            published = next;
        }
        foreach (var record in captured)
        {
            record.MutationState = "pending";
            if (record.Kind == "power-plan")
            {
                record.SaveCreatedPlanFingerprint = fingerprint =>
                {
                    record.CreatedPlanFingerprint = fingerprint;
                    PersistIntent();
                };
            }
            // Start with no authority to restore any field. Persist each intent separately
            // so an interruption after USB cannot claim an unrelated boost change.
            if (record.Kind is "power-tuning" or "power-aspm" or "power-setting")
            {
                record.PostPowerValue = record.OldPowerValue;
                record.PostUsbValue = record.OldUsbValue;
                record.PostBoostValue = record.OldBoostValue;
                record.PostAspmValue = record.OldAspmValue;
                record.SavePowerIntent = (index, value) =>
                {
                    if (record.Kind == "power-setting") record.PostPowerValue = value;
                    else if (record.Kind == "power-aspm") record.PostAspmValue = value;
                    else if (index == 0) record.PostUsbValue = value;
                    else record.PostBoostValue = value;
                    PersistIntent();
                };
            }
        }
        records.AddRange(captured);
        published = SerializeRecords(file, records);
        AtomicFile.WriteAllTextDurable(file, published, new UTF8Encoding(false));
        return captured;
    }

    internal static string OperationId(string file) => DecodeDocument(File.ReadAllText(file)).OperationId;
    internal static bool IsOperationResolved(string file)
    {
        if (!IsSafeBackupFilePath(file)) return false;
        var current = File.Exists(file) ? file : file + ".restored";
        return File.Exists(current) && ReadRecords(current, requireLocalOrigin: true).All(r => r.Restored);
    }
    internal static void EnsureNoPendingWrites(IReadOnlyList<string> ids)
    {
        var targetsPlan = ids.Any(PowerOption.TargetsPlan);
        foreach (var file in ListBackups())
        {
            foreach (var record in ReadRecords(file))
                if (!record.Restored && NeedsWriteReview(record) &&
                    (ids.Contains(record.Id) || targetsPlan && record.Kind == "power-plan"))
                    throw new InvalidOperationException(Str.T("Str.BackupPendingWrite"));
        }
    }

    internal static void CompleteCapture(string file, OptimizationApplyResult result)
    {
        var records = ReadRecords(file, requireLocalOrigin: true);
        foreach (var record in records.Where(r => r.Id == result.Id))
        {
            if (result.Ok && !result.Changed || result.Issue is { Write: WriteState.None, Stage: "launch" }
                or { Write: WriteState.None, Cause: FailureKind.TargetChanged })
            {
                record.Restored = true;
                record.MutationState = "unchanged";
                continue;
            }
            // A lost reply can mean the plan was created and even activated. Retain
            // the sealed identity and require an explicit review before any retry.
            if (record.Kind == "power-plan" && !result.Ok)
            {
                // AppendCapture already published this pending row. Do not replace
                // the on-disk evidence after an interrupted or conflicting write.
                return;
            }
            record.MutationState = result.Ok ? "applied" : "uncertain";
            // Keep the exact authorized power values, never an external readback on failure.
            if (record.Kind == "power-setting")
            {
                if (result.Ok && PowerOption.For(record.Id).Read(record.TargetPlanGuid!) != record.PostPowerValue)
                    throw new NativeOptimizationEngine.ReadbackFailure();
            }
            else if (record.Kind is not ("power-tuning" or "power-aspm")) CapturePostState(record);
            if (record.Kind == "power-plan" && record.CreatedPlanGuid is { } created &&
                (!created.Equals(record.PostActiveGuid, StringComparison.OrdinalIgnoreCase) ||
                 record.CreatedPlanFingerprint is null || NativePowerSettings.Fingerprint(created) != record.CreatedPlanFingerprint ||
                 !created.Equals(NativePowerSettings.RequireActiveGuid(), StringComparison.OrdinalIgnoreCase)))
                throw new NativeOptimizationEngine.ReadbackFailure();
        }
        AtomicFile.WriteAllTextDurable(file, SerializeRecords(file, records), new UTF8Encoding(false));
    }

    private static void CapturePostState(BackupRecord record)
    {
        if (record.Kind == "registry")
        {
            var snapshot = RegistryHelper.ReadSnapshot(Enum.Parse<Microsoft.Win32.RegistryHive>(record.Hive), record.Path, record.Name);
            var expected = record.Id == "gpu-pstate-lock" ? 1 : SimpleRegistryTweak.For(record.Id)?.Value;
            if (expected.HasValue && (snapshot.Kind != Microsoft.Win32.RegistryValueKind.DWord ||
                !snapshot.Existed || !Equals(snapshot.Value, expected.Value)) &&
                !(snapshot.Existed == record.Existed && SameValue(snapshot.Value, record.OldValue)))
                throw new NativeOptimizationEngine.ReadbackFailure();
            record.PostExisted = snapshot.Existed; record.PostValue = snapshot.Value;
            if (record.SecondaryExisted.HasValue)
            {
                var second = RegistryHelper.ReadSnapshot(Enum.Parse<Microsoft.Win32.RegistryHive>(record.SecondaryHive!), record.SecondaryPath!, record.SecondaryName!);
                record.SecondaryPostExisted = second.Existed; record.SecondaryPostValue = second.Value;
            }
        }
        else if (record.Kind == "power-plan")
        {
            record.PostActiveGuid = NativePowerSettings.RequireActiveGuid();
        }
        else if (record.Kind == "power-setting") record.PostPowerValue = PowerOption.For(record.Id).Read(record.TargetPlanGuid!);
        else if (record.Kind == "power-tuning")
        {
            record.PostUsbValue = NativePowerSettings.ReadAc(record.TargetPlanGuid!, "2a737441-1930-4402-8d77-b2bebba308a3", "48e6b7a6-50f5-4782-a5d4-53bb8f07e226");
            record.PostBoostValue = NativePowerSettings.ReadAc(record.TargetPlanGuid!, "54533251-82be-4824-96c1-47b60b740d00", "be337238-0d82-4146-a960-4f3749d470c7");
        }
        else if (record.Kind == "power-aspm") record.PostAspmValue = NativePowerSettings.ReadAc(record.TargetPlanGuid!, "501a4d13-42af-4429-9fd1-a8218c268e20", "ee12f906-d277-404b-b6da-e5fa1a576df5");
        else if (record.Kind == "power-overlay")
        {
            // 与 Capture 同源读取：实际生效优先，读不到再退注册表持久值；都读不到留空，
            // 还原端对空 Post 只接受「当前 == Old」。
            var persisted = RegistryHelper.ReadValue(Microsoft.Win32.RegistryHive.LocalMachine,
                NativePowerOverlay.UserPowerSchemesKey, NativePowerOverlay.AcOverlayValueName)?.ToString();
            record.PostAcOverlayGuid = (NativePowerOverlay.ReadActual()
                ?? (Guid.TryParse(persisted, out var postGuid) ? postGuid : null))?.ToString("D");
        }
        else if (record.Kind == "service")
        {
            record.PostStartValue = NativeSystem.GetServiceStartValue(record.ServiceName!);
            record.PostState = NativeSystem.GetServiceState(record.ServiceName!);
            var delayed = RegistryHelper.ReadSnapshot(Microsoft.Win32.RegistryHive.LocalMachine,
                @"SYSTEM\CurrentControlSet\Services\" + record.ServiceName, "DelayedAutostart");
            if (delayed.Existed && (delayed.Kind != Microsoft.Win32.RegistryValueKind.DWord || delayed.Value is not int))
                throw new InvalidDataException(Str.T("Str.BackupTargetChanged"));
            record.PostDelayedExisted = delayed.Existed;
            record.PostDelayedValue = delayed.Existed ? (int)delayed.Value! : null;
        }
        else if (record.Kind == "bcdedit") record.PostState = NativeSystem.GetDynamicTickState().ToString().ToLowerInvariant();
        else if (record.Kind == MemoryCompression.Kind) record.PostState = MemoryCompression.State();
        else if (record.Kind == "hibernate") record.PostState = NativeSystem.IsHibernateEnabled() ? "on" : "off";
    }


    private static bool SameValue(object? a, object? b)
        => JsonSerializer.Serialize(a) == JsonSerializer.Serialize(b);

    private enum RequiredState { Either, Original, Target }

    private static void VerifyRestorableState(BackupRecord record, RequiredState required = RequiredState.Either)
    {
        bool Accept(bool original, bool target) => required switch
        {
            RequiredState.Original => original,
            RequiredState.Target => target,
            _ => original || target
        };
        if (record.Id == GpuIdentityService.BackupId) GpuIdentityService.VerifyIdentity(record);
        if (record.Id == "gpu-pstate-lock") GpuIdentityService.VerifyDriverTarget(record);
        if (record.Id is "nic-power-save-off" or "net-nagle-off") VerifyNetworkTarget(record);
        if (record.MutationState == "legacy")
        {
            var expected = record.Id == "gpu-pstate-lock" ? 1 : SimpleRegistryTweak.For(record.Id)?.Value;
            if (record.Kind == "registry" && expected is int target)
            {
                var current = RegistryHelper.ReadSnapshot(Enum.Parse<Microsoft.Win32.RegistryHive>(record.Hive), record.Path, record.Name);
                var original = current.Existed == record.Existed && SameValue(current.Value, record.OldValue);
                if (current.Existed && current.Kind != Microsoft.Win32.RegistryValueKind.DWord ||
                    !original && !(current.Existed && Equals(current.Value, target)))
                    throw new BackupCompatibilityException(Str.T("Str.BackupTargetChanged"));
            }
            return;
        }
        if (record.MutationState is not ("applied" or "uncertain" or "unchanged"))
            throw new BackupCompatibilityException(Str.T("Str.BackupPendingWrite"));
        if (record.Kind == "registry")
        {
            if (!record.PostExisted.HasValue) throw new BackupCompatibilityException(Str.T("Str.BackupPendingWrite"));
            var current = RegistryHelper.ReadSnapshot(Enum.Parse<Microsoft.Win32.RegistryHive>(record.Hive), record.Path, record.Name);
            if (current.Existed && current.Kind.ToString() != record.ValueKind)
                throw new BackupCompatibilityException(Str.T("Str.BackupTargetChanged"));
            if (!Accept(current.Existed == record.Existed && SameValue(current.Value, record.OldValue),
                current.Existed == record.PostExisted && SameValue(current.Value, record.PostValue)))
                throw new BackupCompatibilityException(Str.T("Str.BackupTargetChanged"));
            if (record.SecondaryExisted.HasValue)
            {
                var second = RegistryHelper.ReadSnapshot(Enum.Parse<Microsoft.Win32.RegistryHive>(record.SecondaryHive!), record.SecondaryPath!, record.SecondaryName!);
                if (second.Existed && second.Kind != Microsoft.Win32.RegistryValueKind.DWord)
                    throw new BackupCompatibilityException(Str.T("Str.BackupTargetChanged"));
                if (!Accept(second.Existed == record.SecondaryExisted && SameValue(second.Value, record.SecondaryValue),
                    second.Existed == record.SecondaryPostExisted && SameValue(second.Value, record.SecondaryPostValue)))
                    throw new BackupCompatibilityException(Str.T("Str.BackupTargetChanged"));
            }
        }
        else if (record.Kind == "service")
        {
            if (record.PostState is not ("RUNNING" or "STOPPED" or "STOP_PENDING") || !record.PostStartValue.HasValue || !record.PostDelayedExisted.HasValue)
                throw new BackupCompatibilityException(Str.T("Str.BackupPendingWrite"));
            var start = NativeSystem.GetServiceStartValue(record.ServiceName!);
            var state = NativeSystem.GetServiceState(record.ServiceName!);
            var delayed = RegistryHelper.ReadSnapshot(Microsoft.Win32.RegistryHive.LocalMachine,
                @"SYSTEM\CurrentControlSet\Services\" + record.ServiceName, "DelayedAutostart");
            if (!Accept(start == record.OldStartValue, start == record.PostStartValue) ||
                !Accept(state == record.OldState, state == record.PostState || record.PostState == "STOP_PENDING" && state == "STOPPED") ||
                delayed.Existed && delayed.Kind != Microsoft.Win32.RegistryValueKind.DWord ||
                !Accept(delayed.Existed == record.OldDelayedExisted && SameValue(delayed.Value, record.OldDelayedValue),
                    delayed.Existed == record.PostDelayedExisted && SameValue(delayed.Value, record.PostDelayedValue)))
                throw new BackupCompatibilityException(Str.T("Str.BackupTargetChanged"));
        }
        else if (record.Kind is "bcdedit" or "hibernate" or MemoryCompression.Kind)
        {
            if (record.PostState is null) throw new BackupCompatibilityException(Str.T("Str.BackupPendingWrite"));
            var current = record.Kind switch
            {
                MemoryCompression.Kind => MemoryCompression.State(),
                "bcdedit" => NativeSystem.GetDynamicTickState().ToString().ToLowerInvariant(),
                _ => NativeSystem.IsHibernateEnabled() ? "on" : "off"
            };
            if (!Accept(current == record.OldState, current == record.PostState))
                throw new BackupCompatibilityException(Str.T("Str.BackupTargetChanged"));
        }
        else if (record.Kind == "power-plan")
        {
            var current = NativePowerSettings.RequireActiveGuid();
            if (!Accept(current.Equals(record.OldActiveGuid, StringComparison.OrdinalIgnoreCase),
                current.Equals(record.PostActiveGuid, StringComparison.OrdinalIgnoreCase) &&
                (record.CreatedPlanGuid is null || current.Equals(record.CreatedPlanGuid, StringComparison.OrdinalIgnoreCase))))
                throw new BackupCompatibilityException(Str.T("Str.BackupTargetChanged"));
        }
        else if (record.Kind == "power-setting")
        {
            RequirePowerTarget(record);
            var current = PowerOption.For(record.Id).Read(record.TargetPlanGuid!);
            if (current != record.PostPowerValue && current != record.OldPowerValue)
                throw new BackupCompatibilityException(Str.T("Str.BackupTargetChanged"));
        }
        else if (record.Kind is "power-tuning" or "power-aspm")
        {
            RequirePowerTarget(record);
            void Check(string group, string setting, int? post, int? original)
            {
                var current = NativePowerSettings.ReadAc(record.TargetPlanGuid!, group, setting);
                if (!Accept(current == original, current == post)) throw new BackupCompatibilityException(Str.T("Str.BackupTargetChanged"));
            }
            if (record.Kind == "power-aspm") Check("501a4d13-42af-4429-9fd1-a8218c268e20", "ee12f906-d277-404b-b6da-e5fa1a576df5", record.PostAspmValue, record.OldAspmValue);
            else
            {
                Check("2a737441-1930-4402-8d77-b2bebba308a3", "48e6b7a6-50f5-4782-a5d4-53bb8f07e226", record.PostUsbValue, record.OldUsbValue);
                Check("54533251-82be-4824-96c1-47b60b740d00", "be337238-0d82-4146-a960-4f3749d470c7", record.PostBoostValue, record.OldBoostValue);
            }
        }
        else if (record.Kind == "power-overlay")
        {
            // 唯一此前没有漂移闸的类别：应用后用户/系统改了电源滑条时，还原会无提示覆盖新值。
            var current = NativePowerOverlay.ReadActual() ?? NativePowerOverlay.ReadPersistedAc();
            var matchesPost = current is { } c && Guid.TryParse(record.PostAcOverlayGuid, out var post) && c == post;
            var matchesOld = current is { } c2 && Guid.TryParse(record.OldAcOverlayGuid, out var old) && c2 == old;
            if (current is null || (!matchesPost && !matchesOld))
                throw new BackupCompatibilityException(Str.T("Str.BackupTargetChanged"));
        }
    }
}
