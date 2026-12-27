using FpsTune.Wpf.Core;
using FpsTune.Wpf.Services;
using Xunit;

namespace FpsTune.Wpf.Tests;

[Collection("BackupService serial")]
public sealed class BottleneckDiagnosticsTests : IDisposable
{
    private readonly bool _headless = Str.HeadlessChinese;

    public void Dispose()
    {
        Str.HeadlessChinese = _headless;
        BottleneckDiagnostics.DisplayOverride = null;
        BottleneckDiagnostics.FreePercentOverride = null;
        BottleneckDiagnostics.MediaTypeOverride = null;
    }

    [Theory]
    [InlineData(60, "attention")]
    [InlineData(240, "ok")]
    public void Refresh_uses_only_compatible_modes_at_the_current_resolution(int hz, string status)
    {
        Str.HeadlessChinese = true;
        BottleneckDiagnostics.DisplayOverride = () => (new(2560, 1440, hz),
            [new(2560, 1440, 60), new(1920, 1080, 360), new(2560, 1440, 240),
             new(2560, 1440, 300, Flags: 2), new(2560, 1440, 480, Bits: 16)]);
        var check = BottleneckDiagnostics.RefreshCheck();
        Assert.Equal(status, check.Status);
        Assert.Contains($"{hz} Hz", check.Message);
        Assert.Contains("240 Hz", check.Message);
        Assert.DoesNotContain("360 Hz", check.Message);
    }

    [Theory]
    [InlineData(0, 240)]
    [InlineData(120, 60)]
    [InlineData(60, 0)]
    [InlineData(60, -1)]
    public void Unreliable_modes_are_not_reported_as_maximum(int hz, int maximum)
    {
        BottleneckDiagnostics.DisplayOverride = () => maximum < 0
            ? throw new InvalidOperationException()
            : (new(2560, 1440, hz), [new(1920, 1080, 360), new(2560, 1440, maximum)]);
        var check = BottleneckDiagnostics.RefreshCheck();
        Assert.Equal("attention", check.Status);
        Assert.Equal(Str.T("Str.DiagRefreshUnknown"), check.Message);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(@"Games\game.exe")]
    [InlineData(@"D:game.exe")]
    public void Missing_or_relative_game_does_not_measure_the_working_drive(string? gamePath)
        => Assert.Empty(BottleneckDiagnostics.GameDiskChecks(gamePath));

    [Theory]
    [InlineData(0d, 3, "attention", "Str.DiagGameSpaceLow", "Str.DiagGameHdd")]
    [InlineData(9.99, 4, "attention", "Str.DiagGameSpaceLow", "Str.DiagGameSsd")]
    [InlineData(10d, 4, "ok", "Str.DiagGameSpaceOk", "Str.DiagGameSsd")]
    [InlineData(100d, 0, "ok", "Str.DiagGameSpaceOk", "Str.DiagGameMediaUnknown")]
    [InlineData(null, null, "attention", "Str.DiagGameSpaceUnknown", "Str.DiagGameMediaUnknown")]
    [InlineData(-1d, 5, "attention", "Str.DiagGameSpaceUnknown", "Str.DiagGameMediaUnknown")]
    public void Game_volume_checks_are_independent(double? percent, int? media, string status, string spaceKey, string mediaKey)
    {
        string? spaceRoot = null, mediaRoot = null;
        BottleneckDiagnostics.FreePercentOverride = root => { spaceRoot = root; return percent; };
        BottleneckDiagnostics.MediaTypeOverride = root => { mediaRoot = root; return media; };
        var checks = BottleneckDiagnostics.GameDiskChecks(@"Z:\Games\demo.exe");
        Assert.Equal(@"Z:\", spaceRoot);
        Assert.Equal(spaceRoot, mediaRoot);
        Assert.Equal(status, checks[0].Status);
        Assert.Equal(Str.T(spaceKey, percent), checks[0].Message);
        Assert.Equal(media == 4 ? "ok" : "attention", checks[1].Status);
        Assert.Equal(Str.T(mediaKey), checks[1].Message);
    }

    [Fact]
    public void Only_a_unique_matching_physical_disk_can_provide_the_medium()
    {
        Assert.Equal(4, BottleneckDiagnostics.ResolveMediaType("disk", [("other", 3), ("DISK", 4)]));
        Assert.Null(BottleneckDiagnostics.ResolveMediaType("disk", [("other", 3)]));
        Assert.Null(BottleneckDiagnostics.ResolveMediaType("", [("", 4)]));
        Assert.Null(BottleneckDiagnostics.ResolveMediaType("disk", [("disk", null), ("disk", 4)]));
        Assert.Null(BottleneckDiagnostics.ResolveMediaType("disk", [("disk", 3), ("disk", 4)]));
    }

    [Fact]
    public void Low_space_does_not_round_up_to_the_threshold_and_missing_space_does_not_hide_hdd()
    {
        Str.HeadlessChinese = true;
        BottleneckDiagnostics.FreePercentOverride = _ => 9.999;
        BottleneckDiagnostics.MediaTypeOverride = _ => 3;
        var low = BottleneckDiagnostics.GameDiskChecks(@"Z:\game.exe");
        Assert.Equal(Str.T("Str.DiagGameSpaceLow", 9.99), low[0].Message);
        BottleneckDiagnostics.FreePercentOverride = _ => throw new IOException();
        var missing = BottleneckDiagnostics.GameDiskChecks(@"Z:\game.exe");
        Assert.Equal(Str.T("Str.DiagGameSpaceUnknown"), missing[0].Message);
        Assert.Contains("HDD", missing[1].Message);
    }

    [Fact]
    public void Missing_management_assembly_preserves_the_low_space_warning()
    {
        BottleneckDiagnostics.FreePercentOverride = _ => 5;
        BottleneckDiagnostics.MediaTypeOverride = _ => throw new FileNotFoundException();
        var checks = BottleneckDiagnostics.GameDiskChecks(@"Z:\game.exe");
        Assert.Equal(Str.T("Str.DiagGameSpaceLow", 5), checks[0].Message);
        Assert.Equal(Str.T("Str.DiagGameMediaUnknown"), checks[1].Message);
    }

    private static BottleneckSnapshot HealthySnapshot() => new(
        MaxFreqCapMHz: 0,
        HypervisorPresent: false,
        VbsStatus: 0,
        IsLaptop: true,
        HybridCpu: true,
        ProcThrottleMinAc: 5,
        HeteroSchedPolicyAc: 2,
        MemoryTopology: new MemoryTopology(2, "DDR5", 5600, 5600),
        TotalRamGiB: 32,
        FreeRamGiB: 18,
        UsedRamPercent: 43,
        ThrottleStopAndXtuConflict: false,
        ThrottleStopRingCapMHz: null,
        DualAntiCheatActive: false);

    [Fact]
    public void Healthy_system_reports_zero_attention_items()
    {
        var checks = BottleneckDiagnostics.Evaluate(HealthySnapshot());

        Assert.Equal(5, checks.Count);
        Assert.Equal(0, BottleneckDiagnostics.CountAttention(checks));
    }

    [Fact]
    public void Flags_freq_cap_vbs_hybrid_min100_current_memory_pressure_and_conflicts()
    {
        var bad = HealthySnapshot() with
        {
            MaxFreqCapMHz = 4800,
            HypervisorPresent = true,
            VbsStatus = 2,
            ProcThrottleMinAc = 100,
            MemoryTopology = new MemoryTopology(1, "DDR5", 5600, 5600),
            TotalRamGiB = 16,
            FreeRamGiB = 1.0,
            UsedRamPercent = 93.5,
            ThrottleStopAndXtuConflict = true,
            ThrottleStopRingCapMHz = 3200,
            DualAntiCheatActive = true
        };

        var checks = BottleneckDiagnostics.Evaluate(bad);

        Assert.Equal(5, checks.Count);
        Assert.Equal(5, BottleneckDiagnostics.CountAttention(checks));
        Assert.Contains(checks, c => c.Message.Contains("4800") || c.Message.Contains("Str.DiagCpuFreqCapped"));
        Assert.Contains(checks, c => c.Message.Contains("3200") || c.Message.Contains("Str.DiagConflictRingLock"));
        Assert.Contains(checks, c => c.Message.Contains("Str.DiagVbsRunning") || c.Message.Contains("VBS"));
        Assert.Contains(checks, c => c.Message.Contains("Str.DiagHybridMin100") || c.Message.Contains("100%"));
        Assert.Contains(checks, c => c.Message.Contains("Str.DiagPagingHighPressure") || c.Message.Contains("93.5"));
    }

    [Fact]
    public void Hypervisor_and_one_memory_module_do_not_claim_vbs_or_single_channel()
    {
        var checks = BottleneckDiagnostics.Evaluate(HealthySnapshot() with
        {
            HypervisorPresent = true, HybridCpu = false, ProcThrottleMinAc = 100,
            MemoryTopology = new(1, "LPDDR5", 6400, 6400)
        });
        Assert.Contains("!Str.DiagHypervisorPresent!", checks[1].Message);
        Assert.DoesNotContain("!Str.DiagVbsRunning!", checks[1].Message);
        Assert.Equal("ok", checks[2].Status);
        Assert.Equal("ok", checks[3].Status);
        Assert.Contains("!Str.DiagMemorySinglePrefix!", checks[3].Message);
    }

    [Fact]
    public void Unavailable_live_memory_data_is_not_a_healthy_zero_reading()
    {
        var checks = BottleneckDiagnostics.Evaluate(HealthySnapshot() with { FreeRamGiB = null, UsedRamPercent = null });
        Assert.Equal("attention", checks[3].Status);
        Assert.Equal("!Str.DiagPagingUnreadable!", checks[3].Message);
    }

    [Fact]
    public void ParseThrottleStopRingCapMHz_detects_3200_lock_and_allows_4500()
    {
        const string lockedIni = "Profile=0\nCacheMinMax0=0x2020\nCacheMinMax1=0x262C\n";
        const string unlockedIni = "Profile=0\nCacheMinMax0=0x082D\nCacheMinMax1=0x262C\n";

        Assert.Equal(3200, BottleneckDiagnostics.ParseThrottleStopRingCapMHz(lockedIni));
        Assert.Null(BottleneckDiagnostics.ParseThrottleStopRingCapMHz(unlockedIni));
    }
}
