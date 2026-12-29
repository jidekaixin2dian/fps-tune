using FpsTune.Wpf.Core;
using Xunit;

namespace FpsTune.Wpf.Tests;

/// <summary>
/// 显卡遥测：nvidia-smi 解析（含 [N/A] 与十六进制降频掩码）与判读优先级。
/// 数值全部来自真机一次真实输出，不编造字段。
/// </summary>
public class GpuTelemetryTests
{
    private const string RealLine =
        "NVIDIA GeForce RTX 5070 Ti Laptop GPU, 0, 3630, 12227, 54, 22.31, 115.00, 1575, 14001, [N/A], 0x0000000000000000";

    private sealed class PreviewClock : TimeProvider
    {
        public long Ticks;
        public override long GetTimestamp() => Ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override DateTimeOffset GetUtcNow() => throw new InvalidOperationException("No wall clock for cache expiry");
    }

    [Fact]
    public void Preview_expires_on_monotonic_time_and_explicit_refresh_is_always_fresh()
    {
        var clock = new PreviewClock();
        var calls = 0;
        var cache = new Services.GpuTelemetryService.PreviewCache(() =>
            new(null, GpuVerdict.Unavailable, DateTimeOffset.UnixEpoch, (++calls).ToString()), clock);
        var first = cache.Read(true);
        clock.Ticks = Services.GpuTelemetryService.CacheWindow.Ticks - 1;
        Assert.Same(first, cache.Read(true));
        clock.Ticks++;
        var next = cache.Read(true);
        Assert.NotSame(first, next);
        var manual = cache.Read(false);
        Assert.NotSame(next, manual);
        Assert.Same(manual, cache.Read(true));
        Assert.Equal(3, calls);
    }

    [Fact]
    public async Task Concurrent_unbound_previews_share_a_single_driver_query()
    {
        using var entered = new ManualResetEventSlim();
        using var contending = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var calls = 0;
        var cache = new Services.GpuTelemetryService.PreviewCache(() =>
        {
            Interlocked.Increment(ref calls);
            entered.Set();
            Assert.True(release.Wait(TimeSpan.FromSeconds(5)));
            return Services.GpuTelemetrySnapshot.Unavailable("offline");
        }, new PreviewClock());
        // Neither side of the blocking handshake should depend on free thread-pool slots.
        var first = Task.Factory.StartNew(() => cache.Read(true), CancellationToken.None,
            TaskCreationOptions.LongRunning, TaskScheduler.Default);
        Task<Services.GpuTelemetrySnapshot>[] waiting;
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
            var second = Task.Factory.StartNew(() =>
            {
                contending.Set();
                return cache.Read(true);
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            Assert.True(contending.Wait(TimeSpan.FromSeconds(5)));
            Assert.False(second.IsCompleted);
            waiting = [second, .. Enumerable.Range(0, 11).Select(_ => Task.Run(() => cache.Read(true)))];
        }
        finally { release.Set(); }
        var result = await first.WaitAsync(TimeSpan.FromSeconds(5));
        var previews = await Task.WhenAll(waiting).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.All(previews, snapshot => Assert.Same(result, snapshot));
        Assert.Equal(1, calls);
    }

    [Fact]
    public void Counter_snapshot_keeps_the_original_sample_timestamp()
    {
        var captured = new DateTime(2025, 9, 2, 11, 30, 0, DateTimeKind.Local);
        var result = Services.GpuTelemetryService.FromCounters(new(captured, null, null, 48, null, null));
        Assert.Equal(new DateTimeOffset(captured), result.At);
    }

    [Fact]
    public void Graphics_adapter_resolution_checks_pid_type_and_uniqueness()
    {
        const string first = "GPU-01ed9414-55fe-4aa3-a61c-641bae0b2189";
        const string second = "GPU-9dd32927-0efe-4049-aa62-30d9275dce33";
        static string Device(string uuid, string type) => $"""
            <gpu>
              <uuid>{uuid}</uuid>
              <processes><process_info><pid>51</pid><type>{type}</type></process_info></processes>
            </gpu>
            """;
        static string Wrap(string body) =>
            "<!DOCTYPE nvidia_smi_log SYSTEM \"nvsmi_device_v12.dtd\"><nvidia_smi_log>" + body + "</nvidia_smi_log>";

        var one = Wrap(Device(first, "C") + Device(second, "C+G"));
        Assert.Equal(second, Services.GpuTelemetryService.FindGraphicsAdapter(one, 51));
        Assert.Null(Services.GpuTelemetryService.FindGraphicsAdapter(one, 120));
        Assert.Null(Services.GpuTelemetryService.FindGraphicsAdapter(Wrap(Device(first, "G") + Device(second, "C+G")), 51));
        Assert.Null(Services.GpuTelemetryService.FindGraphicsAdapter(Wrap(Device("arg", "G")), 51));
        Assert.Null(Services.GpuTelemetryService.FindGraphicsAdapter("<invalid", 51));
    }


    [Fact]
    public void Parses_a_real_nvidia_smi_line_and_keeps_unsupported_fields_null()
    {
        var reading = GpuTelemetry.Parse(RealLine);
        Assert.NotNull(reading);
        Assert.Equal("NVIDIA GeForce RTX 5070 Ti Laptop GPU", reading!.Name);
        Assert.Equal(0, reading.UtilizationPercent);
        Assert.Equal(3630, reading.MemoryUsedMb);
        Assert.Equal(12227, reading.MemoryTotalMb);
        Assert.Equal(54, reading.TemperatureC);
        Assert.Equal(22.31, reading.PowerW!.Value, 2);
        Assert.Equal(115.0, reading.PowerLimitW!.Value, 2);
        Assert.Equal(1575, reading.ClockSmMhz);
        Assert.Equal(14001, reading.ClockMemMhz);
        Assert.Null(reading.FanPercent);
        Assert.Equal(0ul, reading.ThrottleMask);
        Assert.Equal(29.7, reading.MemoryPercent!.Value, 1);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("NVIDIA, 0, 100")]
    [InlineData(", 0, 3630, 12227, 54, 22.31, 115.00, 1575, 14001, [N/A], 0x0")]
    public void Rejects_short_or_nameless_lines(string line)
        => Assert.Null(GpuTelemetry.Parse(line));

    [Fact]
    public void Throttle_masks_are_read_as_hex_or_decimal()
    {
        var line = RealLine.Replace("0x0000000000000000", "0x0000000000000044");
        var reading = GpuTelemetry.Parse(line)!;
        Assert.True(reading.ThermalThrottled);
        Assert.True(reading.PowerThrottled);

        var decimalMask = GpuTelemetry.Parse(RealLine.Replace("0x0000000000000000", "4"))!;
        Assert.False(decimalMask.ThermalThrottled);
        Assert.True(decimalMask.PowerThrottled);
    }

    [Fact]
    public void Vram_pressure_outranks_every_other_verdict()
    {
        var reading = GpuTelemetry.Parse(RealLine.Replace(", 3630, 12227,", ", 11900, 12227,"))!;
        Assert.True(reading.MemoryPercent > GpuTelemetry.VramCriticalPercent);
        Assert.Equal(GpuVerdict.VramCritical, GpuTelemetry.Evaluate(reading));

        var high = GpuTelemetry.Parse(RealLine.Replace(", 3630, 12227,", ", 11150, 12227,"))!;
        Assert.Equal(GpuVerdict.VramHigh, GpuTelemetry.Evaluate(high));
    }

    [Fact]
    public void Throttling_is_reported_before_utilization()
    {
        var thermal = GpuTelemetry.Parse(RealLine.Replace("0x0000000000000000", "0x40"))! with { UtilizationPercent = 99 };
        Assert.Equal(GpuVerdict.ThermalThrottle, GpuTelemetry.Evaluate(thermal));

        var power = GpuTelemetry.Parse(RealLine.Replace("0x0000000000000000", "0x4"))! with { UtilizationPercent = 99 };
        Assert.Equal(GpuVerdict.PowerThrottle, GpuTelemetry.Evaluate(power));
    }

    [Theory]
    [InlineData(99, GpuVerdict.GpuBound)]
    [InlineData(97, GpuVerdict.GpuBound)]
    [InlineData(90, GpuVerdict.GpuBusy)]
    [InlineData(85, GpuVerdict.GpuBusy)]
    [InlineData(60, GpuVerdict.Headroom)]
    [InlineData(5, GpuVerdict.Idle)]
    public void Utilization_maps_to_bound_busy_headroom_or_idle(double utilization, GpuVerdict expected)
    {
        var reading = GpuTelemetry.Parse(RealLine)! with { UtilizationPercent = utilization };
        Assert.Equal(expected, GpuTelemetry.Evaluate(reading));
    }

    [Fact]
    public void A_reading_without_utilization_is_unavailable_instead_of_guessed()
    {
        var reading = GpuTelemetry.Parse(RealLine)! with { UtilizationPercent = null };
        Assert.Equal(GpuVerdict.Unavailable, GpuTelemetry.Evaluate(reading));
    }

    [Fact]
    public void Every_verdict_has_a_verdict_and_advice_key()
    {
        foreach (var verdict in Enum.GetValues<GpuVerdict>())
        {
            Assert.StartsWith("Str.GpuVerdict", GpuTelemetry.VerdictKey(verdict));
            Assert.StartsWith("Str.GpuAdvice", GpuTelemetry.AdviceKey(verdict));
        }
    }
}
