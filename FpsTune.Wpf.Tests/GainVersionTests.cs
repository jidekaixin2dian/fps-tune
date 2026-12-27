using FpsTune.Wpf.Core;
using FpsTune.Wpf.Services;
using Xunit;

namespace FpsTune.Wpf.Tests;

[Collection("BackupService serial")]
public sealed class GainVersionTests : IDisposable
{
    private readonly string _root = Path.Combine(DlssFeedbackTests.RepoRoot(), "work", "version-replay", Guid.NewGuid().ToString("N"));
    private readonly string _game;
    private const string Fingerprint = "gpu|32.0.3|cpu|16";
    private readonly GainEnvironment _before = new("32.0.3", "2.0", "26000.20");
    private readonly GainEnvironment _now = new("32.0.4", "2.1", "26000.21");
    private readonly GainArchiveEntry _entry;

    public GainVersionTests()
    {
        Directory.CreateDirectory(_root);
        UserDataPaths.RootOverride = _root;
        _game = Path.Combine(_root, "fixture.exe");
        File.WriteAllText(_game, "offline");
        GainArchiveService.MachineKeyOverride = () => "this-pc";
        GainArchiveService.FingerprintOverride = () => "gpu|32.0.4|cpu|16";
        GainEnvironment.ReadOverride = _ => _now;
        _entry = new GainArchiveEntry("fixture", DateTimeOffset.Now.AddDays(-1), ["sysmain"], "keep",
            90, 122, 30, 15, 43, 10, -10, 6, 6, 60, null, false, Fingerprint)
        {
            MachineKey = "this-pc", GameKey = ConsoleDashboardData.GameKey(_game),
            Environment = _before, P1Base = 77, P1Test = 96, Setup = new("training", "high", ComparisonFrameGeneration.Off)
        };
    }

    public void Dispose()
    {
        ComparisonPlanner.CaptureOverride = null;
        GainArchiveService.MachineKeyOverride = null;
        GainArchiveService.FingerprintOverride = null;
        GainEnvironment.ReadOverride = null;
        UserDataPaths.RootOverride = null;
    }

    private GainBaseline? Baseline(GainArchiveEntry entry, string hardware = "gpu|32.0.4|cpu|16") =>
        GainBaseline.Select([entry], "this-pc", _entry.GameKey, hardware);

    [Fact]
    public void Mixed_driver_versions_have_stable_order_and_never_publish_device_ids()
    {
        var first = ("Adapter A", @"PCI\VEN_1002&DEV_0", "1.2.3");
        var second = ("Adapter B", @"PCI\VEN_10DE&DEV_1", "3.4.5");
        Assert.Equal("1.2.3 + 3.4.5", GainEnvironment.DriverVersions([second, first]));
        Assert.Equal("1.2.3 + 3.4.5", GainEnvironment.DriverVersions([first, second]));
        Assert.Equal("1.2.3", GainEnvironment.DriverVersions([first]));
        Assert.Null(GainEnvironment.DriverVersions([first, first]));
        Assert.Null(GainEnvironment.DriverVersions([first, ("Adapter B", "unknown", "")]));
        Assert.Null(GainEnvironment.DriverVersions([]));
    }

    [Fact]
    public void Only_known_versions_trigger_change_and_earlier_rows_keep_their_contract()
    {
        Assert.False(_now.ChangedFrom(null));
        Assert.False(_now.ChangedFrom(new(null, "unknown", null)));
        Assert.False(_now.ChangedFrom(new("N/A", @"C:\private\1.0", "unknown")));
        Assert.True(_now.ChangedFrom(_now with { DriverVersion = "32.0.3" }));
        Assert.True(_now.ChangedFrom(_now with { GameVersion = "2.0" }));
        Assert.True(_now.ChangedFrom(_now with { SystemVersion = "26000.20" }));
        var legacy = _entry with { Environment = null, Setup = null };
        GainArchiveService.Append(legacy);
        var json = File.ReadAllText(GainArchiveService.FilePath);
        Assert.DoesNotContain("\"environment\"", json);
        Assert.DoesNotContain("\"setup\"", json);
        Assert.DoesNotContain("\"lastRetest\"", json);
        Assert.DoesNotContain("\"acrossReboot\"", json);
        Assert.Null(Baseline(legacy));
        Assert.NotNull(GainBadges.For("sysmain", [legacy], "fixture", Fingerprint, "this-pc", _entry.GameKey, _now));
        Assert.Null(GainBadges.For("sysmain", [_entry], "fixture", Fingerprint, "this-pc", _entry.GameKey, _now));
        GainArchiveService.Append(_entry);
        GainArchiveService.Append(_entry with { Environment = _now });
        Assert.Equal(3, GainArchiveService.Load().Entries.Count);
    }

    [Fact]
    public void No_retest_across_machines_hardware_installs_or_missing_frames()
    {
        Assert.Null(Baseline(_entry with { MachineKey = "other" }));
        Assert.Null(Baseline(_entry with { GameKey = "other" }));
        Assert.Null(Baseline(_entry with { MachineKey = null }));
        Assert.Null(Baseline(_entry with { P1Test = null }));
        Assert.Null(Baseline(_entry with { AvgTest = double.NaN }));
        Assert.Null(Baseline(_entry, "other|32.0.4|cpu|16"));
        Assert.Null(Baseline(_entry, "gpu|32.0.4|new|16"));
        Assert.Equal(122, Baseline(_entry)!.Average);
        Assert.Equal(90, Baseline(_entry with { RolledBack = true })!.Average);
    }

    [Fact]
    public async Task New_version_uses_one_foreground_capture_and_persists_observations_without_changing_verdict()
    {
        GainArchiveService.Append(_entry);
        var calls = 0;
        ComparisonPlanner.CaptureOverride = (request, _) =>
        {
            Assert.True(request.RequireForeground && request.TrackFrameTypes);
            Assert.Equal(_entry.Setup, request.Conditions?.Setup);
            calls++;
            return Task.FromResult(GpuReplayTests.Capture(_root, request));
        };
        var error = await ComparisonPlanner.RetestVersionAsync(_game, Baseline(_entry)!, _now, CancellationToken.None);
        Assert.Null(error);
        Assert.Equal(1, calls);
        var saved = Assert.Single(GainArchiveService.Load().Entries);
        Assert.Equal(_entry.DedupeKey, saved.DedupeKey);
        Assert.Equal("keep", saved.Verdict);
        Assert.Equal(_before, saved.Environment);
        Assert.Equal(_now, saved.LastRetest?.Current);
        Assert.True(saved.LastRetest!.Regressed);
        Assert.Equal(100, saved.LastRetest.AvgAfter);
        Assert.Equal(100, saved.LastRetest.P1After);
        Assert.Equal(100, Baseline(saved)!.Average);
        Assert.False(GainArchiveService.SaveRetest(_entry, saved.LastRetest));
        Assert.False(GainArchiveService.SaveRetest(saved with { RolledBack = true }, saved.LastRetest));
        Assert.Equal(90, Baseline(saved with { RolledBack = true })!.Average);
    }

    [Theory]
    [InlineData("focus")]
    [InlineData("lost")]
    [InlineData("wrong-path")]
    [InlineData("pid")]
    [InlineData("settings")]
    [InlineData("version")]
    [InlineData("short-wall-clock")]
    [InlineData("missing-clock")]
    [InlineData("changed-hardware")]
    [InlineData("stale-machine")]
    [InlineData("changed-setup")]
    [InlineData("overlong-trace")]
    [InlineData("invalid-frames")]
    public async Task Invalid_capture_never_replaces_previous_baseline(string fault)
    {
        var entry = fault == "settings" ? _entry with { SettingsDigest = "changed" } : _entry;
        GainArchiveService.Append(entry);
        ComparisonPlanner.CaptureOverride = (request, _) =>
        {
            var run = GpuReplayTests.Capture(_root, request);
            if (fault == "version") GainEnvironment.ReadOverride = _ => _before;
            if (fault == "changed-hardware") GainArchiveService.FingerprintOverride = () => "other|32.0.4|cpu|16";
            if (fault == "stale-machine") GainArchiveService.MachineKeyOverride = () => "another-pc";
            if (fault == "overlong-trace")
                File.AppendAllText(run.CsvPath, "42,0x1,75000,10\n");
            return Task.FromResult(fault switch
            {
                "focus" => run with { ForegroundInterrupted = true },
                "lost" => run with { EventsLost = 1 },
                "wrong-path" => run with { GameKey = "other" },
                "pid" => run with { TargetProcessId = 7 },
                "short-wall-clock" => run with { SampleElapsedMs = 3000 },
                "missing-clock" => run with { SampleElapsedMs = null },
                "invalid-frames" => run with { Frames = 0 },
                "changed-setup" => run with { Conditions = new(_entry.Setup! with { Scene = "other" }, null) },
                _ => run
            });
        };
        Assert.NotNull(await ComparisonPlanner.RetestVersionAsync(_game, Baseline(entry)!, _now, CancellationToken.None));
        Assert.Null(Assert.Single(GainArchiveService.Load().Entries).LastRetest);
    }
}
