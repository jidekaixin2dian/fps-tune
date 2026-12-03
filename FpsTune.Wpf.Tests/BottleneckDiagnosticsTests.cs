using FpsTune.Wpf.Core;
using Xunit;

namespace FpsTune.Wpf.Tests;

public sealed class BottleneckDiagnosticsTests
{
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
