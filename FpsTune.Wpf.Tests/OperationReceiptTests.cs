using System.Text.Json.Nodes;
using FpsTune.Wpf.Core;
using Microsoft.Win32;
using Xunit;
using FpsTune.Wpf.Services;

namespace FpsTune.Wpf.Tests;

[Collection("BackupService serial")]
public sealed class OperationReceiptTests : IDisposable
{
    [Theory]
    [InlineData("0.8.0", "20260101", true, 1)]
    [InlineData("0.9.4", "20260102", false, 0)]
    [InlineData("1.6.2", "20260103", true, 1)]
    public void Pre_journal_registry_receipt_is_consumed_once(string source, string date, bool existed, int original)
    {
        // Fixed legacy JSON, deliberately independent of the current BackupRecord serializer.
        var path = Path.Combine(_dir, $"csharp-backup-{date}-000000-000-00000001.json");
        Directory.CreateDirectory(_dir);
        File.WriteAllText(path, $$"""
            [{"Id":"transparency-off","Kind":"registry","Hive":"CurrentUser",
              "Path":"Software\\Microsoft\\Windows\\CurrentVersion\\Themes\\Personalize",
              "Name":"EnableTransparency","ValueKind":"DWord","Existed":{{(existed ? "true" : "false")}},
              "OldValue":{{(existed ? "1" : "null")}},"Restored":false}]
            """);
        object? current = 0;
        int writes = 0;
        RegistryHelper.SnapshotOverride = (_, _, _) => new(current != null, current, RegistryValueKind.DWord);
        RegistryHelper.SetOverride = (_, _, name, value, _) => { Assert.Equal("EnableTransparency", name); writes++; current = value; };
        RegistryHelper.DeleteOverride = (_, _, name) => { Assert.Equal("EnableTransparency", name); writes++; current = null; };
        var first = BackupService.RestoreSystemBackups(["transparency-off"], path);
        Assert.True(first.Failures.Count == 0, source + " " + string.Join(", ", first.Failures));
        Assert.Single(first.Restored);
        Assert.Equal(existed ? (object)original : null, current);
        Assert.Empty(BackupService.RestoreSystemBackups(["transparency-off"]).Restored);
        Assert.Equal(1, writes);
        Assert.True(File.Exists(path + ".restored"));
    }

    [Fact]
    public void Partially_enabled_game_mode_repairs_both_switches_and_restores_the_original_pair()
    {
        var values = new Dictionary<string, object> { ["AutoGameModeEnabled"] = 1, ["AllowAutoGameMode"] = 0 };
        RegistryHelper.SnapshotOverride = (_, _, name) => new(true, values[name], RegistryValueKind.DWord);
        RegistryHelper.SetOverride = (_, _, name, value, _) => values[name] = value;
        var file = BackupService.Capture([], null);
        var applied = NativeOptimizationEngine.ApplyAll(["game-mode"], null,
            id => BackupService.AppendCapture(file, id, null), r => BackupService.CompleteCapture(file, r));
        Assert.True(applied[0].Ok); Assert.True(applied[0].Changed); Assert.Equal(1, values["AllowAutoGameMode"]);
        var restored = BackupService.RestoreSystemBackups(["game-mode"], file);
        Assert.Empty(restored.Failures); Assert.Equal(1, values["AutoGameModeEnabled"]); Assert.Equal(0, values["AllowAutoGameMode"]);
        RegistryHelper.SetOverride = (_, _, _, _, _) => { };
        Assert.False(NativeOptimizationEngine.ApplyAll(["game-mode"], null)[0].Ok);
    }

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "fpstune-receipt-" + Guid.NewGuid().ToString("N"));
    private readonly Func<bool>? _previousOverlay = NativePowerOverlay.SupportedOverride;
    public OperationReceiptTests()
    {
        BackupService.BackupDirOverride = _dir;
        // A cold catalog must not consume registry faults intended for the actual backup.
        NativePowerOverlay.SupportedOverride = () => false;
        OptimizationCatalog.Invalidate();
    }
    public void Dispose()
    {
        RegistryHelper.SnapshotOverride = null; RegistryHelper.SetOverride = null; RegistryHelper.DeleteOverride = null;
        NativeSystem.RunOverride = null; NativePowerSettings.ReadOverride = null;
        NativePowerSettings.FingerprintOverride = null;
        NativePowerOverlay.SupportedOverride = _previousOverlay;
        OptimizationCatalog.Invalidate();
        BackupService.RestoreRecordOverride = null; BackupService.BackupDirOverride = null;
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }

    [Fact]
    public async Task Partial_registry_failure_retains_anchor_and_uncertain_targets_that_can_be_restored()
    {
        var values = new Dictionary<string, object> { ["MouseSpeed"] = "1", ["MouseThreshold1"] = "6", ["MouseThreshold2"] = "10" };
        RegistryHelper.SnapshotOverride = (_, _, name) => new(values.ContainsKey(name), values.GetValueOrDefault(name), RegistryValueKind.String);
        var writes = 0;
        RegistryHelper.SetOverride = (_, _, name, value, _) => { if (++writes == 2) throw new IOException("injected write failure"); values[name] = value; };
        var run = await NativeOptimizationEngine.ApplyItemsWithReceiptAsync(new[] { "mouse-accel-off" }, null);
        Assert.Equal(1, run.FailedCount);
        Assert.True(Assert.Single(run.Results).StateUncertain);
        var file = run.BackupFile;
        Assert.StartsWith("v2-backup-", Path.GetFileName(file));
        Assert.Equal("0", values["MouseSpeed"]);
        RegistryHelper.SetOverride = (_, _, name, value, _) => values[name] = value;
        var restored = BackupService.RestoreSystemBackups(new[] { "mouse-accel-off" }, file);
        Assert.Empty(restored.Failures);
        Assert.Equal("1", values["MouseSpeed"]);
        Assert.Equal("6", values["MouseThreshold1"]);
    }

    [Fact]
    public async Task Read_failure_happens_before_any_write()
    {
        var reads = new List<(RegistryHive Hive, string Name)>();
        RegistryHelper.SnapshotOverride = (hive, _, name) =>
        {
            // Trace.Dispose reads optional GPU metadata on machines with a display driver.
            // Keep the injected failure and the single-read assertion scoped to the backup.
            if (hive == RegistryHive.LocalMachine && name == "DriverVersion")
                return new(true, "31.0.0.1", RegistryValueKind.String);
            reads.Add((hive, name));
            throw new IOException("injected read failure");
        };
        var writes = 0;
        RegistryHelper.SetOverride = (_, _, _, _, _) => writes++;
        RegistryHelper.DeleteOverride = (_, _, _) => writes++;
        var run = await NativeOptimizationEngine.ApplyItemsWithReceiptAsync(new[] { "transparency-off" }, null);
        Assert.Equal(1, run.FailedCount); Assert.Equal(0, writes);
        Assert.False(Assert.Single(run.Results).StateUncertain);
        Assert.Equal((RegistryHive.CurrentUser, "EnableTransparency"), Assert.Single(reads));
        Assert.Equal("capture", run.Results[0].Issue?.Stage);
    }

    [Fact]
    public void Unknown_bcd_value_is_not_treated_as_absent()
        => Assert.Throws<InvalidDataException>(() => NativeSystem.ParseDynamicTickState("disabledynamictick    unknown"));

    [Fact]
    public void Unreadable_hibernation_state_is_not_treated_as_disabled()
    {
        RegistryHelper.SnapshotOverride = (_, _, _) => new(false, null, RegistryValueKind.None);
        Assert.Throws<InvalidOperationException>(() => NativeSystem.IsHibernateEnabled());
    }

    [Fact]
    public void Missing_service_start_configuration_prevents_native_write()
    {
        RegistryHelper.SnapshotOverride = (_, _, _) => new(false, null, RegistryValueKind.None);
        var writes = 0;
        NativeSystem.RunOverride = (_, args) => args[0] == "query" ? new(0, "STATE : 1 STOPPED", "")
            : new(++writes, "", "should not run");
        var file = BackupService.Capture([], null);
        var result = NativeOptimizationEngine.ApplyAll(["wsearch-off"], null,
            id => BackupService.AppendCapture(file, id, null), r => BackupService.CompleteCapture(file, r));
        Assert.False(result[0].Ok); Assert.Equal(0, writes);
        Assert.False(result[0].StateUncertain);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Service_receipt_preserves_delayed_start_and_refuses_foreign_configuration(bool foreignChange)
    {
        var start = 2; var delayed = 1; var configWrites = 0;
        RegistryHelper.SnapshotOverride = (_, _, name) => new(true, name == "Start" ? start : delayed, RegistryValueKind.DWord);
        RegistryHelper.SetOverride = (_, _, _, value, _) => delayed = Convert.ToInt32(value);
        RegistryHelper.DeleteOverride = (_, _, _) => throw new Exception("Original delayed setting must remain present");
        NativeSystem.RunOverride = (_, args) =>
        {
            if (args[0] == "query") return new(0, "STATE : 1 STOPPED", "");
            if (args[0] == "config") { configWrites++; start = args[^1] == "disabled" ? 4 : 2; delayed = 0; }
            return new(0, "", "");
        };
        var file = BackupService.Capture([], null);
        var applied = NativeOptimizationEngine.ApplyAll(["wsearch-off"], null,
            id => BackupService.AppendCapture(file, id, null), r => BackupService.CompleteCapture(file, r));
        Assert.True(applied[0].Ok); Assert.Equal(4, start);
        if (foreignChange) start = 3;
        var restored = BackupService.RestoreSystemBackups(null, file);
        if (foreignChange)
        {
            Assert.Single(restored.Failures); Assert.Equal(1, configWrites); Assert.Equal(3, start);
            Assert.True(File.Exists(file));
        }
        else { Assert.True(restored.Failures.Count == 0, string.Join("\n", restored.Failures)); Assert.Equal(2, start); Assert.Equal(1, delayed); }
    }

    [Fact]
    public void Unknown_legacy_power_target_does_not_block_known_registry_record()
    {
        RegistryHelper.SnapshotOverride = (hive, path, name) =>
        {
            Assert.Equal(RegistryHive.CurrentUser, hive);
            Assert.Equal(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", path);
            Assert.Equal("EnableTransparency", name);
            return new(true, 0, RegistryValueKind.DWord);
        };
        Directory.CreateDirectory(_dir);
        var file = Path.Combine(_dir, "csharp-backup-mixed.json");
        File.WriteAllText(file, System.Text.Json.JsonSerializer.Serialize(new[]
        {
            new BackupRecord { Id="pcie-aspm-off", Kind="power-aspm", OldAspmValue=2 },
            new BackupRecord { Id="transparency-off", Hive="CurrentUser", Path=@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", Name="EnableTransparency", OldValue=1, Existed=true }
        }));
        var restoredIds = new List<string>();
        BackupService.RestoreRecordOverride = record => restoredIds.Add(record.Id);
        var result = BackupService.RestoreSystemBackups();
        Assert.Equal(new[] { "transparency-off" }, restoredIds);
        Assert.Single(result.Failures); Assert.True(File.Exists(file));
        Assert.False(BackupService.ReadRecords(file)[0].Restored);
    }

    [Fact]
    public void Audit_uses_the_recorded_game_and_original_creation_time_after_partial_restoration()
    {
        const string a = @"C:\Games\Alpha.exe", b = @"C:\Games\Beta.exe";
        RegistryHelper.SnapshotOverride = (_, _, key) => new(true,
            key == a ? "GpuPreference=2;" : "GpuPreference=1;", RegistryValueKind.String);
        var old = BackupService.Capture(["gpu-pref"], a);
        var newer = BackupService.Capture(["gpu-pref"], a);
        var other = BackupService.Capture(["gpu-pref"], b);
        var original = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(old))!;
        original["CreatedAt"] = DateTimeOffset.Now.AddDays(-1);
        File.WriteAllText(old, original.ToJsonString());
        File.SetLastWriteTime(old, DateTime.Now.AddMinutes(5));
        var rows = ChangeAudit.CollectPending();
        Assert.Equal(2, rows.Count);
        var alpha = rows.Single(r => r.BackupFileName == Path.GetFileName(newer));
        var beta = rows.Single(r => r.BackupFileName == Path.GetFileName(other));
        Assert.True(alpha.OptimizedNow);
        Assert.False(beta.OptimizedNow);
        Assert.Contains("Alpha.exe", alpha.ItemName);
        Assert.Contains("Beta.exe", beta.ItemName);
    }

    [Fact]
    public void Power_targets_follow_the_plan_created_by_the_previous_item_and_restore_in_reverse()
    {
        var original = "381b4222-f694-41f0-9685-ff5bb260df2e";
        var active = original;
        var index = 2;
        var commands = new List<string[]>();
        NativeSystem.RunOverride = (_, args) =>
        {
            commands.Add(args);
            if (args[0] == "-getactivescheme") return new(0, active, "");
            if (args[0] == "-setactive") active = args[1];
            if (args[0] == "-setacvalueindex") { Assert.Equal(active, args[1]); index = int.Parse(args[4]); }
            return new(0, "", "");
        };
        NativePowerSettings.ReadOverride = (_, _, _) => index;
        NativePowerSettings.FingerprintOverride = _ => index.ToString();
        var file = BackupService.Capture(Array.Empty<string>(), null);
        var result = NativeOptimizationEngine.ApplyAll(new[] { "power-ultimate", "pcie-aspm-off" }, null,
            id => BackupService.AppendCapture(file, id, null), item => BackupService.CompleteCapture(file, item));
        Assert.All(result, item => Assert.True(item.Ok, item.Message));
        var records = BackupService.ReadRecords(file);
        Assert.Equal(records[0].CreatedPlanGuid, records[1].TargetPlanGuid);
        Assert.NotEqual(original, active);
        var blocked = BackupService.RestoreOperationBackup(file, ["power-ultimate"]);
        Assert.Single(blocked.Failures);
        Assert.Empty(blocked.Restored);
        Assert.False(File.Exists(Path.Combine(_dir, ".restore-inflight.json")));
        Assert.Equal(records[0].CreatedPlanGuid, active);
        var restored = BackupService.RestoreSystemBackups(null, file);
        Assert.Empty(restored.Failures);
        Assert.Equal(original, active); Assert.Equal(2, index);
        Assert.Contains(commands, args => args[0] == "-delete" && args[1] == records[0].CreatedPlanGuid);
        Assert.DoesNotContain(commands, args => args.Contains("SCHEME_CURRENT") || args.Contains("-attributes"));
    }

    [Fact]
    public async Task External_change_is_not_overwritten_on_restore()
    {
        var value = 1;
        RegistryHelper.SnapshotOverride = (_, _, _) => new(true, value, RegistryValueKind.DWord);
        RegistryHelper.SetOverride = (_, _, _, v, _) => value = Convert.ToInt32(v);
        var run = await NativeOptimizationEngine.ApplyItemsWithReceiptAsync(new[] { "transparency-off" }, null);
        Assert.Equal(0, run.FailedCount);
        value = 2;
        var file = run.BackupFile;
        var result = BackupService.RestoreSystemBackups(null, file);
        Assert.Single(result.Failures); Assert.Empty(result.Restored); Assert.Equal(2, value);
    }
}
