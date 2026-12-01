using FpsTune.Wpf.Services;
using Xunit;

namespace FpsTune.Wpf.Tests;

[Collection("BackupService serial")]
public sealed class PreparationMemoryIntegrationTests
{
    [Fact]
    public async Task Full_preparation_reuses_working_sets_and_all_standby_but_legacy_plans_do_not_expand()
    {
        var memory = new MemoryCleanupTests.FakeMemory(); var apps = new Apps();
        var service = new GamePreparationService(new(memory, () => false, () => true), new(apps));
        var progress = new List<string>();
        var step = Assert.Single(await service.RunAsync(new() { Configured = true, FullMemoryCleanup = true },
            memoryProgress: new ProgressSink(p => progress.Add(p.Stage))));
        Assert.True(step.Succeeded, step.Detail); Assert.Equal(1, apps.Reads); Assert.Equal(2, apps.Trimmed);
        Assert.True(memory.AllPriorities); Assert.Equal(1, memory.Purges);
        Assert.Contains("discovery", progress); Assert.Contains("apps", progress); Assert.Contains("standby", progress); Assert.Contains("measurement", progress);
        var legacy = System.Text.Json.JsonSerializer.Deserialize<GamePreparationOptions>("{\"Configured\":true,\"AllStandby\":false}")!;
        Assert.False(legacy.FullMemoryCleanup);
        Assert.False(legacy.CleanMemoryOnPressure);
        Assert.True(Assert.Single(await service.RunAsync(legacy)).Succeeded);
        Assert.Equal(1, apps.Reads); Assert.Equal(2, apps.Trimmed); Assert.False(memory.AllPriorities); Assert.False(GamePreparationService.IsRunning);
    }
    [Fact]
    public async Task Owned_cleanup_remains_exclusive_and_stop_preserves_completed_work_without_purging()
    {
        using var entered = new ManualResetEventSlim(); using var release = new ManualResetEventSlim(); using var stop = new CancellationTokenSource();
        var memory = new MemoryCleanupTests.FakeMemory(); var apps = new Apps { OnTrim = () => { entered.Set(); Assert.True(release.Wait(TimeSpan.FromSeconds(5))); } };
        var service = new GamePreparationService(new(memory, () => false, () => true), new(apps));
        var run = service.RunAsync(new() { FullMemoryCleanup = true }, cancellation: stop.Token);
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(3))); Assert.True(GamePreparationService.BlocksMemoryCleanup);
            Assert.Throws<TimeoutException>(() => new MemoryCleanupService(memory, () => false, () => true)
                .Run(MemoryCleanupMode.Full, [], new(apps)));
            stop.Cancel();
        }
        finally { release.Set(); }
        var result = Assert.Single(await run); Assert.False(result.Succeeded); Assert.Equal(1, apps.Trimmed); Assert.Equal(0, memory.Purges);
        Assert.False(GamePreparationService.IsRunning); Assert.False(GamePreparationService.BlocksMemoryCleanup);
        Assert.True(Assert.Single(await service.RunAsync(new())).Succeeded); Assert.Equal(1, memory.Purges);
    }
    [Fact]
    public async Task Full_cleanup_reports_per_target_failure_and_does_not_write_after_failed_measurement_or_discovery()
    {
        var memory = new MemoryCleanupTests.FakeMemory(); var apps = new Apps { FailOne = true };
        var service = new GamePreparationService(new(memory, () => false, () => true), new(apps));
        var partial = Assert.Single(await service.RunAsync(new() { FullMemoryCleanup = true }));
        Assert.False(partial.Succeeded); Assert.Contains("protected fixture", partial.Error); Assert.Equal(1, memory.Purges);
        memory = new() { FailRead = 1 }; apps = new();
        service = new(new(memory, () => false, () => true), new(apps));
        Assert.False(Assert.Single(await service.RunAsync(new() { FullMemoryCleanup = true })).Succeeded);
        Assert.Equal(0, memory.Purges); Assert.Equal(0, apps.Trimmed);
        apps.ThrowRead = true; memory = new(); service = new(new(memory, () => false, () => true), new(apps));
        Assert.False(Assert.Single(await service.RunAsync(new() { FullMemoryCleanup = true })).Succeeded);
        Assert.Equal(0, memory.Reads); Assert.Equal(0, memory.Purges);
    }

    private const string Game = @"C:\Games\DeltaForceClient-Win64-Shipping.exe";
    private static readonly GamePreparationOptions PressurePlan = new() { Configured = true, CleanMemoryOnPressure = true };

    [Theory]
    [InlineData(512, 128, true)]
    [InlineData(1024, 128, false)]
    [InlineData(512, 127, false)]
    [InlineData(512, null, false)]
    public async Task Pressure_cleanup_uses_current_available_memory_and_only_purges_low_priority(int available, int? standby, bool expectedPurge)
    {
        var memory = new PressureMemory(available, standby);
        var service = new GamePreparationService(new(memory, () => false, () => true), observeGame: _ => new(null));
        var old = SettingsService.Current.MemoryAutoCleanup;
        try
        {
            SettingsService.Current.MemoryAutoCleanup = new();
            var step = Assert.Single(await service.RunAsync(PressurePlan, gamePath: Game));
            Assert.Equal(expectedPurge, step.Succeeded);
            Assert.Equal(!expectedPurge, step.Skipped);
            Assert.Null(step.Error);
            Assert.Equal(expectedPurge ? 1 : 0, memory.Purges);
        }
        finally { SettingsService.Current.MemoryAutoCleanup = old; }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Pressure_cleanup_skips_when_game_is_running_or_its_identity_is_unknown(bool running, bool uncertainty)
    {
        var memory = new PressureMemory(128, 128);
        var service = new GamePreparationService(new(memory, () => false, () => false),
            observeGame: _ => new(running ? new GameProcessRun(42, 1) : null, !uncertainty));
        Assert.False(service.NeedsAdministrator(PressurePlan, Game));
        var step = Assert.Single(await service.RunAsync(PressurePlan, gamePath: Game));
        Assert.True(step.Skipped);
        Assert.Contains(Str.T(running ? "Str.PreparePressureGameRunning" : "Str.PreparePressureUnknownGameState"), step.Detail);
        Assert.Equal(0, memory.Purges);
    }

    [Fact]
    public async Task Pressure_preflight_and_mutation_recheck_after_a_game_starts_and_when_memory_is_unreadable()
    {
        var memory = new PressureMemory(128, 128);
        var admin = false;
        var running = false;
        var service = new GamePreparationService(new(memory, () => false, () => admin),
            observeGame: _ => new(running ? new GameProcessRun(42, 1) : null));
        Assert.True(service.NeedsAdministrator(PressurePlan, Game));
        var unprivileged = Assert.Single(await service.RunAsync(PressurePlan, gamePath: Game));
        Assert.True(unprivileged.Skipped);
        Assert.Equal(Str.T("Str.MemoryAdmin"), unprivileged.Detail);
        admin = true;
        running = true;
        var started = Assert.Single(await service.RunAsync(PressurePlan, gamePath: Game));
        Assert.True(started.Skipped);
        Assert.Equal(Str.T("Str.PreparePressureGameRunning"), started.Detail);
        memory.FailRead = true;
        var unreadable = Assert.Single(await service.RunAsync(PressurePlan, gamePath: Game));
        Assert.True(unreadable.Skipped);
        Assert.Equal(Str.T("Str.PreparePressureUnreadable", "snapshot unavailable"), unreadable.Detail);
        Assert.Equal(0, memory.Purges);
    }

    [Fact]
    public async Task Automatic_launch_skips_every_memory_mode_even_when_the_legacy_plan_requests_full_cleanup()
    {
        var memory = new PressureMemory(128, 300);
        var apps = new Apps();
        var service = new GamePreparationService(new(memory, () => false, () => false), new(apps),
            observeGame: _ => throw new InvalidOperationException("launch edge already confirmed"));
        var legacyFull = new GamePreparationOptions { Configured = true, FullMemoryCleanup = true };
        Assert.False(service.NeedsAdministrator(legacyFull, Game, gameAlreadyStarted: true));
        var step = Assert.Single(await service.RunAsync(legacyFull, gamePath: Game, gameAlreadyStarted: true));
        Assert.True(step.Skipped);
        Assert.False(step.Succeeded);
        Assert.Equal(Str.T("Str.PreparePressureGameRunning"), step.Detail);
        Assert.Equal(0, memory.Reads);
        Assert.Equal(0, memory.Purges);
        Assert.Equal(0, apps.Reads);
    }

    private sealed class PressureMemory(int availableMiB, int? standbyMiB) : IMemoryCleanupApi
    {
        public int Reads, Purges;
        public bool FailRead;
        public MemorySnapshot Read()
        {
            Reads++;
            if (FailRead) throw new InvalidOperationException("snapshot unavailable");
            return new(16UL << 30, (ulong)availableMiB << 20, standbyMiB is { } standby ? (ulong)standby << 20 : null);
        }
        public void PurgeStandby(bool allPriorities)
        {
            Assert.False(allPriorities);
            Purges++;
        }
    }

    internal sealed class Apps : IBackgroundMemoryApi
    {
        public int Reads, Trimmed; public bool FailOne, ThrowRead; public Action? OnTrim;
        public IReadOnlyList<MemoryProcessTarget> Read()
        {
            Reads++; if (ThrowRead) throw new InvalidOperationException("discovery unavailable");
            return [new(10001, 1, "background-a", "background-a.exe", 100), new(10002, 2, "background-b", "background-b.exe", 100)];
        }
        public MemoryProcessResult Trim(MemoryProcessTarget target)
        {
            Trimmed++; OnTrim?.Invoke();
            return new(target.Name, 100, FailOne && target.Pid == 10002 ? null : 50, FailOne && target.Pid == 10002 ? "protected fixture" : null);
        }
    }
    private sealed class ProgressSink(Action<MemoryCleanupProgress> report) : IProgress<MemoryCleanupProgress>
    { public void Report(MemoryCleanupProgress value) => report(value); }
}
