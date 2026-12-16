using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text.Json;
using FpsTune.Wpf.Core;
using FpsTune.Wpf.Services;
using Microsoft.Win32;
using Xunit;

namespace FpsTune.Wpf.Tests;

[Collection("BackupService serial")]
public sealed class TuningSafetyTests : IDisposable
{
    private const string AltTab = "alt-tab-windows-only";
    private const string GameBar = "gamebar-startup-panel-off";
    private readonly string _root = Directory.CreateTempSubdirectory("fpstune-check-").FullName;
    private int _writes;

    public TuningSafetyTests()
    {
        UserDataPaths.RootOverride = _root;
        BackupService.BackupDirOverride = Path.Combine(_root, "backup");
        RegistryHelper.KeyExistsOverride = (_, _) => true;
        RegistryHelper.SnapshotOverride = (_, _, _) => new(false, null, RegistryValueKind.None);
        RegistryHelper.SetOverride = (_, _, _, _, _) => _writes++;
        RegistryHelper.DeleteOverride = (_, _, _) => _writes++;
        AdminHelper.IsAdministratorOverride = () => false;
        AdminHelper.StartOverride = _ => throw new InvalidOperationException();
    }

    public void Dispose()
    {
        UserDataPaths.RootOverride = BackupService.BackupDirOverride = null;
        RegistryHelper.KeyExistsOverride = null;
        RegistryHelper.SnapshotOverride = null;
        RegistryHelper.SetOverride = null;
        RegistryHelper.DeleteOverride = null;
        AdminHelper.IsAdministratorOverride = null;
        AdminHelper.StartOverride = null;
        Directory.Delete(_root, true);
    }

    [Fact]
    public void Legacy_registry_receipts_require_explicit_existence_and_refuse_unexpected_values()
    {
        const string item = "transparency-off";
        var target = SimpleRegistryTweak.For(item)!;
        var file = BackupService.Capture([item], null);
        var record = Assert.Single(BackupService.ReadRecords(file));
        Assert.False(record.Existed);
        var rows = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(file))!;
        var incomplete = rows["Records"]![0]!.AsObject();
        Assert.True(incomplete.Remove("Existed"));
        Assert.Throws<InvalidDataException>(() => BackupService.DecodeRecords(rows.ToJsonString()));
        Assert.Throws<InvalidDataException>(() => BackupService.DecodeRecords("[" + incomplete.ToJsonString() + "]"));
        var current = 17;
        RegistryHelper.SnapshotOverride = (_, _, _) => new(true, current, RegistryValueKind.DWord);
        Assert.NotEmpty(BackupService.RestoreSystemBackups([item], file).Failures);
        Assert.Equal(0, _writes);
        Assert.False(Assert.Single(BackupService.ReadRecords(file)).Restored);
        current = target.Value;
        RegistryHelper.DeleteOverride = (_, _, _) =>
        {
            _writes++;
            RegistryHelper.SnapshotOverride = (_, _, _) => new(false, null, RegistryValueKind.None);
        };
        Assert.Empty(BackupService.RestoreSystemBackups([item], file).Failures);
        Assert.Equal(1, _writes);
    }

    [Fact]
    public void Pinned_bytes_and_only_explicit_choices()
    {
        Assert.Equal(21, OptimizationCatalog.Items.Count(i => i.Targets is not null));
        Assert.Equal(51, OptimizationCatalog.ResolvePreset("full").Count);
        foreach (var id in new[] { AltTab, GameBar })
        {
            var def = OptimizationCatalog.Items.Single(i => i.Id == id);
            Assert.True(def.ManualOnly);
            Assert.DoesNotContain("Str.", def.DisplayName);
            foreach (var preset in OptimizationCatalog.PresetNames)
                Assert.DoesNotContain(id, OptimizationCatalog.ResolvePreset(preset));
            var target = Assert.Single(def.Targets!);
            Assert.Throws<InvalidDataException>(() => (target with { Name = "*" }).Validate(def, []));
            Assert.Throws<InvalidDataException>(() => (target with { Value = 5 }).Validate(def, []));
            Assert.Throws<InvalidDataException>(() => (target with { Root = "HKLM" }).Validate(def, []));
            Assert.Throws<InvalidDataException>(() => (target with { Kind = "String" }).Validate(def, []));
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            target.Validate(def, seen);
            Assert.Throws<InvalidDataException>(() => target.Validate(def, seen));
        }
        var bytes = BundledAssets.ReadCatalog("catalog.json");
        var file = Path.Combine(_root, "catalog.json");
        File.WriteAllBytes(file, bytes);
        BundledAssets.CheckLooseCatalog(_root);
        bytes[^1] ^= 1;
        File.WriteAllBytes(file, bytes);
        Assert.Throws<AssetIntegrityException>(() => BundledAssets.CheckLooseCatalog(_root));
        Assert.Throws<AssetIntegrityException>(() => BundledAssets.Digest("foreign"));
        Assert.Throws<AssetIntegrityException>(() => BundledAssets.ParseManifest("{}"u8.ToArray()));
        Assert.NotEmpty(BundledAssets.ReadCatalog("games.json"));
    }

    [Theory]
    [InlineData(AltTab, 2, 3)]
    [InlineData(GameBar, 1, 0)]
    public void Fixed_changes_restore_only_the_preexisting_value(string id, int initial, int target)
    {
        var tweak = SimpleRegistryTweak.For(id)!;
        var current = initial;
        RegistryHelper.SnapshotOverride = (_, _, name) => name == tweak.Name
            ? new(true, current, RegistryValueKind.DWord) : new(false, null, RegistryValueKind.None);
        RegistryHelper.SetOverride = (hive, path, name, value, kind) =>
        {
            Assert.Equal(RegistryHive.CurrentUser, hive);
            Assert.Equal(tweak.Path, path);
            Assert.Equal(tweak.Name, name);
            Assert.Equal(RegistryValueKind.DWord, kind);
            current = Assert.IsType<int>(value);
            _writes++;
        };
        var run = NativeOptimizationEngine.ApplyItemsWithReceipt([id], null);
        Assert.True(Assert.Single(run.Results).Changed);
        Assert.Equal(target, current);
        Assert.Equal(WriteState.Confirmed, Assert.Single(OperationDiagnostics.Read().Operations.Single().Items!).Write);
        current = 9;
        Assert.NotEmpty(BackupService.RestoreSystemBackups([id], run.BackupFile).Failures);
        Assert.Equal(1, _writes);
        current = target;
        Assert.Empty(BackupService.RestoreSystemBackups([id], run.BackupFile).Failures);
        Assert.Equal(initial, current);
        Assert.Equal(2, _writes);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(-1)]
    [InlineData(4)]
    [InlineData("1")]
    public void Unsupported_preference_never_creates_a_target_or_pending_record(object? invalid)
    {
        RegistryHelper.SnapshotOverride = (_, _, _) => new(invalid is not null, invalid,
            invalid is int ? RegistryValueKind.DWord : RegistryValueKind.String);
        var run = NativeOptimizationEngine.ApplyItemsWithReceipt([AltTab, GameBar], null);
        Assert.All(run.Results, r => Assert.True(r.Skipped));
        Assert.Empty(BackupService.ReadRecords(run.BackupFile));
        Assert.Equal(0, _writes);
    }

    [Fact]
    public void Drift_before_first_write_does_not_claim_the_changed_value()
    {
        var current = 1;
        RegistryHelper.SnapshotOverride = (_, _, _) => new(true, current, RegistryValueKind.DWord);
        var file = BackupService.Capture([], null);
        var result = Assert.Single(NativeOptimizationEngine.ApplyAll([AltTab], null, id =>
        {
            var saved = BackupService.AppendCapture(file, id, null);
            current = 2;
            return saved;
        }, item => BackupService.CompleteCapture(file, item)));
        Assert.Equal(FailureKind.TargetChanged, result.Issue?.Cause);
        Assert.Equal(0, _writes);
        Assert.True(Assert.Single(BackupService.ReadRecords(file)).Restored);
    }

    [Fact]
    public void Foreign_readback_retains_safe_pending_record_and_rejects_restore()
    {
        RegistryHelper.SnapshotOverride = (_, _, _) => new(true, _writes == 0 ? 1 : 2, RegistryValueKind.DWord);
        var run = NativeOptimizationEngine.ApplyItemsWithReceipt([AltTab], null);
        var result = Assert.Single(run.Results);
        Assert.Equal(FailureKind.Readback, result.Issue?.Cause);
        Assert.Equal(WriteState.Uncertain, result.Write);
        Assert.Equal("pending", Assert.Single(BackupService.ReadRecords(run.BackupFile)).MutationState);
        Assert.NotEmpty(BackupService.RestoreSystemBackups([AltTab], run.BackupFile).Failures);
        Assert.Equal(1, _writes);
    }

    [Theory]
    [InlineData("password=fake-marker")]
    [InlineData("Bearer fake-marker")]
    [InlineData("--api-key fake-marker")]
    [InlineData("-----BEGIN PRIVATE KEY-----")]
    [InlineData("{\"access_token\":\"fake-marker\"}")]
    public void Sensitive_old_value_prevents_system_write_and_never_reaches_receipts(string value)
    {
        RegistryHelper.SnapshotOverride = (_, _, _) => new(true, value, RegistryValueKind.String);
        var run = NativeOptimizationEngine.ApplyItemsWithReceipt(["keyboard-repeat"], null);
        var failed = Assert.Single(run.Results);
        Assert.Equal(FailureKind.Sensitive, failed.Issue?.Cause);
        Assert.Equal("capture", failed.Issue?.Stage);
        Assert.Equal(0, _writes);
        Assert.Empty(BackupService.ReadRecords(run.BackupFile));
        foreach (var file in Directory.GetFiles(_root, "*.json", SearchOption.AllDirectories))
            Assert.DoesNotContain("fake-marker", File.ReadAllText(file));
    }

    [Fact]
    public void Postwrite_secret_never_overwrites_last_safe_copy()
    {
        RegistryHelper.SnapshotOverride = (_, _, _) => new(true, _writes == 0 ? "1" : "authorization=fake-marker", RegistryValueKind.String);
        var run = NativeOptimizationEngine.ApplyItemsWithReceipt(["keyboard-repeat"], null);
        var row = Assert.Single(run.Results);
        Assert.True(row.StateUncertain);
        Assert.Equal(FailureKind.Sensitive, row.Issue?.Cause);
        Assert.Equal("finalize", row.Issue?.Stage);
        Assert.All(BackupService.ReadRecords(run.BackupFile), b => Assert.Equal("pending", b.MutationState));
        Assert.DoesNotContain("fake-marker", File.ReadAllText(run.BackupFile));
        Assert.DoesNotContain("fake-marker", JsonSerializer.Serialize(OperationDiagnostics.Read()));
        Assert.Throws<SensitiveBackupException>(() => BackupService.ReviewInterrupted());
    }

    [Fact]
    public void Nested_and_secondary_secrets_are_rejected_even_in_inert_history()
    {
        var json = JsonSerializer.Serialize(new[] { new { Id = "game-mode", SecondaryValue = new[] { new { SessionId = "dummy" } } } });
        Assert.Throws<SensitiveBackupException>(() => BackupService.DecodeRecords(json));
        Assert.Throws<SensitiveBackupException>(() => RecoveryValueGuard.Check("""[{"SecondaryName":"token","SecondaryValue":"x"}]"""));
        Assert.Throws<SensitiveBackupException>(() => RecoveryValueGuard.Check("""[{"PostValue":"\u0070assword=x"}]"""));
        var input = Path.Combine(_root, "import.zip");
        using (var zip = ZipFile.Open(input, ZipArchiveMode.Create))
        using (var stream = new StreamWriter(zip.CreateEntry("csharp-backup-20261212.json").Open()))
            stream.Write(json);
        Assert.Equal((0, 0, 1), BackupService.ImportBackups(input));
        var history = Directory.CreateDirectory(Path.Combine(BackupService.BackupDirOverride!, "history", "audit")).FullName;
        File.WriteAllText(Path.Combine(history, "archive.json"), json);
        var output = Path.Combine(_root, "export.zip");
        Assert.Throws<SensitiveBackupException>(() => BackupService.ExportBackups(output));
        Assert.False(File.Exists(output));
    }

    [Fact]
    public void Review_restart_is_single_purpose_and_never_passes_game_paths()
    {
        var path = Path.Combine(_root, "game.exe");
        File.WriteAllBytes(path, []);
        var calls = 0;
        ProcessStartInfo? launch = null;
        AdminHelper.StartOverride = psi => { calls++; launch = psi; throw new Win32Exception(1223); };
        var cancel = AdminHelper.TryRestart([AltTab, "dvr-off"], path);
        Assert.Equal(FailureKind.Cancelled, cancel?.Cause);
        Assert.Equal(WriteState.None, cancel?.Write);
        Assert.Equal(1, calls);
        Assert.Equal("runas", launch!.Verb);
        Assert.True(launch.UseShellExecute);
        Assert.Equal(Environment.ProcessPath, launch.FileName);
        var args = launch.ArgumentList.ToArray();
        Assert.DoesNotContain(path, string.Join(" ", args));
        Assert.Null(AdminHelper.ReadReview(args, path));
        AdminHelper.IsAdministratorOverride = () => true;
        Assert.Equal(new[] { AltTab, "dvr-off" }, AdminHelper.ReadReview(args, path)!);
        Assert.Null(AdminHelper.ReadReview(args, null));
        Assert.Null(AdminHelper.ReadReview([args[0], args[1], "-Apply"], path));
        Assert.Null(AdminHelper.ReadReview([.. args, "extra"], path));
        Assert.NotNull(AdminHelper.TryRestart(["unknown"], null));
        Assert.Equal(1, calls);
        Assert.Equal(0, _writes);
    }

    [Fact]
    public async Task Cancelled_worker_launch_and_malformed_receipts_are_not_successes()
    {
        AdminHelper.StartOverride = psi =>
        {
            Assert.Equal("-DpcLatencyWorker", psi.ArgumentList[0]);
            Assert.Equal(ProcessWindowStyle.Hidden, psi.WindowStyle);
            throw new Win32Exception(1223);
        };
        var result = await DpcLatencyService.MeasureElevatedAsync(5);
        Assert.Equal(FailureKind.Cancelled, result.Issue?.Cause);
        Assert.False(DpcLatencyService.ValidReportPath(Path.Combine(_root, "wrong.json")));
        Assert.False(DpcLatencyService.ValidReportPath(Path.Combine(_root, "other", $"dpc-latency-{Guid.NewGuid():N}.json")));
        foreach (var raw in new[] { "null", "{}", "{", "{\"Ok\":true}" })
            Assert.Equal(FailureKind.Receipt, DpcLatencyService.ReadWorkerReport(raw, 5, 0).Issue?.Cause);
        Assert.Equal(FailureKind.Permission, OperationIssue.From(new UnauthorizedAccessException(), "launch").Cause);
        Assert.Equal(FailureKind.Dependency, OperationIssue.ExitKind(unchecked((int)0xc0000135)));
        Assert.Equal(FailureKind.MissingPath, OperationIssue.From(new Win32Exception(2), "launch").Cause);
        Assert.Equal(FailureKind.Exit, OperationIssue.ExitKind(3));
        Assert.Equal(FailureKind.Timeout, OperationIssue.From(new TimeoutException(), "measure").Cause);
        Assert.Equal(FailureKind.Launch, OperationIssue.From(new InvalidOperationException(), "launch").Cause);
        Assert.Equal(FailureKind.Backup, OperationIssue.From(new IOException(), "capture").Cause);
    }
}
