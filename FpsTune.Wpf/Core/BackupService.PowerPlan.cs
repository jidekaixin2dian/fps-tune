using System.ComponentModel;
using System.IO;
using System.Text;
using FpsTune.Wpf.Services;

namespace FpsTune.Wpf.Core;

public static partial class BackupService
{
    // Older v2 builds could mark a failed activation uncertain without retaining
    // an identity for the newly created plan. Normal restore cannot delete it.
    private static bool NeedsWriteReview(BackupRecord record) =>
        record.MutationState == "pending" || record is
            { Kind: "power-plan", MutationState: "uncertain", CreatedPlanGuid: not null, CreatedPlanFingerprint: null };

    // A new pending row starts with the original index as its only allowed
    // value. Older receipts without an intent still have a fixed product target.
    private static void CheckPowerObservation(BackupRecord record, BackupRecord observed)
    {
        static bool Accept(int? actual, int? original, int? intent, int target) =>
            actual is not null && (actual == original || actual == target && (intent is null || intent == target));
        var allowed = record.Kind switch
        {
            "power-aspm" => Accept(observed.PostAspmValue, record.OldAspmValue, record.PostAspmValue, 0),
            "power-tuning" => Accept(observed.PostUsbValue, record.OldUsbValue, record.PostUsbValue, 0)
                && Accept(observed.PostBoostValue, record.OldBoostValue, record.PostBoostValue, 2),
            "power-setting" => Accept(observed.PostPowerValue, record.OldPowerValue, record.PostPowerValue,
                PowerOption.For(record.Id).Target),
            _ => true
        };
        if (!allowed) throw new BackupCompatibilityException(Str.T("Str.BackupTargetChanged"));
    }

    // Only the in-memory proposal changes here. Confirmation rebuilds the proposal
    // from disk and from fresh probes, and archives the original receipt and journal.
    private static (string Summary, string Active) ReviewPowerPlan(BackupRecord record, string created, bool marked, string file,
        byte[] original, Func<IReadOnlyList<Guid>> powerPlans)
    {
        var active = NativePowerSettings.RequireActiveGuid();
        var onOriginal = active.Equals(record.OldActiveGuid, StringComparison.OrdinalIgnoreCase);
        if (!onOriginal && !active.Equals(created, StringComparison.OrdinalIgnoreCase))
            throw new BackupCompatibilityException(Str.T("Str.BackupTargetChanged"));

        string current;
        try { current = NativePowerSettings.Fingerprint(created); }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 2 && onOriginal)
        {
            // A missing setting inside a still-existing scheme can also return
            // ERROR_FILE_NOT_FOUND. Verify the scheme inventory independently.
            var plans = powerPlans();
            if (plans.Contains(Guid.Parse(created)) || !plans.Contains(Guid.Parse(active)) ||
                plans.Contains(Guid.Empty) || plans.Distinct().Count() != plans.Count ||
                !active.Equals(NativePowerSettings.RequireActiveGuid(), StringComparison.OrdinalIgnoreCase))
                throw new BackupCompatibilityException(Str.T("Str.BackupTargetChanged"));
            record.Restored = true;
            if (!marked) record.MutationState = "unchanged";
            return (Str.T("Str.RecoveryReviewPlanAbsent", active, created), active);
        }

        if (record.CreatedPlanFingerprint is { } expected)
        {
            if (!string.Equals(expected, current, StringComparison.Ordinal) || string.IsNullOrWhiteSpace(expected))
                throw new BackupCompatibilityException(Str.T("Str.BackupTargetChanged"));
        }
        else
        {
            // A recovery import or a legacy array cannot establish ownership of
            // an arbitrary plan by presenting its GUID. Require local evidence.
            if (marked || !Path.GetFileName(file).StartsWith(V2BackupPrefix, StringComparison.OrdinalIgnoreCase)
                || DecodeDocument(Encoding.UTF8.GetString(original).TrimStart('\uFEFF')).ImportedOriginId is not null
                || !IsSha256(current))
                throw new BackupCompatibilityException(Str.T("Str.BackupTargetChanged"));
            record.CreatedPlanFingerprint = current;
        }
        // The pending restore journal identifies an already sealed receipt.
        // Review observes the live plan but cannot rewrite its original target.
        if (!marked)
        {
            record.MutationState = "uncertain";
            record.PostActiveGuid = active;
        }
        VerifyRestorableState(record);
        return (Str.T("Str.RecoveryReviewPlanPresent", active, created, current), active);
    }
}
