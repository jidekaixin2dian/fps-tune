using System.Text.Json;
using FpsTune.Wpf.Core;
using FpsTune.Wpf.Services;
using Xunit;

namespace FpsTune.Wpf.Tests;

public sealed class ConsoleDashboardDataTests
{
    private const string ThisInstall = @"C:\Games\Delta\DeltaForceClient-Win64-Shipping.exe";
    private const string OtherInstall = @"D:\Other\DeltaForceClient-Win64-Shipping.exe";
    private const string GameId = "DeltaForceClient-Win64-Shipping";
    private const string ThisMachine = "local-machine";
    private const string Fingerprint = "gpu|driver|cpu|16";
    private static readonly DateTimeOffset BaseTime = DateTimeOffset.UnixEpoch.AddDays(100);

    [Fact]
    public void Latest_comparison_requires_exact_installation_machine_and_comparable_numbers()
    {
        var key = ConsoleDashboardData.GameKey(ThisInstall)!;
        var latest = Entry(2) with { GameKey = key, MachineKey = ThisMachine, P1Base = 60, P1Test = 78 };
        var archive = new GainArchive(1,
        [
            Entry(1) with { GameKey = key, MachineKey = ThisMachine },
            latest,
            Entry(3) with { GameKey = ConsoleDashboardData.GameKey(OtherInstall), MachineKey = ThisMachine },
            Entry(4) with { GameKey = key, MachineKey = "other-machine" },
            Entry(5) with { GameKey = key, MachineKey = ThisMachine, Verdict = "insufficient" },
            Entry(6) with { GameKey = key, MachineKey = ThisMachine, AvgTest = double.NaN },
            Entry(7),
        ]);

        var selected = ConsoleDashboardData.SelectRecent(archive, key, GameId, ThisMachine, Fingerprint, _ => null);

        Assert.NotNull(selected);
        Assert.Equal(latest.At, selected.At);
        Assert.Equal((100d, 112d), (selected.AverageBefore, selected.AverageAfter));
        Assert.Equal(60, selected.OnePercentLowBefore);
        Assert.Equal(78, selected.OnePercentLowAfter);
    }

    [Fact]
    public void Legacy_average_requires_an_original_local_backup_with_unique_executable_path()
    {
        var legacy = Entry(0);
        var origin = Guid.NewGuid().ToString("N");
        var document = new BackupDocument { OriginId = origin, Records = [GpuPreference(ThisInstall)] };
        var archive = new GainArchive(1, [legacy]);
        var key = ConsoleDashboardData.GameKey(ThisInstall)!;

        var selected = ConsoleDashboardData.SelectRecent(archive, key, GameId, ThisMachine, Fingerprint,
            entry => ConsoleDashboardData.LegacyGameKey(entry, document, origin));

        Assert.NotNull(selected);
        Assert.Equal((100d, 112d), (selected.AverageBefore, selected.AverageAfter));
        Assert.Null(selected.OnePercentLowBefore);
        Assert.Null(selected.OnePercentLowAfter);
        Assert.Null(ConsoleDashboardData.SelectRecent(archive, ConsoleDashboardData.GameKey(OtherInstall)!,
            GameId, ThisMachine, Fingerprint, entry => ConsoleDashboardData.LegacyGameKey(entry, document, origin)));
        Assert.Null(ConsoleDashboardData.LegacyGameKey(legacy, document, Guid.NewGuid().ToString("N")));

        document.Records.Add(GpuPreference(OtherInstall));
        Assert.Null(ConsoleDashboardData.LegacyGameKey(legacy, document, origin));
        document.Records.RemoveAt(1);
        document.ImportedOriginId = Guid.NewGuid().ToString("N");
        Assert.Null(ConsoleDashboardData.LegacyGameKey(legacy, document, origin));
    }

    [Fact]
    public void Archive_fields_are_optional_and_installation_participates_in_deduplication()
    {
        var old = Entry(0);
        var json = JsonSerializer.Serialize(old);
        Assert.DoesNotContain(nameof(GainArchiveEntry.GameKey), json);
        Assert.Null(JsonSerializer.Deserialize<GainArchiveEntry>(json)!.P1Base);
        var current = old with
        {
            GameKey = ConsoleDashboardData.GameKey(ThisInstall),
            MachineKey = ThisMachine, P1Base = 83, P1Test = 95
        };
        var other = current with { GameKey = ConsoleDashboardData.GameKey(OtherInstall) };
        Assert.NotEqual(current.DedupeKey, other.DedupeKey);
        var restored = JsonSerializer.Deserialize<GainArchiveEntry>(JsonSerializer.Serialize(current));
        Assert.Equal(current.GameKey, restored!.GameKey);
        Assert.Equal(current.P1Test, restored.P1Test);
        Assert.Equal(ConsoleDashboardData.GameKey(ThisInstall), ConsoleDashboardData.GameKey(ThisInstall.ToLowerInvariant()));
        Assert.Null(ConsoleDashboardData.GameKey(GameId + ".exe"));
    }

    private static GainArchiveEntry Entry(int minute) =>
        new(GameId, BaseTime.AddMinutes(minute), ["gpu-pref"], "keep", 100, 112, 12, 10, 14,
            null, null, 6, 6, 60, null, false, Fingerprint);

    private static BackupRecord GpuPreference(string name) => new()
    {
        Id = "gpu-pref", Hive = "CurrentUser", Name = name,
        Path = @"Software\Microsoft\DirectX\UserGpuPreferences"
    };
}
