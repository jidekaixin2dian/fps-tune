using System.IO;
using FpsTune.Wpf.Core;

namespace FpsTune.Wpf.Services;

/// <summary>对照流程的阶段（结论卡按此显示进度）。</summary>
public enum ComparisonStage
{
    /// <summary>改前采样。</summary>
    Before,
    /// <summary>应用所选项目（写入仍走既有审阅确认，不由本流程自动写系统）。</summary>
    Apply,
    /// <summary>冷却等待（写入生效、帧率回落稳态）。</summary>
    Cooldown,
    /// <summary>改后采样。</summary>
    After,
    /// <summary>判定。</summary>
    Verdict,
}

/// <summary>对照请求：所选优化项 + 目标游戏（路径锚）。</summary>
public sealed record ComparisonRequest(
    IReadOnlyList<string> Items,
    string? GamePath,
    int SampleSeconds = 60,
    int CooldownSeconds = 10);

/// <summary>应用步骤的回执：成败、错误、备份快照与真正改动项（对照的回滚依据）。</summary>
public sealed record ComparisonApplyOutcome(
    bool Ok, string? Error, string? BackupFile, IReadOnlyList<string> ChangedIds);

/// <summary>一键回滚的结果（沿用 BackupService.RestoreAll 的口径）。</summary>
public sealed record ComparisonRollbackResult(bool Ok, int RestoredCount, string? Error);

/// <summary>
/// 对照全流程结果。Ok=false 时 Error 说明在哪一步中止（含自动还原结果）、ReasonCode 是机器分类；
/// Verdict 在流程完成时给出。BackupFile 留给结论卡的一键回滚。
/// </summary>
public sealed record ComparisonResult(
    bool Ok,
    string? Error,
    string? ReasonCode,
    GainVerdictResult? Verdict,
    CaptureRun? Before,
    CaptureRun? After,
    string? BackupFile,
    IReadOnlyList<string> AppliedIds,
    bool RolledBack,
    string? RollbackError,
    ComparisonStage? FailedStage = null)
{
    public bool AcrossReboot { get; init; }
    internal bool WaitingForRestart { get; init; }
}

/// <summary>
/// 自动前后对照的状态机（0.5.0 M2）：改前采样 → 应用 → 冷却 → 改后采样 → 判定。
///
/// 安全规则（与 A/B 实验管线同源）：
/// - 应用必须先取得本流程自己的备份快照（<see cref="NativeOptimizationEngine.ApplyItemsWithReceiptAsync"/> 内含），
///   没有快照就中止且不采样；
/// - 应用失败或改后采样失败，按快照自动还原已改动项并如实报告还原结果；
/// - 写入由调用方提供的应用回调执行——GUI 侧弹既有审阅窗确认后才写系统，本流程绝不绕过审阅；
/// - 判定只读两侧 frames.csv，不再写任何系统状态。
/// </summary>
public static partial class ComparisonPlanner
{
    // 测试注入点：采样 / 应用 / 还原 / 冷却（沿用项目既有注入习惯）。
    internal static Func<CaptureRequest, CancellationToken, Task<CaptureRun>>? CaptureOverride;
    internal static Func<IReadOnlyList<string>, string?, CancellationToken, Task<ComparisonApplyOutcome>>? ApplyOverride;
    internal static Func<string?, IReadOnlyList<string>, ComparisonRollbackResult>? RestoreOverride;
    internal static Func<int, CancellationToken, Task>? CooldownOverride;

    public static async Task<ComparisonResult> RunAsync(
        ComparisonRequest request, CancellationToken ct, IProgress<ComparisonStage>? progress = null,
        Func<IReadOnlyList<string>, string?, CancellationToken, Task<ComparisonApplyOutcome>>? applyOverride = null,
        Func<ComparisonStage, CancellationToken, Task<ComparisonSetup?>>? confirmSetup = null,
        Func<Task<bool>>? restartReview = null, string? resumeOperation = null)
    {
        var items = request.Items.Distinct(StringComparer.Ordinal).ToArray();
        if (items.Length == 0)
            return new(false, Str.T("Str.ComparisonNoItems"), "no-items",
                null, null, null, null, [], false, null);
        // The in-session apply delegate does not guarantee a pre-write receipt.
        // Restart runs accept a review callback only and own the write themselves.
        if (restartReview != null || resumeOperation != null ||
            items.Any(id => OptimizationCatalog.Items.Any(item => item.Id == id && item.Reboot)))
        {
            if (confirmSetup is null || restartReview is null && resumeOperation is null || applyOverride is not null)
                return new(false, Str.T("Str.ComparisonNeedsSeparateSessions"), "restart-required",
                    null, null, null, null, [], false, null);
            return await RunRebootAsync(request, ct, progress, confirmSetup, restartReview, resumeOperation)
                .ConfigureAwait(false);
        }

        using var trace = OperationDiagnostics.Begin("comparison",
            $"{items.Length} · {request.SampleSeconds}s × 2", null);
        var stage = ComparisonStage.Before;
        var requiresEvidence = confirmSetup is not null || !string.IsNullOrWhiteSpace(request.GamePath);
        CaptureRun? before = null;
        CaptureRun? after = null;
        ComparisonApplyOutcome? applied = null;
        try
        {
            StartStage(ComparisonStage.Before, "before");
            var gameKey = SessionConditionRules.CaptureGame(request.GamePath, null).GameKey;
            var beforeConditions = await ReadConditionsAsync().ConfigureAwait(false);
            if (requiresEvidence && beforeConditions?.Setup.IsComplete != true)
                return Fail(Str.T("Str.ComparisonConditionsIncomplete"), "conditions-incomplete");
            before = await CaptureAsync(request, beforeConditions, ct).ConfigureAwait(false);
            if (before.Error is not null)
                return Fail(ClassifyCaptureReason(before.ReasonCode, before.Error), before.ReasonCode ?? "before-failed");
            var beforeFrames = await ReadFramesAsync(before, ct).ConfigureAwait(false);
            if (!HasSamples(beforeFrames))
                return Fail(Str.T(ParseFailureKey(beforeFrames.Error, isBefore: true)), "before-parse-failed");
            if (WindowIssue(before, beforeFrames.Series!, beforeConditions, gameKey,
                    request.SampleSeconds, requiresEvidence) is { } unusableBefore)
                return Fail(Str.T(unusableBefore.Key), unusableBefore.Code);
            trace.Item("before", "succeeded", before.Frames.ToString(System.Globalization.CultureInfo.InvariantCulture));

            StartStage(ComparisonStage.Apply, "apply");
            applied = applyOverride is { } applyLocal
                ? await applyLocal(items, request.GamePath, ct).ConfigureAwait(false)
                : ApplyOverride is { } applyInject
                    ? await applyInject(items, request.GamePath, ct).ConfigureAwait(false)
                    : await ApplyDefaultAsync(items, request.GamePath, ct).ConfigureAwait(false);
            if (!applied.Ok)
                return Fail(Str.T("Str.ComparisonApplyFailed", applied.Error ?? ""), "apply-failed", restore: true);
            if (applied.ChangedIds.Count == 0)
                return Fail(Str.T("Str.ComparisonNoEffectiveChanges"), "no-changes");
            if (string.IsNullOrEmpty(applied.BackupFile) || !File.Exists(applied.BackupFile))
                return Fail(Str.T("Str.ComparisonBackupMissing"), "no-backup", restore: true);
            trace.Item("apply", "succeeded", applied.ChangedIds.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));

            StartStage(ComparisonStage.Cooldown, "cooldown");
            if (CooldownOverride is { } cooldownInject)
                await cooldownInject(request.CooldownSeconds, ct).ConfigureAwait(false);
            else
                await Task.Delay(TimeSpan.FromSeconds(request.CooldownSeconds), ct).ConfigureAwait(false);

            StartStage(ComparisonStage.After, "after");
            var afterConditions = await ReadConditionsAsync().ConfigureAwait(false);
            if (requiresEvidence && ComparisonCaptureConditions.Issue(beforeConditions, afterConditions) is { } conditionIssue)
                return Fail(Str.T(conditionIssue), "conditions-changed", restore: true);
            after = await CaptureAsync(request, afterConditions, ct).ConfigureAwait(false);
            if (after.Error is not null)
                return Fail(ClassifyCaptureReason(after.ReasonCode, after.Error), after.ReasonCode ?? "after-failed", restore: true);
            trace.Item("after", "succeeded", after.Frames.ToString(System.Globalization.CultureInfo.InvariantCulture));

            StartStage(ComparisonStage.Verdict, "verdict");
            var afterFrames = await ReadFramesAsync(after, ct).ConfigureAwait(false);
            if (!HasSamples(afterFrames))
                return Fail(Str.T(ParseFailureKey(afterFrames.Error, isBefore: false)), "verdict-failed", restore: true);

            var issue = WindowIssue(after, afterFrames.Series!, afterConditions, gameKey,
                request.SampleSeconds, requiresEvidence)
                ?? PairIssue(before, after, beforeFrames.Series!, afterFrames.Series!);
            var verdict = GainVerdict.EvaluateTimed(beforeFrames.Series!, afterFrames.Series!,
                request.SampleSeconds, before.GameKey ?? request.GamePath ?? "",
                beforeConditions?.Setup.Scene ?? "", issue?.Key);
            if (issue is not null)
            {
                var restored = RollbackInternal(applied.BackupFile, applied.ChangedIds, trace);
                trace.Item("verdict", "reference-only", issue.Code);
                trace.Settle("failed");
                return new(true, Str.T("Str.ComparisonReferenceOnly") + RollbackNote(restored), issue.Code,
                    verdict, before, after, applied.BackupFile, applied.ChangedIds,
                    restored?.Ok == true, restored is { Ok: false } ? restored.Error : null);
            }
            trace.Item("verdict", "succeeded", verdict.Decision.ToString());
            AppendArchive(request with { Items = applied.ChangedIds }, verdict, before, after, applied.BackupFile);
            trace.Settle("succeeded");
            return new(true, null, null, verdict, before, after, applied.BackupFile, applied.ChangedIds, false, null);
        }
        catch (OperationCanceledException) when (applied is not null)
        {
            return Fail(Str.T("Str.ComparisonCancelled"), "cancelled", restore: true);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            trace.Fail(ex);
            return Fail(Str.T("Str.ComparisonUnexpected", PrivacyScrub.Sanitize(ex.Message)),
                "unexpected", restore: applied is not null);
        }

        void StartStage(ComparisonStage next, string name)
        {
            stage = next;
            progress?.Report(next);
            trace.Stage(name);
        }

        async Task<ComparisonCaptureConditions?> ReadConditionsAsync()
        {
            if (confirmSetup is null) return null;
            var setup = await confirmSetup(stage, ct).ConfigureAwait(false);
            if (setup is null) throw new OperationCanceledException();
            if (!setup.IsComplete) return new ComparisonCaptureConditions(setup, null);
            return await Task.Run(() => ComparisonCaptureConditions.Collect(request.GamePath, setup), ct)
                .ConfigureAwait(false);
        }

        ComparisonResult Fail(string message, string code, bool restore = false)
        {
            trace.Item("result", "failed", code);
            ComparisonRollbackResult? restored = restore && applied is { ChangedIds.Count: > 0 }
                ? RollbackInternal(applied.BackupFile, applied.ChangedIds, trace) : null;
            trace.Settle("failed");
            return new(false, message + RollbackNote(restored), code, null, before, after,
                applied?.BackupFile, applied?.ChangedIds ?? [], restored?.Ok == true,
                restored is { Ok: false } ? restored.Error : null, stage);
        }
    }

    private static Task<FrameCaptureParseResult> ReadFramesAsync(CaptureRun run, CancellationToken ct) =>
        Task.Run(() => FrameTimeStats.ReadCaptureSeries(File.ReadLines(run.CsvPath), ct,
            FrameTimeStats.MaxFrameCount, run.TargetProcessId), ct);

    private static bool HasSamples(FrameCaptureParseResult parsed) =>
        parsed.Series is { } series && series.AppFrames.Take(30).Count() == 30;

    private sealed record EvidenceProblem(string Key, string Code);

    private static string ParseFailureKey(FrameParseError? error, bool isBefore) => error switch
    {
        FrameParseError.AmbiguousSwapChain => "Str.CaptureAmbiguousSwapChain",
        FrameParseError.TargetMismatch => "Str.CaptureTargetMismatch",
        _ => isBefore ? "Str.ComparisonBeforeParseFailed" : "Str.ComparisonAfterParseFailed",
    };

    private static EvidenceProblem? WindowIssue(CaptureRun run, FrameCaptureSeries series,
        ComparisonCaptureConditions? conditions, string? gameKey, int seconds, bool required)
    {
        if (run.EventsLost is > 0) return new("Str.ComparisonEventsLost", "events-lost");
        if (run.ForegroundInterrupted == true) return new("Str.ComparisonForegroundChanged", "foreground-changed");
        if (series.SpanMs < seconds * 900d
            || GainVerdict.BuildTimedRounds(series, Math.Min(series.SpanMs, seconds * 1000d))
                .Count(round => round is not null) < StatisticsThresholds.MinRounds)
            return new("Str.ComparisonShortWindow", "short-window");
        if (!required) return null;

        if (series.TimeEstimated)
            return new("Str.ComparisonTimestampUnverified", "timestamp-unverified");
        if (run.ForegroundInterrupted is null)
            return new("Str.ComparisonForegroundUnverified", "foreground-unverified");
        if (gameKey is null || !string.Equals(gameKey, run.GameKey, StringComparison.Ordinal)
            || run.TargetProcessId is not > 0 || run.TargetProcessId != series.ProcessId
            || ReadSwapChainAddress(series.SwapChainAddress) is null)
            return new("Str.ComparisonCaptureIdentityMissing", "identity-unverified");

        if (conditions?.Setup.FrameGeneration == ComparisonFrameGeneration.On && !series.CanSeparateGeneratedFrames)
            return new("Str.ComparisonGeneratedFramesUnverified", "frame-generation-unverified");
        if (conditions?.Setup.FrameGeneration == ComparisonFrameGeneration.Off && series.GeneratedFrameObserved)
            return new("Str.ComparisonUnexpectedGeneratedFrames", "frame-generation-unexpected");
        return null;
    }

    private static ulong? ReadSwapChainAddress(string? value)
    {
        var text = value.AsSpan().Trim();
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            text = text[2..];
        return ulong.TryParse(text, System.Globalization.NumberStyles.AllowHexSpecifier,
            System.Globalization.CultureInfo.InvariantCulture, out var address) && address > 0 ? address : null;
    }

    private static EvidenceProblem? PairIssue(CaptureRun before, CaptureRun after,
        FrameCaptureSeries beforeSeries, FrameCaptureSeries afterSeries)
    {
        if (before.TargetProcessId is { } pid && after.TargetProcessId is { } afterPid && pid != afterPid
            || before.TargetStartedUtcTicks != after.TargetStartedUtcTicks)
            return new("Str.ComparisonProcessChanged", "process-changed");
        var beforeChain = ReadSwapChainAddress(beforeSeries.SwapChainAddress);
        var afterChain = ReadSwapChainAddress(afterSeries.SwapChainAddress);
        if ((beforeChain is not null || afterChain is not null) ? beforeChain != afterChain
            : !string.Equals(beforeSeries.SwapChainAddress, afterSeries.SwapChainAddress, StringComparison.OrdinalIgnoreCase))
            return new("Str.ComparisonSwapChainChanged", "swap-chain-changed");
        if (beforeSeries.HasFrameKinds != afterSeries.HasFrameKinds)
            return new("Str.ComparisonFrameKindsMismatch", "frame-kinds-changed");
        return null;
    }

    /// <summary>结论卡上的一键回滚：按本流程自己的备份快照还原已改动项。</summary>
    public static ComparisonRollbackResult Rollback(string? backupFile, IReadOnlyList<string> changedIds)
    {
        using var trace = OperationDiagnostics.Begin("comparison-rollback", Str.T("Str.RebootItemCount", changedIds.Count), null);
        var result = RollbackInternal(backupFile, changedIds, trace);
        trace.Settle(result?.Ok == true ? "succeeded" : "failed");
        if (result is null)
            return new ComparisonRollbackResult(false, 0, Str.T("Str.NoRestorableBackups"));
        if (result.Ok)
            GainArchiveService.MarkRolledBack(backupFile, changedIds);
        return result;
    }

    /// <summary>测试注入：档案条目构造（默认由对照结果生成，指纹取当前机器）。</summary>
    internal static Func<ComparisonResult, GainArchiveEntry>? ArchiveEntryOverride;

    /// <summary>对照结论入册收益档案（M3）。档案是辅助记录，写入失败不阻塞对照。</summary>
    private static bool AppendArchive(
        ComparisonRequest request, GainVerdictResult verdict, CaptureRun before, CaptureRun after, string backupFile,
        RebootConditions? restart = null)
    {
        try
        {
            var entry = ArchiveEntryOverride?.Invoke(new ComparisonResult(
                true, null, null, verdict, before, after, backupFile, request.Items, false, null) { AcrossReboot = restart != null })
                ?? new GainArchiveEntry(
                    GameId: string.IsNullOrWhiteSpace(request.GamePath)
                        ? request.GamePath ?? "unknown"
                        : Path.GetFileNameWithoutExtension(request.GamePath),
                    At: DateTimeOffset.Now,
                    Items: request.Items.ToArray(),
                    Verdict: verdict.Decision switch
                    {
                        GainDecision.Keep => "keep",
                        GainDecision.Rollback => "rollback",
                        _ => "insufficient",
                    },
                    AvgBase: verdict.FrameEvidence?.Before.AvgFps ?? verdict.Analysis.AvgBase,
                    AvgTest: verdict.FrameEvidence?.After.AvgFps ?? verdict.Analysis.AvgTest,
                    AvgDiffPct: verdict.Analysis.AvgDiffPct,
                    AvgDiffLowerPct: verdict.Analysis.AvgDiffLowerPct,
                    AvgDiffUpperPct: verdict.Analysis.AvgDiffUpperPct,
                    P1DiffPct: verdict.Analysis.P1DiffPct,
                    P99DiffPct: verdict.Analysis.P99DiffPct,
                    SegmentsBefore: verdict.SegmentsBefore,
                    SegmentsAfter: verdict.SegmentsAfter,
                    SampleSeconds: request.SampleSeconds,
                    BackupFile: backupFile,
                    RolledBack: false,
                    MachineFingerprint: restart?.Hardware ?? GainArchiveService.CurrentFingerprint())
                {
                    GameKey = before.GameKey,
                    DetailVerdict = verdict.Analysis.Verdict,
                    MachineKey = restart?.Machine ?? GainArchiveService.CurrentMachineKey(),
                    AcrossReboot = restart != null,
                    P1Base = verdict.FrameEvidence?.Before.P1Low,
                    Environment = restart?.Versions ?? GainEnvironment.Read(request.GamePath),
                    Setup = after.Conditions?.Setup,
                    SettingsDigest = GainBaseline.Digest(after.Conditions),
                    P1Test = verdict.FrameEvidence?.After.P1Low
                };
            GainArchiveService.Append(entry);
            return restart is null || GainArchiveService.LoadReadOnly().Entries.Any(e => e.AcrossReboot
                && e.BackupFile == backupFile && e.DedupeKey == entry.DedupeKey && !e.RolledBack);
        }
        catch
        {
            // 档案写入失败不阻塞对照；错误由 GainArchiveService 内部记录。
            return false;
        }
    }

    private static ComparisonRollbackResult? RollbackInternal(
        string? backupFile, IReadOnlyList<string> changedIds, OperationDiagnostics.Trace trace)
    {
        if (changedIds.Count == 0)
        {
            trace.Item("rollback", "skipped", "no-changes");
            return new ComparisonRollbackResult(false, 0, Str.T("Str.NoRestorableBackups"));
        }
        ComparisonRollbackResult outcome;
        try
        {
            outcome = string.IsNullOrWhiteSpace(backupFile)
                ? new(false, 0, Str.T("Str.NoRestorableBackups"))
                : RestoreOverride is { } restoreInject
                    ? restoreInject(backupFile, changedIds)
                    : RestoreDefault(backupFile, changedIds);
        }
        catch (Exception ex) { outcome = new(false, 0, PrivacyScrub.Sanitize(ex.Message)); }
        trace.Item("rollback", outcome.Ok ? "succeeded" : "failed",
            outcome.Ok ? Str.T("Str.RebootItemCount", outcome.RestoredCount) : outcome.Error);
        return outcome;
    }

    private static ComparisonRollbackResult RestoreDefault(string backupFile, IReadOnlyList<string> changedIds)
        => Task.Run(() => VerifyRollback(backupFile, changedIds,
            BackupService.RestoreOperationBackup(backupFile, changedIds))).GetAwaiter().GetResult();

    internal static ComparisonRollbackResult VerifyRollback(string backupFile,
        IReadOnlyList<string> changedIds, BackupService.RestoreAllResult result)
    {
        var requested = changedIds.ToHashSet(StringComparer.Ordinal);
        if (requested.Count == 0)
            return new(false, 0, Str.T("Str.NoRestorableBackups"));
        var path = Path.GetFullPath(backupFile);
        var restored = result.Restored.Concat(result.PreviouslyRestored).Where(item => requested.Contains(item.Id)
                && string.Equals(Path.GetFullPath(item.File), path, StringComparison.OrdinalIgnoreCase))
            .Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
        var missing = requested.Except(restored, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var errors = new List<string>(result.Failures);
        if (result.ArchivedStale.Count > 0)
            errors.Add(Str.T("Str.ComparisonRollbackArchived"));
        if (missing.Length > 0)
            errors.Add(Str.T("Str.ComparisonRollbackMissingIds", string.Join(", ", missing)));
        return new(errors.Count == 0, restored.Count, errors.Count == 0 ? null : string.Join(" ", errors));
    }

    private static async Task<CaptureRun> CaptureAsync(ComparisonRequest request,
        ComparisonCaptureConditions? conditions, CancellationToken ct)
    {
        var name = string.IsNullOrWhiteSpace(request.GamePath)
            ? null
            : Path.GetFileNameWithoutExtension(request.GamePath);
        var captureRequest = new CaptureRequest(
            name ?? "", GamePath: request.GamePath, DurationSec: request.SampleSeconds, Label: "comparison",
            IncludeResourceTimeline: conditions is not null,
            TrackFrameTypes: true, RequireForeground: conditions is not null, Conditions: conditions);
        return CaptureOverride is { } injected
            ? await injected(captureRequest, ct).ConfigureAwait(false)
            : await CaptureOrchestrator.CaptureAsync(captureRequest, ct).ConfigureAwait(false);
    }

    private static async Task<ComparisonApplyOutcome> ApplyDefaultAsync(
        IReadOnlyList<string> ids, string? gamePath, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var receipt = await NativeOptimizationEngine.ApplyItemsWithReceiptAsync(ids, gamePath).ConfigureAwait(false);
        var changed = receipt.Results.Where(r => r.Changed || r.StateUncertain).Select(r => r.Id).ToList();
        var errors = receipt.Results.Where(r => !r.Ok && !r.Skipped).Select(r => r.Id + " — " + r.Message).ToList();
        return new ComparisonApplyOutcome(errors.Count == 0,
            errors.Count == 0 ? null : string.Join("; ", errors), receipt.BackupFile, changed);
    }

    /// <summary>采样失败原因的统一措辞（见 <see cref="CaptureGuidance"/>）：对照这一侧不再自备一套文案。</summary>
    private static string ClassifyCaptureReason(string? reasonCode, string fallback)
        => CaptureGuidance.Describe(reasonCode, fallback);

    private static string RollbackNote(ComparisonRollbackResult? rollback) => rollback switch
    {
        null => "",
        { Ok: true, RestoredCount: > 0 } => Str.T("Str.ComparisonRollbackNoteDone"),
        { Ok: true } => Str.T("Str.ComparisonRollbackNoteEmpty"),
        { Ok: false } => Str.T("Str.ComparisonRollbackNoteError", rollback.Error ?? ""),
    };
}
