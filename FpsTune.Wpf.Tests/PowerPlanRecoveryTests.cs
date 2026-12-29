using System.ComponentModel;
using System.Text.Json.Nodes;
using FpsTune.Wpf.Core;
using FpsTune.Wpf.Services;
using Xunit;

namespace FpsTune.Wpf.Tests;

[Collection("BackupService serial")]
public sealed class PowerPlanRecoveryTests : IDisposable
{
    private const string Original = "381b4222-f694-41f0-9685-ff5bb260df2e";
    private const string Other = "a1841308-3541-4fab-bc81-f71556f20b4a";
    private readonly string _directory = Directory.CreateTempSubdirectory("plan-recovery-").FullName;
    private readonly Func<bool>? _previousOverlay = NativePowerOverlay.SupportedOverride;
    private readonly List<string> _writes = [];
    private string _active = Original;
    private string? _created;
    private string _fingerprint = new('A', 64);
    private string? _timeout;
    private bool _exists;
    private bool _deleted;
    private Action? _onRename;
    private string? _sealedBeforeActivation;
    private readonly string _file;
    private string Journal => Path.Combine(_directory, ".restore-inflight.json");
    private BackupRecord Record => Assert.Single(BackupService.ReadRecords(_file, requireLocalOrigin: true));
    private IReadOnlyList<Guid> PlanIds() => _exists
        ? [Guid.Parse(Original), Guid.Parse(_created!)] : [Guid.Parse(Original)];

    public PowerPlanRecoveryTests()
    {
        BackupService.BackupDirOverride = _directory;
        NativePowerOverlay.SupportedOverride = () => false;
        OptimizationCatalog.Invalidate();
        NativeSystem.RunOverride = Simulate;
        NativePowerSettings.FingerprintOverride = plan =>
        {
            Assert.Equal(_created, plan);
            return _exists ? _fingerprint : throw new Win32Exception(2);
        };
        _file = BackupService.Capture([], null);
    }

    public void Dispose()
    {
        NativeSystem.RunOverride = null;
        NativePowerSettings.FingerprintOverride = null;
        NativePowerOverlay.SupportedOverride = _previousOverlay;
        OptimizationCatalog.Invalidate();
        BackupService.RestoreProgressWriteOverride = null;
        BackupService.BackupDirOverride = null;
        Directory.Delete(_directory, recursive: true);
    }

    private NativeResult Simulate(string name, string[] args)
    {
        Assert.Equal("powercfg.exe", name);
        var command = args[0];
        if (command == "-getactivescheme") return new(0, _active, "");
        _writes.Add(command);
        switch (command)
        {
            case "-duplicatescheme":
                _created = args[2];
                _exists = true;
                break;
            case "-changename":
                Assert.Equal(_created, args[1]);
                _onRename?.Invoke();
                break;
            case "-setactive":
                Assert.True(args[1] == Original || args[1] == _created);
                if (args[1] == _created) _sealedBeforeActivation = Record.CreatedPlanFingerprint;
                _active = args[1];
                break;
            case "-delete":
                Assert.Equal(Original, _active);
                Assert.Equal(_created, args[1]);
                Assert.True(_exists);
                _exists = false;
                _deleted = true;
                break;
            default: throw new InvalidOperationException("Unexpected system command.");
        }
        return _timeout == command
            ? NativeSystem.ReadReceipt(0, Task.FromResult("partial"), Task.FromResult(""), TimeSpan.Zero)
            : new(0, "", "");
    }

    private OptimizationApplyResult Apply(Action? afterCapture = null) =>
        Assert.Single(NativeOptimizationEngine.ApplyAll(["power-ultimate"], null, id =>
        {
            var rows = BackupService.AppendCapture(_file, id, null);
            afterCapture?.Invoke();
            return rows;
        }, result => BackupService.CompleteCapture(_file, result)));

    [Fact]
    public void A_switch_with_a_lost_receipt_has_a_durable_identity_and_can_be_reviewed_and_restored_once()
    {
        _timeout = "-setactive";
        var apply = Apply();
        Assert.False(apply.Ok);
        Assert.True(apply.StateUncertain);
        Assert.Equal(FailureKind.Timeout, apply.Issue?.Cause);
        Assert.Equal(_created, _active);
        Assert.Equal(_fingerprint, _sealedBeforeActivation);
        Assert.Equal(_fingerprint, Record.CreatedPlanFingerprint);
        Assert.Equal("pending", Record.MutationState);
        _timeout = null;
        _writes.Clear();
        Assert.Throws<InvalidOperationException>(() => BackupService.EnsureNoPendingWrites(["power-ultimate"]));
        Assert.NotEmpty(BackupService.RestoreOperationBackup(_file, ["power-ultimate"]).Failures);
        var original = File.ReadAllBytes(_file);
        var review = BackupService.ReviewInterrupted();
        Assert.Equal(1, review.Count);
        Assert.Equal(original, File.ReadAllBytes(_file));
        Assert.Equal(1, BackupService.ConfirmInterruptedReview(review));
        Assert.Empty(_writes);
        Assert.Equal(original, File.ReadAllBytes(Directory.GetFiles(Path.Combine(_directory, "history"),
            Path.GetFileName(_file), SearchOption.AllDirectories).Single()));
        Assert.Empty(BackupService.RestoreOperationBackup(_file, ["power-ultimate"]).Failures);
        Assert.Equal(Original, _active);
        Assert.True(_deleted);
        Assert.True(File.Exists(_file + ".restored"));
        Assert.Equal(new[] { "-setactive", "-delete" }, _writes);
    }

    [Fact]
    public void A_plan_change_after_capture_prevents_even_the_duplicate_command()
    {
        var result = Apply(() => _active = Other);
        Assert.False(result.Ok);
        Assert.Equal(FailureKind.TargetChanged, result.Issue?.Cause);
        Assert.False(result.StateUncertain);
        Assert.Empty(_writes);
        Assert.Equal(Other, _active);
        Assert.True(Record.Restored);
    }

    private void LoseDeleteReceipt()
    {
        Assert.True(Apply().Ok);
        _timeout = "-delete";
        var result = BackupService.RestoreOperationBackup(_file, ["power-ultimate"]);
        Assert.Single(result.Failures);
        Assert.Empty(result.Restored);
        Assert.True(File.Exists(Journal));
        Assert.False(Record.Restored);
        Assert.Equal(Original, _active);
        Assert.True(_deleted);
        _writes.Clear();
        Assert.NotEmpty(BackupService.RestoreSystemBackups().Failures);
        Assert.Empty(_writes);
    }

    [Fact]
    public void A_journal_created_during_preflight_is_not_replaced_by_the_next_restore()
    {
        Assert.True(Apply().Ok);
        _writes.Clear();
        var original = File.ReadAllBytes(_file);
        var other = "{\"RecordIndex\":7}"u8.ToArray();
        NativePowerSettings.FingerprintOverride = _ =>
        {
            File.WriteAllBytes(Journal, other);
            return _fingerprint;
        };
        Assert.NotEmpty(BackupService.RestoreOperationBackup(_file, ["power-ultimate"]).Failures);
        Assert.Equal(other, File.ReadAllBytes(Journal));
        Assert.Equal(original, File.ReadAllBytes(_file));
        Assert.Empty(_writes);
        Assert.True(_exists);
    }

    [Fact]
    public void A_new_journal_arriving_during_confirmation_is_never_unlocked_or_overwritten()
    {
        LoseDeleteReceipt();
        var review = BackupService.ReviewInterrupted(PlanIds);
        var original = File.ReadAllBytes(_file);
        var newer = JsonNode.Parse(File.ReadAllBytes(Journal))!;
        newer["RecordIndex"] = 3;
        var bytes = System.Text.Encoding.UTF8.GetBytes(newer.ToJsonString());
        IReadOnlyList<Guid> WhileConfirming()
        {
            File.WriteAllBytes(Journal, bytes);
            return PlanIds();
        }
        Assert.Throws<InvalidOperationException>(() => BackupService.ConfirmInterruptedReview(review, WhileConfirming));
        Assert.Equal(bytes, File.ReadAllBytes(Journal));
        Assert.Equal(original, File.ReadAllBytes(_file));
        Assert.Empty(_writes);
    }

    [Fact]
    public void Confirming_a_matching_journal_retains_its_exact_original_bytes()
    {
        LoseDeleteReceipt();
        var bytes = System.Text.Encoding.UTF8.GetPreamble().Concat(File.ReadAllBytes(Journal)).ToArray();
        File.WriteAllBytes(Journal, bytes);
        var review = BackupService.ReviewInterrupted(PlanIds);
        Assert.Equal(1, BackupService.ConfirmInterruptedReview(review, PlanIds));
        var archived = Directory.GetFiles(Path.Combine(_directory, "history"), Path.GetFileName(Journal),
            SearchOption.AllDirectories).Single();
        Assert.Equal(bytes, File.ReadAllBytes(archived));
        Assert.False(File.Exists(Journal));
        Assert.Empty(_writes);
    }

    [Fact]
    public void Resolving_an_inflight_restore_does_not_enroll_an_unrelated_unverifiable_copy()
    {
        LoseDeleteReceipt();
        var unrelated = BackupService.Capture(["power-ultimate"], null);
        var doc = JsonNode.Parse(File.ReadAllBytes(unrelated))!;
        var row = doc["Records"]![0]!;
        row["MutationState"] = "uncertain";
        var created = row["CreatedPlanGuid"]!.GetValue<string>();
        doc["ImportedOriginId"] = Guid.NewGuid().ToString("N");
        File.WriteAllText(unrelated, doc.ToJsonString());
        var bytes = File.ReadAllBytes(unrelated);
        var probes = 0;
        NativePowerSettings.FingerprintOverride = plan =>
        {
            if (plan == _created) throw new Win32Exception(2);
            Assert.Equal(created, plan);
            probes++;
            return _fingerprint;
        };
        var review = BackupService.ReviewInterrupted(PlanIds);
        Assert.Equal(1, review.Count);
        Assert.DoesNotContain(Path.GetFileName(unrelated), review.Summary);
        Assert.Equal(1, BackupService.ConfirmInterruptedReview(review, PlanIds));
        Assert.True(Record.Restored);
        Assert.False(File.Exists(Journal));
        Assert.Equal(0, probes);
        Assert.Equal(bytes, File.ReadAllBytes(unrelated));
        Assert.Throws<BackupCompatibilityException>(() => BackupService.ReviewInterrupted());
        Assert.Empty(_writes);
    }

    [Fact]
    public void A_journal_replaced_while_persisting_progress_is_left_for_review()
    {
        Assert.True(Apply().Ok);
        byte[]? bytes = null;
        BackupService.RestoreProgressWriteOverride = (file, json) =>
        {
            File.WriteAllText(file, json);
            var newer = JsonNode.Parse(File.ReadAllBytes(Journal))!;
            newer["RecordIndex"] = 9;
            bytes = System.Text.Encoding.UTF8.GetBytes(newer.ToJsonString());
            File.WriteAllBytes(Journal, bytes);
        };
        var result = BackupService.RestoreOperationBackup(_file, ["power-ultimate"]);
        Assert.NotNull(bytes);
        Assert.NotEmpty(result.Failures);
        Assert.Equal(bytes, File.ReadAllBytes(Journal));
        Assert.True(Record.Restored);
        _writes.Clear();
        Assert.NotEmpty(BackupService.RestoreSystemBackups().Failures);
        Assert.Empty(_writes);
    }

    [Fact]
    public void A_completed_delete_with_a_lost_receipt_requires_confirmation_without_repeating_writes()
    {
        LoseDeleteReceipt();
        var evidence = File.ReadAllBytes(_file);
        var marker = File.ReadAllBytes(Journal);
        var review = BackupService.ReviewInterrupted(PlanIds);
        Assert.Equal(1, review.Count);
        Assert.Equal(marker, File.ReadAllBytes(Journal));
        Assert.Equal(evidence, File.ReadAllBytes(_file));
        Assert.Equal(1, BackupService.ConfirmInterruptedReview(review, PlanIds));
        Assert.False(File.Exists(Journal));
        Assert.True(Record.Restored);
        Assert.Equal(marker, File.ReadAllBytes(Directory.GetFiles(Path.Combine(_directory, "history"),
            ".restore-inflight.json", SearchOption.AllDirectories).Single()));
        var restore = BackupService.RestoreSystemBackups();
        Assert.Empty(restore.Failures);
        Assert.Empty(restore.Restored);
        Assert.Empty(_writes);
        Assert.True(File.Exists(_file + ".restored"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Interrupted_review_cannot_authorize_a_changed_plan_or_a_third_active_scheme(bool externalPlan)
    {
        Assert.True(Apply().Ok);
        _timeout = "-setactive";
        Assert.NotEmpty(BackupService.RestoreOperationBackup(_file, ["power-ultimate"]).Failures);
        _writes.Clear();
        var bytes = File.ReadAllBytes(_file);
        var marker = File.ReadAllBytes(Journal);
        if (externalPlan) _active = Other;
        else _fingerprint = new string('B', 64);
        Assert.Throws<BackupCompatibilityException>(() => BackupService.ReviewInterrupted());
        Assert.Equal(marker, File.ReadAllBytes(Journal));
        Assert.Equal(bytes, File.ReadAllBytes(_file));
        Assert.Empty(_writes);
    }

    [Fact]
    public void A_changed_backup_is_never_replaced_or_used_to_activate_the_copy()
    {
        string? changed = null;
        _onRename = () =>
        {
            changed = File.ReadAllText(_file) + "\n";
            File.WriteAllText(_file, changed);
        };
        var result = Apply();
        Assert.False(result.Ok);
        Assert.True(result.StateUncertain);
        Assert.Equal(new[] { "-duplicatescheme", "-changename" }, _writes);
        Assert.Equal(Original, _active);
        Assert.Equal(changed, File.ReadAllText(_file));
    }

    [Fact]
    public void An_external_switch_before_activation_is_not_overwritten()
    {
        _onRename = () => _active = Other;
        var result = Apply();
        Assert.False(result.Ok);
        Assert.True(result.StateUncertain);
        Assert.Equal(_fingerprint, Record.CreatedPlanFingerprint);
        Assert.Equal(new[] { "-duplicatescheme", "-changename" }, _writes);
        Assert.Equal(Other, _active);
        Assert.Throws<BackupCompatibilityException>(() => BackupService.ReviewInterrupted());
    }

    [Fact]
    public void An_uncreated_plan_can_be_retired_by_review_without_any_new_command()
    {
        _timeout = "-duplicatescheme";
        Assert.False(Apply().Ok);
        Assert.Equal(new[] { "-duplicatescheme" }, _writes);
        _exists = false; // No copy is present at the time of recovery.
        _writes.Clear();
        var review = BackupService.ReviewInterrupted(PlanIds);
        Assert.Equal(1, review.Count);
        Assert.False(Record.Restored);
        Assert.Equal(1, BackupService.ConfirmInterruptedReview(review, PlanIds));
        Assert.True(Record.Restored);
        Assert.Empty(_writes);
    }

    [Theory]
    [InlineData("still-listed")]
    [InlineData("empty")]
    [InlineData("wrong-active")]
    [InlineData("duplicate")]
    [InlineData("invalid")]
    public void An_incomplete_or_contradictory_inventory_never_clears_the_journal(string probe)
    {
        LoseDeleteReceipt();
        var original = File.ReadAllBytes(Journal);
        var id = Guid.Parse(Original);
        IReadOnlyList<Guid> Inventory() => probe switch
        {
            "still-listed" => [id, Guid.Parse(_created!)],
            "empty" => [],
            "wrong-active" => [Guid.Parse(Other)],
            "duplicate" => [id, id],
            "invalid" => [id, Guid.Empty],
            _ => throw new InvalidOperationException()
        };
        Assert.Throws<BackupCompatibilityException>(() => BackupService.ReviewInterrupted(Inventory));
        Assert.Equal(original, File.ReadAllBytes(Journal));
        Assert.False(Record.Restored);
        Assert.Empty(_writes);
    }

    [Fact]
    public void Access_denied_and_inventory_errors_are_not_mistaken_for_a_missing_plan()
    {
        LoseDeleteReceipt();
        var marker = File.ReadAllBytes(Journal);
        var error = Assert.Throws<Win32Exception>(() =>
            BackupService.ReviewInterrupted(() => throw new Win32Exception(5)));
        Assert.Equal(5, error.NativeErrorCode);
        NativePowerSettings.FingerprintOverride = _ => throw new Win32Exception(5);
        error = Assert.Throws<Win32Exception>(() => BackupService.ReviewInterrupted(PlanIds));
        Assert.Equal(5, error.NativeErrorCode);
        Assert.Equal(marker, File.ReadAllBytes(Journal));
        Assert.False(Record.Restored);
        Assert.Empty(_writes);
    }

    [Fact]
    public void A_plan_reappearing_between_review_and_confirmation_preserves_the_journal()
    {
        LoseDeleteReceipt();
        var marker = File.ReadAllBytes(Journal);
        var review = BackupService.ReviewInterrupted(PlanIds);
        _exists = true;
        Assert.Throws<InvalidOperationException>(() => BackupService.ConfirmInterruptedReview(review, PlanIds));
        Assert.Equal(marker, File.ReadAllBytes(Journal));
        Assert.False(Record.Restored);
        Assert.Empty(_writes);
    }

    [Fact]
    public void Completion_must_be_durable_before_a_deleted_plans_journal_is_removed()
    {
        LoseDeleteReceipt();
        var marker = File.ReadAllBytes(Journal);
        var review = BackupService.ReviewInterrupted(PlanIds);
        BackupService.RestoreProgressWriteOverride = (_, _) => throw new IOException("storage unavailable");
        Assert.Throws<IOException>(() => BackupService.ConfirmInterruptedReview(review, PlanIds));
        Assert.Equal(marker, File.ReadAllBytes(Journal));
        Assert.False(Record.Restored);
        BackupService.RestoreProgressWriteOverride = null;
        Assert.Equal(1, BackupService.ConfirmInterruptedReview(review, PlanIds));
        Assert.True(Record.Restored);
        Assert.False(File.Exists(Journal));
        Assert.Empty(_writes);
    }

    [Theory]
    [InlineData(Original)]
    [InlineData(Other)]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    public void The_old_plan_or_a_built_in_scheme_cannot_become_a_deletion_target(string id)
    {
        Assert.True(Apply().Ok);
        var row = Record;
        row.CreatedPlanGuid = id;
        row.PostActiveGuid = id;
        Assert.Throws<InvalidOperationException>(() => BackupService.ValidateRecord(row));
    }

    [Fact]
    public void Reviewing_a_lost_switch_back_preserves_the_original_receipt_and_retry_only_deletes_the_copy()
    {
        Assert.True(Apply().Ok);
        _timeout = "-setactive";
        Assert.Single(BackupService.RestoreOperationBackup(_file, ["power-ultimate"]).Failures);
        Assert.Equal(Original, _active);
        Assert.True(_exists);
        var receipt = File.ReadAllBytes(_file);
        _writes.Clear();
        var review = BackupService.ReviewInterrupted();
        Assert.Equal(1, review.Count);
        Assert.Equal(1, BackupService.ConfirmInterruptedReview(review));
        Assert.False(File.Exists(Journal));
        Assert.Equal(receipt, File.ReadAllBytes(_file));
        Assert.Empty(_writes);
        Assert.Empty(BackupService.RestoreOperationBackup(_file, ["power-ultimate"]).Failures);
        Assert.Equal(new[] { "-delete" }, _writes);
        Assert.False(_exists);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Restore_rechecks_the_active_plan_after_fingerprinting_before_each_write(bool beforeDelete)
    {
        Assert.True(Apply().Ok);
        _writes.Clear();
        NativePowerSettings.FingerprintOverride = _ =>
        {
            if (File.Exists(Journal) == beforeDelete) _active = Other;
            return _fingerprint;
        };
        Assert.NotEmpty(BackupService.RestoreOperationBackup(_file, ["power-ultimate"]).Failures);
        Assert.Equal(Other, _active);
        Assert.True(_exists);
        Assert.False(Record.Restored);
        if (beforeDelete) Assert.Equal(new[] { "-setactive" }, _writes);
        else Assert.Empty(_writes);
    }

    [Fact]
    public void An_external_switch_after_journaling_but_before_dispatch_preserves_the_copy_without_locking_other_restores()
    {
        Assert.True(Apply().Ok);
        _writes.Clear();
        NativeSystem.RunOverride = (name, args) =>
        {
            if (File.Exists(Journal) && args[0] == "-getactivescheme") _active = Other;
            return Simulate(name, args);
        };
        Assert.NotEmpty(BackupService.RestoreOperationBackup(_file, ["power-ultimate"]).Failures);
        Assert.Equal(Other, _active);
        Assert.True(_exists);
        Assert.Empty(_writes);
        Assert.False(Record.Restored);
        Assert.False(File.Exists(Journal));
    }

    [Fact]
    public void Legacy_uncertain_receipts_from_a_different_origin_cannot_claim_a_local_plan()
    {
        Assert.True(Apply().Ok);
        var document = JsonNode.Parse(File.ReadAllText(_file))!;
        document["ImportedOriginId"] = Guid.NewGuid().ToString("N");
        var row = document["Records"]![0]!;
        row["MutationState"] = "uncertain";
        row["CreatedPlanFingerprint"] = null;
        File.WriteAllText(_file, document.ToJsonString());
        _writes.Clear();
        Assert.Throws<BackupCompatibilityException>(() => BackupService.ReviewInterrupted());
        Assert.Null(Record.CreatedPlanFingerprint);
        Assert.Empty(_writes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Unsealed_import_allows_unrelated_review_then_separate_archive_without_adoption(bool sameFile)
    {
        Assert.True(Apply().Ok);
        _active = Original;
        _writes.Clear();
        var previous = RegistryHelper.SnapshotOverride;
        try
        {
            var value = 1;
            RegistryHelper.SnapshotOverride = (_, _, _) => new(true, value, Microsoft.Win32.RegistryValueKind.DWord);
            var other = sameFile ? _file : BackupService.Capture([], null);
            BackupService.AppendCapture(other, "transparency-off", null);
            value = 0;
            var document = JsonNode.Parse(File.ReadAllText(_file))!;
            document["ImportedOriginId"] = Guid.NewGuid().ToString("N");
            var row = document["Records"]![0]!;
            row["MutationState"] = "uncertain";
            row["CreatedPlanFingerprint"] = null;
            File.WriteAllText(_file, document.ToJsonString());

            var ordinary = BackupService.ReviewInterrupted(offerArchive: true);
            Assert.False(ordinary.ArchiveOnly);
            Assert.Equal(1, BackupService.ConfirmInterruptedReview(ordinary));
            BackupService.EnsureNoPendingWrites(["transparency-off"]);
            Assert.Throws<InvalidOperationException>(() => BackupService.EnsureNoPendingWrites(["cpu-epp-ac"]));
            Assert.Null(BackupService.ReadRecords(_file)[0].CreatedPlanFingerprint);

            var archive = BackupService.ReviewInterrupted(offerArchive: true);
            Assert.True(archive.ArchiveOnly);
            File.AppendAllText(_file, " ");
            Assert.Throws<InvalidOperationException>(() => BackupService.ConfirmInterruptedReview(archive));
            var before = File.ReadAllBytes(_file);
            archive = BackupService.ReviewInterrupted(offerArchive: true);
            Assert.Equal(1, BackupService.ConfirmInterruptedReview(archive));
            Assert.Contains(Directory.EnumerateFiles(Path.Combine(_directory, "history"), Path.GetFileName(_file),
                SearchOption.AllDirectories), path => File.ReadAllBytes(path).SequenceEqual(before));
            Assert.Equal("transparency-off", Assert.Single(BackupService.ReadRecords(other)).Id);
            Assert.DoesNotContain(BackupService.ReadRecords(_file), r => r.Kind == "power-plan");
            BackupService.EnsureNoPendingWrites(["cpu-epp-ac", "power-ultimate"]);
            Assert.True(_exists);
            Assert.Empty(_writes);
        }
        finally { RegistryHelper.SnapshotOverride = previous; }
    }

    [Fact]
    public void Older_local_uncertain_receipt_without_a_fingerprint_still_needs_explicit_review()
    {
        Assert.True(Apply().Ok);
        var json = JsonNode.Parse(File.ReadAllText(_file))!;
        var row = json["Records"]![0]!;
        row["MutationState"] = "uncertain";
        row["CreatedPlanFingerprint"] = null;
        File.WriteAllText(_file, json.ToJsonString());
        _writes.Clear();
        Assert.NotEmpty(BackupService.RestoreOperationBackup(_file, ["power-ultimate"]).Failures);
        var review = BackupService.ReviewInterrupted();
        Assert.Equal(1, review.Count);
        Assert.Null(Record.CreatedPlanFingerprint);
        Assert.Equal(1, BackupService.ConfirmInterruptedReview(review));
        Assert.Equal(_fingerprint, Record.CreatedPlanFingerprint);
        Assert.Empty(_writes);
        _fingerprint = new string('B', 64);
        Assert.NotEmpty(BackupService.RestoreOperationBackup(_file, ["power-ultimate"]).Failures);
        Assert.Empty(_writes);
    }
}
