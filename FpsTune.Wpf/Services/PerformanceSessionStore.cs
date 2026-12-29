using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FpsTune.Wpf.Services;

/// <summary>
/// 性能会话本地持久化：%LOCALAPPDATA%\FpsTune\sessions\&lt;id&gt;.json。
/// - 原子写入（AtomicFile）；
/// - 损坏文件留档 .corrupt 并跳过，不阻塞其余会话；
/// - schemaVersion 不兼容时返回明确错误，不删除用户数据；
/// - 保留上限 MaxSessions，超出删除最旧（仅限本目录、仅限符合命名规则的文件）；
/// - 运行中会话周期性快照到 _active.json，进程异常退出后下次启动可恢复。
/// </summary>
public static class PerformanceSessionStore
{
    public const int CurrentSchemaVersion = 1;
    public const int MaxSessions = 30;
    // Persisted sessions must remain readable when a user later enables low-spec
    // mode (whose live buffer is smaller), so this is independent of UI settings.
    public const int MaxSamplesPerSession = 14400;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never
    };

    internal static string? OverrideDir { get; set; }
    internal static Action<string>? DeleteFileOverride { get; set; }
    internal static Action<string>? WriteActiveTombstoneOverride { get; set; }
    private static readonly object ActiveOwnershipSync = new();
    private static FileStream? ActiveOwner;

    public static string SessionsDir => OverrideDir ?? Path.Combine(UserDataPaths.Root, "sessions");

    public static string ActiveSessionPath => Path.Combine(SessionsDir, "_active.json");

    internal static string ActiveLockPath => Path.Combine(SessionsDir, "_active.lock");
    internal static string ActiveCancellationPath => Path.Combine(SessionsDir, "_active.cancelled");

    /// <summary>
    /// 获取运行中会话的跨进程所有权。锁句柄必须保持到会话结束；进程崩溃时由
    /// OS 释放句柄，下一实例即可安全接管恢复。同一进程也只允许一个持有者。
    /// </summary>
    internal static ActiveSessionLease? TryAcquireActiveSessionOwnership()
    {
        lock (ActiveOwnershipSync)
        {
            if (ActiveOwner is not null)
                return null;

            FileStream? stream = null;
            try
            {
                Directory.CreateDirectory(SessionsDir);
                var lockPath = ActiveLockPath;
                stream = new FileStream(
                    lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                ActiveOwner = stream;
                return new ActiveSessionLease(stream, lockPath);
            }
            catch
            {
                stream?.Dispose();
                return null;
            }
        }
    }

    internal static bool HasActiveSessionOwnership
    {
        get
        {
            lock (ActiveOwnershipSync)
                return ActiveOwner is not null;
        }
    }

    public static void Save(PerformanceSession session)
    {
        EnsureValidSessionForSave(session);
        Directory.CreateDirectory(SessionsDir);
        var path = Path.Combine(SessionsDir, FileNameFor(session.Id));
        AtomicFile.WriteAllText(path, JsonSerializer.Serialize(session, JsonOpts), new UTF8Encoding(false));
    }

    /// <summary>加载全部会话（按开始时间倒序）。损坏文件留档后跳过。</summary>
    public static List<PerformanceSession> LoadAll()
        => EnumerateSessions().OrderByDescending(s => s.StartedAt).ToList();

    /// <summary>历史页面只保留摘要；逐文件读取，避免同时持有全部采样点。</summary>
    public static List<SessionHistoryEntry> LoadHistory()
        => EnumerateSessions().Select(s => new SessionHistoryEntry(
            s with { Samples = Array.Empty<SessionSamplePoint>(),
                EndedAt = s.EndedAt ?? (s.Samples.Count > 0 ? s.Samples[^1].T : s.StartedAt) },
            SessionStatistics.Summarize(s)))
            .OrderByDescending(s => s.Header.StartedAt).ToList();

    private static IEnumerable<PerformanceSession> EnumerateSessions()
    {
        List<string>? files = null;
        try
        {
            if (!Directory.Exists(SessionsDir))
                yield break;
            files = Directory.GetFiles(SessionsDir, "*.json").ToList();
        }
        catch
        {
            files = null;
        }

        if (files is null) yield break;
        foreach (var file in files)
        {
            if (IsManagedSessionFile(file) && TryLoadFile(file, out var session, out _) && session is not null)
                yield return session;
        }
    }

    /// <summary>诊断只读：不触发损坏留档，不加载活动会话，也不长期持有所有历史的采样点。</summary>
    internal static (IReadOnlyList<SessionHistoryEntry> Recent, int Unreadable) ReadForDiagnostics(string directory)
    {
        const int limit = 5;
        string[] files;
        try { files = Directory.GetFiles(directory, "*.json"); }
        catch (DirectoryNotFoundException) { return ([], 0); }

        var recent = new List<PerformanceSession>(limit + 1);
        var unreadable = 0;
        foreach (var file in files.Where(IsManagedSessionFile))
        {
            if (!TryLoadFileCore(file, preserveCorrupt: false, out var session, out _, out _) || session is null)
            {
                unreadable++;
                continue;
            }
            var index = recent.FindIndex(other => other.StartedAt < session.StartedAt);
            recent.Insert(index < 0 ? recent.Count : index, session);
            if (recent.Count > limit) recent.RemoveAt(limit);
        }
        return (recent.Select(s => new SessionHistoryEntry(
            s with { Samples = [] }, SessionStatistics.Summarize(s))).ToArray(), unreadable);
    }

    /// <summary>读取单个会话文件。schemaVersion 不兼容时 error 说明且不删除；损坏时留档 .corrupt。</summary>
    public static bool TryLoadFile(string path, out PerformanceSession? session, out string? error)
        => TryLoadFileCore(path, preserveCorrupt: true, out session, out error, out _);

    private static bool TryLoadFileCore(string path, bool preserveCorrupt, out PerformanceSession? session,
        out string? error, out bool invalidData)
    {
        session = null;
        error = null;
        invalidData = false;
        string? json = null;
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                error = "文件不存在";
                return false;
            }
            json = File.ReadAllText(path, Encoding.UTF8);
            var parsed = JsonSerializer.Deserialize<PerformanceSession>(json, JsonOpts);
            if (parsed is null)
            {
                invalidData = true;
                error = "会话数据不完整";
                if (preserveCorrupt) AtomicFile.PreserveCorrupt(path);
                return false;
            }
            if (parsed.SchemaVersion > CurrentSchemaVersion)
            {
                error = $"会话格式版本过新（v{parsed.SchemaVersion}，当前支持 v{CurrentSchemaVersion}）";
                return false;
            }
            if (parsed.SchemaVersion < CurrentSchemaVersion)
            {
                invalidData = string.IsNullOrWhiteSpace(parsed.Id) && !HasFutureSchema(json);
                error = $"会话格式版本过旧（v{parsed.SchemaVersion}，当前支持 v{CurrentSchemaVersion}）";
                if (preserveCorrupt) AtomicFile.PreserveCorrupt(path);
                return false;
            }
            if (string.IsNullOrWhiteSpace(parsed.Id))
            {
                invalidData = true;
                error = "会话数据不完整";
                if (preserveCorrupt) AtomicFile.PreserveCorrupt(path);
                return false;
            }
            if (!TryValidateSession(parsed, allowActiveId: false, out error))
            {
                invalidData = true;
                if (preserveCorrupt) AtomicFile.PreserveCorrupt(path);
                return false;
            }
            session = parsed;
            return true;
        }
        catch (Exception ex)
        {
            // A newer schema may also have an incompatible shape for a known field.
            invalidData = ex is JsonException && json is not null && !HasFutureSchema(json);
            if (preserveCorrupt) AtomicFile.PreserveCorrupt(path);
            error = preserveCorrupt ? "会话文件损坏，已留档 .corrupt：" + ex.Message : ex.GetType().Name;
            return false;
        }
    }

    /// <summary>仅删除指定 id 的会话文件；id 必须是合法会话标识，绝不递归清理目录。</summary>
    public static bool Delete(string id)
    {
        if (!IsValidSessionId(id))
            return false;
        try
        {
            var path = Path.Combine(SessionsDir, FileNameFor(id));
            if (!File.Exists(path))
                return false;
            File.Delete(path);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>保留最近 max 个会话，删除更旧的；只处理本目录下符合命名规则的会话文件。</summary>
    public static void EnforceRetention(int max = MaxSessions)
    {
        try
        {
            if (!Directory.Exists(SessionsDir))
                return;
            max = Math.Max(0, max);
            var sessions = LoadAll();
            foreach (var old in sessions.Skip(max))
                Delete(old.Id);
        }
        catch
        {
            // 保留策略失败不影响主流程
        }
    }

    // ---------- 运行中快照（进程异常退出后的恢复） ----------

    public static void SaveActiveSnapshot(PerformanceSession partial)
    {
        using var lease = TryAcquireActiveSessionOwnership();
        lease?.SaveSnapshot(partial);
    }

    private static bool WriteActiveSnapshot(PerformanceSession partial)
    {
        if (!TryValidateSession(partial, allowActiveId: true, out _))
            return false;
        Directory.CreateDirectory(SessionsDir);
        AtomicFile.WriteAllText(ActiveSessionPath, JsonSerializer.Serialize(partial, JsonOpts), new UTF8Encoding(false));
        return true;
    }

    public static PerformanceSession? LoadActiveSnapshot()
    {
        try
        {
            if (!File.Exists(ActiveSessionPath))
                return null;
            var parsed = JsonSerializer.Deserialize<PerformanceSession>(File.ReadAllText(ActiveSessionPath, Encoding.UTF8), JsonOpts);
            if (parsed is null)
            {
                AtomicFile.PreserveCorrupt(ActiveSessionPath);
                return null;
            }
            // A future schema must stay untouched so a newer build can recover it;
            // promoting it here would write data the current build cannot interpret.
            if (parsed.SchemaVersion > CurrentSchemaVersion)
                return null;
            if (parsed.SchemaVersion < CurrentSchemaVersion ||
                !TryValidateSession(parsed, allowActiveId: true, out _))
            {
                AtomicFile.PreserveCorrupt(ActiveSessionPath);
                return null;
            }
            return parsed;
        }
        catch
        {
            AtomicFile.PreserveCorrupt(ActiveSessionPath);
            return null;
        }
    }

    /// <summary>
    /// 是否存在"本版本无法解释"的活动快照（来自更新的版本，或已损坏/结构不合法）。
    /// 这类快照会阻塞新会话，但绝不能静默删除，必须由用户明确决定是否归档。
    /// 注意：损坏文件会在读取时按既有约定留档一份 .corrupt。
    /// </summary>
    public static bool HasUnreadableActiveSnapshot()
    {
        try
        {
            if (!File.Exists(ActiveSessionPath))
                return false;
            if (IsFutureSchemaActiveSnapshot())
                return true;
            return LoadActiveSnapshot() is null;
        }
        catch
        {
            return File.Exists(ActiveSessionPath);
        }
    }

    /// <summary>
    /// 用户明确要求后，把无法解释的活动快照改名留档（绝不删除、不参与统计），
    /// 让性能会话恢复可用。可读的快照一律拒绝归档，避免丢掉可恢复数据。
    /// </summary>
    public static bool TryArchiveUnreadableActiveSnapshot(out string? archivedPath, out string? error)
    {
        archivedPath = null;
        error = null;

        var ownership = TryAcquireActiveSessionOwnership();
        if (ownership is null)
        {
            error = "性能会话正在使用中，或另一个 FpsTune 实例持有会话锁。";
            return false;
        }

        using (ownership)
        {
            if (!File.Exists(ActiveSessionPath))
            {
                error = "没有需要归档的活动快照。";
                return false;
            }

            if (!HasUnreadableActiveSnapshot())
            {
                error = "当前活动快照可以被本版本读取，请走正常恢复流程，未执行归档。";
                return false;
            }

            try
            {
                Directory.CreateDirectory(SessionsDir);
                var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
                var target = Path.Combine(SessionsDir, $"_active.archived-{stamp}.json");
                for (var i = 1; File.Exists(target) && i < 100; i++)
                    target = Path.Combine(SessionsDir, $"_active.archived-{stamp}-{i}.json");

                File.Move(ActiveSessionPath, target);
                archivedPath = target;
                // 墓碑只对原快照有意义：归档成功后一并清理（清理失败不影响归档结果）。
                ownership.ClearTombstone();
                return !File.Exists(ActiveSessionPath);
            }
            catch (Exception ex)
            {
                error = "归档失败：" + (string.IsNullOrWhiteSpace(ex.Message) ? ex.GetType().Name : ex.Message);
                return false;
            }
        }
    }

    public static bool ClearActiveSnapshot()
    {
        using var lease = TryAcquireActiveSessionOwnership();
        return lease?.ClearSnapshot() == true;
    }

    private static bool DeleteSnapshot()
    {
        if (!HasActiveSnapshot)
            return true;
        if (DeleteFileOverride is { } delete)
            delete(ActiveSessionPath);
        else
            File.Delete(ActiveSessionPath);
        return !HasActiveSnapshot;
    }

    public static bool MarkActiveSnapshotCancelled()
    {
        using var lease = TryAcquireActiveSessionOwnership();
        return lease?.MarkCancelled() == true;
    }

    private static bool WriteTombstone(string marker)
    {
        Directory.CreateDirectory(SessionsDir);
        if (WriteActiveTombstoneOverride is { } write)
            write(ActiveCancellationPath);
        else
            AtomicFile.WriteAllTextDurable(ActiveCancellationPath, marker + "\n", new UTF8Encoding(false));
        return true;
    }

    public static bool ClearActiveCancellation()
    {
        using var lease = TryAcquireActiveSessionOwnership();
        return lease?.ClearTombstone() == true;
    }

    private static bool DeleteTombstone()
    {
        if (HasActiveCancellation)
            File.Delete(ActiveCancellationPath);
        return !HasActiveCancellation;
    }

    internal static bool HasActiveSnapshot => Occupied(ActiveSessionPath);
    internal static bool HasActiveCancellation => Occupied(ActiveCancellationPath);

    // File.Exists also returns false for access errors and directories. Only a
    // genuinely absent path allows us to forget the corresponding receipt.
    private static bool Occupied(string path)
    {
        try { _ = File.GetAttributes(path); return true; }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return false; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; }
    }

    private enum ActiveTombstoneKind
    {
        None,
        Cancelled,
        Handled,
        Unknown,
        Unreadable
    }

    private static ActiveTombstoneKind ReadActiveTombstone()
    {
        try
        {
            return File.ReadAllText(ActiveCancellationPath, Encoding.UTF8) switch
            {
                "cancelled" or "cancelled\n" or "cancelled\r\n" => ActiveTombstoneKind.Cancelled,
                "handled" or "handled\n" or "handled\r\n" => ActiveTombstoneKind.Handled,
                _ => ActiveTombstoneKind.Unknown
            };
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return ActiveTombstoneKind.None;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A sharing violation gives no information about the marker's bytes.
            return ActiveTombstoneKind.Unreadable;
        }
    }

    private static bool IsFutureSchemaActiveSnapshot()
    {
        try
        {
            if (!File.Exists(ActiveSessionPath))
                return false;
            return HasFutureSchema(File.ReadAllText(ActiveSessionPath, Encoding.UTF8));
        }
        catch { return false; }
    }

    private static bool HasFutureSchema(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return false;
            if (!document.RootElement.TryGetProperty("SchemaVersion", out var schema) &&
                !document.RootElement.TryGetProperty("schemaVersion", out schema))
                return false;
            return schema.ValueKind == JsonValueKind.Number &&
                schema.TryGetInt32(out var version) &&
                version > CurrentSchemaVersion;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool QuarantineUnknownActiveTombstone()
    {
        var path = ActiveCancellationPath;
        var archive = path + ".corrupt";
        if (Occupied(archive)) archive = path + "." + Guid.NewGuid().ToString("N") + ".corrupt";
        File.Move(path, archive);
        return !HasActiveCancellation;
    }

    /// <summary>
    /// 启动恢复与新录制共用清理规则。仅对已确认取消或已处理且本版本可读的快照重试删除。
    /// 返回值表示路径已可供新会话使用。无法解释的快照仍须由用户明确归档。
    /// </summary>
    private static bool TryFinishCleanup(ActiveSessionLease ownership, ActiveTombstoneKind tombstone)
    {
        if (tombstone == ActiveTombstoneKind.None) return !HasActiveSnapshot;
        if (tombstone == ActiveTombstoneKind.Unknown) return ownership.QuarantineMarker() && !HasActiveSnapshot;
        if (tombstone is not (ActiveTombstoneKind.Cancelled or ActiveTombstoneKind.Handled)) return false;

        if (HasActiveSnapshot && (IsFutureSchemaActiveSnapshot() || LoadActiveSnapshot() is null || !ownership.ClearSnapshot()))
            return false;
        return ownership.ClearTombstone() && !HasActiveSnapshot;
    }

    /// <summary>
    /// 恢复上次异常退出的会话：快照样本数 ≥ minSamples 时转正保存并返回，否则直接丢弃。
    /// </summary>
    public static PerformanceSession? RecoverInterruptedSession(int minSamples = 5)
    {
        // Recovery is destructive (it may clear _active.json), so it must own
        // the same cross-process lease as a running session first.
        var ownership = TryAcquireActiveSessionOwnership();
        if (ownership is null)
            return null;
        using (ownership)
        {
            var tombstone = ReadActiveTombstone();
            if (tombstone != ActiveTombstoneKind.None)
            {
                TryFinishCleanup(ownership, tombstone);
                return null;
            }

            var snapshot = LoadActiveSnapshot();
            if (snapshot is null)
                return null;
            var original = ProbeHistory(snapshot, allowDrainedFps: true);
            if (original == HistoryStatus.Unreadable)
                return null;
            if (original == HistoryStatus.Matching)
            {
                // History was committed before a crash or a failed handled-marker write.
                // A failed cleanup may be retried without re-importing the same session.
                if (ownership.ClearSnapshot())
                    ownership.ClearTombstone();
                return null;
            }
            if (snapshot.Samples.Count < Math.Max(0, minSamples))
            {
                ownership.MarkCancelled();
                if (ownership.ClearSnapshot())
                    ownership.ClearTombstone();
                return null;
            }

            var recoveryId = RecoveryIdFor(snapshot);
            var recovered = snapshot with
            {
                Id = recoveryId,
                Name = string.IsNullOrWhiteSpace(snapshot.Name) ? "（上次中断的会话）" : snapshot.Name + "（中断恢复）",
                EndedAt = snapshot.Samples.Count > 0 ? snapshot.Samples[^1].T : snapshot.StartedAt
            };
            var destination = ProbeHistory(recovered, allowDrainedFps: false);
            if (destination is HistoryStatus.Unreadable or HistoryStatus.Different)
                return null;
            if (destination == HistoryStatus.Missing)
            {
                try
                {
                    EnsureValidSessionForSave(recovered);
                    var path = Path.Combine(SessionsDir, FileNameFor(recoveryId));
                    AtomicFile.WriteAllTextDurable(path, JsonSerializer.Serialize(recovered, JsonOpts),
                        new UTF8Encoding(false), overwrite: false);
                }
                catch
                {
                    // A late collision or failed save must leave the source intact for retry.
                    return null;
                }
            }
            if (ownership.ClearSnapshot())
                ownership.ClearTombstone();
            return recovered;
        }
    }

    private enum HistoryStatus { Missing, Matching, Different, Unreadable }

    private static HistoryStatus ProbeHistory(PerformanceSession snapshot, bool allowDrainedFps)
    {
        // Legacy autosaves use "active-snapshot" and never had a target history path.
        if (!IsValidSessionId(snapshot.Id)) return HistoryStatus.Missing;
        var path = Path.Combine(SessionsDir, FileNameFor(snapshot.Id));
        try
        {
            // File.Exists also returns false on access errors. A read-only probe must
            // distinguish confirmed absence, damaged data and a temporary lock.
            if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                return HistoryStatus.Unreadable;
        }
        catch (FileNotFoundException) { return HistoryStatus.Missing; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return HistoryStatus.Unreadable;
        }
        if (!TryLoadFileCore(path, preserveCorrupt: false, out var history, out _, out var invalidData) || history is null)
            // Conflicting data at the original ID allows a separate recovery ID.
            // At the recovery ID, Different still blocks publication and cleanup.
            return invalidData ? HistoryStatus.Different : HistoryStatus.Unreadable;

        // Only FPS and its reason can arrive after the frozen hardware samples. Compare every
        // other field and each sample by value, including any FPS data already in the snapshot.
        if (allowDrainedFps && snapshot.Fps is null && snapshot.FpsNote is null)
            history = history with { Fps = null, FpsNote = null };
        return history with { Samples = snapshot.Samples } == snapshot
            && history.Samples.SequenceEqual(snapshot.Samples)
            ? HistoryStatus.Matching : HistoryStatus.Different;
    }

    private static string RecoveryIdFor(PerformanceSession snapshot)
    {
        // Exclude the active marker itself so the same snapshot has the same
        // legal 32-hex recovery Id across retries and process restarts.
        var canonical = snapshot with { Id = "" };
        var json = JsonSerializer.Serialize(canonical, JsonOpts);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(json));
        return Convert.ToHexString(hash.AsSpan(0, 16)).ToLowerInvariant();
    }

    // ---------- 标识与文件名 ----------

    public static string NewSessionId() => Guid.NewGuid().ToString("N");

    public static string FileNameFor(string id)
    {
        if (!IsValidSessionId(id))
            throw new ArgumentException("会话 id 必须是 32 位十六进制标识", nameof(id));
        return id + ".json";
    }

    public static bool IsValidSessionId(string? id)
        => !string.IsNullOrWhiteSpace(id)
           && id.All(c => Uri.IsHexDigit(c))
           && id.Length is 32;

    /// <summary>只认 <32位hex>.json 的会话文件；_active.json、.corrupt 等不参与保留策略。</summary>
    public static bool IsManagedSessionFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;
        var name = Path.GetFileName(path);
        if (!name.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            return false;
        return IsValidSessionId(name[..^5]);
    }

    private static void EnsureValidSessionForSave(PerformanceSession session)
    {
        if (session is null)
            throw new ArgumentNullException(nameof(session));
        if (!TryValidateSession(session, allowActiveId: false, out var error))
            throw new ArgumentException(error, nameof(session));
    }

    /// <summary>
    /// 拒绝语法上是 JSON、但结构不完整或数值越界的文件，避免坏数据进入
    /// UI/洞察并在后续恢复时被当成可信会话。
    /// </summary>
    private static bool TryValidateSession(PerformanceSession? session, bool allowActiveId, out string error)
    {
        error = "";
        if (session is null)
        {
            error = "会话数据为空";
            return false;
        }
        if (string.IsNullOrWhiteSpace(session.Id) ||
            (!allowActiveId && !IsValidSessionId(session.Id)))
        {
            error = "会话 id 不完整或不合法";
            return false;
        }
        if (string.IsNullOrWhiteSpace(session.Name))
        {
            error = "会话名称不完整";
            return false;
        }
        if (session.StartedAt == default)
        {
            error = "会话开始时间不完整";
            return false;
        }
        if (session.EndedAt is { } ended && ended < session.StartedAt)
        {
            error = "会话结束时间早于开始时间";
            return false;
        }
        if (!double.IsFinite(session.IntervalSeconds) || session.IntervalSeconds <= 0)
        {
            error = "采样间隔不合法";
            return false;
        }
        if (session.Samples is null)
        {
            error = "样本列表缺失";
            return false;
        }
        if (!SessionConditionRules.IsValid(session.Conditions))
        {
            error = Str.T("Str.ConditionInvalid");
            return false;
        }
        if (session.Samples.Count > MaxSamplesPerSession)
        {
            error = "样本数量超过本地缓冲上限";
            return false;
        }
        if (session.VramTotalMib is { } total &&
            (!double.IsFinite(total) || total <= 0))
        {
            error = "显存容量不合法";
            return false;
        }
        foreach (var sample in session.Samples)
        {
            if (sample is null || sample.T == default)
            {
                error = "样本时间不完整";
                return false;
            }
            if (!IsPercent(sample.CpuPct) || !IsPercent(sample.MemPct) || !IsPercent(sample.GpuPct))
            {
                error = "百分比样本超出 0-100 或不是有限数值";
                return false;
            }
            if (sample.VramUsedMib is { } used &&
                (!double.IsFinite(used) || used < 0))
            {
                error = "显存用量样本不合法";
                return false;
            }
        }
        return true;
    }

    private static bool IsPercent(double? value)
        => value is null || (double.IsFinite(value.Value) && value.Value is >= 0 and <= 100);

    internal sealed class ActiveSessionLease : IDisposable
    {
        private FileStream? _stream;
        private readonly string _lockPath;

        public ActiveSessionLease(FileStream stream, string lockPath)
        {
            _stream = stream;
            _lockPath = lockPath;
        }

        internal void SaveSnapshot(PerformanceSession session) => WithOwnership(() => WriteActiveSnapshot(session));

        internal bool ClearSnapshot() => WithOwnership(DeleteSnapshot);
        internal void CommitRecording(PerformanceSession session)
        {
            try { Save(session); }
            catch
            {
                // Retain the drained FPS result as well if the historical write failed.
                SaveSnapshot(session);
                throw;
            }
            EnforceRetention();
            FinishSnapshot(cancelled: false);
        }

        internal void CancelRecording() => FinishSnapshot(cancelled: true);

        private void FinishSnapshot(bool cancelled)
        {
            if (HasActiveSnapshot)
            {
                // Keep the durable marker until the snapshot is gone. On marker failure the
                // caller must see an error and the only recoverable copy must stay intact.
                if (!(cancelled ? MarkCancelled() : MarkHandled()))
                    throw new IOException(Str.T(cancelled ? "Str.SessionCancelReceiptFailed" : "Str.SessionHandledReceiptFailed"));
                if (!ClearSnapshot()) return;
            }
            ClearTombstone();
        }

        internal bool MarkCancelled() => WithOwnership(() => WriteTombstone("cancelled"));
        internal bool MarkHandled() => WithOwnership(() => WriteTombstone("handled"));
        internal bool ClearTombstone() => WithOwnership(DeleteTombstone);
        internal bool QuarantineMarker() => WithOwnership(QuarantineUnknownActiveTombstone);
        internal bool PrepareForNewSession() => WithOwnership(() => TryFinishCleanup(this, ReadActiveTombstone()));

        private bool WithOwnership(Func<bool> action)
        {
            lock (ActiveOwnershipSync)
            {
                if (_stream is null || !ReferenceEquals(_stream, ActiveOwner))
                    return false;
                try { return action(); }
                catch { return false; }
            }
        }

        public void Dispose()
        {
            var stream = Interlocked.Exchange(ref _stream, null);
            if (stream is null)
                return;
            try
            {
                lock (ActiveOwnershipSync)
                {
                    try { stream.Dispose(); }
                    finally
                    {
                        if (ReferenceEquals(ActiveOwner, stream))
                            ActiveOwner = null;
                    }
                }
            }
            finally
            {
                // The handle must be closed before attempting cleanup. A
                // competing process may acquire the same lock in this window;
                // in that case deletion fails harmlessly and must not revoke
                // the other process's ownership.
                try { File.Delete(_lockPath); }
                catch { /* stale lock cleanup is best effort */ }
            }
        }
    }
}
