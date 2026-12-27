using System.IO;
using System.Text;
using FpsTune.Wpf.Core;
using FpsTune.Wpf.Services;
using Microsoft.Win32;
using Xunit;

namespace FpsTune.Wpf.Tests;

[Collection("BackupService serial")]
public sealed class GameTuningDepthTests : IDisposable
{
    private const string Delta = "[/Script/Engine.GameUserSettings]\n";
    private const string Val = "[/Script/ShooterGame.ShooterGameUserSettings]\n";
    private const string Quality = "\n[ScalabilityGroups]\nsg.ResolutionQuality=87.5000\nsg.ShadowQuality=3\nsg.EffectsQuality=2\nsg.TextureQuality=1\nsg.PostProcessQuality=0\nsg.AntiAliasingQuality=4\n";
    private readonly string _root = Directory.CreateTempSubdirectory("ft-config-").FullName;

    public GameTuningDepthTests() => UserDataPaths.RootOverride = Path.Combine(_root, "user");
    public void Dispose()
    {
        RegistryHelper.SnapshotOverride = null;
        UserDataPaths.RootOverride = null;
        Directory.Delete(_root, true);
    }
    private string Put(string relative, string contents, Encoding? encoding = null)
    {
        var path = Path.GetFullPath(Path.Combine(_root, relative));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, contents, encoding ?? Encoding.UTF8);
        return path;
    }

    [Fact]
    public void Two_file_names_and_multiple_accounts_keep_independent_read_only_baselines()
    {
        var exe = Put("VALORANT-Win64-Shipping.exe", "fixture");
        var a = Put("VALORANT/Saved/Config/user-a/WindowsClient/ShooterGameUserSettings.ini",
            Val + "ResolutionSizeX=1920\nResolutionSizeY=1080\nbUseVSync=False\nbLimitFPSAlways=True\nMaxFPSAlways=240.00000\n" +
            "bLimitFPSInMenus=True\nMaxFPSInMenus=60\nbLimitFPSInBackground=False\nMaxFPSInBackground=30\nUserEmail=ignored\n" + Quality,
            Encoding.Unicode);
        var b = Put("VALORANT/Saved/Config/user-b/WindowsClient/GameUserSettings.ini", Val + "ResolutionSizeX=1440");
        var c = Put("VALORANT/Saved/Config/user-a/WindowsClient/GameUserSettings.ini", Val + "ResolutionSizeX=1280");
        Put("VALORANT/Saved/Config/user-c/Other/GameUserSettings.ini", Val + "ResolutionSizeX=2048");
        var choices = GameVideoConfig.Discover(exe, CompetitiveGame.Valorant, _root);
        Assert.Equal(3, choices.Count);
        Assert.Contains(a, choices); Assert.Contains(b, choices); Assert.Contains(c, choices);
        var original = File.ReadAllBytes(a);
        var config = GameVideoConfig.Read(a, CompetitiveGame.Valorant);
        Assert.Equal("87.5", config.Values["render"]);
        Assert.Equal("3", config.Values["shadow"]);
        Assert.Equal("240", config.Values["fps"]);
        Assert.Equal("60", config.Values["menu"]);
        Assert.Equal("0", config.Values["backgroundOn"]);
        Assert.True(GameVideoConfig.ValidValues(config.Values));
        GameConfigBaselines.Save(exe, config);
        Assert.Equal(config.Values.Count, GameConfigBaselines.Load(exe, a)!.Values.Count);
        Assert.Null(GameConfigBaselines.Load(exe, b));
        Assert.Null(GameConfigBaselines.Load(exe, c));
        Assert.DoesNotContain("ignored", File.ReadAllText(Directory.GetFiles(UserDataPaths.Root, "*.json", SearchOption.AllDirectories).Single()));
        Assert.Equal(original, File.ReadAllBytes(a));
        File.AppendAllText(a, "\n;updated", Encoding.Unicode);
        Assert.Throws<IOException>(() => GameConfigBaselines.Save(exe, config));
        Assert.Throws<IOException>(() => GameBenchmark.Request(exe, CompetitiveGame.Valorant, config, true, ComparisonFrameGeneration.Off));
    }

    [Theory]
    [InlineData("bLimitFPSAlways=False\nMaxFPSAlways=240", "0")]
    [InlineData("bLimitFPSAlways=True\nMaxFPSAlways=240", "240")]
    [InlineData("bLimitFPSAlways=True", null)]
    [InlineData("MaxFPSAlways=240", null)]
    [InlineData("bLimitFPSAlways=True\nMaxFPSAlways=240\nFrameRateLimit=144", null)]
    [InlineData("bLimitFPSAlways=True\nMaxFPSAlways=240\nbLimitFPSAlways=False", null)]
    [InlineData("bLimitFPSAlways=False\nMaxFPSAlways=-20", null)]
    [InlineData("bLimitFPSAlways=True\nMaxFPSAlways=NaN", null)]
    [InlineData("bLimitFPSAlways=True\nMaxFPSAlways=1500", null)]
    [InlineData("bLimitFPSInMenus=True\nMaxFPSInMenus=30", null)]
    [InlineData("bLimitFPSInBackground=True\nMaxFPSInBackground=50", null)]
    public void Match_caps_require_a_valid_switch_value_pair(string settings, string? expected)
    {
        var parsed = GameVideoConfig.Parse(Val + "ResolutionSizeX=1920\n" + settings, CompetitiveGame.Valorant);
        Assert.Equal(expected, parsed.GetValueOrDefault("fps"));
    }

    [Fact]
    public void Delta_limits_discovery_to_its_exact_root_and_ignores_foreign_sections()
    {
        var exe = Put("Games/Delta/Binaries/Win64/DeltaForceClient-Win64-Shipping.exe", "fixture");
        var data = Delta + "ResolutionSizeX=2560\nsg.EffectsQuality=3\nbUseVSync=1\nFrameRateLimit=144\n" +
            "[unrelated]\nFullScreenMode=0\nMaxFPSAlways=30\n" + Quality + "sg.ShadowQuality=5\nResolutionSizeX=800";
        var file = Put("Games/Delta/Saved/Config/WindowsNoEditor/GameUserSettings.ini", data);
        Put("Games/Saved/Config/WindowsClient/GameUserSettings.ini", data);
        Put("Games/Delta/Binaries/Saved/Config/WindowsClient/GameUserSettings.ini", data);
        Assert.Equal(file, Assert.Single(GameVideoConfig.Discover(exe, CompetitiveGame.DeltaForce, _root)));
        var parsed = GameVideoConfig.Read(file, CompetitiveGame.DeltaForce).Values;
        Assert.Equal("2", parsed["effects"]);
        Assert.Equal("144", parsed["fps"]);
        Assert.Equal("2560", parsed["width"]);
        Assert.False(parsed.ContainsKey("mode")); Assert.False(parsed.ContainsKey("shadow"));
        Assert.Throws<InvalidDataException>(() => GameVideoConfig.Parse(Val + Quality, CompetitiveGame.DeltaForce));
        Assert.Throws<InvalidDataException>(() => GameVideoConfig.Parse(Delta + new string('x', 1024 * 1024), CompetitiveGame.DeltaForce));
        Assert.False(GameVideoConfig.ValidValues(new() { ["post"] = "5" }));
        Assert.False(GameVideoConfig.ValidValues(new() { ["unknown"] = "1" }));
        Assert.Equal(data, File.ReadAllText(file));
    }

    [Fact]
    public void Cpu_checks_require_ac_power_and_positive_evidence_and_security_readout_preserves_unknown()
    {
        var cpu = new CpuTuningChecks(true, 95, 3200, true, 5, SecureBootReading.Missing);
        Assert.Equal(new[] { "cpu-max-ac", "cpu-freq-unlock", "cpu-pcore-sched" }, cpu.Suggestions());
        Assert.Empty((cpu with { OnAc = false }).Suggestions());
        Assert.Empty((cpu with { OnAc = null }).Suggestions());
        Assert.Empty((cpu with { MaxMhz = 0, MaxPercent = 100, Hybrid = false }).Suggestions());
        Assert.Empty((cpu with { MaxMhz = null, MaxPercent = null, Policy = null }).Suggestions());
        Assert.Empty((cpu with { MaxMhz = 0, MaxPercent = 100, Policy = 2 }).Suggestions());
        RegistryHelper.SnapshotOverride = (_, _, _) => new(false, null, RegistryValueKind.Unknown);
        Assert.Equal(SecureBootReading.Missing, GameTuningChecks.ReadSecureBoot());
        RegistryHelper.SnapshotOverride = (_, _, _) => new(true, 0, RegistryValueKind.DWord);
        Assert.Equal(SecureBootReading.Disabled, GameTuningChecks.ReadSecureBoot());
        RegistryHelper.SnapshotOverride = (_, _, _) => new(true, 1, RegistryValueKind.DWord);
        Assert.Equal(SecureBootReading.Enabled, GameTuningChecks.ReadSecureBoot());
        RegistryHelper.SnapshotOverride = (_, _, _) => throw new UnauthorizedAccessException();
        Assert.Equal(SecureBootReading.Unreadable, GameTuningChecks.ReadSecureBoot());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Comparisons_are_scoped_to_game_account_and_confirmed_conditions(bool valorant)
    {
        var game = valorant ? CompetitiveGame.Valorant : CompetitiveGame.DeltaForce;
        var exe = Put(valorant ? "VALORANT-Win64-Shipping.exe" : "DeltaForceClient-Win64-Shipping.exe", "fixture");
        var file = Put("GameUserSettings.ini", (valorant ? Val : Delta) + "ResolutionSizeX=1920\nResolutionSizeY=1080\n" + Quality);
        var config = GameVideoConfig.Read(file, game);
        var request = GameBenchmark.Request(exe, game, config, true, ComparisonFrameGeneration.Off);
        Assert.Equal(60, request.DurationSec);
        Assert.True(request.RequireForeground && request.IncludeResourceTimeline && request.TrackFrameTypes);
        Assert.Equal(GameTuning.Key(file), request.Conditions!.ConfigKey);
        foreach (var seconds in new[] { 60, 120, 180 })
            Assert.Equal(seconds, GameTuning.RecordingConditions(config, game, seconds, exe).TargetSeconds);
        var run = new CaptureRun("a", DateTimeOffset.Now, 60, null, 8000, 134, 90, 10, 4, null, null, "", "", null, null)
            { TargetProcessId = 123, GameKey = GameTuning.Key(exe), Conditions = request.Conditions, ForegroundInterrupted = false, SampleElapsedMs = 60000 };
        var a = new TuningAdviceResult(run, null, []);
        var b = a with { Run = run with { Id = "b", StartedAt = run.StartedAt.AddMinutes(4), AvgFps = 144, Stutters = 1 } };
        var delta = Assert.IsType<BenchmarkDelta>(GameBenchmark.Compare(a, b, out _));
        Assert.Equal(10, delta.Average); Assert.Equal(-3, delta.Stutters);
        foreach (var changed in new[]
        {
            b.Run with { GameKey = "other" }, b.Run with { ForegroundInterrupted = true }, b.Run with { Frames = 15 },
            b.Run with { Conditions = request.Conditions with { ConfigKey = "other-account" } },
            b.Run with { Conditions = request.Conditions with { Setup = request.Conditions.Setup with { Scene = "another" } } },
            b.Run with { Conditions = request.Conditions with { Setup = request.Conditions.Setup with { FrameGeneration = ComparisonFrameGeneration.Unknown } } },
            b.Run with { Conditions = request.Conditions with { GameSettings = new Dictionary<string, string>(config.Values) { ["effects"] = "1", ["shadow"] = "0" } } }
        }) Assert.Null(GameBenchmark.Compare(a, b with { Run = changed }, out _));
        Assert.Null(GameBenchmark.Compare(a, b with { EvidenceNote = "invalid" }, out _));
    }

    [Fact]
    public void Workspace_capabilities_unlock_benchmark_for_cs2_and_ue_clients_but_block_launchers()
    {
        var cs2 = Put("cs2/cs2.exe", "fixture");
        var naraka = Put("NarakaBladepoint/NarakaBladepoint.exe", "fixture");
        var marvelClient = Put("MarvelRivals/Marvel-Win64-Shipping.exe", "fixture");
        var marvelLauncher = Put("MarvelRivals/MarvelRivals_Launcher.exe", "fixture");

        var cs2Caps = GameTuning.CapabilitiesFor(cs2, CompetitiveGame.Cs2);
        Assert.True(cs2Caps.SupportsAdvice && cs2Caps.SupportsBenchmark && cs2Caps.SupportsConsoleCommands);
        Assert.False(cs2Caps.SupportsCacheRepair || cs2Caps.SupportsCpuChecks);

        var narakaCaps = GameTuning.CapabilitiesFor(naraka, CompetitiveGame.Ue);
        Assert.True(narakaCaps.SupportsAdvice && narakaCaps.SupportsBenchmark && narakaCaps.SupportsConfig);

        var marvelClientCaps = GameTuning.CapabilitiesFor(marvelClient, CompetitiveGame.Ue);
        Assert.True(marvelClientCaps.SupportsAdvice && marvelClientCaps.SupportsBenchmark);

        var marvelLauncherCaps = GameTuning.CapabilitiesFor(marvelLauncher, CompetitiveGame.Ue);
        Assert.True(GameTuning.IsLauncherExecutable(marvelLauncher));
        Assert.False(marvelLauncherCaps.SupportsAdvice || marvelLauncherCaps.SupportsBenchmark);
        Assert.Throws<InvalidOperationException>(() =>
            GameBenchmark.Request(marvelLauncher, CompetitiveGame.Ue, null, true, ComparisonFrameGeneration.Off));

        var cs2Req = GameBenchmark.Request(cs2, CompetitiveGame.Cs2, null, true, ComparisonFrameGeneration.Off);
        Assert.Equal(60, cs2Req.DurationSec);
        Assert.True(cs2Req.RequireForeground && cs2Req.IncludeResourceTimeline);

        var narakaReq = GameBenchmark.Request(naraka, CompetitiveGame.Ue, null, true, ComparisonFrameGeneration.Off);
        Assert.Equal(60, narakaReq.DurationSec);
    }
}
