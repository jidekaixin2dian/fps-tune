using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Text;
using FpsTune.Wpf.Services;
using Microsoft.Win32;

namespace FpsTune.Wpf.Core;

public sealed class BackupRecord
{
    public string Id { get; set; } = "";
    public string Kind { get; set; } = "registry";
    public string Hive { get; set; } = "";
    public string Path { get; set; } = "";
    public string Name { get; set; } = "";
    public object? OldValue { get; set; }
    public string ValueKind { get; set; } = "DWord";

    // 第二个关联注册表值（如 game-mode 的 AllowAutoGameMode、dvr-off 的 AllowGameDVR 策略），
    // 用于无损还原；旧版本备份没有该字段（null）时还原保持不动。
    // 缺少原始 AC 值时拒绝还原，不猜测默认值。
    public int? OldPowerValue { get; set; }
    public int? PostPowerValue { get; set; }
    public int? OldUsbValue { get; set; }
    public int? OldBoostValue { get; set; }
    public int? OldIdleValue { get; set; }

    // pcie-aspm-off 的原始 AC 值；null 表示当时读取失败/平台不支持，还原时跳过该设置。
    public int? OldAspmValue { get; set; }

    public string? SecondaryHive { get; set; }
    public string? SecondaryPath { get; set; }
    public string? SecondaryName { get; set; }
    public bool? SecondaryExisted { get; set; }
    public object? SecondaryValue { get; set; }
    public bool Existed { get; set; }
    public string? ServiceName { get; set; }
    public int? OldStartValue { get; set; }
    public string? OldStartMode { get; set; }
    public string? OldActiveGuid { get; set; }
    public string? TargetPlanGuid { get; set; }
    public string? CreatedPlanGuid { get; set; }
    public string? CreatedPlanFingerprint { get; set; }
    public string MutationState { get; set; } = "legacy";
    public bool? PostExisted { get; set; }
    public object? PostValue { get; set; }
    public bool? SecondaryPostExisted { get; set; }
    public object? SecondaryPostValue { get; set; }
    public string? PostActiveGuid { get; set; }
    public string? DeviceFingerprint { get; set; }
    public int? PostUsbValue { get; set; }
    public int? PostBoostValue { get; set; }
    public int? PostAspmValue { get; set; }
    // In-memory callback on a freshly captured row only. Never deserialized from a backup.
    internal Action<int, int>? SavePowerIntent { get; set; }
    internal Action<string>? SaveCreatedPlanFingerprint { get; set; }
    public string? OldState { get; set; }
    public string? PostState { get; set; }
    public int? PostStartValue { get; set; }
    public bool? OldDelayedExisted { get; set; }
    public int? OldDelayedValue { get; set; }
    public bool? PostDelayedExisted { get; set; }
    public int? PostDelayedValue { get; set; }

    // power-overlay-perf 的原始接电/电池 overlay GUID（零 GUID = 平衡态）。
    public string? OldAcOverlayGuid { get; set; }
    public string? OldDcOverlayGuid { get; set; }
    // 应用完成后的接电 overlay 快照：还原前与其他类别同款漂移闸比对。
    public string? PostAcOverlayGuid { get; set; }

    // 定向还原后保留原始快照供审计，同时防止同一记录被后续 RestoreAll 重复覆盖。
    public bool Restored { get; set; }
    internal BackupRecord Copy() => (BackupRecord)MemberwiseClone();
}

public static partial class BackupService
{
    private const string CSharpBackupPrefix = "csharp-backup-";
    private const string LegacyBackupPrefix = "backup-";
    private const string AutostartBackupId = "autostart";
    private const string AutostartRunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string AutostartRunValueName = "FpsTune";
    private const string RestoreJournalFileName = ".restore-inflight.json";
    internal const string RestoreMutexName = @"Local\FpsTune.RestoreAll";
    private static readonly TimeSpan RestoreMutexWaitTimeout = TimeSpan.FromSeconds(30);

    // 测试可注入；生产代码保持默认目录
    internal static string? BackupDirOverride { get; set; }
    internal static Action<BackupRecord>? RestoreRecordOverride { get; set; }
    internal static Action<string, string>? RestoreProgressWriteOverride { get; set; }
    internal static TimeSpan? RestoreMutexWaitTimeoutOverride { get; set; }

    private sealed class RestoreInFlight
    {
        // Exact bytes read from disk. This is not a member of the persisted schema.
        internal byte[] Original { get; set; } = [];
        public string BackupFile { get; set; } = "";
        public int RecordIndex { get; set; }
        public string RecordId { get; set; } = "";
        public string RecordFingerprint { get; set; } = "";
    }

    private static string BackupDir =>
        BackupDirOverride ?? Path.Combine(UserDataPaths.Root, "backup");

    /// <summary>0.2.2 C-B：把全部备份文件（含 .restored 审计）打包导出为 zip，返回导出的文件数。</summary>
    public static int ExportBackups(string zipPath)
        => ExportBundle(zipPath);

    /// <summary>0.2.2 C-B：从 zip 导入备份。逐条过 ValidateRecord 校验（目标必须在 Capture 白名单内），
    /// 同名文件跳过（重复导入幂等），校验失败的单文件跳过并计数。返回 (导入, 跳过重复, 校验失败)。</summary>
    public static (int Imported, int SkippedDuplicate, int SkippedInvalid) ImportBackups(string zipPath)
    {
        using var gate = SystemMutationGate.Acquire();
        const long totalLimit = 100L * 1024 * 1024;
        const int fileLimit = 10 * 1024 * 1024;
        if (new FileInfo(zipPath).Length > totalLimit)
            throw new InvalidDataException(Str.T("Str.BackupArchiveTooLarge"));
        using var archive = System.IO.Compression.ZipFile.OpenRead(zipPath);
        if (archive.Entries.Count > 1000 || archive.Entries.Any(e => e.Length > totalLimit) ||
            archive.Entries.Sum(e => e.Length) > totalLimit)
            throw new InvalidDataException(Str.T("Str.BackupImportLimit"));
        if (archive.Entries.Any(e => e.FullName == BundleManifestName)) return ImportBundle(archive);
        int imported = 0, dup = 0, invalid = 0;
        long actualRead = 0;
        Directory.CreateDirectory(BackupDir);
        foreach (var entry in archive.Entries)
        {
            var name = Path.GetFileName(entry.Name);
            if (!IsBackupTransferName(name))
                continue;
            if (File.Exists(Path.Combine(BackupDir, name)))
            {
                dup++;
                continue;
            }
            string json;
            byte[] bytes;
            try
            {
                if (entry.Length > fileLimit) throw new InvalidDataException(Str.T("Str.BackupImportLimit"));
                using var stream = entry.Open();
                using var buffer = new MemoryStream();
                var chunk = new byte[81920];
                int read;
                while ((read = stream.Read(chunk, 0, chunk.Length)) > 0)
                {
                    actualRead += read;
                    if (buffer.Length + read > fileLimit || actualRead > totalLimit)
                        throw new InvalidDataException(Str.T("Str.BackupImportLimit"));
                    buffer.Write(chunk, 0, read);
                }
                bytes = buffer.ToArray();
                buffer.Position = 0;
                using var reader = new StreamReader(buffer);
                json = reader.ReadToEnd();
            }
            catch
            {
                invalid++;
                continue;
            }
            try
            {
                var records = DecodeRecords(json);
                if (records is null || records.Count == 0 || records.Count > 10000)
                    throw new InvalidOperationException("empty backup file");
                foreach (var r in records)
                    ValidateRecord(r);
                if (name.StartsWith(V2BackupPrefix, StringComparison.OrdinalIgnoreCase) && DecodeDocument(json).OriginId != GetOriginId())
                    throw new BackupCompatibilityException(Str.T("Str.BackupOtherOrigin"));
            }
            catch
            {
                invalid++;
                continue;
            }
            var target = Path.Combine(BackupDir, name);
            var created = false;
            try
            {
                using var outFile = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                created = true;
                outFile.Write(bytes);
                outFile.Flush(flushToDisk: true);
                imported++;
            }
            catch (IOException) when (!created && File.Exists(target))
            {
                dup++;   // 罕见并发冲突视为重复
            }
            catch
            {
                invalid++;
                if (created) { try { File.Delete(target); } catch { } }
            }
        }
        return (imported, dup, invalid);
    }

    private static bool IsBackupTransferName(string name) =>
        (name.StartsWith(V2BackupPrefix, StringComparison.OrdinalIgnoreCase)
         || name.StartsWith(CSharpBackupPrefix, StringComparison.OrdinalIgnoreCase)
         || name.StartsWith(LegacyBackupPrefix, StringComparison.OrdinalIgnoreCase))
        && (name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".json.restored", StringComparison.OrdinalIgnoreCase));

}
