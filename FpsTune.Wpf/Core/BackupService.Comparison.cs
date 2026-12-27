using System.IO;
using System.Security.Cryptography;
using System.Text;
using FpsTune.Wpf.Services;
using Microsoft.Win32;

namespace FpsTune.Wpf.Core;

public static partial class BackupService
{
    // The restart marker contains a basename, never a destination supplied to RestoreAll.
    internal static string ComparisonFile(string name)
    {
        if (!IsSafeBackupFileName(name) || name != Path.GetFileName(name)
            || !name.StartsWith(V2BackupPrefix, StringComparison.Ordinal)
            || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new InvalidDataException(Str.T("Str.BackupFormatInvalid"));
        return Path.GetFullPath(Path.Combine(BackupDir, name));
    }

    internal static IReadOnlyList<BackupRecord> ComparisonRecords(RebootComparison job)
    {
        if (string.IsNullOrEmpty(job.Environment?.Machine) || job.Environment.Machine != RebootConditions.CurrentMachine)
            throw new InvalidDataException(Str.T("Str.BackupOtherOrigin"));
        var file = ComparisonFile(job.BackupName);
        var current = File.Exists(file) ? file : file + ".restored";
        var records = ReadRecords(current, requireLocalOrigin: true);
        if (OperationId(current) != job.OperationId || records.Any(r => r.Id != job.ItemId)
            || job.Step == RebootStep.Preparing && (job.TargetDigest is not null || job.BackupDigest is not null
                || records.Any(r => r.MutationState != "pending"))
            || job.Step != RebootStep.Preparing && (records.Count == 0 || job.TargetDigest != ComparisonTargetDigest(records, job))
            || job.Step is RebootStep.AwaitingRestart or RebootStep.RecoverOnly && job.BackupDigest is not { Length: 64 }
            || job.BackupDigest is { } digest && digest != ComparisonDigest(records)
            || current != file && records.Any(r => !r.Restored))
            throw new InvalidDataException(Str.T("Str.BackupTargetChanged"));
        foreach (var record in records) ValidateRecord(record);
        return records;
    }

    // Restore progress is deliberately excluded. A partial, verified rollback can be
    // retried, but replacing or truncating any row invalidates the comparison.
    internal static string ComparisonDigest(IEnumerable<BackupRecord> rows) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Concat(rows.Select(RecordFingerprint)))));

    // Sealed before the first mutation. Normalize only the post-write fields so a crash
    // during native readback cannot grant authority over a different original or target.
    internal static string ComparisonTargetDigest(IEnumerable<BackupRecord> rows, RebootComparison job) =>
        ComparisonDigest(rows.Select(row => Planned(row, job)));

    private static BackupRecord Planned(BackupRecord row, RebootComparison job)
    {
        if (row.Id != job.ItemId) throw new InvalidDataException(Str.T("Str.BackupTargetChanged"));
        var planned = row.Copy();
        SetComparisonTargets(planned, job);
        planned.MutationState = "uncertain";
        ValidateRecord(planned);
        return planned;
    }

    internal static void RequireAppliedComparison(RebootComparison job, bool checkDetection = true)
    {
        using var gate = SystemMutationGate.Acquire();
        var records = ComparisonRecords(job);
        if (records.Count == 0 || records.Any(r => r.Restored || r.MutationState != "applied"))
            throw new InvalidDataException(Str.T("Str.BackupTargetChanged"));
        foreach (var row in records)
        {
            VerifyRestorableState(row, RequiredState.Target);
            VerifyRestorableState(Planned(row, job), RequiredState.Target);
        }
        var item = OptimizationCatalog.Items.Single(i => i.Id == job.ItemId && i.Reboot);
        if (checkDetection && job.ItemId is not ("keyboard-latency" or "mouse-latency") &&
            !DetectionService.GetItemState(item, null).Optimized)
            throw new InvalidDataException(Str.T("Str.BackupTargetChanged"));
    }

    internal static ComparisonRollbackResult RestoreComparison(RebootComparison job, bool explicitRetry, bool confirmedNoWrite = false)
    {
        using var gate = SystemMutationGate.Acquire();
        var file = ComparisonFile(job.BackupName);
        var records = ComparisonRecords(job);
        if (records.Count == 0) return new(true, 0, null); // Preparing, before capture.
        if (!TryLoadRestoreJournal(out var journal, out var error)) throw new InvalidDataException(error);
        if (journal is not null && (journal.BackupFile != job.BackupName || journal.RecordId != job.ItemId ||
            journal.RecordIndex >= records.Count || RecordFingerprint(records[journal.RecordIndex]) != journal.RecordFingerprint))
            throw new InvalidDataException(Str.T("Str.BackupTargetChanged"));
        // Only a live, matching apply result can attest that no write was attempted.
        // A progress flag found after a crash is not sufficient evidence.
        if (confirmedNoWrite && job.Step == RebootStep.Applying && journal is null &&
            records.All(r => r is { Restored: true, MutationState: "unchanged" }))
            return new(true, 0, null);
        var updated = false;
        foreach (var row in records)
        {
            var planned = Planned(row, job);
            if (row.Restored || job.Step == RebootStep.Preparing)
            {
                VerifyRestorableState(planned, RequiredState.Original);
                if (job.Step != RebootStep.Preparing) continue;
            }
            else
            {
                // A recorded post value alone is insufficient. Never claim a third-party
                // change made between the native write and the first successful readback.
                VerifyRestorableState(planned);
                try { VerifyRestorableState(planned, RequiredState.Original); }
                catch (BackupCompatibilityException)
                {
                    if (row.MutationState == "pending")
                    {
                        // Older pending receipts have no per-field intent. New ones narrow
                        // recovery to commands that were about to run before interruption.
                        if (row is not ({ Kind: "power-tuning", PostBoostValue: not null } or
                            { Kind: "power-aspm", PostAspmValue: not null }))
                            SetComparisonTargets(row, job);
                        row.MutationState = "uncertain";
                        updated = true;
                    }
                    VerifyRestorableState(row);
                    continue;
                }
            }
            // A process can die after restoring a row but before persisting progress.
            // Mark only verified originals. The normal journal path still checks its
            // file, row index and fingerprint before clearing an in-flight entry.
            row.Restored = true;
            updated = true;
        }
        if (!File.Exists(file))
        {
            if (journal is not null || updated || !File.Exists(file + ".restored") || !records.All(r => r.Restored))
                throw new InvalidDataException(Str.T("Str.BackupTargetChanged"));
            return new(true, 0, null);
        }
        if (explicitRetry && journal is not null && records[journal.RecordIndex] is { Restored: false } interrupted)
        {
            // An explicit retry can finish this exact journalled operation. Keep the journal
            // intact until the original has been verified and progress is durable. The
            // automatic path and unrelated backups still refuse uncertain writes.
            job.RequireOwner();
            if (RecordFingerprint(interrupted) != journal.RecordFingerprint)
                throw new InvalidDataException(Str.T("Str.BackupTargetChanged"));
            VerifyRestorableState(Planned(interrupted, job));
            VerifyRestorableState(interrupted);
            RestoreAndMark(interrupted, verifyOriginal: true);
            updated = true;
        }
        if (updated) PersistRestoreProgress(file, SerializeRecords(file, records));

        string[] ids = [job.ItemId];
        var result = ComparisonPlanner.VerifyRollback(file, ids, RestoreBackups(ids, file, job));
        return result.Ok && !IsOperationResolved(file)
            ? new(false, result.RestoredCount, Str.T("Str.BackupPendingWrite")) : result;
    }

    private static void SetComparisonTargets(BackupRecord row, RebootComparison job)
    {
        switch (row.Kind)
        {
            case "registry":
                row.PostValue = row.Id switch
                {
                    "net-nagle-off" or "gpu-pstate-lock" => 1,
                    "nic-power-save-off" => (row.Existed ? (int)ConvertValue(row.OldValue!, RegistryValueKind.DWord) : 0) | 0x18,
                    "keyboard-latency" or "mouse-latency" when job.QueueDepth is int depth &&
                        depth == InputQueuePolicy.Normalize(depth) => depth,
                    _ => SimpleRegistryTweak.For(row.Id)?.Value ?? throw new InvalidDataException(Str.T("Str.BackupPendingWrite"))
                };
                row.PostExisted = true;
                if (row.Id == "net-nagle-off")
                {
                    row.SecondaryPostExisted = true;
                    row.SecondaryPostValue = 1;
                }
                break;
            case "service":
                row.PostStartValue = 4;
                row.PostState = "STOPPED";
                row.PostDelayedExisted = row.OldDelayedExisted;
                row.PostDelayedValue = row.OldDelayedValue;
                break;
            case "power-tuning":
                row.PostUsbValue = 0;
                row.PostBoostValue = 2;
                break;
            case "power-aspm":
                row.PostAspmValue = 0;
                break;
            case MemoryCompression.Kind or "hibernate":
                row.PostState = "off";
                break;
            case "bcdedit":
                row.PostState = "yes";
                break;
            default:
                throw new InvalidDataException(Str.T("Str.BackupPendingWrite"));
        }
    }
}
