using FpsTune.Wpf.Core;
using Xunit;

namespace FpsTune.Wpf.Tests;

[Collection("BackupService serial")]
public sealed class ProcessorPowerTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "fpstune-cpu-" + Guid.NewGuid().ToString("N"));
    private const string Plan = "381b4222-f694-41f0-9685-ff5bb260df2e";
    private readonly Func<bool>? _overlay = NativePowerOverlay.SupportedOverride;
    public ProcessorPowerTests()
    {
        BackupService.BackupDirOverride = _dir;
        NativePowerOverlay.SupportedOverride = () => false;
        CpuTopology.EfficiencyClassesOverride = () => [1, 1, 0, 0];
        OptimizationCatalog.Invalidate();
    }
    [Fact]
    public void Pending_processor_changes_are_grouped_read_and_selected_by_the_exact_plan()
    {
        const string id = "cpu-max-ac";
        var other = Guid.NewGuid().ToString("D");
        var active = Plan;
        var values = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { [Plan] = 70, [other] = 80 };
        NativePowerSettings.ReadOverride = (plan, _, _) => values[plan];
        NativeSystem.RunOverride = (_, args) => args[0] == "-getactivescheme" ? new(0, active, "") : throw new InvalidOperationException();
        var first = BackupService.Capture([id], null);
        active = other;
        var second = BackupService.Capture([id], null);
        values[Plan] = 100;
        values[other] = 93;
        active = Plan;
        var rows = ChangeAudit.CollectPending().Where(r => r.ItemId == id).ToArray();
        Assert.Equal(2, rows.Length);
        Assert.True(Assert.Single(rows, r => r.MatchesTuning(id, "game", Plan)).OptimizedNow);
        var otherRow = Assert.Single(rows, r => r.MatchesTuning(id, "game", other));
        Assert.False(otherRow.OptimizedNow);
        Assert.Contains("93", otherRow.CurrentNow);
        Assert.DoesNotContain(rows, r => r.MatchesTuning(id, "game", null));
        var record = Assert.Single(BackupService.ReadRecords(first));
        Assert.True(ChangeAudit.ForTuning(record, "game", active));
        Assert.False(ChangeAudit.ForTuning(record, "game", other));
        ChangeAudit.VerifyAuditTarget(otherRow, BackupService.ReadRecords(second));
        Assert.Throws<BackupCompatibilityException>(() => ChangeAudit.VerifyAuditTarget(otherRow, [record]));
    }

    public void Dispose()
    {
        NativeSystem.RunOverride = null; NativePowerSettings.ReadOverride = null; BackupService.BackupDirOverride = null;
        CpuTopology.EfficiencyClassesOverride = null;
        NativePowerOverlay.SupportedOverride = _overlay;
        OptimizationCatalog.Invalidate();
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Hybrid_scheduling_skips_before_creating_a_backup_if_the_cpu_is_not_known_to_be_hybrid(bool topologyReadable)
    {
        CpuTopology.EfficiencyClassesOverride = () => topologyReadable ? [0, 0, 0, 0] : [];
        OptimizationCatalog.Invalidate();
        Assert.Contains("cpu-pcore-sched", OptimizationCatalog.ResolvePreset("full"));
        var result = Assert.Single(NativeOptimizationEngine.ApplyAll(["cpu-pcore-sched"], null,
            _ => throw new Xunit.Sdk.XunitException("Unsupported hardware must skip before backup.")));
        Assert.True(result.Skipped);
        Assert.False(result.Changed);
    }

    [Theory]
    [InlineData("wifi-performance-ac", false)] [InlineData("wifi-performance-ac", true)]
    [InlineData("disk-awake-ac", false)] [InlineData("disk-awake-ac", true)]
    [InlineData("cpu-epp-ac", false)] [InlineData("cpu-max-ac", false)]
    [InlineData("cpu-epp-ac", true)] [InlineData("cpu-max-ac", true)]
    [InlineData("cpu-freq-unlock", false)] [InlineData("cpu-freq-unlock", true)]
    [InlineData("cpu-pcore-sched", false)] [InlineData("cpu-pcore-sched", true)]
    public void Receipt_restores_exact_AC_target_and_preserves_external_change(string id, bool externalChange)
    {
        var option = PowerOption.For(id);
        var original = id switch { "wifi-performance-ac" => 3, "cpu-freq-unlock" => 4800, "cpu-pcore-sched" => 5, _ => 50 };
        var value = original;
        var external = id switch { "wifi-performance-ac" => 2, "cpu-freq-unlock" => 4200, "cpu-pcore-sched" => 4, _ => 75 };
        var active = Plan; var writes = new List<string[]>();
        NativePowerSettings.ReadOverride = (plan, group, setting) =>
        {
            Assert.Equal(Plan, plan); Assert.Equal(option.Group ?? PowerOption.ProcessorGroup, group); Assert.Equal(option.Setting, setting);
            return value;
        };
        NativeSystem.RunOverride = (_, args) =>
        {
            if (args[0] == "-getactivescheme") return new(0, active, "");
            writes.Add(args);
            Assert.Equal("-setacvalueindex", args[0]); Assert.Equal(Plan, args[1]);
            value = int.Parse(args[4]); return new(0, "", "");
        };
        var file = BackupService.Capture([], null);
        // The active plan can change after capture. Applying a setting must not switch it back.
        var results = NativeOptimizationEngine.ApplyAll([id], null,
            item => { var records = BackupService.AppendCapture(file, item, null); active = Guid.NewGuid().ToString("D"); return records; },
            result => BackupService.CompleteCapture(file, result));
        Assert.True(results[0].Ok, results[0].Message); Assert.Equal(option.Target, value);
        if (externalChange) value = external;
        var restored = BackupService.RestoreSystemBackups(null, file);
        if (externalChange) { Assert.Single(restored.Failures); Assert.Single(writes); Assert.Equal(external, value); }
        else { Assert.Empty(restored.Failures); Assert.Equal(original, value); Assert.Equal(2, writes.Count); }
        Assert.False(OptimizationCatalog.Items.Single(i => i.Id == id).Default);
    }

    [Fact]
    public void A_value_changed_after_backup_is_not_overwritten_or_claimed()
    {
        var value = 70;
        var writes = 0;
        NativePowerSettings.ReadOverride = (_, _, _) => value;
        NativeSystem.RunOverride = (_, args) =>
        {
            if (args[0] == "-getactivescheme") return new(0, Plan, "");
            writes++;
            if (args[0] == "-setacvalueindex") value = int.Parse(args[4]);
            return new(0, "", "");
        };
        var file = BackupService.Capture([], null);
        var result = Assert.Single(NativeOptimizationEngine.ApplyAll(["cpu-max-ac"], null, id =>
        {
            var rows = BackupService.AppendCapture(file, id, null);
            value = 86;
            return rows;
        }, r => BackupService.CompleteCapture(file, r)));
        Assert.Equal(0, writes);
        Assert.Equal(86, value);
        Assert.Equal(FailureKind.TargetChanged, result.Issue?.Cause);
        Assert.False(result.StateUncertain);
        Assert.True(Assert.Single(BackupService.ReadRecords(file)).Restored);
        Assert.Empty(BackupService.RestoreOperationBackup(file, ["cpu-max-ac"]).Restored);
        Assert.Equal(0, writes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Finalization_cannot_grant_rollback_rights_over_an_external_index(bool lostReply)
    {
        var value = 70;
        var writes = 0;
        NativePowerSettings.ReadOverride = (_, _, _) => value;
        NativeSystem.RunOverride = (_, args) =>
        {
            if (args[0] == "-getactivescheme") return new(0, Plan, "");
            if (args[0] == "-setacvalueindex")
            {
                writes++;
                value = int.Parse(args[4]);
                if (lostReply) return new(1, "", "command interrupted");
            }
            return new(0, "", "");
        };
        var file = BackupService.Capture([], null);
        var result = Assert.Single(NativeOptimizationEngine.ApplyAll(["cpu-max-ac"], null,
            id => BackupService.AppendCapture(file, id, null), r =>
            {
                value = 91;
                BackupService.CompleteCapture(file, r);
            }));
        Assert.False(result.Ok);
        Assert.True(result.StateUncertain);
        Assert.Equal(100, Assert.Single(BackupService.ReadRecords(file)).PostPowerValue);
        Assert.NotEmpty(BackupService.RestoreOperationBackup(file, ["cpu-max-ac"]).Failures);
        Assert.Equal(1, writes);
        Assert.Equal(91, value);
    }

    [Fact]
    public void Restore_rechecks_the_index_after_persisting_its_journal()
    {
        var value = 70;
        var writes = 0;
        var journal = Path.Combine(_dir, ".restore-inflight.json");
        var dispatched = false;
        NativePowerSettings.ReadOverride = (_, _, _) =>
        {
            if (!dispatched && File.Exists(journal)) value = 83;
            return value;
        };
        NativeSystem.RunOverride = (_, args) =>
        {
            if (args[0] == "-getactivescheme") return new(0, Plan, "");
            if (args[0] == "-setacvalueindex")
            {
                writes++;
                value = dispatched ? 83 : int.Parse(args[4]);
            }
            return new(0, "", "");
        };
        var file = BackupService.Capture([], null);
        var result = Assert.Single(NativeOptimizationEngine.ApplyAll(["cpu-max-ac"], null,
            id => BackupService.AppendCapture(file, id, null), r => BackupService.CompleteCapture(file, r)));
        Assert.True(result.Ok);
        Assert.Equal(100, value);
        Assert.NotEmpty(BackupService.RestoreOperationBackup(file, ["cpu-max-ac"]).Failures);
        Assert.Equal(1, writes);
        Assert.Equal(83, value);
        Assert.False(Assert.Single(BackupService.ReadRecords(file)).Restored);
        Assert.False(File.Exists(journal));
        Assert.Equal(0, BackupService.ReviewInterrupted().Count);
        Assert.NotEmpty(BackupService.RestoreOperationBackup(file, ["cpu-max-ac"]).Failures);
        Assert.Equal(1, writes);

        // A conflict before dispatch must not block an unrelated, verifiable restore.
        var epp = 55;
        var key = PowerOption.For("cpu-epp-ac").Setting;
        var probe = NativePowerSettings.ReadOverride;
        var run = NativeSystem.RunOverride;
        NativePowerSettings.ReadOverride = (p, g, s) => s == key ? epp : probe(p, g, s);
        NativeSystem.RunOverride = (name, args) =>
        {
            if (args[0] != "-setacvalueindex" || args[3] != key) return run(name, args);
            epp = int.Parse(args[4]);
            return new(0, "", "");
        };
        var other = BackupService.Capture(["cpu-epp-ac"], null);
        epp = 0;
        var unrelated = BackupService.RestoreOperationBackup(other, ["cpu-epp-ac"]);
        Assert.Empty(unrelated.Failures);
        Assert.Single(unrelated.Restored);
        Assert.Equal(55, epp);
        Assert.Equal(83, value);
        Assert.Equal(1, writes);

        // Same external value observed after dispatch is uncertain. It must keep
        // the matching marker, block a retry and remain ineligible for enrollment.
        dispatched = true;
        value = 100;
        Assert.NotEmpty(BackupService.RestoreOperationBackup(file, ["cpu-max-ac"]).Failures);
        Assert.True(File.Exists(journal));
        Assert.Equal(2, writes);
        Assert.Equal(83, value);
        Assert.Throws<BackupCompatibilityException>(() => BackupService.ReviewInterrupted());
        Assert.NotEmpty(BackupService.RestoreSystemBackups().Failures);
        Assert.Equal(2, writes);
        Assert.True(File.Exists(journal));
    }

    [Fact]
    public void A_zero_write_conflict_cannot_clear_a_journal_that_changed_during_the_probe()
    {
        var journal = Path.Combine(_dir, ".restore-inflight.json");
        string? replacement = null;
        var value = 70;
        var writes = 0;
        NativePowerSettings.ReadOverride = (_, _, _) =>
        {
            if (File.Exists(journal) && replacement is null)
            {
                replacement = File.ReadAllText(journal) + "\n";
                File.WriteAllText(journal, replacement);
                value = 83;
            }
            return value;
        };
        NativeSystem.RunOverride = (_, args) =>
        {
            if (args[0] == "-getactivescheme") return new(0, Plan, "");
            if (args[0] == "-setacvalueindex") { value = int.Parse(args[4]); writes++; }
            return new(0, "", "");
        };
        var file = BackupService.Capture([], null);
        Assert.True(Assert.Single(NativeOptimizationEngine.ApplyAll(["cpu-max-ac"], null,
            id => BackupService.AppendCapture(file, id, null), r => BackupService.CompleteCapture(file, r))).Ok);
        Assert.NotEmpty(BackupService.RestoreOperationBackup(file, ["cpu-max-ac"]).Failures);
        Assert.NotNull(replacement);
        Assert.Equal(replacement, File.ReadAllText(journal));
        Assert.Equal(1, writes);
        Assert.Equal(83, value);
        Assert.False(Assert.Single(BackupService.ReadRecords(file)).Restored);
    }

    [Fact]
    public void An_interruption_before_the_first_command_cannot_claim_user_changes_to_the_same_target()
    {
        var value = 70;
        NativePowerSettings.ReadOverride = (_, _, _) => value;
        NativeSystem.RunOverride = (_, args) => args[0] == "-getactivescheme" ? new(0, Plan, "") :
            throw new InvalidOperationException("Unexpected write.");
        var file = BackupService.Capture([], null);
        _ = BackupService.AppendCapture(file, "cpu-max-ac", null);
        value = 100;
        Assert.Throws<BackupCompatibilityException>(() => BackupService.ReviewInterrupted());
        Assert.Equal(70, Assert.Single(BackupService.ReadRecords(file)).PostPowerValue);
    }

    [Fact]
    public void Unsupported_read_or_missing_original_prevents_write()
    {
        var writes = 0;
        NativeSystem.RunOverride = (_, args) => args[0] == "-getactivescheme" ? new(0, Plan, "") : new(++writes, "", "");
        NativePowerSettings.ReadOverride = (_, _, _) => throw new InvalidOperationException("Unsupported");
        Assert.Throws<InvalidOperationException>(() => BackupService.Capture(["cpu-epp-ac"], null));
        Assert.False(DetectionService.GetItemState(OptimizationCatalog.Items.Single(item => item.Id == "cpu-epp-ac"), null).Optimized);
        Assert.Throws<InvalidOperationException>(() => BackupService.ValidateRecord(new() { Id="cpu-max-ac", Kind="power-setting", TargetPlanGuid=Plan }));
        Assert.Throws<InvalidOperationException>(() => PowerOption.For("unknown"));
        Assert.Equal(0, writes);
    }
}
