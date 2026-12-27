using System.IO;
using FpsTune.Wpf.Core;

namespace FpsTune.Wpf.Services;

public static partial class ComparisonPlanner
{
    // Reuse the ordinary sampler, per-window gates, timed statistics and archive. Only
    // same-process comparisons require the PID and swap chain to survive across windows.
    private static async Task<ComparisonResult> RunRebootAsync(
        ComparisonRequest request, CancellationToken ct, IProgress<ComparisonStage>? progress,
        Func<ComparisonStage, CancellationToken, Task<ComparisonSetup?>> confirmSetup,
        Func<Task<bool>>? review, string? resumeOperation = null)
    {
        using var lease = RebootComparison.TryLock();
        var stage = ComparisonStage.Before;
        CaptureRun? before = null, after = null;
        RebootComparison? job = null;
        var confirmedNoWrite = false;
        try
        {
            if (lease is null) return Fail("Str.RebootAlreadyPending", "busy");
            if (!AdminHelper.IsAdministrator()) return Fail("Str.NeedsAdmin", "needs-admin");
            if (resumeOperation is null)
            {
                if (RebootComparison.Pending) return Fail("Str.RebootAlreadyPending", "pending");
                if (request.Items is not [var id] || review is null || request.SampleSeconds != 60 ||
                    !OptimizationCatalog.Items.Any(i => i.Id == id && i.Available && i.Reboot))
                    return Fail("Str.RebootSingle", "invalid-request");
                if (string.IsNullOrWhiteSpace(request.GamePath))
                    return Fail("Str.ComparisonTargetRequired", "target-required");
                var boot = RebootComparison.Boot();
                if (boot == Guid.Empty) return Fail("Str.RebootUnverified", "boot-unverified");

                progress?.Report(stage);
                var baseline = await ConditionsAsync().ConfigureAwait(false);
                var environment = RebootConditions.Read(request.GamePath);
                before = await CaptureAsync(request, baseline, ct).ConfigureAwait(false);
                if (before.Error is not null)
                    return Fail(null, before.ReasonCode ?? "before-failed", ClassifyCaptureReason(before.ReasonCode, before.Error));
                var path = RebootComparison.SamplePath(before.Id);
                if (!string.Equals(path, before.CsvPath, StringComparison.OrdinalIgnoreCase))
                    return Fail("Str.RebootBadSample", "invalid-capture");
                var digest = RebootComparison.Digest(path);
                var baselineFrames = await ReadFramesAsync(before, ct).ConfigureAwait(false);
                if (CheckWindow(before, baselineFrames, baseline, environment.GameKey, true) is { } issue)
                    return Fail(issue.Key, issue.Code);

                stage = ComparisonStage.Apply;
                progress?.Report(stage);
                if (!await review().ConfigureAwait(false))
                    return Fail("Str.ComparisonReviewCancelled", "review-cancelled");
                ct.ThrowIfCancellationRequested();
                if (!SameConditions(environment, baseline) || digest != RebootComparison.Digest(path))
                    return Fail("Str.RebootDrift", "conditions-changed");

                var receipt = await NativeOptimizationEngine.ApplyItemsWithReceiptAsync([id], request.GamePath, file =>
                {
                    ct.ThrowIfCancellationRequested();
                    int? queueDepth = id switch
                    {
                        "keyboard-latency" => InputQueuePolicy.Normalize(SettingsService.Current.KeyboardQueueDepth),
                        "mouse-latency" => InputQueuePolicy.Normalize(SettingsService.Current.MouseQueueDepth),
                        _ => null
                    };
                    var marker = new RebootComparison(1, RebootStep.Preparing, id, boot, Path.GetFileName(file),
                        BackupService.OperationId(file), queueDepth, environment, before with
                        {
                            CsvPath = "", JsonPath = "", Conditions = baseline,
                            ResourceTimeline = null, GpuTimeline = null
                        }, digest) { GameName = Path.GetFileNameWithoutExtension(request.GamePath) };
                    marker.Publish();
                    job = marker;
                }, captured =>
                {
                    if (job is not { Step: RebootStep.Preparing } || captured.Count == 0)
                        throw new InvalidDataException(Str.T("Str.ComparisonBackupMissing"));
                    ct.ThrowIfCancellationRequested();
                    var applying = job with
                    {
                        Step = RebootStep.Applying,
                        TargetDigest = BackupService.ComparisonTargetDigest(captured, job)
                    };
                    applying.Publish();
                    job = applying;
                    applying.SaveRollback();
                    // The queue writer consumes this in-memory value, even if settings change.
                    if (applying.QueueDepth is int depth) captured.Single().PostValue = depth;
                }).ConfigureAwait(false);
                if (job is null || receipt.OperationId != job.OperationId)
                    return Fail("Str.ComparisonBackupMissing", "no-backup");
                confirmedNoWrite = receipt.Results is [{ Write: WriteState.None } result] && result.Id == id;
                ct.ThrowIfCancellationRequested();
                if (receipt.FailedCount > 0)
                    return Fail(null, "apply-failed", Str.T("Str.ComparisonApplyFailed", receipt.Results.First().Message));
                if (receipt.RebootIds is not [var changed] || changed != id)
                    return Fail("Str.ComparisonNoEffectiveChanges", "no-changes");
                if (BackupService.ComparisonRecords(job) is not { Count: > 0 } rows ||
                    rows.Any(r => r.Restored || r.MutationState != "applied"))
                    return Fail("Str.BackupPendingWrite", "apply-unverified");
                ct.ThrowIfCancellationRequested();
                var waiting = (job with
                {
                    Step = RebootStep.AwaitingRestart, BackupDigest = BackupService.ComparisonDigest(rows)
                }).SealEvidence();
                BackupService.RequireAppliedComparison(waiting, checkDetection: false);
                job.RequireOwner();
                waiting.SaveRollback();
                waiting.Publish();
                return new(true, null, null, null, before, null, receipt.BackupFile, [id], false, null)
                    { AcrossReboot = true, WaitingForRestart = true };
            }

            stage = ComparisonStage.After;
            var pending = RebootComparison.Load();
            if (pending.OperationId != resumeOperation || request.Items is not [var item] || pending.ItemId != item)
                return Fail("Str.RebootMarkerInvalid", "operation-changed");
            job = pending;
            job.RequireOwner();
            if (job.ResumeBlock(RebootComparison.Boot()) is { } block)
                return Fail(block, "restart-not-verified");
            // Once a second run is requested, an interruption may only roll back. Never
            // silently re-use a half-completed comparison or repeat an application.
            (job with { Step = RebootStep.RecoverOnly }).Publish();
            if (request.SampleSeconds != 60 || string.IsNullOrWhiteSpace(request.GamePath)
                || job.Before?.Conditions is not { Setup.IsComplete: true } locked ||
                job.Environment is null || job.Environment != RebootConditions.Read(request.GamePath))
                return Fail("Str.RebootDrift", "conditions-changed");
            BackupService.RequireAppliedComparison(job);
            var csv = RebootComparison.SamplePath(job.Before.Id);
            if (job.CsvDigest != RebootComparison.Digest(csv))
                return Fail("Str.RebootBadSample", "baseline-changed");
            before = job.Before with { CsvPath = csv, JsonPath = Path.Combine(Path.GetDirectoryName(csv)!, "run.json") };
            var first = await ReadFramesAsync(before, ct).ConfigureAwait(false);
            if (CheckWindow(before, first, locked, job.Environment.GameKey, true) is { } beforeIssue)
                return Fail(beforeIssue.Key, beforeIssue.Code);

            progress?.Report(stage);
            var conditions = await ConditionsAsync().ConfigureAwait(false);
            if (ComparisonCaptureConditions.Issue(locked, conditions) is not null || !SameConditions(job.Environment, locked))
                return Fail("Str.RebootDrift", "conditions-changed");
            after = await CaptureAsync(request, conditions, ct).ConfigureAwait(false);
            if (after.Error is not null)
                return Fail(null, after.ReasonCode ?? "after-failed", ClassifyCaptureReason(after.ReasonCode, after.Error));

            stage = ComparisonStage.Verdict;
            progress?.Report(stage);
            var second = await ReadFramesAsync(after, ct).ConfigureAwait(false);
            if (CheckWindow(after, second, locked, job.Environment.GameKey, false) is { } afterIssue)
                return Fail(afterIssue.Key, afterIssue.Code);
            if (first.Series!.HasFrameKinds != second.Series!.HasFrameKinds)
                return Fail("Str.ComparisonFrameKindsMismatch", "frame-kinds-changed");
            if (!SameConditions(job.Environment, locked) || job.CsvDigest != RebootComparison.Digest(csv)
                || before.Id == after.Id)
                return Fail("Str.RebootDrift", "conditions-changed");
            ct.ThrowIfCancellationRequested();
            var verdict = GainVerdict.EvaluateTimed(first.Series, second.Series, 60, job.Environment.GameKey,
                locked.Setup.Scene, null);
            var backup = BackupService.ComparisonFile(job.BackupName);
            using var mutation = SystemMutationGate.Acquire();
            BackupService.RequireAppliedComparison(job);
            job.RequireOwner(completing: true);
            if (!AppendArchive(request, verdict, before, after, backup, job.Environment))
                return Fail("Str.RebootArchiveFailed", "archive-failed");
            job.Retire();
            return new(true, null, null, verdict, before, after, backup, [item], false, null) { AcrossReboot = true };
        }
        catch (OperationCanceledException) { return Fail("Str.ComparisonCancelled", "cancelled"); }
        catch (Exception ex)
        {
            return Fail(null, "unexpected", Str.T("Str.ComparisonUnexpected", PrivacyScrub.Sanitize(ex.Message)));
        }

        async Task<ComparisonCaptureConditions> ConditionsAsync()
        {
            var setup = await confirmSetup(stage, ct).ConfigureAwait(false);
            if (setup is null) throw new OperationCanceledException();
            if (!setup.IsComplete) throw new InvalidDataException(Str.T("Str.ComparisonConditionsIncomplete"));
            return ComparisonCaptureConditions.Collect(request.GamePath, setup);
        }

        bool SameConditions(RebootConditions expected, ComparisonCaptureConditions baseline) =>
            expected == RebootConditions.Read(request.GamePath!) &&
            ComparisonCaptureConditions.Issue(baseline, ComparisonCaptureConditions.Collect(request.GamePath, baseline.Setup)) is null;

        ComparisonResult Fail(string? key, string reason, string? error = null)
        {
            var restored = job is null ? null : RestoreJob(job, confirmedNoWrite: confirmedNoWrite);
            var note = restored is { Ok: true, RestoredCount: > 0 } ? " " + Str.T("Str.RebootRestored") : RollbackNote(restored);
            return new(false, (error ?? Str.T(key!)) + note, reason, null, before, after,
                job is null ? null : BackupService.ComparisonFile(job.BackupName), job is null || confirmedNoWrite ? [] : [job.ItemId],
                !confirmedNoWrite && restored?.Ok == true, restored?.Error, stage) { AcrossReboot = true };
        }
    }

    private static EvidenceProblem? CheckWindow(CaptureRun run, FrameCaptureParseResult frames,
        ComparisonCaptureConditions expected, string gameKey, bool baseline)
    {
        if (run.Error is not null || run.DurationSec != 60 || run.SampleElapsedMs is not (>= 55_000 and <= 65_000)
            || run.Frames < 30 || !HasSamples(frames))
            return new(ParseFailureKey(frames.Error, baseline), "invalid-window");
        if (ComparisonCaptureConditions.Issue(expected, run.Conditions) is { } reason)
            return new(reason, "conditions-changed");
        if (frames.Series!.SpanMs > 65_000 || frames.Series.SpanMs > run.SampleElapsedMs + 1000)
            return new("Str.RebootBadSample", "invalid-window");
        return WindowIssue(run, frames.Series, expected, gameKey, 60, true);
    }

    internal static ComparisonRollbackResult RollbackPending(string operationId)
    {
        using var lease = RebootComparison.TryLock();
        if (lease is null) return new(false, 0, Str.T("Str.RebootAlreadyPending"));
        if (!AdminHelper.IsAdministrator()) return new(false, 0, Str.T("Str.NeedsAdmin"));
        try
        {
            var job = RebootComparison.Load();
            return job.OperationId != operationId
                ? new(false, 0, Str.T("Str.RebootMarkerInvalid"))
                : RestoreJob(job, explicitRetry: true);
        }
        catch (Exception ex) { return new(false, 0, PrivacyScrub.Sanitize(ex.Message)); }
    }

    private static ComparisonRollbackResult RestoreJob(RebootComparison job, bool explicitRetry = false, bool confirmedNoWrite = false)
    {
        try
        {
            job.RequireOwner(restoring: true);
            try
            {
                if (job.Step == RebootStep.AwaitingRestart && job.BackupDigest is not null)
                    (job with { Step = RebootStep.RecoverOnly }).Publish();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { /* Keep the last durable anchor and still try restoring. */ }
            var restored = BackupService.RestoreComparison(job, explicitRetry, confirmedNoWrite);
            if (restored.Ok)
            {
                GainArchiveService.MarkRolledBack(BackupService.ComparisonFile(job.BackupName), [job.ItemId]);
                job.Retire();
            }
            return restored;
        }
        catch (Exception ex) { return new(false, 0, PrivacyScrub.Sanitize(ex.Message)); }
    }
}
