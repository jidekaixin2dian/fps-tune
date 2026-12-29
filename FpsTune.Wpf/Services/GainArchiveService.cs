using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FpsTune.Wpf.Core;
using Microsoft.Win32;

namespace FpsTune.Wpf.Services;

/// <summary>导出/导入预演结果。导入不覆盖更可信的既有数据：重复条目跳过，不静默改写。</summary>
public sealed record GainArchiveImportPreview(
    bool Ok, string? Error, int SchemaVersion, int IncomingCount, int NewCount, int DuplicateCount);

/// <summary>
/// 每游戏收益档案（0.5.0 M3）：本机对照结论的长期记录，写入与读取全部本地。
/// 文件是 UserDataPaths.Root\gain-archive.json；损坏留档 .corrupt、未来 schema 留档
/// .future-<时间戳> 后按空档案继续（不崩、不静默改写）。容量有界（截断最旧）。
/// </summary>
public static class GainArchiveService
{
    /// <summary>档案容量上限：超过按最旧截断（对照是低频操作，200 条覆盖约数年使用）。</summary>
    public const int MaxEntries = 200;

    /// <summary>测试注入：容量上限（默认 MaxEntries）。</summary>
    internal static int CapacityOverride;

    private static int Capacity => CapacityOverride > 0 ? CapacityOverride : MaxEntries;
    private static readonly object ArchiveLock = new();

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>测试注入：档案文件路径（默认用户数据根）。</summary>
    internal static string? FilePathOverride;

    /// <summary>测试注入：机器指纹（默认 GPU 名+驱动版本+CPU 名+逻辑核数）。</summary>
    internal static Func<string>? FingerprintOverride;

    internal static string FilePath => FilePathOverride
        ?? Path.Combine(UserDataPaths.Root, "gain-archive.json");

    /// <summary>机器指纹：指纹变化（换卡/换机/驱动大版本）时旧结论只作参考，UI 会提示。</summary>
    public static string CurrentFingerprint()
    {
        if (FingerprintOverride is { } injected) return injected();
        var hardware = HardwareInfoService.Get();
        return GainArchiveEntry.Fingerprint(hardware.Gpu, hardware.Cpu, GainEnvironment.ReadDriverVersion() ?? "unavailable");
    }

    private static readonly Lazy<string?> MachineKey = new(ReadMachineKey);
    internal static Func<string?>? MachineKeyOverride { get; set; }
    internal static string? CurrentMachineKey() => MachineKeyOverride is { } read ? read() : MachineKey.Value;

    private static string? ReadMachineKey()
    {
        try
        {
            using var root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = root.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
            return Guid.TryParse(key?.GetValue("MachineGuid") as string, out var guid)
                ? Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"FpsTune.GainArchive|{guid:D}"))) : null;
        }
        catch { return null; }
    }

    internal static event Action? ArchiveChanged;

    private static void PublishArchiveChanged()
    {
        if (ArchiveChanged is not { } listeners) return;
        foreach (Action listener in listeners.GetInvocationList())
        {
            try { listener(); }
            catch (Exception ex) { FailureLog.Record("gain-archive.changed", ex); }
        }
    }

    /// <summary>读取档案。损坏 / 未来 schema 时留档原文件并返回空档案；读取失败同样按空处理。</summary>
    public static GainArchive Load() => ReadArchive(preserveMalformed: true);

    internal static GainArchive LoadReadOnly() => ReadArchive(preserveMalformed: false);

    private static GainArchive ReadArchive(bool preserveMalformed)
    {
        lock (ArchiveLock) return ReadArchiveCore(preserveMalformed);
    }

    // 诊断不能覆盖旧的 .corrupt、创建 .future 副本，或把读失败说成零条记录。
    internal static GainArchive ReadForDiagnostics(string path)
    {
        lock (ArchiveLock)
        {
            try
            {
                var archive = ReadFile(path);
                return archive?.Entries is not null && archive.SchemaVersion <= GainArchive.CurrentSchemaVersion
                    ? archive : throw new InvalidDataException("Unsupported or incomplete gain archive.");
            }
            catch (FileNotFoundException) { return new GainArchive(GainArchive.CurrentSchemaVersion, []); }
            catch (DirectoryNotFoundException) { return new GainArchive(GainArchive.CurrentSchemaVersion, []); }
        }
    }

    private static GainArchive? ReadFile(string path)
    {
        var archive = JsonSerializer.Deserialize<GainArchive>(File.ReadAllText(path, Encoding.UTF8), JsonOpts);
        return archive?.Entries is null ? archive : archive with { Entries = archive.Entries.TakeLast(Capacity).ToList() };
    }

    private static GainArchive ReadArchiveCore(bool preserveMalformed)
    {
        try
        {
            if (!File.Exists(FilePath)) return new GainArchive(GainArchive.CurrentSchemaVersion, []);
            var archive = ReadFile(FilePath);
            if (archive?.Entries is null)
            {
                if (preserveMalformed) AtomicFile.PreserveCorrupt(FilePath);
                return new GainArchive(GainArchive.CurrentSchemaVersion, []);
            }
            if (archive.SchemaVersion > GainArchive.CurrentSchemaVersion)
            {
                // 未来版本：原文件留档拒绝改写；本版本按空档案继续工作。
                if (preserveMalformed) PreserveFuture(FilePath);
                return new GainArchive(GainArchive.CurrentSchemaVersion, []);
            }
            return archive;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                   or System.Text.Json.JsonException or InvalidOperationException)
        {
            if (preserveMalformed)
            {
                try { AtomicFile.PreserveCorrupt(FilePath); } catch { /* 留档失败不阻塞读取。 */ }
                ErrorLog.Write("gain-archive", ex);
            }
            return new GainArchive(GainArchive.CurrentSchemaVersion, []);
        }
    }

    private static void PreserveFuture(string path)
    {
        try { File.Copy(path, path + ".future-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture), overwrite: true); }
        catch { /* 留档失败不阻塞。 */ }
    }

    /// <summary>追加一条对照记录：同键去重、容量截断、原子落盘。失败静默（档案是辅助记录，不阻塞对照）。</summary>
    public static void Append(GainArchiveEntry entry)
        => Update(entries =>
        {
            if (entries.Any(e => e.DedupeKey == entry.DedupeKey)) return false;
            entries.Add(entry);
            return true;
        });

    // 复测只更新附属记录。采样期间若发生了还原、替换或并发复测，拒绝覆盖较新的状态。
    internal static bool SaveRetest(GainArchiveEntry origin, GainRetest retest)
    {
        var changed = false;
        SaveChanges(entries =>
        {
            var index = entries.FindIndex(e => e.At == origin.At && e.DedupeKey == origin.DedupeKey
                && e.RolledBack == origin.RolledBack && e.LastRetest == origin.LastRetest && e.Setup == origin.Setup
                && e.SettingsDigest == origin.SettingsDigest);
            if (index < 0) return false;
            entries[index] = entries[index] with { LastRetest = retest };
            changed = true;
            return true;
        });
        return changed;
    }

    public static void MarkRolledBack(string? backupFile, IReadOnlyList<string> items)
    {
        if (items.Count == 0 || FullPath(backupFile) is not { } target) return;
        var ids = items.ToHashSet(StringComparer.Ordinal);
        Update(entries =>
        {
            var index = -1;
            for (var i = 0; i < entries.Count; i++)
            {
                var entry = entries[i];
                if (entry is not { RolledBack: false, Items: not null } || !ids.SetEquals(entry.Items)
                    || !target.Equals(FullPath(entry.BackupFile), StringComparison.OrdinalIgnoreCase)) continue;
                if (index < 0 || entry.At >= entries[index].At) index = i;
            }
            if (index < 0) return false;
            entries[index] = entries[index] with { RolledBack = true };
            return true;
        });

        static string? FullPath(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return null;
            try { return Path.GetFullPath(path); }
            catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException) { return null; }
        }
    }

    /// <summary>将备份页/全部还原/CLI 还原成功的 (备份文件, 优化项) 同步回写到收益档案，避免已还原项目残留过期徽标或把部分失败误记为已撤回。</summary>
    internal static void MarkRestoredFromResults(IEnumerable<(string File, string Id)> restored, IReadOnlyList<string>? failures = null)
    {
        var failureLines = failures ?? [];
        var byFile = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (file, id) in restored)
        {
            if (string.IsNullOrWhiteSpace(file) || string.IsNullOrWhiteSpace(id)) continue;
            var norm = NormalizeBackupPath(file);
            if (norm is null) continue;
            var fileName = Path.GetFileName(norm);
            if (failureLines.Any(line =>
                line.Contains(id, StringComparison.OrdinalIgnoreCase)
                && (line.Contains(fileName, StringComparison.OrdinalIgnoreCase) || !line.Contains(" / ", StringComparison.Ordinal))))
            {
                continue;
            }
            if (!byFile.TryGetValue(norm, out var set))
            {
                set = new HashSet<string>(StringComparer.Ordinal);
                byFile[norm] = set;
            }
            set.Add(id);
        }
        if (byFile.Count == 0) return;

        Update(entries =>
        {
            var changed = false;
            var pendingCache = new Dictionary<string, HashSet<string>?>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < entries.Count; i++)
            {
                var entry = entries[i];
                if (entry is not { RolledBack: false, Items.Count: > 0 }) continue;
                var entryPath = NormalizeBackupPath(entry.BackupFile);
                if (entryPath is null || !byFile.TryGetValue(entryPath, out var restoredIds)) continue;

                // 满足以下之一即可认定已完全撤回：
                // 1) 本次成功集合已涵盖该记录全部项目；
                // 2) 分批还原后该备份中已无该记录的未还原项目（且本次确实还原了其中至少一项）。
                var allInBatch = entry.Items.All(restoredIds.Contains);
                if (!allInBatch && entry.Items.Any(restoredIds.Contains))
                {
                    if (!pendingCache.TryGetValue(entryPath, out var pending))
                    {
                        pending = ReadPendingIds(entryPath);
                        pendingCache[entryPath] = pending;
                    }
                    allInBatch = pending is not null && entry.Items.All(id => !pending.Contains(id));
                }
                if (allInBatch)
                {
                    entries[i] = entry with { RolledBack = true };
                    changed = true;
                }
            }
            return changed;
        });

        static HashSet<string>? ReadPendingIds(string normalizedPath)
        {
            try
            {
                if (!File.Exists(normalizedPath))
                    return File.Exists(normalizedPath + ".restored") ? new HashSet<string>(StringComparer.Ordinal) : null;
                var records = BackupService.ReadRecords(normalizedPath, requireLocalOrigin: false);
                return records.Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
            }
            catch { return null; }
        }

        static string? NormalizeBackupPath(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return null;
            try
            {
                var full = Path.GetFullPath(path);
                if (full.EndsWith(".restored", StringComparison.OrdinalIgnoreCase))
                    full = full[..^".restored".Length];
                return full;
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException) { return null; }
        }
    }

    private static void Update(Func<List<GainArchiveEntry>, bool> mutate)
    {
        try
        {
            SaveChanges(mutate);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            ErrorLog.Write("gain-archive", ex);
        }
    }

    private static void SaveChanges(Func<List<GainArchiveEntry>, bool> mutate)
    {
        lock (ArchiveLock)
        {
            var entries = ReadArchiveCore(preserveMalformed: true).Entries.ToList();
            if (!mutate(entries)) return;
            var archive = new GainArchive(GainArchive.CurrentSchemaVersion, entries.TakeLast(Capacity).ToList());
            AtomicFile.WriteAllTextDurable(FilePath, JsonSerializer.Serialize(archive, JsonOpts), new UTF8Encoding(false));
        }
        PublishArchiveChanged();
    }

    /// <summary>某游戏的最佳一次确认收益（值得保留里 diffPct 最高的）与最近对照时间。</summary>
    public static (GainArchiveEntry? Best, GainArchiveEntry? Latest, int Count) Summary(
        GainArchive archive, string gameId)
    {
        var entries = archive.Entries
            .Where(e => string.Equals(e.GameId, gameId, StringComparison.OrdinalIgnoreCase))
            .OrderBy(e => e.At).ToList();
        var best = entries
            .Where(e => string.Equals(e.Verdict, "keep", StringComparison.OrdinalIgnoreCase) && e.AvgDiffPct is { })
            .OrderByDescending(e => e.AvgDiffPct!.Value).FirstOrDefault();
        return (best, entries.Count > 0 ? entries[^1] : null, entries.Count);
    }

    /// <summary>导出当前档案（单 JSON，带 schemaVersion 与导出时间）。</summary>
    public static int Export(string path)
    {
        var archive = Load();
        var payload = new { exportedAt = DateTimeOffset.Now, archive.SchemaVersion, archive.Entries };
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        File.WriteAllText(path, JsonSerializer.Serialize(payload, JsonOpts), new UTF8Encoding(false));
        return archive.Entries.Count;
    }

    /// <summary>导入预演：只读外部文件并统计会新增几条、跳过几条重复，不写任何数据。</summary>
    public static GainArchiveImportPreview PreviewImport(string path)
    {
        return ReadExternal(path) is not { } incoming
            ? new GainArchiveImportPreview(false, "文件无法解析，或不是本程序导出的收益档案。", 0, 0, 0, 0)
            : CountPreview(incoming);
    }

    /// <summary>执行导入：跳过与现有重复的条目（同键即同一条），新增条目并入并落盘。</summary>
    public static GainArchiveImportPreview Import(string path)
    {
        if (ReadExternal(path) is not { } incoming)
            return new GainArchiveImportPreview(false, "文件无法解析，或不是本程序导出的收益档案。", 0, 0, 0, 0);
        var preview = CountPreview(incoming);
        if (!preview.Ok) return preview;

        try
        {
            SaveChanges(entries =>
            {
                var indexByKey = new Dictionary<string, int>(StringComparer.Ordinal);
                for (var i = 0; i < entries.Count; i++)
                    indexByKey.TryAdd(entries[i].DedupeKey, i);
                var addedCount = 0;
                var updated = false;
                foreach (var entry in incoming.Entries.OrderBy(e => e.At))
                {
                    if (indexByKey.TryGetValue(entry.DedupeKey, out var existingIdx))
                    {
                        if (!entries[existingIdx].RolledBack && entry.RolledBack)
                        {
                            entries[existingIdx] = entries[existingIdx] with { RolledBack = true };
                            updated = true;
                        }
                        continue;
                    }
                    indexByKey[entry.DedupeKey] = entries.Count;
                    entries.Add(entry);
                    addedCount++;
                }
                preview = preview with { NewCount = addedCount, DuplicateCount = incoming.Entries.Count - addedCount };
                return addedCount > 0 || updated;
            });
            return preview;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            ErrorLog.Write("gain-archive", ex);
            return new GainArchiveImportPreview(false, "写入失败：" + ex.Message, preview.SchemaVersion, preview.IncomingCount, 0, preview.DuplicateCount);
        }
    }

    private static GainArchive? ReadExternal(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var json = File.ReadAllText(path, Encoding.UTF8);
            // 导出文件两种形态都收：裸档案或带导出时间的包裹。
            if (JsonSerializer.Deserialize<GainArchive>(json, JsonOpts) is { Entries.Count: > 0 } bare)
                return bare.SchemaVersion > GainArchive.CurrentSchemaVersion ? null : bare;
            if (JsonSerializer.Deserialize<ExportPayload>(json, JsonOpts) is { } wrapped)
            {
                if (wrapped.SchemaVersion > GainArchive.CurrentSchemaVersion) return null;
                return new GainArchive(wrapped.SchemaVersion, wrapped.Entries ?? []);
            }
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                   or System.Text.Json.JsonException or InvalidOperationException)
        {
            ErrorLog.Write("gain-archive", ex);
            return null;
        }
    }

    private sealed record ExportPayload(DateTimeOffset ExportedAt, int SchemaVersion, IReadOnlyList<GainArchiveEntry>? Entries);

    private static GainArchiveImportPreview CountPreview(GainArchive incoming)
    {
        var seen = Load().Entries.Select(e => e.DedupeKey).ToHashSet(StringComparer.Ordinal);
        var added = incoming.Entries.Count(e => seen.Add(e.DedupeKey));
        return new GainArchiveImportPreview(true, null, incoming.SchemaVersion,
            incoming.Entries.Count, added, incoming.Entries.Count - added);
    }
}
