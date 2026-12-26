using FpsTune.Wpf.Core;
using FpsTune.Wpf.Services;
using Xunit;

namespace FpsTune.Wpf.Tests;

/// <summary>同步 IProgress：Progress&lt;T&gt; 的回调经线程池异步派发，断言需要确定性的顺序与完成时机。</summary>
file sealed class SyncProgress(Action<ComparisonStage> action) : IProgress<ComparisonStage>
{
    public void Report(ComparisonStage stage) => action(stage);
}

/// <summary>
/// ComparisonPlanner：状态机正常路径、各中断路径（改前失败 / 应用失败 / 无备份快照 /
/// 改后失败自动还原 / 还原失败如实报告）与回滚接线。采样、应用、还原、冷却全部注入。
/// UserDataPaths.RootOverride 是全局静态：与其他设置它的测试类共享串行 collection。
/// </summary>
[Collection("BackupService serial")]
public sealed class ComparisonPlannerTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "fpstune-compare-tests-" + Guid.NewGuid().ToString("N"));

    public ComparisonPlannerTests()
    {
        Directory.CreateDirectory(_root);
        UserDataPaths.RootOverride = _root;
    }

    public void Dispose()
    {
        UserDataPaths.RootOverride = null;
        ComparisonPlanner.CaptureOverride = null;
        ComparisonPlanner.ApplyOverride = null;
        ComparisonPlanner.RestoreOverride = null;
        ComparisonPlanner.CooldownOverride = null;
        ComparisonPlanner.ArchiveEntryOverride = null;
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    /// <summary>
    /// 生成约 60 秒的逐帧 CSV，保留少量分段波动供近似区间计算。
    /// </summary>
    private string WriteFrameCsv(string name, double ms = 1000.0 / 60)
    {
        var path = Path.Combine(_root, name);
        var lines = new List<string> { "msBetweenPresents,msInPresentAPI" };
        var perRound = (int)Math.Round(10_000d / ms);
        var frameCount = perRound * 6;
        for (var i = 0; i < frameCount; i++)
        {
            var bias = ((i / perRound) % 6 - 2.5) * 0.0006;
            lines.Add((ms * (1 + bias)).ToString("0.0000", System.Globalization.CultureInfo.InvariantCulture) + ",1.0");
        }
        File.WriteAllLines(path, lines);
        return path;
    }

    private static CaptureRun SuccessfulRun(string csvPath) => new(
        "capture-test", DateTimeOffset.Now, 60, "comparison", 3600, 60, 37.5, 26.7, 12,
        null, null, csvPath, Path.ChangeExtension(csvPath, ".json"), null, null);

    private static CaptureRun FailedRun(string reasonCode) => new(
        "capture-test", DateTimeOffset.Now, 60, "comparison", 0, 0, 0, 0, 0,
        null, null, Path.Combine(Path.GetTempPath(), "frames.csv"),
        Path.Combine(Path.GetTempPath(), "run.json"), "采样失败文案", reasonCode);

    private static ComparisonRequest Request(params string[] items) =>
        new(items, GamePath: null, SampleSeconds: 60, CooldownSeconds: 0);

    [Fact]
    public async Task Happy_path_produces_verdict_and_rolls_back_nothing()
    {
        var beforeCsv = WriteFrameCsv("before.csv", ms: 1000.0 / 100); // 100 FPS
        var afterCsv = WriteFrameCsv("after.csv", ms: 1000.0 / 110);   // 110 FPS（+10%）
        var backup = Path.Combine(_root, "backup.json");
        File.WriteAllText(backup, "{}");
        var stages = new List<ComparisonStage>();
        var rollbackCalled = 0;
        var captureRuns = 0;
        ComparisonPlanner.CaptureOverride = (_, _) => Task.FromResult(
            SuccessfulRun(++captureRuns == 1 ? beforeCsv : afterCsv));
        ComparisonPlanner.ApplyOverride = (_, _, _) => Task.FromResult(
            new ComparisonApplyOutcome(true, null, backup, ["sysmain"]));
        ComparisonPlanner.RestoreOverride = (_, _) => { rollbackCalled++; return new ComparisonRollbackResult(true, 1, null); };
        ComparisonPlanner.CooldownOverride = (_, _) => Task.CompletedTask;

        var result = await ComparisonPlanner.RunAsync(
            Request("sysmain"), CancellationToken.None, new SyncProgress(stages.Add));

        Assert.True(result.Ok);
        Assert.Null(result.Error);
        Assert.NotNull(result.Verdict);
        Assert.Equal(GainDecision.Keep, result.Verdict!.Decision);
        Assert.Equal(["sysmain"], result.AppliedIds);
        Assert.Equal(backup, result.BackupFile);
        Assert.False(result.RolledBack);
        Assert.Equal(0, rollbackCalled);
        Assert.Equal(
            [ComparisonStage.Before, ComparisonStage.Apply, ComparisonStage.Cooldown, ComparisonStage.After, ComparisonStage.Verdict],
            stages);
    }

    [Fact]
    public async Task Before_capture_failure_aborts_without_applying()
    {
        ComparisonPlanner.CaptureOverride = (_, _) => Task.FromResult(FailedRun("no-permission"));
        var applyCalled = false;
        ComparisonPlanner.ApplyOverride = (_, _, _) => { applyCalled = true; throw new InvalidOperationException("不应被调用"); };

        var result = await ComparisonPlanner.RunAsync(Request("sysmain"), CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Equal("no-permission", result.ReasonCode);
        Assert.Contains("管理员", result.Error);
        Assert.Empty(result.AppliedIds);
        Assert.Null(result.BackupFile);
        Assert.False(applyCalled);
    }

    [Fact]
    public async Task Apply_failure_aborts()
    {
        ComparisonPlanner.CaptureOverride = (_, _) => Task.FromResult(SuccessfulRun(WriteFrameCsv("b.csv")));
        ComparisonPlanner.ApplyOverride = (_, _, _) =>
            Task.FromResult(new ComparisonApplyOutcome(false, "sysmain — 拒绝访问", null, []));

        var result = await ComparisonPlanner.RunAsync(Request("sysmain"), CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Equal("apply-failed", result.ReasonCode);
        Assert.Equal(ComparisonStage.Apply, result.FailedStage);
        Assert.Empty(result.AppliedIds);
    }

    [Fact]
    public async Task Apply_without_backup_snapshot_aborts()
    {
        ComparisonPlanner.CaptureOverride = (_, _) => Task.FromResult(SuccessfulRun(WriteFrameCsv("b2.csv")));
        ComparisonPlanner.ApplyOverride = (_, _, _) =>
            Task.FromResult(new ComparisonApplyOutcome(true, null, null, ["sysmain"]));

        var result = await ComparisonPlanner.RunAsync(Request("sysmain"), CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Equal("no-backup", result.ReasonCode);
        Assert.Equal(ComparisonStage.Apply, result.FailedStage);
        Assert.NotNull(result.RollbackError);
    }

    [Fact]
    public async Task Partial_apply_failure_rolls_back_only_its_changed_items()
    {
        ComparisonPlanner.CaptureOverride = (_, _) => Task.FromResult(SuccessfulRun(WriteFrameCsv("partial.csv")));
        var backup = Path.Combine(_root, "partial-backup.json");
        File.WriteAllText(backup, "{}");
        ComparisonPlanner.ApplyOverride = (_, _, _) =>
            Task.FromResult(new ComparisonApplyOutcome(false, "error", backup, ["sysmain"]));
        ComparisonPlanner.RestoreOverride = (file, ids) =>
        {
            Assert.Equal(backup, file);
            Assert.Equal(["sysmain"], ids);
            return new(true, 1, null);
        };

        var result = await ComparisonPlanner.RunAsync(Request("sysmain", "timer-res"), CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Equal(ComparisonStage.Apply, result.FailedStage);
        Assert.True(result.RolledBack);
        Assert.Equal(["sysmain"], result.AppliedIds);
    }

    [Fact]
    public async Task After_capture_failure_rolls_back_applied_items()
    {
        var beforeCsv = WriteFrameCsv("b3.csv");
        var callCount = 0;
        ComparisonPlanner.CaptureOverride = (_, _) => Task.FromResult(
            ++callCount == 1 ? SuccessfulRun(beforeCsv) : FailedRun("no-process"));
        var backup = Path.Combine(_root, "backup2.json");
        File.WriteAllText(backup, "{}");
        ComparisonPlanner.ApplyOverride = (_, _, _) =>
            Task.FromResult(new ComparisonApplyOutcome(true, null, backup, ["sysmain", "timer-res"]));
        List<string>? restored = null;
        ComparisonPlanner.RestoreOverride = (_, ids) => { restored = ids.ToList(); return new ComparisonRollbackResult(true, ids.Count, null); };
        ComparisonPlanner.CooldownOverride = (_, _) => Task.CompletedTask;

        var result = await ComparisonPlanner.RunAsync(Request("sysmain", "timer-res"), CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Equal("no-process", result.ReasonCode);
        Assert.Equal(ComparisonStage.After, result.FailedStage);
        Assert.True(result.RolledBack);
        Assert.Null(result.RollbackError);
        Assert.NotNull(restored);
        Assert.Equal(["sysmain", "timer-res"], restored);
    }

    [Fact]
    public async Task Failed_rollback_is_reported_not_hidden()
    {
        var beforeCsv = WriteFrameCsv("b4.csv");
        var callCount = 0;
        ComparisonPlanner.CaptureOverride = (_, _) => Task.FromResult(
            ++callCount == 1 ? SuccessfulRun(beforeCsv) : FailedRun("no-process"));
        var backup = Path.Combine(_root, "backup3.json");
        File.WriteAllText(backup, "{}");
        ComparisonPlanner.ApplyOverride = (_, _, _) =>
            Task.FromResult(new ComparisonApplyOutcome(true, null, backup, ["sysmain"]));
        ComparisonPlanner.RestoreOverride = (_, _) => new ComparisonRollbackResult(false, 0, "备份文件被占用");

        var result = await ComparisonPlanner.RunAsync(Request("sysmain"), CancellationToken.None);

        Assert.False(result.Ok);
        Assert.False(result.RolledBack);
        Assert.NotNull(result.RollbackError);
        Assert.Contains("占用", result.RollbackError);
    }

    [Fact]
    public async Task Verdict_rollback_decision_keeps_backupfile_for_manual_rollback()
    {
        var beforeCsv = WriteFrameCsv("b5.csv", ms: 1000.0 / 100);
        var afterCsv = WriteFrameCsv("a5.csv", ms: 1000.0 / 100.2); // 效应过小 → negligible → Rollback
        var backup = Path.Combine(_root, "backup4.json");
        File.WriteAllText(backup, "{}");
        var runs = 0;
        ComparisonPlanner.CaptureOverride = (_, _) => Task.FromResult(SuccessfulRun(++runs == 1 ? beforeCsv : afterCsv));
        ComparisonPlanner.ApplyOverride = (_, _, _) =>
            Task.FromResult(new ComparisonApplyOutcome(true, null, backup, ["sysmain"]));
        ComparisonPlanner.CooldownOverride = (_, _) => Task.CompletedTask;
        var manualRollbacks = 0;
        ComparisonPlanner.RestoreOverride = (_, ids) => { manualRollbacks++; return new ComparisonRollbackResult(true, ids.Count, null); };

        var result = await ComparisonPlanner.RunAsync(Request("sysmain"), CancellationToken.None);

        // 判定为建议回滚时，流程不自动还原——由用户在结论卡上按「立即回滚」。
        Assert.True(result.Ok);
        Assert.Equal(GainDecision.Rollback, result.Verdict!.Decision);
        Assert.False(result.RolledBack);
        var entry = Assert.Single(GainArchiveService.Load().Entries);
        Assert.Equal(result.Verdict.Analysis.Verdict, entry.DetailVerdict);
        Assert.False(entry.RolledBack);

        var rollback = ComparisonPlanner.Rollback(result.BackupFile, result.AppliedIds);
        Assert.True(rollback.Ok);
        Assert.Equal(1, rollback.RestoredCount);
        Assert.Equal(1, manualRollbacks);
        Assert.True(Assert.Single(GainArchiveService.Load().Entries).RolledBack);
    }

    [Fact]
    public void Restore_progress_retries_only_transient_file_replacement_and_keeps_original_on_failure()
    {
        var source = Path.Combine(_root, "progress.tmp");
        var target = Path.Combine(_root, "progress.json");
        File.WriteAllText(source, "new");
        File.WriteAllText(target, "old");
        var calls = 0;
        var transient = new IOException("ERROR_UNABLE_TO_REMOVE_REPLACED", unchecked((int)0x80070497));
        Assert.Throws<IOException>(() => BackupService.ReplaceRestoreProgress(source, target,
            (_, _) => { calls++; throw transient; }));
        Assert.Equal(4, calls);
        Assert.Equal("old", File.ReadAllText(target));
        Assert.Equal("new", File.ReadAllText(source));
        calls = 0;
        Assert.Throws<IOException>(() => BackupService.ReplaceRestoreProgress(source, target,
            (_, _) => { calls++; throw new IOException("permanent"); }));
        Assert.Equal(1, calls);
        calls = 0;
        BackupService.ReplaceRestoreProgress(source, target, (from, to) =>
        {
            if (++calls == 1) throw transient;
            File.Move(from, to, overwrite: true);
        });
        Assert.Equal(2, calls);
        Assert.Equal("new", File.ReadAllText(target));
    }

    [Fact]
    public void Failed_restore_leaves_the_archive_and_badge_unchanged()
    {
        var path = Path.Combine(_root, "failed.json");
        GainArchiveService.Append(new("game", DateTimeOffset.Now, ["sysmain"], "rollback",
            100, 95, -5, null, null, null, null, 6, 6, 60, path, false, "here")
        {
            DetailVerdict = VerdictCodes.VerdictHarmful,
            MachineKey = GainArchiveService.CurrentMachineKey(),
        });
        ComparisonPlanner.RestoreOverride = (_, _) => new(false, 0, "failed");
        Assert.False(ComparisonPlanner.Rollback(path, ["sysmain"]).Ok);
        var entries = GainArchiveService.Load().Entries;
        Assert.False(Assert.Single(entries).RolledBack);
        Assert.Equal(Str.T("Str.VerdictBadgeRollback"), GainBadges.For("sysmain", entries, "game", "here"));
    }

    [Fact]
    public async Task Empty_items_are_rejected()
    {
        var result = await ComparisonPlanner.RunAsync(Request(), CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Equal("no-items", result.ReasonCode);
    }

    [Fact]
    public async Task Unparseable_after_data_reports_verdict_failure()
    {
        var beforeCsv = WriteFrameCsv("b6.csv");
        var badPath = Path.Combine(_root, "bad.csv");
        await File.WriteAllLinesAsync(badPath, ["foo,bar", "1,2"]);
        var backup = Path.Combine(_root, "backup5.json");
        File.WriteAllText(backup, "{}");
        var runs = 0;
        ComparisonPlanner.CaptureOverride = (_, _) => Task.FromResult(
            SuccessfulRun(++runs == 1 ? beforeCsv : badPath));
        ComparisonPlanner.ApplyOverride = (_, _, _) =>
            Task.FromResult(new ComparisonApplyOutcome(true, null, backup, ["sysmain"]));
        ComparisonPlanner.CooldownOverride = (_, _) => Task.CompletedTask;

        var result = await ComparisonPlanner.RunAsync(Request("sysmain"), CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Equal("verdict-failed", result.ReasonCode);
        Assert.Equal(ComparisonStage.Verdict, result.FailedStage);
        Assert.Equal(backup, result.BackupFile);
    }

    [Fact]
    public async Task Reboot_required_items_skip_capture_and_application()
    {
        var captures = 0;
        ComparisonPlanner.CaptureOverride = (_, _) =>
        {
            captures++;
            return Task.FromResult(FailedRun("not-expected"));
        };

        var result = await ComparisonPlanner.RunAsync(Request("hags"), CancellationToken.None);
        Assert.Equal("restart-required", result.ReasonCode);
        Assert.Equal(0, captures);
    }

    [Fact]
    public async Task Lost_events_in_baseline_block_writing()
    {
        var frameCsv = WriteFrameCsv("lost.csv");
        ComparisonPlanner.CaptureOverride = (_, _) => Task.FromResult(SuccessfulRun(frameCsv) with { EventsLost = 13 });
        ComparisonPlanner.ApplyOverride = (_, _, _) => throw new InvalidOperationException("Must not apply");

        var result = await ComparisonPlanner.RunAsync(Request("sysmain"), CancellationToken.None);
        Assert.Equal("events-lost", result.ReasonCode);
        Assert.Empty(result.AppliedIds);
    }

    [Fact]
    public async Task Cancellation_after_writing_uses_the_original_backup()
    {
        var csv = WriteFrameCsv("cancel.csv");
        var backup = Path.Combine(_root, "cancel-backup.json");
        File.WriteAllText(backup, "{}");
        ComparisonPlanner.CaptureOverride = (_, _) => Task.FromResult(SuccessfulRun(csv));
        ComparisonPlanner.ApplyOverride = (_, _, _) => Task.FromResult(new ComparisonApplyOutcome(true, null, backup, ["sysmain"]));
        ComparisonPlanner.CooldownOverride = (_, _) => throw new OperationCanceledException();
        ComparisonPlanner.RestoreOverride = (path, ids) =>
        {
            Assert.Equal(backup, path);
            Assert.Equal(["sysmain"], ids);
            return new(true, 1, null);
        };

        var result = await ComparisonPlanner.RunAsync(Request("sysmain"), CancellationToken.None);
        Assert.Equal("cancelled", result.ReasonCode);
        Assert.True(result.RolledBack);
    }

    [Fact]
    public async Task Changing_recording_conditions_rolls_back_without_a_second_sample()
    {
        var baseline = GuidedRun("conditions-a", "0xa");
        var backup = PrepareGuidedApply();
        var captures = new List<CaptureRequest>();
        ComparisonPlanner.CaptureOverride = (request, _) =>
        {
            captures.Add(request);
            return Task.FromResult(baseline);
        };

        var result = await ComparisonPlanner.RunAsync(GuidedRequest(), CancellationToken.None,
            confirmSetup: (stage, _) => Task.FromResult<ComparisonSetup?>(new("route",
                stage == ComparisonStage.Before ? "low" : "high", ComparisonFrameGeneration.Off)));

        Assert.False(result.Ok);
        Assert.Equal("conditions-changed", result.ReasonCode);
        Assert.True(result.RolledBack);
        Assert.Equal(baseline, result.Before);
        Assert.Equal(backup, result.BackupFile);
        Assert.Null(result.After);
        Assert.True(Assert.Single(captures).RequireForeground);
    }

    [Theory]
    [InlineData("conditions")]
    [InlineData("identity")]
    [InlineData("foreground-unverified")]
    [InlineData("timestamp-unverified")]
    [InlineData("frame-generation-unverified")]
    [InlineData("frame-generation-unexpected")]
    public async Task Invalid_guided_baseline_prevents_system_writes(string issue)
    {
        var source = GuidedRun("preflight", "0xa", generated: issue == "frame-generation-unexpected",
            estimated: issue == "timestamp-unverified");
        var setup = new ComparisonSetup("route", "low", ComparisonFrameGeneration.Off);
        if (issue == "conditions") setup = setup with { Quality = "" };
        if (issue == "identity") source = source with { TargetProcessId = null };
        if (issue == "foreground-unverified") source = source with { ForegroundInterrupted = null };
        if (issue == "frame-generation-unverified") setup = setup with { FrameGeneration = ComparisonFrameGeneration.On };
        var applied = 0;
        ComparisonPlanner.ApplyOverride = (_, _, _) =>
        {
            applied++;
            return Task.FromResult(new ComparisonApplyOutcome(false, "unexpected apply", null, []));
        };
        ComparisonPlanner.CaptureOverride = (_, _) => Task.FromResult(source);

        var result = await ComparisonPlanner.RunAsync(GuidedRequest(), CancellationToken.None,
            confirmSetup: (_, _) => Task.FromResult<ComparisonSetup?>(setup));

        Assert.False(result.Ok);
        Assert.Equal(issue switch
        {
            "conditions" => "conditions-incomplete",
            "identity" => "identity-unverified",
            _ => issue,
        }, result.ReasonCode);
        Assert.Equal(0, applied);
    }

    [Theory]
    [InlineData("events-lost")]
    [InlineData("foreground-changed")]
    [InlineData("swap-chain-changed")]
    [InlineData("timestamp-unverified")]
    public async Task Invalid_after_context_keeps_frame_evidence_and_rolls_back(string problem)
    {
        var before = GuidedRun("after-a", "0xa");
        var after = GuidedRun("after-b", problem == "swap-chain-changed" ? "0xb" : "0xa",
            estimated: problem == "timestamp-unverified");
        if (problem == "events-lost") after = after with { EventsLost = 23 };
        if (problem == "foreground-changed") after = after with { ForegroundInterrupted = true };
        var count = 0;
        ComparisonPlanner.CaptureOverride = (_, _) => Task.FromResult(++count == 1 ? before : after);
        var backup = PrepareGuidedApply();
        var entries = 0;
        ComparisonPlanner.ArchiveEntryOverride = _ =>
        {
            entries++;
            throw new InvalidOperationException("Invalid evidence may not be archived");
        };

        var result = await ComparisonPlanner.RunAsync(GuidedRequest(), CancellationToken.None,
            confirmSetup: (_, _) => Task.FromResult<ComparisonSetup?>(new("range", "low", ComparisonFrameGeneration.Off)));

        Assert.True(result.Ok);
        Assert.Equal(problem, result.ReasonCode);
        Assert.Equal(GainDecision.Insufficient, result.Verdict!.Decision);
        Assert.NotNull(result.Verdict.FrameEvidence);
        Assert.Equal(backup, result.BackupFile);
        Assert.Equal(after, result.After);
        Assert.True(result.RolledBack);
        Assert.Equal(0, entries);
    }

    [Fact]
    public async Task No_effective_application_skips_second_sample_and_gain_archive()
    {
        var before = GuidedRun("no-changes", "0xa");
        var samples = 0;
        ComparisonPlanner.CaptureOverride = (_, _) => { samples++; return Task.FromResult(before); };
        ComparisonPlanner.ApplyOverride = (_, _, _) =>
            Task.FromResult(new ComparisonApplyOutcome(true, null, null, []));
        var entries = 0;
        ComparisonPlanner.ArchiveEntryOverride = _ =>
        {
            entries++;
            throw new InvalidOperationException("No changes may not be archived");
        };

        var result = await ComparisonPlanner.RunAsync(GuidedRequest(), CancellationToken.None,
            confirmSetup: (_, _) => Task.FromResult<ComparisonSetup?>(new("range", "low", ComparisonFrameGeneration.Off)));

        Assert.Equal("no-changes", result.ReasonCode);
        Assert.Equal(before, result.Before);
        Assert.Equal(1, samples);
        Assert.Equal(0, entries);
    }

    [Fact]
    public void Rollback_requires_each_requested_id_from_this_snapshot_and_rejects_stale_archives()
    {
        var backup = Path.Combine(_root, "op.json");
        var otherBackup = Path.Combine(_root, "other.json");
        var result = new BackupService.RestoreAllResult();
        result.Restored.Add((backup, "a"));
        result.Restored.Add((backup, "a"));
        result.Restored.Add((otherBackup, "b"));
        result.Restored.Add((backup, "unrequested"));
        var partial = ComparisonPlanner.VerifyRollback(backup, ["a", "b"], result);
        Assert.False(partial.Ok);
        Assert.Equal(1, partial.RestoredCount);

        result.Restored.Add((backup, "b"));
        Assert.True(ComparisonPlanner.VerifyRollback(backup, ["a", "b"], result).Ok);
        result.ArchivedStale.Add("op.json");
        Assert.False(ComparisonPlanner.VerifyRollback(backup, ["a", "b"], result).Ok);
    }

    private ComparisonRequest GuidedRequest() =>
        new(["sysmain"], Path.Combine(_root, "FixtureGame.exe"), CooldownSeconds: 0);

    private CaptureRun GuidedRun(string name, string chain, bool generated = false, bool estimated = false)
    {
        const int pid = 101;
        var path = Path.Combine(_root, name + ".csv");
        var rows = Enumerable.Range(1, 6000).Select(i => generated && i == 40
            ? $"{pid},{chain},{i * 10},0,Generated,NA"
            : $"{pid},{chain},{(estimated ? "" : (i * 10).ToString(System.Globalization.CultureInfo.InvariantCulture))},10,Application,10");
        File.WriteAllLines(path, new[] { "ProcessID,SwapChainAddress,TimeInMs,FrameTime,FrameType,DisplayedTime" }.Concat(rows));
        return SuccessfulRun(path) with
        {
            GameKey = SessionConditionRules.CaptureGame(GuidedRequest().GamePath, null).GameKey,
            TargetProcessId = pid,
            ForegroundInterrupted = false
        };
    }

    private string PrepareGuidedApply()
    {
        var backup = Path.Combine(_root, "guided-backup.json");
        File.WriteAllText(backup, "{}");
        ComparisonPlanner.ApplyOverride = (_, _, _) =>
            Task.FromResult(new ComparisonApplyOutcome(true, null, backup, ["sysmain"]));
        ComparisonPlanner.RestoreOverride = (path, ids) =>
        {
            Assert.Equal(backup, path);
            Assert.Equal(["sysmain"], ids);
            return new(true, 1, null);
        };
        return backup;
    }
}
