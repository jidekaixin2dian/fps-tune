using FpsTune.Wpf.Core;
using FpsTune.Wpf.Services;
using Xunit;

namespace FpsTune.Wpf.Tests;

[Collection("BackupService serial")]
public sealed class GameSessionOrchestratorTests : IDisposable
{
    private const string AppPath = @"C:\Fixture\Worker.exe";
    private const string GamePath = @"C:\Fixture\Play.exe";
    private readonly string? _originalRoot = UserDataPaths.RootOverride;
    private readonly string _root = Directory.CreateTempSubdirectory("fps-session-").FullName;
    private readonly int _pid = 771;
    private DateTime? _start = DateTime.UnixEpoch;
    private nuint _mask = 15;
    private uint _priority = 0x20;
    private EcoPolicy? _eco = new(false, false);
    private bool _failPriority;
    private readonly List<string> _writes = [];
    private bool _sawIntent = true;

    public GameSessionOrchestratorTests()
    {
        UserDataPaths.RootOverride = _root;
        NativeProcessScheduling.ReadOverride = pid => pid == _pid ? (_mask, _priority) : null;
        NativeProcessScheduling.ReadEcoOverride = _ => _eco;
        NativeProcessScheduling.WriteAffinityOverride = (_, value) => { Observe("affinity"); _mask = value; return true; };
        NativeProcessScheduling.WritePriorityOverride = (_, value) =>
        {
            Observe("priority");
            if (_failPriority) return false;
            _priority = value;
            return true;
        };
        NativeProcessScheduling.WriteEcoOverride = (_, value) => { Observe("eco"); _eco = value; return true; };
    }

    private void Observe(string channel)
    {
        _sawIntent &= File.Exists(BackgroundSchedulingGuard.JournalPath);
        _writes.Add(channel);
    }

    private BackgroundSchedulingGuard Guard() => new() { TestStart = _ => _start };
    private void Start(BackgroundSchedulingGuard guard, bool isolate = true, bool eco = true) =>
        guard.Update([AppPath], path => path == AppPath ? [_pid] : [], 12, isolate, eco, "off");

    [Fact]
    public void Defaults_and_pause_do_not_probe_processes()
    {
        var settings = new AppSettings();
        Assert.False(settings.AutoEcoQosEnabled || settings.AutoAffinityIsolateEnabled || settings.AutoRecordEnabled);
        var calls = 0;
        SessionFrame Frame(bool paused) => new(settings, paused, () => { calls++; return []; }, _ => { calls++; return new(null); });
        Assert.Empty(Frame(false).Games);
        settings.GameTimerBoostEnabled = settings.AutoRecordEnabled = settings.AutoEcoQosEnabled = true;
        settings.AutoRecordGames = [GamePath];
        Assert.Empty(Frame(true).Games);
        Assert.Equal(0, calls);
    }

    [Fact]
    public void Consumers_share_one_discovery_and_a_single_path_probe_even_on_error()
    {
        var settings = new AppSettings
        {
            AutoRecordEnabled = true, AutoRecordGames = [GamePath.ToUpperInvariant()],
            AutoProfileEnabled = true, AutoProfileBindings = [new() { ExePath = GamePath }],
            GameTimerBoostEnabled = true, AutoPreparationEnabled = true, AutoAffinityIsolateEnabled = true
        };
        int reads = 0, probes = 0;
        var frame = new SessionFrame(settings, false,
            () => { reads++; return [new("fixture", GamePath, "Test", DateTime.UnixEpoch)]; },
            _ => { probes++; throw new IOException(); });
        Assert.False(frame.Observe(GamePath).Reliable);
        Assert.Same(frame.Observe(GamePath), frame.Observe(GamePath.ToUpperInvariant()));
        Assert.False(frame.Observe(AppPath).Reliable);
        Assert.Equal((1, 1), (reads, probes));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public void Crash_recovery_replays_only_owned_fields_in_reverse_order(bool controlled, bool enabled)
    {
        var before = _eco = new(controlled, enabled);
        var guard = Guard();
        Start(guard);
        Start(guard);
        Assert.True(_sawIntent);
        Assert.Equal(["affinity", "priority", "eco"], _writes);
        Assert.Equal(1, guard.EcoCount);
        Assert.Equal(new EcoPolicy(true, true), _eco);
        Assert.Equal(12u, _mask);
        Assert.Equal(NativeProcessScheduling.PriorityBelowNormal, _priority);
        var restart = Guard();
        restart.Restore("startup");
        restart.Restore("again");
        Assert.Equal(["affinity", "priority", "eco", "eco", "priority", "affinity"], _writes);
        Assert.True(_sawIntent);
        Assert.Equal(before, _eco);
        Assert.Equal(15u, _mask);
        Assert.Equal(0x20u, _priority);
        Assert.False(File.Exists(BackgroundSchedulingGuard.JournalPath));
    }

    [Fact]
    public void Missing_identity_prevents_initial_mutation_and_ambiguous_recovery_keeps_receipt()
    {
        _start = null;
        Start(Guard());
        Assert.Empty(_writes);
        Assert.False(File.Exists(BackgroundSchedulingGuard.JournalPath));
        _start = DateTime.UnixEpoch;
        Start(Guard());
        _writes.Clear();
        _start = null;
        var restart = Guard();
        restart.Restore("startup");
        Assert.True(restart.Pending);
        Assert.True(File.Exists(BackgroundSchedulingGuard.JournalPath));
        Assert.Empty(_writes);
        _start = DateTime.UnixEpoch.AddTicks(1);
        restart.Restore("reuse");
        Assert.False(restart.Pending);
        Assert.False(File.Exists(BackgroundSchedulingGuard.JournalPath));
        Assert.Empty(_writes);
    }

    [Fact]
    public void External_drift_does_not_block_recovery_of_other_fields_and_failed_restore_is_retryable()
    {
        Start(Guard());
        _mask = 1;
        _failPriority = true;
        var restart = Guard();
        restart.Restore("startup");
        Assert.True(restart.Pending);
        Assert.True(File.Exists(BackgroundSchedulingGuard.JournalPath));
        Assert.Equal(1u, _mask);
        Assert.Equal(new EcoPolicy(false, false), _eco);
        _writes.Clear();
        _failPriority = false;
        restart.Restore("retry");
        Assert.Equal(["priority"], _writes);
        Assert.Equal(1u, _mask);
        Assert.Equal(0x20u, _priority);
        Assert.False(File.Exists(BackgroundSchedulingGuard.JournalPath));
    }

    [Fact]
    public void Partial_restore_releases_confirmed_and_external_fields_even_across_another_crash()
    {
        Start(Guard());
        _mask = 3;
        _failPriority = true;
        var retry = Guard();
        retry.Restore("partial");
        Assert.True(retry.Pending);
        Assert.Equal(3u, _mask);
        Assert.Equal(new EcoPolicy(false, false), _eco);

        // Another tool now chooses the old temporary values. Only priority is still ours.
        _mask = 12;
        _eco = new(true, true);
        _failPriority = false;
        _writes.Clear();
        Guard().Restore("restart");
        Assert.Equal(["priority"], _writes);
        Assert.Equal(0x20u, _priority);
        Assert.Equal(12u, _mask);
        Assert.Equal(new EcoPolicy(true, true), _eco);
        Assert.False(File.Exists(BackgroundSchedulingGuard.JournalPath));
    }

    [Theory]
    [InlineData("duplicate-pid")]
    [InlineData("missing-eco-field")]
    [InlineData("impossible-owner")]
    public void Structurally_damaged_scheduling_receipt_cannot_trigger_a_write(string damage)
    {
        Start(Guard());
        var path = BackgroundSchedulingGuard.JournalPath;
        var json = File.ReadAllText(path);
        var broken = damage switch
        {
            "duplicate-pid" => json.Replace("\"Pid\":", "\"Pid\":880,\"Pid\":"),
            "missing-eco-field" => json.Replace("\"Controlled\":false,", ""),
            _ => json.Replace($"\"StartedUtcTicks\":{FilterRecoveryOwner.Current.StartedUtcTicks}",
                $"\"StartedUtcTicks\":{long.MaxValue}")
        };
        Assert.NotEqual(json, broken);
        File.WriteAllText(path, broken);
        _writes.Clear();
        var recovery = Guard();
        recovery.Restore("restart");
        Assert.Empty(_writes);
        Assert.True(recovery.Pending);
        Assert.Equal(broken, File.ReadAllText(path));
    }

    [Fact]
    public void Declined_priority_write_does_not_claim_a_concurrent_external_change()
    {
        NativeProcessScheduling.WritePriorityOverride = (_, value) =>
        {
            _priority = value;
            Observe("priority");
            return false;
        };
        Start(Guard());
        _writes.Clear();
        Guard().Restore("restart");
        Assert.Equal(["eco", "affinity"], _writes);
        Assert.Equal(0x4000u, _priority);
    }

    [Fact]
    public void Unchecking_a_worker_releases_it_even_if_the_game_is_temporarily_unreadable()
    {
        var settings = SettingsService.Current;
        var previous = (settings.AutoEcoQosEnabled, settings.MemoryBackgroundApps, settings.AutoPreparationEnabled,
            settings.AutoRefreshBoostEnabled, settings.AutoAffinityIsolateEnabled);
        try
        {
            settings.AutoEcoQosEnabled = true;
            settings.AutoPreparationEnabled = settings.AutoRefreshBoostEnabled = settings.AutoAffinityIsolateEnabled = false;
            settings.MemoryBackgroundApps = [AppPath];
            using var service = new GameSessionAutomationService
            {
                ProcessStartedAtOverride = _ => _start,
                PidsByPathOverride = _ => [_pid]
            };
            void Poll(GameProcessObservation observation) => service.Poll(new(settings, false,
                () => [new("fixture", GamePath, "Test", DateTime.UnixEpoch)], _ => observation));
            Poll(new(new GameProcessRun(101, 500)));
            Assert.Equal(new EcoPolicy(true, true), _eco);
            settings.MemoryBackgroundApps = [@"C:\Fixture\Other.exe"];
            Poll(new(null, false));
            Assert.Equal(new EcoPolicy(false, false), _eco);
            Assert.Equal(["eco", "eco"], _writes);
            Assert.False(File.Exists(BackgroundSchedulingGuard.JournalPath));
        }
        finally
        {
            (settings.AutoEcoQosEnabled, settings.MemoryBackgroundApps, settings.AutoPreparationEnabled,
                settings.AutoRefreshBoostEnabled, settings.AutoAffinityIsolateEnabled) = previous;
        }
    }

    [Fact]
    public void Bad_journal_is_preserved_and_blocks_writes()
    {
        var file = BackgroundSchedulingGuard.JournalPath;
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "{bad");
        var guard = Guard();
        Start(guard);
        Assert.True(guard.Pending);
        Assert.Empty(_writes);
        Assert.Equal("{bad", File.ReadAllText(file));
    }

    [Fact]
    public void Failure_to_publish_intent_prevents_all_writes()
    {
        File.WriteAllText(Path.GetDirectoryName(BackgroundSchedulingGuard.JournalPath)!, "blocked");
        var guard = Guard();
        Start(guard);
        Assert.True(guard.Pending);
        Assert.Empty(_writes);
    }

    [Fact]
    public void Unsupported_power_api_and_partial_write_never_claim_failed_fields()
    {
        _eco = null;
        _failPriority = true;
        var guard = Guard();
        Start(guard);
        Assert.True(guard.Unavailable);
        Assert.Equal(0, guard.EcoCount);
        Assert.Equal(1, guard.Count);
        _writes.Clear();
        guard.Restore("off");
        Assert.Equal(["affinity"], _writes);
        Assert.False(File.Exists(BackgroundSchedulingGuard.JournalPath));
    }

    [Fact]
    public void Removing_a_selection_restores_early_and_eco_alone_never_changes_priority()
    {
        var guard = Guard();
        Start(guard, isolate: false);
        Assert.Equal(["eco"], _writes);
        guard.Update([], _ => [_pid], 12, false, true, "removed");
        Assert.Equal(["eco", "eco"], _writes);
        Assert.Equal(new EcoPolicy(false, false), _eco);
        Assert.False(File.Exists(BackgroundSchedulingGuard.JournalPath));
    }

    [Fact]
    public void Unknown_game_state_is_not_an_exit_and_game_paths_are_excluded_from_background_apps()
    {
        var settings = SettingsService.Current;
        var previous = (settings.AutoEcoQosEnabled, settings.MemoryBackgroundApps, settings.AutoPreparationEnabled, settings.AutoRefreshBoostEnabled);
        try
        {
            settings.AutoEcoQosEnabled = true;
            settings.AutoPreparationEnabled = settings.AutoRefreshBoostEnabled = false;
            settings.MemoryBackgroundApps = [AppPath, GamePath];
            var lookedUp = new List<string>();
            using var service = new GameSessionAutomationService
            {
                ProcessStartedAtOverride = _ => _start,
                PidsByPathOverride = path => { lookedUp.Add(path); return [_pid]; }
            };
            var observation = new GameProcessObservation(new(102, 400));
            void Poll(bool paused = false) => service.Poll(new(settings, paused,
                () => [new("fixture", GamePath, "Test", DateTime.UnixEpoch)], _ => observation));
            Poll();
            Assert.Equal([AppPath], lookedUp);
            observation = new(null, false);
            Poll();
            Assert.Equal(["eco"], _writes);
            Poll(paused: true);
            Assert.Equal(["eco", "eco"], _writes);
            Assert.False(File.Exists(BackgroundSchedulingGuard.JournalPath));
        }
        finally
        {
            (settings.AutoEcoQosEnabled, settings.MemoryBackgroundApps, settings.AutoPreparationEnabled, settings.AutoRefreshBoostEnabled) = previous;
        }
    }

    [Fact]
    public void Live_scheduler_republishes_lost_receipt_before_releasing_owned_fields()
    {
        var guard = Guard();
        Start(guard);
        File.Delete(BackgroundSchedulingGuard.JournalPath);
        _writes.Clear();
        guard.Restore("pause");
        Assert.True(_sawIntent);
        Assert.Equal(["eco", "priority", "affinity"], _writes);
        Assert.Equal(15u, _mask);
        Assert.Equal(0x20u, _priority);
        Assert.False(guard.Pending);
        Assert.False(File.Exists(BackgroundSchedulingGuard.JournalPath));
    }

    [Fact]
    public void Well_formed_but_changed_original_affinity_is_not_authority_to_write()
    {
        Start(Guard());
        var path = BackgroundSchedulingGuard.JournalPath;
        var data = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!;
        data["Entries"]![0]!["Before"]!["Affinity"] = 31;
        File.WriteAllText(path, data.ToJsonString());
        _writes.Clear();
        var restart = Guard();
        restart.Restore("startup");
        Assert.Empty(_writes);
        Assert.True(restart.Pending);
        Assert.True(File.Exists(path));
    }

    [Fact]
    public async Task A_broken_display_receipt_cannot_prevent_a_pause_from_restoring_the_scheduler()
    {
        using var session = new PerformanceSessionService();
        BackgroundSchedulingGuard? scheduler = null;
        using var guard = new GameSessionOrchestrator(session, (settings, paused) =>
        {
            Start(scheduler!);
            FullscreenPendingStore.DirectoryOverride = Path.Combine(_root, "invalid\0display");
            return new SessionFrame(settings, paused);
        });
        scheduler = guard.Automation.Background;
        scheduler.TestStart = _ => _start;
        guard.TogglePause();
        try
        {
            await guard.CycleAsync();
            Assert.True(guard.Status.Paused);
            Assert.True(guard.Status.Pending);
            Assert.Equal(15u, _mask);
            Assert.Equal(0x20u, _priority);
            Assert.Equal(0, scheduler.Count);
            Assert.False(File.Exists(BackgroundSchedulingGuard.JournalPath));
        }
        finally { FullscreenPendingStore.DirectoryOverride = null; }
    }

    public void Dispose()
    {
        NativeProcessScheduling.ReadOverride = null;
        NativeProcessScheduling.ReadEcoOverride = null;
        NativeProcessScheduling.WritePriorityOverride = null;
        NativeProcessScheduling.WriteAffinityOverride = null;
        NativeProcessScheduling.WriteEcoOverride = null;
        UserDataPaths.RootOverride = _originalRoot;
        Directory.Delete(_root, recursive: true);
    }
}
