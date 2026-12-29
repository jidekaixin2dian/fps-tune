using FpsTune.Wpf.Core;
using FpsTune.Wpf.Services;
using Xunit;

namespace FpsTune.Wpf.Tests;

[Collection("BackupService serial")]
public sealed class SettingsRecoveryTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("fpstune-settings-");
    private readonly string? _previous = UserDataPaths.RootOverride;
    private string FilePath => Path.Combine(_root.FullName, "settings.json");

    public SettingsRecoveryTests() => UserDataPaths.RootOverride = _root.FullName;

    public void Dispose()
    {
        UserDataPaths.RootOverride = _previous;
        SettingsService.Load(readOnly: true);
        _root.Delete(true);
    }

    [Theory]
    [InlineData("{broken")]
    [InlineData("null")]
    public void A_saved_repair_restores_input_estimates_without_erasing_the_startup_warning(string damaged)
    {
        File.WriteAllText(FilePath, damaged);
        SettingsService.Load();
        Assert.True(SettingsService.SettingsFileCorrupt);
        Assert.NotNull(SettingsService.LoadWarning);
        Assert.Equal(default, BudgetInput.Current);
        var settings = SettingsService.Current;
        settings.MousePollingRate = 500;
        settings.MouseQueueDepth = 120;
        Assert.Equal(SettingsSaveDisposition.Saved, SettingsService.Save(settings));
        Assert.Equal(new BudgetInput(500, 120), BudgetInput.Current);
        Assert.True(SettingsService.SettingsFileCorrupt);
        Assert.NotNull(SettingsService.LoadWarning);
        Assert.Equal(damaged, File.ReadAllText(FilePath + ".corrupt"));
        SettingsService.Load();
        Assert.Null(SettingsService.LoadWarning);
        Assert.Equal(new BudgetInput(500, 120), BudgetInput.Current);
    }

    [Fact]
    public void Distinct_corrupt_revisions_survive_repeated_reads_and_a_repair()
    {
        File.WriteAllText(FilePath + ".corrupt", "original evidence");
        File.WriteAllText(FilePath, "{second");
        SettingsService.Load();
        SettingsService.Load();
        Assert.Equal(SettingsSaveDisposition.Saved, SettingsService.Save(SettingsService.Current));
        Assert.Equal("original evidence", File.ReadAllText(FilePath + ".corrupt"));
        Assert.Equal(new[] { "{second", "original evidence" }, _root.GetFiles("*.corrupt")
            .Select(file => File.ReadAllText(file.FullName)).OrderByDescending(text => text, StringComparer.Ordinal));
    }

    [Fact]
    public void A_failed_archive_cannot_authorize_writing_fallback_settings_over_the_source()
    {
        Directory.CreateDirectory(FilePath + ".corrupt");
        File.WriteAllText(FilePath, "{only copy");
        SettingsService.Load();
        Assert.Equal(SettingsSaveDisposition.MemoryOnly, SettingsService.Save(SettingsService.Current));
        Assert.Equal("{only copy", File.ReadAllText(FilePath));
        Assert.Equal(default, BudgetInput.Current);
    }

    [Fact]
    public void A_repaired_file_is_rechecked_before_replacing_a_corrupt_revision()
    {
        File.WriteAllText(FilePath, "{original");
        SettingsService.Load();
        const string repaired = """{"MousePollingRate":250,"MouseQueueDepth":128}""";
        File.WriteAllText(FilePath, repaired);
        Assert.Equal(SettingsSaveDisposition.MemoryOnly, SettingsService.Save(SettingsService.Current));
        Assert.Equal(repaired, File.ReadAllText(FilePath));
        Assert.Equal("{original", File.ReadAllText(FilePath + ".corrupt"));
        SettingsService.Load();
        Assert.Equal(new BudgetInput(250, 128), BudgetInput.Current);
    }

    [Fact]
    public void Archival_preserves_the_original_bytes_even_if_a_repair_arrived_during_parsing()
    {
        const string repaired = """{"MouseQueueDepth":120}""";
        File.WriteAllText(FilePath, repaired);
        byte[] loaded = [0xEF, 0xBB, 0xBF, 0x7B, 0x21];
        var repair = SettingsRepair.Preserve(FilePath, loaded)!;
        Assert.Equal(loaded, File.ReadAllBytes(repair.ArchivePath));
        Assert.False(repair.TryWrite(FilePath, "{}"));
        Assert.Equal(repaired, File.ReadAllText(FilePath));
        Assert.Empty(_root.GetFiles("*.tmp"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Concurrent_versions_at_the_OS_replace_boundary_survive_repair(bool thirdWriter)
    {
        File.WriteAllText(FilePath, "{original");
        var repair = SettingsRepair.Preserve(FilePath, File.ReadAllBytes(FilePath))!;
        const string concurrent = """{"MousePollingRate":500}""";
        const string latest = """{"MousePollingRate":2000}""";
        bool Attempt() => repair.TryWrite(FilePath, "{}", (staged, target, backup) =>
        {
            Assert.Equal("{}", File.ReadAllText(staged));
            File.WriteAllText(target, concurrent);
            File.Replace(staged, target, backup);
            if (thirdWriter) File.WriteAllText(target, latest);
        });
        if (thirdWriter)
        {
            Assert.Throws<IOException>(() => Attempt());
            Assert.Equal(latest, File.ReadAllText(FilePath));
            Assert.Equal(concurrent, File.ReadAllText(Assert.Single(_root.GetFiles("*.conflict")).FullName));
        }
        else
        {
            Assert.False(Attempt());
            Assert.Equal(concurrent, File.ReadAllText(FilePath));
            Assert.Empty(_root.GetFiles("*.conflict"));
        }
        Assert.Equal("{original", File.ReadAllText(repair.ArchivePath));
        Assert.Empty(_root.GetFiles("*.tmp"));
    }

    [Fact]
    public void Legacy_BOM_settings_load_without_migration_or_a_recovery_flag()
    {
        File.WriteAllText(FilePath, """{"MousePollingRate":500,"MouseQueueDepth":120}""", System.Text.Encoding.Unicode);
        var original = File.ReadAllBytes(FilePath);
        SettingsService.Load();
        Assert.Null(SettingsService.LoadWarning);
        Assert.Equal(new BudgetInput(500, 120), BudgetInput.Current);
        Assert.Equal(original, File.ReadAllBytes(FilePath));
        NativeOptimizationEngine.EnsureInputQueueSettings(InputQueueWriter.ItemIds);
        Assert.Equal(SettingsSaveDisposition.Saved, SettingsService.Save(SettingsService.Current));
        Assert.DoesNotContain("InputQueueNeedsConfirmation", File.ReadAllText(FilePath));
        Assert.DoesNotContain("PollingRateConfirmedDuringRecovery", File.ReadAllText(FilePath));
        Assert.Empty(_root.GetFiles("*.corrupt"));
    }

    [Fact]
    public void Replaced_settings_and_a_replaced_archive_are_not_the_revision_read_at_startup()
    {
        File.WriteAllText(FilePath, "{original");
        SettingsService.Load();
        const string other = """{"MousePollingRate":500,"MouseQueueDepth":120}""";
        File.WriteAllText(FilePath, other);
        File.WriteAllText(FilePath + ".corrupt", other);
        Assert.Equal(SettingsSaveDisposition.MemoryOnly, SettingsService.Save(SettingsService.Current));
        Assert.Equal(other, File.ReadAllText(FilePath));
    }

    [Theory]
    [InlineData("keyboard-latency")]
    [InlineData("mouse-latency")]
    public async Task Queue_selection_is_rejected_at_both_engine_entries_before_any_backup(string id)
    {
        File.WriteAllText(FilePath, "{unreadable");
        SettingsService.Load();
        var admin = AdminHelper.IsAdministratorOverride;
        var backups = BackupService.BackupDirOverride;
        var backupDir = _root.CreateSubdirectory("backup").FullName;
        var attempted = false;
        try
        {
            AdminHelper.IsAdministratorOverride = () => true;
            BackupService.BackupDirOverride = backupDir;
            NativeOptimizationEngine.EnsureInputQueueSettings(["keyboard-speed"]);
            Assert.Throws<InvalidDataException>(() => NativeOptimizationEngine.ApplyAll([id], null,
                beforeApply: _ => { attempted = true; throw new InvalidOperationException("unexpected capture"); }));
            await Assert.ThrowsAsync<InvalidDataException>(() => NativeOptimizationEngine.ApplyItemsWithReceiptAsync(
                OptimizationCatalog.ResolvePreset("competitive"), null,
                beforeWrite: _ => { attempted = true; throw new InvalidOperationException("unexpected write"); }));
            Assert.False(attempted);
            Assert.Empty(Directory.GetFiles(backupDir, "*", SearchOption.AllDirectories));
        }
        finally
        {
            AdminHelper.IsAdministratorOverride = admin;
            BackupService.BackupDirOverride = backups;
        }
    }

    [Fact]
    public void Missing_input_defaults_never_become_trusted_by_saving_an_unrelated_preference()
    {
        File.WriteAllText(FilePath, "{lost inputs");
        SettingsService.Load();
        SettingsService.Current.ThemeMode = "light";
        Assert.Equal(SettingsSaveDisposition.Saved, SettingsService.Save(SettingsService.Current));
        Assert.Equal(default, BudgetInput.Current);
        Assert.Throws<InvalidDataException>(() =>
            NativeOptimizationEngine.EnsureInputQueueSettings(["mouse-latency"]));
    }

    [Theory]
    [InlineData(500)]
    [InlineData(1000)]
    public void A_measured_polling_rate_can_be_confirmed_independently_of_lost_driver_depths(int rate)
    {
        File.WriteAllText(FilePath, "{lost inputs");
        SettingsService.Load();
        Assert.Equal(SettingsSaveDisposition.Saved, InputQueueWriter.RememberMeasuredRate(rate));
        Assert.Equal(new BudgetInput(rate, null), BudgetInput.Current);
        SettingsService.Load();
        Assert.Equal(new BudgetInput(rate, null), BudgetInput.Current);
        Assert.Throws<InvalidDataException>(() =>
            NativeOptimizationEngine.EnsureInputQueueSettings(["mouse-latency"]));
        Assert.Throws<InvalidDataException>(() =>
            NativeOptimizationEngine.EnsureInputQueueSettings(["keyboard-latency"]));
        Assert.Equal("{lost inputs", File.ReadAllText(FilePath + ".corrupt"));
        Assert.Throws<ArgumentOutOfRangeException>(() => InputQueueWriter.RememberMeasuredRate(-1));
        Assert.Equal(new BudgetInput(rate, null), BudgetInput.Current);
    }

    [Fact]
    public void Accepting_a_measurement_rolls_back_both_values_when_persistence_throws()
    {
        File.WriteAllText(FilePath, "{lost inputs");
        SettingsService.Load();
        var settings = SettingsService.Current;
        Assert.Equal(SettingsSaveDisposition.Saved, SettingsService.Save(settings));
        var saved = FilePath + ".saved";
        File.Move(FilePath, saved);
        Directory.CreateDirectory(FilePath);
        var error = Record.Exception(() => InputQueueWriter.RememberMeasuredRate(500));
        Assert.True(error is IOException or UnauthorizedAccessException);
        Assert.Equal(1000, settings.MousePollingRate);
        Assert.False(settings.PollingRateConfirmedDuringRecovery);
        Assert.True(settings.InputQueueNeedsConfirmation);
        Assert.Equal(default, BudgetInput.Current);
        Assert.Throws<InvalidDataException>(() => NativeOptimizationEngine.EnsureInputQueueSettings(InputQueueWriter.ItemIds));
        Assert.Equal("{lost inputs", File.ReadAllText(FilePath + ".corrupt"));
        Assert.True(File.Exists(saved));
        Assert.Empty(_root.GetFiles("*.tmp"));
    }

    [Fact]
    public async Task Saving_an_unrelated_preference_cannot_authorize_queue_defaults_after_corruption()
    {
        File.WriteAllText(FilePath, "{lost inputs");
        SettingsService.Load();
        SettingsService.Current.TourSeenVersion = "2.0.0";
        Assert.Equal(SettingsSaveDisposition.Saved, SettingsService.Save(SettingsService.Current));
        SettingsService.Load();
        Assert.Equal("2.0.0", SettingsService.Current.TourSeenVersion);
        Assert.Equal(default, BudgetInput.Current);
        Assert.Throws<InvalidDataException>(() => NativeOptimizationEngine.ApplyAll(["mouse-latency"], null,
            beforeApply: _ => throw new InvalidOperationException("unexpected capture")));
        Assert.Equal(SettingsSaveDisposition.Saved, InputQueueWriter.RememberMeasuredRate(1000));
        Assert.Equal(new BudgetInput(1000, null), BudgetInput.Current);
        Assert.Throws<InvalidDataException>(() => NativeOptimizationEngine.EnsureInputQueueSettings(InputQueueWriter.ItemIds));
        var original = InputQueueWriter.WriteOverride;
        var calls = 0;
        try
        {
            InputQueueWriter.WriteOverride = (_, _) =>
            {
                calls++;
                return Task.FromResult<IReadOnlyList<OptimizationApplyResult>>([]);
            };
            await InputQueueWriter.WriteAsync(104, 104, 1000);
            SettingsService.Load();
            Assert.Equal(1, calls);
            Assert.Equal(new BudgetInput(1000, 104), BudgetInput.Current);
            Assert.DoesNotContain("PollingRateConfirmedDuringRecovery", File.ReadAllText(FilePath));
            Assert.DoesNotContain("InputQueueNeedsConfirmation", File.ReadAllText(FilePath));
            NativeOptimizationEngine.EnsureInputQueueSettings(InputQueueWriter.ItemIds);
            Assert.Equal("{lost inputs", File.ReadAllText(FilePath + ".corrupt"));
        }
        finally { InputQueueWriter.WriteOverride = original; }
    }

    [Fact]
    public void Read_only_inspection_preserves_every_byte_and_never_creates_an_archive()
    {
        File.WriteAllText(FilePath, "{fixture");
        SettingsService.Load(readOnly: true);
        Assert.NotNull(SettingsService.LoadWarning);
        Assert.Equal(default, BudgetInput.Current);
        Assert.Equal("{fixture", File.ReadAllText(FilePath));
        Assert.Equal(FilePath, Assert.Single(_root.GetFiles()).FullName);
    }

    [Fact]
    public void A_directory_in_place_of_settings_is_unreadable_and_never_treated_as_a_new_profile()
    {
        Directory.CreateDirectory(FilePath);
        SettingsService.Load();
        Assert.True(SettingsService.SettingsFileUnreadable);
        Assert.NotNull(SettingsService.LoadWarning);
        Assert.Equal(SettingsSaveDisposition.MemoryOnly, SettingsService.Save(SettingsService.Current));
        Assert.Equal(default, BudgetInput.Current);
        Assert.True(Directory.Exists(FilePath));
    }

    [Fact]
    public async Task The_queue_writer_cannot_call_the_engine_if_settings_are_only_in_memory()
    {
        File.WriteAllText(FilePath, """{"MouseQueueDepth":160}""");
        using (File.Open(FilePath, FileMode.Open, FileAccess.Read, FileShare.None))
            SettingsService.Load();
        Assert.True(SettingsService.SettingsFileUnreadable);
        var settings = SettingsService.Current;
        var previous = (settings.KeyboardQueueDepth, settings.MouseQueueDepth, settings.MousePollingRate);
        var original = InputQueueWriter.WriteOverride;
        var called = false;
        try
        {
            InputQueueWriter.WriteOverride = (_, _) =>
            {
                called = true;
                return Task.FromResult<IReadOnlyList<OptimizationApplyResult>>([]);
            };
            await Assert.ThrowsAsync<InvalidDataException>(() => InputQueueWriter.WriteAsync(200, 120, 500));
            Assert.False(called);
            Assert.Equal(previous, (settings.KeyboardQueueDepth, settings.MouseQueueDepth, settings.MousePollingRate));
            Assert.Equal("""{"MouseQueueDepth":160}""", File.ReadAllText(FilePath));
            Assert.Empty(_root.GetFiles("*.corrupt"));
        }
        finally { InputQueueWriter.WriteOverride = original; }
    }
}
