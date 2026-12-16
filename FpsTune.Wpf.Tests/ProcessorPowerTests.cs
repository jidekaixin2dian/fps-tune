using FpsTune.Wpf.Core;
using Xunit;

namespace FpsTune.Wpf.Tests;

[Collection("BackupService serial")]
public sealed class ProcessorPowerTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "fpstune-cpu-" + Guid.NewGuid().ToString("N"));
    private const string Plan = "381b4222-f694-41f0-9685-ff5bb260df2e";
    public ProcessorPowerTests()
    {
        BackupService.BackupDirOverride = _dir;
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
