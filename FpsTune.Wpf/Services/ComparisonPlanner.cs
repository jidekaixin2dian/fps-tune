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
    ComparisonStage? FailedStage = null);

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
public static class ComparisonPlanner
{
    // 测试注入点：采样 / 应用 / 还原 / 冷却（沿用项目既有注入习惯）。
    internal static Func<CaptureRequest, CancellationToken, Task<CaptureRun>>? CaptureOverride;
    internal static Func<IReadOnlyList<string>, string?, CancellationToken, Task<ComparisonApplyOutcome>>? ApplyOverride;
    internal static Func<string?, IReadOnlyList<string>, ComparisonRollbackResult>? RestoreOverride;
    internal static Func<int, CancellationToken, Task>? CooldownOverride;

    public static async Task<ComparisonResult> RunAsync(
        ComparisonRequest request, CancellationToken ct, IProgress<ComparisonStage>? progress = null,
        Func<IReadOnlyList<string>, string?, CancellationToken, Task<ComparisonApplyOutcome>>? applyOverride = null,
        Func<ComparisonStage, CancellationToken, Task<ComparisonSetup?>>? confirmSetup = null)
    {
        var items = request.Items.Distinct(StringComparer.Ordinal).ToArray();
        if (items.Length == 0)
            return new(false, Str.T("Str.ComparisonNoItems"), "no-items",
                null, null, null, null, [], false, null);
        if (items.Any(id => OptimizationCatalog.Items.Any(item => item.Id == id && item.Reboot)))
            return new(false, Str.T("Str.ComparisonNeedsSeparateSessions"), "restart-required",
                null, null, null, null, [], false, null);

        using var trace = OperationDiagnostics.Begin("comparison",
            $"{items.Length} · {request.SampleSeconds}s × 2", null);
        var stage = ComparisonStage.Before;
        CaptureRun? before = null;
        CaptureRun? after = null;
        ComparisonApplyOutcome? applied = null;
        try
        {
            StartStage(ComparisonStage.Before, "before");
            var beforeConditions = await ReadConditionsAsync().ConfigureAwait(false);
            before = await CaptureAsync(request, beforeConditions, ct).ConfigureAwait(false);
            if (before.Error is not null)
                return Fail(ClassifyCaptureReason(before.ReasonCode, before.Error), before.ReasonCode ?? "before-failed");
            var beforeFrames = await ReadFramesAsync(before, ct).ConfigureAwait(false);
            if (!HasSamples(beforeFrames))
                return Fail(Str.T("Str.ComparisonBeforeParseFailed"), "before-parse-failed");
            if (before.EventsLost is > 0 || before.ForegroundInterrupted == true)
                return Fail(Str.T(before.EventsLost is > 0 ? "Str.ComparisonEventsLost" : "Str.ComparisonForegroundChanged"),
                    before.EventsLost is > 0 ? "events-lost" : "foreground-changed");
            if (confirmSetup is not null && beforeFrames.Series!.SpanMs < request.SampleSeconds * 900d)
                return Fail(Str.T("Str.ComparisonShortWindow"), "before-short-window");
            trace.Item("before", "succeeded", before.Frames.ToString(System.Globalization.CultureInfo.InvariantCulture));

            StartStage(ComparisonStage.Apply, "apply");
            applied = applyOverride is { } applyLocal
                ? await applyLocal(items, request.GamePath, ct).ConfigureAwait(false)
                : ApplyOverride is { } applyInject
                    ? await applyInject(items, request.GamePath, ct).ConfigureAwait(false)
                    : await ApplyDefaultAsync(items, request.GamePath, ct).ConfigureAwait(false);
            if (!applied.Ok)
                return Fail(Str.T("Str.ComparisonApplyFailed", applied.Error ?? ""), "apply-failed", restore: true);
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
            after = await CaptureAsync(request, afterConditions, ct).ConfigureAwait(false);
            if (after.Error is not null)
                return Fail(ClassifyCaptureReason(after.ReasonCode, after.Error), after.ReasonCode ?? "after-failed", restore: true);
            trace.Item("after", "succeeded", after.Frames.ToString(System.Globalization.CultureInfo.InvariantCulture));

            StartStage(ComparisonStage.Verdict, "verdict");
            var afterFrames = await ReadFramesAsync(after, ct).ConfigureAwait(false);
            if (!HasSamples(afterFrames))
                return Fail(Str.T("Str.ComparisonAfterParseFailed"), "verdict-failed", restore: true);

            var issue = EvidenceIssue(before, after, beforeConditions, afterConditions, confirmSetup is not null);
            var verdict = GainVerdict.EvaluateTimed(beforeFrames.Series!, afterFrames.Series!,
                request.SampleSeconds, before.GameKey ?? request.GamePath ?? "",
                beforeConditions?.Setup.Scene ?? "", issue);
            trace.Item("verdict", "succeeded", verdict.Decision.ToString());
            AppendArchive(request, verdict, before, after, applied.BackupFile);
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

    private static string? EvidenceIssue(CaptureRun before, CaptureRun after,
        ComparisonCaptureConditions? beforeConditions, ComparisonCaptureConditions? afterConditions, bool required)
    {
        if (before.EventsLost is > 0 || after.EventsLost is > 0) return "Str.ComparisonEventsLost";
        if (before.ForegroundInterrupted == true || after.ForegroundInterrupted == true)
            return "Str.ComparisonForegroundChanged";
        if (before.TargetProcessId is { } pid && after.TargetProcessId is { } afterPid && pid != afterPid)
            return "Str.ComparisonProcessChanged";
        return required ? ComparisonCaptureConditions.Issue(beforeConditions, afterConditions) : null;
    }

    /// <summary>结论卡上的一键回滚：按本流程自己的备份快照还原已改动项。</summary>
    public static ComparisonRollbackResult Rollback(string? backupFile, IReadOnlyList<string> changedIds)
    {
        using var trace = OperationDiagnostics.Begin("comparison-rollback", $"{changedIds.Count} 项", null);
        var result = RollbackInternal(backupFile, changedIds, trace);
        trace.Settle(result?.Ok == true ? "succeeded" : "failed");
        if (result is null)
            return new ComparisonRollbackResult(false, 0, "没有需要还原的改动。");
        return result;
    }

    /// <summary>测试注入：档案条目构造（默认由对照结果生成，指纹取当前机器）。</summary>
    internal static Func<ComparisonResult, GainArchiveEntry>? ArchiveEntryOverride;

    /// <summary>对照结论入册收益档案（M3）。档案是辅助记录，写入失败不阻塞对照。</summary>
    private static void AppendArchive(
        ComparisonRequest request, GainVerdictResult verdict, CaptureRun before, CaptureRun after, string backupFile)
    {
        try
        {
            var entry = ArchiveEntryOverride?.Invoke(new ComparisonResult(
                true, null, null, verdict, before, after, backupFile, request.Items, false, null))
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
                    AvgBase: verdict.Analysis.AvgBase,
                    AvgTest: verdict.Analysis.AvgTest,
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
                    MachineFingerprint: GainArchiveService.CurrentFingerprint());
            GainArchiveService.Append(entry);
        }
        catch
        {
            // 档案写入失败不阻塞对照；错误由 GainArchiveService 内部记录。
        }
    }

    private static ComparisonRollbackResult? RollbackInternal(
        string? backupFile, IReadOnlyList<string> changedIds, OperationDiagnostics.Trace trace)
    {
        if (changedIds.Count == 0)
        {
            trace.Item("rollback", "skipped", "no-changes");
            return new ComparisonRollbackResult(true, 0, null);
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
            outcome.Ok ? $"{outcome.RestoredCount} 项" : outcome.Error);
        return outcome;
    }

    private static ComparisonRollbackResult RestoreDefault(string backupFile, IReadOnlyList<string> changedIds)
    {
        return Task.Run(() =>
        {
            var result = BackupService.RestoreOperationBackup(backupFile, changedIds);
            if (result.Failures.Count > 0)
                return new ComparisonRollbackResult(false, result.Restored.Count, string.Join("；", result.Failures));
            return new ComparisonRollbackResult(true, result.Restored.Count, null);
        }).GetAwaiter().GetResult();
    }

    private static async Task<CaptureRun> CaptureAsync(ComparisonRequest request,
        ComparisonCaptureConditions? conditions, CancellationToken ct)
    {
        var name = string.IsNullOrWhiteSpace(request.GamePath)
            ? null
            : Path.GetFileNameWithoutExtension(request.GamePath);
        var captureRequest = new CaptureRequest(
            name ?? "", GamePath: request.GamePath, DurationSec: request.SampleSeconds, Label: "comparison",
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
