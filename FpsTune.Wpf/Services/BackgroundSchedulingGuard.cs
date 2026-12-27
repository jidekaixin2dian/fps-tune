using System.IO;
using FpsTune.Wpf.Core;

namespace FpsTune.Wpf.Services;

/// <summary>
/// 每项调度变更都有原值和目标值。原子预写后才改进程，恢复只处理仍等于所写目标的字段。
/// 已退出、复用 PID 和第三方修改均不写回；暂时无法确认的旧身份保留凭证，阻止覆盖。
/// </summary>
internal sealed class BackgroundSchedulingGuard
{
    private sealed record Entry(int Pid, long StartedUtcTicks, string Path, SchedulingState Before, SchedulingState Target);
    private sealed record Journal(int Version, FilterRecoveryOwner Owner, Entry[] Entries, string? Digest = null);

    private const int ReceiptLimit = 2 * 1024 * 1024;
    private static readonly EcoPolicy Eco = new(true, true);
    private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;
    internal static string JournalPath => Path.Combine(UserDataPaths.Root, "session", "background-pending.json");

    private readonly HashSet<Entry> _active = [];
    private string _policy = "";
    internal Func<int, DateTime?>? TestStart { get; set; }
    internal int Count => _active.Count;
    internal bool Pending { get; private set; }
    internal int EcoCount => _active.Count(e => e.Before.Eco != e.Target.Eco);

    internal void Restore(string reason) => Update([], _ => [], 0, false, false, reason);

    internal void Update(string[] selected, Func<string, IReadOnlyList<int>> pids, nuint backgroundMask,
        bool isolate, bool eco, string reason)
    {
        try
        {
            using var gate = SystemMutationGate.Acquire(TimeSpan.FromSeconds(2));
            var journal = Read();
            if (journal is not null && journal.Owner != FilterRecoveryOwner.Current && journal.Owner.IsAlive())
            {
                Pending = true;
                return;
            }

            var entries = journal?.Entries.ToList() ?? [];
            if (journal is null && _active.Count > 0)
            {
                // The running owner can replace a missing file, never a damaged or competing one.
                entries.AddRange(_active);
                Publish(entries);
            }
            var policy = $"{isolate}|{eco}|{backgroundMask}";
            if (_policy != policy) _active.Clear();
            _policy = policy;
            _active.IntersectWith(entries);
            var restored = 0;
            var skipped = 0;
            foreach (var entry in entries.ToArray())
            {
                var keep = _active.Contains(entry) && selected.Contains(entry.Path, Paths);
                using var process = NativeProcessScheduling.Open(entry.Pid, entry.Path, TestStart, out var gone);
                if (process is null && !gone)
                {
                    if (!keep) _active.Remove(entry);
                    continue;
                }
                if (process?.StartedUtcTicks == entry.StartedUtcTicks)
                {
                    if (keep) continue;
                    _active.Remove(entry);
                    if (process.Read() is not { } current) continue;
                    var remaining = RestoreFields(process, entry, current, out var drift);
                    if (remaining != entry.Before)
                    {
                        if (remaining != entry.Target)
                        {
                            entries[entries.IndexOf(entry)] = entry with { Target = remaining };
                            Publish(entries);
                        }
                        continue;
                    }
                    if (drift) skipped++; else restored++;
                }
                else skipped++;
                entries.Remove(entry);
                _active.Remove(entry);
                Publish(entries);
            }
            if (restored != 0) Audit(Str.T("Str.AutoSessionAffinityOff", restored, reason));
            if (skipped != 0) Audit(Str.T("Str.GuardDrift", skipped));
            Pending = entries.Count > _active.Count;
            if (Pending) return;
            if (!isolate && !eco || selected.Length == 0)
            {
                Unavailable = false;
                return;
            }

            var changed = 0;
            var unsupported = false;
            foreach (var path in selected)
            foreach (var pid in pids(path))
            {
                if (Pending) return;
                if (entries.Any(e => e.Pid == pid) || entries.Count >= 256) continue;
                using var process = NativeProcessScheduling.Open(pid, path, TestStart, out _);
                if (process?.Read() is not { } before) continue;
                var mask = before.Affinity & backgroundMask;
                var target = new SchedulingState(
                    isolate && mask != 0 ? mask : before.Affinity,
                    isolate && CanLower(before.Priority) ? NativeProcessScheduling.PriorityBelowNormal : before.Priority,
                    eco && before.Eco is not null ? Eco : before.Eco);
                if (eco && before.Eco is null) unsupported = true;
                if (target == before) continue;
                var entry = new Entry(pid, process.StartedUtcTicks, path, before, target);
                entries.Add(entry);
                Publish(entries);
                var affinityWritten = before.Affinity != target.Affinity && process.WriteAffinity(target.Affinity);
                var priorityWritten = before.Priority != target.Priority && process.WritePriority(target.Priority);
                var ecoWritten = before.Eco != target.Eco && process.WriteEco(Eco);
                var after = process.Read();
                // 读回未知时保留已写入字段的凭证。明确被拒绝的写入即使恰好读到目标值也不接管。
                var confirmed = new SchedulingState(
                    affinityWritten && (after is null || after.Value.Affinity == target.Affinity) ? target.Affinity : before.Affinity,
                    priorityWritten && (after is null || after.Value.Priority == target.Priority) ? target.Priority : before.Priority,
                    ecoWritten && (after?.Eco is null || after.Value.Eco == target.Eco) ? target.Eco : before.Eco);
                if (confirmed != target)
                {
                    unsupported = true;
                    entries.Remove(entry);
                    entry = entry with { Target = confirmed };
                    if (confirmed != before) entries.Add(entry);
                    Publish(entries);
                }
                if (confirmed != before && (after is null || ecoWritten && after.Value.Eco is null))
                {
                    Pending = true;
                    break;
                }
                if (confirmed == before) continue;
                _active.Add(entry);
                changed++;
            }
            if (changed != 0) Audit(Str.T("Str.AutoSessionAffinityOn", changed));
            if (unsupported && !Unavailable) Audit(Str.T("Str.GuardUnsupported"));
            Unavailable = unsupported || _active.Any(e => eco && e.Target.Eco != Eco);
        }
        catch (Exception ex)
        {
            if (!Pending) Audit(Str.T("Str.AutoSessionAuditFailed", PrivacyScrub.Sanitize(ex.Message)));
            Pending = true;
        }
    }

    internal bool Unavailable { get; private set; }

    private static SchedulingState RestoreFields(NativeProcessScheduling process, Entry entry, SchedulingState current, out bool drift)
    {
        var before = entry.Before;
        var target = entry.Target;
        var eco = before.Eco != target.Eco && (current.Eco is null || current.Eco == target.Eco);
        var priority = before.Priority != target.Priority && current.Priority == target.Priority;
        var affinity = before.Affinity != target.Affinity && current.Affinity == target.Affinity;
        if (eco && current.Eco is not null) process.WriteEco(before.Eco!.Value);
        if (priority) process.WritePriority(before.Priority);
        if (affinity) process.WriteAffinity(before.Affinity);
        var after = process.Read();
        drift = before.Eco != target.Eco && after?.Eco != before.Eco
            || before.Priority != target.Priority && after?.Priority != before.Priority
            || before.Affinity != target.Affinity && after?.Affinity != before.Affinity;
        // 一个字段失败不能让下一次重试重新取得其他已还原或外部接管字段的写权。
        return new(
            affinity && (after is null || after.Value.Affinity == target.Affinity) ? target.Affinity : before.Affinity,
            priority && (after is null || after.Value.Priority == target.Priority) ? target.Priority : before.Priority,
            eco && (after?.Eco is null || after.Value.Eco == target.Eco) ? target.Eco : before.Eco);
    }

    private static bool CanLower(uint priority) => priority is 0x20 or 0x8000 or 0x80;

    private static Journal? Read()
    {
        var journal = SessionJournal.Read<Journal>(JournalPath, ReceiptLimit);
        if (journal is null) return null;
        if (journal is not { Version: 1 or 2, Owner.Valid: true, Entries.Length: > 0 and <= 256 }
            || journal.Digest != (journal.Version == 1 ? null : SessionJournal.Digest(journal with { Digest = null }))
            || !journal.Entries.All(Valid) || journal.Entries.DistinctBy(e => e.Pid).Count() != journal.Entries.Length)
            throw new InvalidDataException(Str.T("Str.BackupFormatInvalid"));
        return journal;
    }

    private static bool Valid(Entry e) => e is { Pid: > 0, StartedUtcTicks: > 0, Path.Length: <= 1024 }
        && e.StartedUtcTicks <= DateTime.MaxValue.Ticks && e.Before.Priority != 0
        && Paths.Equals(AutoPerformanceSessionService.NormalizePaths([e.Path]).SingleOrDefault(), e.Path)
        && e.Target != e.Before && e.Target.Affinity != 0 && (e.Target.Affinity & e.Before.Affinity) == e.Target.Affinity
        && (e.Target.Priority == e.Before.Priority || CanLower(e.Before.Priority) && e.Target.Priority == NativeProcessScheduling.PriorityBelowNormal)
        && (e.Target.Eco == e.Before.Eco || e.Before.Eco is not null && e.Target.Eco == Eco);

    private static void Publish(List<Entry> entries)
    {
        if (entries.Count == 0) { File.Delete(JournalPath); return; }
        if (!entries.All(Valid)) throw new InvalidDataException(Str.T("Str.BackupFormatInvalid"));
        var journal = new Journal(2, FilterRecoveryOwner.Current, entries.ToArray());
        SessionJournal.Write(JournalPath, journal with { Digest = SessionJournal.Digest(journal) }, ReceiptLimit);
    }

    private static void Audit(string message)
        => AutoProfileActivityStore.Append(new AutoProfileEvent(DateTime.Now, AutoProfileActivityStore.KindInfo, "", null, message));
}
