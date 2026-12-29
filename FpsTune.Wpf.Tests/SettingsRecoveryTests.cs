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
