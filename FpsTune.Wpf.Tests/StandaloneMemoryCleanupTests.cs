using System.Text.Json;
using FpsTune.Wpf.Services;
using Xunit;

namespace FpsTune.Wpf.Tests;

[Collection("BackupService serial")]
public sealed class StandaloneMemoryCleanupTests
{
    private const ulong OneGb = 1UL << 30;

    [Theory]
    [InlineData(true, "Str.MemoryQuickCleanDone")]
    [InlineData(false, "Str.MemoryQuickCleanWorkingSetOnly")]
    public void Discovers_and_trims_background_apps_with_standby_cleanup_only_as_admin(bool admin, string messageKey)
    {
        var memory = new MemoryApi();
        var background = new ProcessApi([new(10, 1, "browser", "browser.exe", 100)]);
        var stages = new List<MemoryCleanupProgress>();
        var service = new MemoryCleanupService(memory, () => false, () => admin);

        var result = service.RunStandaloneQuickClean(new(background, () => false, () => 99), new InlineProgress(stages.Add));

        Assert.True(result.Ok);
        Assert.Equal(admin, result.CleanedStandby);
        Assert.Equal(1, result.TrimmedProcesses);
        Assert.Equal(12 * OneGb, result.BeforeAvailableBytes);
        Assert.Equal(13 * OneGb, result.AfterAvailableBytes);
        Assert.Equal(Str.T(messageKey, "12.00 GB", "13.00 GB"), result.Message);
        Assert.Equal(1, background.Reads);
        Assert.Equal(10, Assert.Single(background.Trimmed));
        Assert.Equal(admin ? new[] { true } : Array.Empty<bool>(), memory.Purges);
        Assert.Equal(admin, stages.Any(stage => stage.Stage == "standby"));
        Assert.Equal("measurement", stages.Last().Stage);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void An_empty_background_list_or_sub_display_precision_change_can_complete(bool admin)
    {
        const ulong available = 512UL << 20;
        var memory = new MemoryApi(available, available + 64);
        var background = new ProcessApi([]);
        var service = new MemoryCleanupService(memory, () => false, () => admin);

        var result = service.RunStandaloneQuickClean(new(background, () => false));

        Assert.True(result.Ok);
        Assert.Equal(admin, result.CleanedStandby);
        Assert.Equal(0, result.TrimmedProcesses);
        Assert.Equal(Str.T(admin ? "Str.MemoryQuickCleanNoChange" : "Str.MemoryQuickCleanNothingToDo", "512 MB"), result.Message);
        Assert.Equal(available + 64, result.AfterAvailableBytes);
        Assert.Empty(background.Trimmed);
    }

    [Fact]
    public void Cancellation_keeps_completed_trims_and_skips_the_remaining_steps()
    {
        using var cancellation = new CancellationTokenSource();
        var memory = new MemoryApi();
        var background = new ProcessApi([new(10, 1, "browser", "browser.exe", 100), new(11, 1, "editor", "editor.exe", 100)]);
        var service = new MemoryCleanupService(memory, () => false, () => true);
        var progress = new InlineProgress(p => { if (p.Stage == "apps" && p.Completed == 1) cancellation.Cancel(); });

        var result = service.RunStandaloneQuickClean(new(background, () => false, () => 99), progress, cancellation.Token);

        Assert.False(result.Ok);
        Assert.False(result.CleanedStandby);
        Assert.Equal(1, result.TrimmedProcesses);
        Assert.Empty(memory.Purges);
        Assert.Equal(10, Assert.Single(background.Trimmed));
    }

    [Fact]
    public void Quick_cleanup_rechecks_foreground_and_leaves_streaming_apps_alone()
    {
        var processes = new ProcessApi([
            new(10, 1, "browser", "browser.exe", 100),
            new(11, 1, "game", "unknown-game.exe", 100),
            new(12, 1, "studio", "obs64.exe", 100)
        ]);
        var service = new MemoryCleanupService(new MemoryApi(), () => false, () => false);
        var activePid = 99;
        var progress = new InlineProgress(p => { if (p.Stage == "apps" && p.Completed == 1) activePid = 11; });
        var result = service.RunStandaloneQuickClean(new(processes, () => false, () => activePid), progress);
        Assert.True(result.Ok);
        Assert.Equal(10, Assert.Single(processes.Trimmed));
        var skipped = new ProcessApi([new(11, 1, "game", "unknown-game.exe", 100)]);
        Assert.Equal(0, service.RunStandaloneQuickClean(new(skipped, () => false, () => 0)).TrimmedProcesses);
        Assert.Empty(skipped.Trimmed);
    }

    [Fact]
    public void A_failed_standby_purge_retains_completed_working_set_trims_and_readings()
    {
        var memory = new MemoryApi { FailPurge = true };
        var background = new ProcessApi([new(10, 1, "browser", "browser.exe", 100)]);
        var service = new MemoryCleanupService(memory, () => false, () => true);

        var result = service.RunStandaloneQuickClean(new(background, () => false, () => 99));

        Assert.False(result.Ok);
        Assert.False(result.CleanedStandby);
        Assert.Equal(1, result.TrimmedProcesses);
        Assert.Equal(12 * OneGb, result.BeforeAvailableBytes);
        Assert.Equal(13 * OneGb, result.AfterAvailableBytes);
        Assert.Equal(Str.T("Str.MemoryFailed", "purge failed"), result.Message);
    }

    [Fact]
    public void Tour_version_and_dismissed_tips_round_trip_through_settings_json()
    {
        var original = new AppSettings { TourSeenVersion = "0.9.0", DismissedPageTips = ["filters", "tools"] };
        var restored = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(original));
        Assert.NotNull(restored);
        Assert.Equal(original.TourSeenVersion, restored.TourSeenVersion);
        Assert.Equal(original.DismissedPageTips, restored.DismissedPageTips);

        var legacy = JsonSerializer.Deserialize<AppSettings>("""{"ThemeMode":"dark"}""");
        Assert.NotNull(legacy);
        Assert.Empty(legacy.TourSeenVersion);
        Assert.Empty(legacy.DismissedPageTips);
    }

    private sealed class MemoryApi(ulong before = 12 * OneGb, ulong after = 13 * OneGb) : IMemoryCleanupApi
    {
        private int _reads;
        internal List<bool> Purges { get; } = [];
        internal bool FailPurge { get; init; }
        public MemorySnapshot Read() => new(16 * OneGb, _reads++ == 0 ? before : after, null);
        public void PurgeStandby(bool allPriorities)
        {
            Purges.Add(allPriorities);
            if (FailPurge) throw new InvalidOperationException("purge failed");
        }
    }

    private sealed class ProcessApi(IReadOnlyList<MemoryProcessTarget> targets) : IBackgroundMemoryApi
    {
        internal int Reads { get; private set; }
        internal List<int> Trimmed { get; } = [];
        public IReadOnlyList<MemoryProcessTarget> Read()
        {
            Reads++;
            return targets;
        }
        public MemoryProcessResult Trim(MemoryProcessTarget target)
        {
            Trimmed.Add(target.Pid);
            return new(target.Name, target.WorkingSet, target.WorkingSet / 2, null);
        }
    }

    private sealed class InlineProgress(Action<MemoryCleanupProgress> report) : IProgress<MemoryCleanupProgress>
    {
        public void Report(MemoryCleanupProgress value) => report(value);
    }
}
