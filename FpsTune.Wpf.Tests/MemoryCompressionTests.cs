using FpsTune.Wpf.Core;
using FpsTune.Wpf.Services;
using Xunit;

namespace FpsTune.Wpf.Tests;

[Collection("BackupService serial")]
public sealed class MemoryCompressionTests : IDisposable
{
    private const string Id = MemoryCompression.Id;
    private bool _enabled = true;
    private readonly List<bool> _writes = [];
    private static OptimizationItemDefinition Item => OptimizationCatalog.Items.Single(i => i.Id == Id);

    public MemoryCompressionTests()
    {
        BackupService.BackupDirOverride = Path.Combine(Path.GetTempPath(), "compression-" + Guid.NewGuid().ToString("N"));
        MemoryCompression.ReadOverride = () => _enabled;
        MemoryCompression.WriteOverride = enabled => { _writes.Add(enabled); _enabled = enabled; };
    }

    public void Dispose()
    {
        MemoryCompression.ReadOverride = null;
        MemoryCompression.WriteOverride = null;
        AdminHelper.IsAdministratorOverride = null;
        BackupService.BackupDirOverride = null;
    }

    private static OptimizationApplyResult Apply(string file) => Assert.Single(NativeOptimizationEngine.ApplyAll([Id], null,
        id => BackupService.AppendCapture(file, id, null), result => BackupService.CompleteCapture(file, result)));

    [Fact]
    public void Apply_and_restore_use_the_verified_boolean_and_keep_old_registry_backups_readable()
    {
        Assert.True(Item.Available && Item.Admin && Item.Reboot && !Item.Default);
        Assert.All(OptimizationCatalog.PresetNames, preset => Assert.DoesNotContain(Id, OptimizationCatalog.ResolvePreset(preset)));
        Assert.False(DetectionService.GetItemState(Item, null).Optimized);
        var file = BackupService.Capture([], null);
        var result = Apply(file);
        Assert.True(result.Ok && result.Changed && !result.Skipped, result.Detail);
        Assert.True(DetectionService.GetItemState(Item, null).Optimized);
        Assert.True(BackupService.RestoreNeedsAdmin());
        var backup = Assert.Single(BackupService.ReadRecords(file));
        Assert.Equal(("on", "off", "applied"), (backup.OldState, backup.PostState, backup.MutationState));
        Assert.Empty(BackupService.RestoreSystemBackups(null, file).Failures);
        Assert.True(_enabled);
        Assert.Equal(new[] { false, true }, _writes);
        BackupService.ValidateRecord(new() { Id=Id, Kind="registry", Hive="LocalMachine",
            Path=@"SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management", Name="EnableCompression",
            Existed=false, ValueKind="DWord" });
        Assert.Throws<InvalidOperationException>(() => BackupService.ValidateRecord(new() { Id=Id, Kind="registry",
            Hive="LocalMachine", Path=@"SOFTWARE\Unrelated", Name="EnableCompression", Existed=false, ValueKind="DWord" }));
        Assert.Throws<InvalidOperationException>(() => BackupService.ValidateRecord(new()
            { Id=Id, Kind=MemoryCompression.Kind, OldState="unknown" }));
    }

    [Fact]
    public void Legacy_snapshot_uses_current_metadata_and_requires_fresh_detection()
    {
        var old = new System.Text.Json.Nodes.JsonObject
        {
            ["items"] = new System.Text.Json.Nodes.JsonArray(new System.Text.Json.Nodes.JsonObject
                { ["id"] = Id, ["name"] = "legacy", ["current"] = "unavailable", ["optimized"] = true })
        };
        var item = Assert.Single(DetectionData.ParseItems(old));
        Assert.Equal(Item.DisplayName, item.Name);
        Assert.True(item.RequiresAdmin && item.RequiresReboot && !item.Optimized);
        Assert.Equal(Str.T("Str.StatusNotDetected"), item.Current);
    }

    [Fact]
    public void Compression_is_captured_before_disabling_sysmain_in_either_order()
    {
        foreach (var ids in new[] { new[] { "sysmain-off", Id }, new[] { Id, "sysmain-off" } })
        {
            var order = new List<string>();
            NativeOptimizationEngine.ApplyAll(ids, null, id =>
            {
                order.Add(id);
                throw new InvalidOperationException("Stop before writing");
            });
            Assert.Equal([Id, "sysmain-off"], order);
        }
    }

    [Fact]
    public void Already_off_does_not_create_a_restore_that_turns_it_on()
    {
        _enabled = false;
        var file = BackupService.Capture([], null);
        var result = Apply(file);
        Assert.True(result.Ok && !result.Changed);
        Assert.True(Assert.Single(BackupService.ReadRecords(file)).Restored);
        Assert.Empty(_writes);
    }

    [Fact]
    public void Missing_backup_or_unreadable_state_never_writes()
    {
        Assert.False(Assert.Single(NativeOptimizationEngine.ApplyAll([Id], null)).Ok);
        MemoryCompression.ReadOverride = null;
        AdminHelper.IsAdministratorOverride = () => false;
        Assert.False(DetectionService.GetItemState(Item, null).Optimized);
        var file = BackupService.Capture([], null);
        Assert.False(Apply(file).Ok);
        Assert.Empty(BackupService.ReadRecords(file));
        Assert.Empty(_writes);
    }

    [Fact]
    public void Mismatch_or_failed_restore_keeps_recovery_information()
    {
        var file = BackupService.Capture([], null);
        MemoryCompression.WriteOverride = _ => { };
        var result = Apply(file);
        Assert.True(!result.Ok && result.StateUncertain);
        Assert.Equal("uncertain", Assert.Single(BackupService.ReadRecords(file)).MutationState);
        var applied = BackupService.Capture([], null);
        MemoryCompression.WriteOverride = value => _enabled = value;
        Assert.True(Apply(applied).Ok);
        MemoryCompression.WriteOverride = _ => { };
        Assert.NotEmpty(BackupService.RestoreSystemBackups(null, applied).Failures);
        Assert.False(Assert.Single(BackupService.ReadRecords(applied)).Restored);
    }
}
