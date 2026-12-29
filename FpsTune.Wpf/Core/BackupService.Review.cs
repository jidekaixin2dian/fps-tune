using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FpsTune.Wpf.Services;

namespace FpsTune.Wpf.Core;

public static partial class BackupService
{
    internal sealed record InterruptedReview(string Fingerprint, string Summary, int Count, bool ArchiveOnly);
    private sealed record ReviewedFile(string Path, byte[] Original, string Updated);
    private sealed record ReviewPlan(List<ReviewedFile> Files, byte[]? Journal, string Summary, int Count,
        string? JournalObservation, bool ArchiveOnly = false)
    {
        internal string Fingerprint => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            JsonSerializer.Serialize(new { Files, Journal, JournalObservation, ArchiveOnly }))));
    }

    internal static InterruptedReview ReviewInterrupted(Func<IReadOnlyList<Guid>>? powerPlans = null, bool offerArchive = false)
    {
        using var gate = SystemMutationGate.Acquire();
        var plan = PrepareInterruptedReview(powerPlans ?? NativePowerSettings.SchemeIds, offerArchive);
        return new(plan.Fingerprint, plan.Summary, plan.Count, plan.ArchiveOnly);
    }

    // Explicit confirmation registers observed post-values; it never writes the system.
    // Normal RestoreAll still checks the physical target and drift immediately before each write.
    internal static int ConfirmInterruptedReview(InterruptedReview review, Func<IReadOnlyList<Guid>>? powerPlans = null)
    {
        using var gate = SystemMutationGate.Acquire();
        var plan = PrepareInterruptedReview(powerPlans ?? NativePowerSettings.SchemeIds, review.ArchiveOnly);
        if (plan.Fingerprint != review.Fingerprint) throw new InvalidOperationException(Str.T("Str.RecoveryReviewChanged"));
        CheckRestoreJournal(plan.Journal);
        var history = Path.Combine(BackupDir, "history", "review-" + Guid.NewGuid().ToString("N"));
        foreach (var file in plan.Files)
            PublishImportedFile(Path.Combine(history, Path.GetFileName(file.Path)), file.Original);
        if (plan.Journal is not null)
        {
            PublishImportedFile(Path.Combine(history, RestoreJournalFileName), plan.Journal);
            // Review of a legacy or pending row can change its fingerprint.
            // Sealed rows keep their journal until any progress is durable.
            if (plan.JournalObservation is null) ClearRestoreJournal(plan.Journal);
        }
        foreach (var file in plan.Files)
        {
            if (!AtomicFile.Matches(file.Path, SHA256.HashData(file.Original)))
                throw new InvalidOperationException(Str.T("Str.RecoveryReviewChanged"));
            if (!file.Original.AsSpan().SequenceEqual(Encoding.UTF8.GetBytes(file.Updated)))
                PersistRestoreProgress(file.Path, file.Updated);
        }
        if (plan.JournalObservation is not null && plan.Journal is not null) ClearRestoreJournal(plan.Journal);
        return plan.Count;
    }

    private static ReviewPlan PrepareInterruptedReview(Func<IReadOnlyList<Guid>> powerPlans, bool offerArchive)
    {
        if (!TryLoadRestoreJournal(out var marker, out var error)) throw new InvalidDataException(error);
        var journal = marker?.Original;
        string? journalObservation = null;
        var comparison = RebootComparison.Pending ? RebootComparison.Load() : null;
        comparison?.RequireOwner();
        var reserved = false;
        var archives = new List<ReviewedFile>();
        var deferred = new List<string>();
        var files = new List<ReviewedFile>(); var text = new StringBuilder(); var count = 0; var matchedMarker = marker is null;
        foreach (var file in ListBackups())
        {
            // An in-flight restore blocks every other restore. Resolve only that
            // exact row first, even if another receipt cannot be reviewed.
            if (marker is not null && Path.GetFileName(file) != marker.BackupFile) continue;
            // Bind origin, reviewed rows and archived bytes to a single read.
            CheckSnapshotSize(file);
            var original = File.ReadAllBytes(file);
            var records = DecodeSnapshotRecords(file, Encoding.UTF8.GetString(original).TrimStart('\uFEFF'),
                requireLocalOrigin: true, out var document);
            var touched = false;
            var unowned = new HashSet<BackupRecord>();
            for (var index = 0; index < records.Count; index++)
            {
                var record = records[index];
                if (marker is not null && index != marker.RecordIndex) continue;
                var marked = marker is not null;
                if (marked)
                {
                    if (record.Id != marker!.RecordId || RecordFingerprint(record) != marker.RecordFingerprint)
                        throw new InvalidDataException(Str.T("Str.BackupTargetChanged"));
                    matchedMarker = true;
                }
                if (!marked && (record.Restored || !NeedsWriteReview(record))) continue;
                // The comparison owns the sealed row and any matching journal until
                // RollbackPending has verified both the original and the planned target.
                if (comparison is not null && string.Equals(Path.GetFileName(file), comparison.BackupName,
                    StringComparison.OrdinalIgnoreCase))
                {
                    reserved = true;
                    continue;
                }
                ValidateRecord(record);
                // An imported GUID alone is never local proof of ownership. Keep
                // these rows locked while unrelated receipts are being reviewed.
                if (!marked && record is { Kind: "power-plan", MutationState: "uncertain", CreatedPlanFingerprint: null }
                    && document?.ImportedOriginId is not null)
                {
                    deferred.Add(Path.GetFileName(file) + " / " + record.CreatedPlanGuid);
                    unowned.Add(record);
                    continue;
                }
                if (record.Id == GpuIdentityService.BackupId) GpuIdentityService.VerifyIdentity(record);
                var before = DescribeReviewValue(record, true);
                string? planSummary = null;
                if (!record.Restored && record.Kind == "power-plan" && record.CreatedPlanGuid is { } created)
                {
                    var observed = ReviewPowerPlan(record, created, marked, document, powerPlans);
                    planSummary = observed.Summary;
                    if (marked)
                    {
                        if (RecordFingerprint(record) != marker!.RecordFingerprint)
                            throw new InvalidDataException(Str.T("Str.BackupTargetChanged"));
                        journalObservation = observed.Active;
                    }
                }
                else if (!record.Restored)
                {
                    var observed = record.Copy();
                    try { CapturePostState(observed); }
                    catch (NativeOptimizationEngine.ReadbackFailure ex)
                    {
                        throw new InvalidOperationException(Str.T("Str.RecoveryReviewChanged"), ex);
                    }
                    if (marked && record.MutationState is "applied" or "uncertain")
                    {
                        // Reviewing a failed restore must not grant permission to
                        // overwrite a third-party value seen after the interruption.
                        VerifyRestorableState(record);
                        journalObservation = RecordFingerprint(observed);
                    }
                    else
                    {
                        CheckPowerObservation(record, observed);
                        observed.MutationState = "uncertain";
                        VerifyRestorableState(observed);
                        records[index] = observed;
                    }
                    record = observed;
                }
                text.AppendLine(Path.GetFileName(file) + " / " + (OptimizationCatalog.MetadataFor(record.Id)?.Name ?? record.Id));
                if (record.Kind == "registry") text.AppendLine(record.Hive + "\\" + record.Path);
                text.AppendLine(Str.T("Str.RecoveryReviewOriginal") + before);
                text.AppendLine(planSummary ?? (record.Restored ? Str.T("Str.RecoveryReviewAlreadyRestored") :
                    Str.T("Str.RecoveryReviewCurrent") + DescribeReviewValue(record, false)));
                text.AppendLine();
                count++; touched = true;
            }
            if (touched) files.Add(new(file, original, SerializeSnapshotRecords(document, records)));
            else if (offerArchive && unowned.Count > 0)
            {
                records.RemoveAll(unowned.Contains);
                archives.Add(new(file, original, SerializeSnapshotRecords(document, records)));
            }
        }
        if (!matchedMarker) throw new InvalidDataException(Str.T("Str.BackupTargetChanged"));
        if (reserved && count == 0) throw new InvalidOperationException(Str.T("Str.RebootAlreadyPending"));
        if (deferred.Count > 0)
        {
            if (count > 0) text.AppendLine(Str.T("Str.RecoveryReviewDeferred", deferred.Count));
            else
            {
                // This separate consent only archives the original bytes and removes
                // the unowned rows. No journal, restore or plan adoption is allowed.
                if (!offerArchive) throw new BackupCompatibilityException(Str.T("Str.BackupTargetChanged"));
                return new(archives, null, string.Join(Environment.NewLine, deferred), deferred.Count, null, ArchiveOnly: true);
            }
        }
        return new(files, journal, text.ToString(), count, journalObservation);
    }

    private static string DescribeReviewValue(BackupRecord r, bool original) => r.Kind switch
    {
        "registry" => r.Name + " = " + ReviewValue(original ? r.Existed : r.PostExisted, original ? r.OldValue : r.PostValue)
            + (r.SecondaryName is null ? "" : "; " + r.SecondaryName + " = " + ReviewValue(original ? r.SecondaryExisted : r.SecondaryPostExisted,
                original ? r.SecondaryValue : r.SecondaryPostValue)),
        "service" => r.ServiceName + " / " + Str.T("Str.RecoveryReviewService", original ? r.OldStartValue : r.PostStartValue,
            original ? r.OldState : r.PostState, original ? r.OldDelayedValue : r.PostDelayedValue),
        "power-plan" => Str.T("Str.RecoveryReviewPlan", original ? r.OldActiveGuid : r.PostActiveGuid, r.CreatedPlanGuid),
        "power-setting" => r.TargetPlanGuid + " / " + (original ? r.OldPowerValue : r.PostPowerValue),
        "power-tuning" => r.TargetPlanGuid + " / USB=" + (original ? r.OldUsbValue : r.PostUsbValue) + " / Boost=" + (original ? r.OldBoostValue : r.PostBoostValue),
        "power-aspm" => r.TargetPlanGuid + " / " + (original ? r.OldAspmValue : r.PostAspmValue),
        "power-overlay" => "AC overlay = " + (original ? r.OldAcOverlayGuid : r.PostAcOverlayGuid ?? "?"),
        _ => (original ? r.OldState : r.PostState) ?? "?"
    };

    private static string ReviewValue(bool? exists, object? value)
        => exists == false ? Str.T("Str.RecoveryReviewAbsent") : JsonSerializer.Serialize(value);
}
