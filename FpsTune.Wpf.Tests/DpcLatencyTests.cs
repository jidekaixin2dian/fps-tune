using System.Buffers.Binary;
using System.Text;
using FpsTune.Wpf.Services;
using Xunit;

namespace FpsTune.Wpf.Tests;

public sealed class DpcLatencyTests
{
    [Fact]
    public void Non_admin_gets_actionable_result_without_starting_etw()
    {
        var report = DpcLatencyService.Measure(5, isAdmin: false);
        Assert.False(report.Ok);
        Assert.False(string.IsNullOrWhiteSpace(report.Error));
        Assert.Empty(report.Drivers);
    }

    [Fact]
    public async Task Cancelled_measurement_does_not_request_elevation_or_start_a_trace()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var direct = DpcLatencyService.Measure(5, cancellation.Token, isAdmin: true);
        var elevated = await DpcLatencyService.MeasureElevatedAsync(5, cancellation.Token);
        Assert.Equal(Str.T("Str.DpcCancelled"), direct.Error);
        Assert.Equal(direct.Error, elevated.Error);
        Assert.Equal(0, elevated.DurationSeconds);
    }

    [Fact]
    public void Sample_collector_rolls_up_dpc_and_isr_by_driver_and_keeps_unknown()
    {
        var modules = new[]
        {
            new DpcLatencyService.KernelModule(0x1000, 0x1000, "a.sys"),
            new DpcLatencyService.KernelModule(0x3000, 0x1000, "b.sys"),
        };
        var collector = new DpcLatencyService.SampleCollector(modules);
        collector.AddDpc(0x1100, 1.5);
        collector.AddDpc(0x1100, 0.25);
        collector.AddIsr(0x1100, 0.75);
        collector.AddDpc(0x3100, 3.0);
        collector.AddIsr(0x3200, 0.5);
        collector.AddDpc(0x9999, 0.1);

        var report = collector.Build(10, 10);
        Assert.True(report.Ok);
        Assert.Equal(4, report.DpcCount);
        Assert.Equal(2, report.IsrCount);
        Assert.Equal(4.85, report.DpcTotalMs, 2);
        Assert.Equal(1.25, report.IsrTotalMs, 2);
        Assert.Equal("b.sys", report.Drivers[0].Module);
        Assert.Equal(2, report.Drivers[0].CombinedCount);
        Assert.Equal(3.5, report.Drivers[0].CombinedTotalMs, 2);
        Assert.Contains(report.Drivers, d => d.Module == "Unknown");
    }

    [Fact]
    public void Image_load_can_arrive_after_dpc_and_still_attributes_the_driver()
    {
        var collector = new DpcLatencyService.SampleCollector(Array.Empty<DpcLatencyService.KernelModule>());
        collector.AddDpc(0x8800, 1.25);           // 先到 DPC，此时还没有模块表
        collector.AddImage(0x8000, 0x2000, @"C:\Windows\System32\drivers\fixture.sys");
        var report = collector.Build(10, 10);
        Assert.Equal("fixture.sys", report.Drivers.Single().Module);
        Assert.Equal(1.25, report.Drivers.Single().DpcTotalMs, 2);
    }

    [Fact]
    public void Duration_outside_allowed_range_is_rejected_before_sampling()
    {
        var report = DpcLatencyService.Measure(1, isAdmin: true);
        Assert.False(report.Ok);
        Assert.Equal(0, report.DurationSeconds);
        Assert.False(string.IsNullOrWhiteSpace(report.Error));
    }

    [Fact]
    public void Native_etw_parser_decodes_x64_dpc_isr_and_image_load_v2_payloads()
    {
        const long qpcFreq = 10_000_000; // 10 MHz (10,000 ticks = 1 ms)
        var collector = new DpcLatencyService.SampleCollector(Array.Empty<DpcLatencyService.KernelModule>());

        // ImageLoad V2 payload (x64): ImageBase@0 (8B), ImageSize@8 (8B), FileName UTF-16LE@56
        var nameBytes = Encoding.Unicode.GetBytes(@"\SystemRoot\System32\drivers\nvlddmkm.sys" + "\0");
        var imgPayload = new byte[56 + nameBytes.Length];
        BinaryPrimitives.WriteUInt64LittleEndian(imgPayload.AsSpan(0, 8), 0xFFFFF800_10000000UL);
        BinaryPrimitives.WriteUInt64LittleEndian(imgPayload.AsSpan(8, 8), 0x00400000UL);
        nameBytes.CopyTo(imgPayload, 56);
        DpcLatencyService.ProcessEventRecord(DpcLatencyService.ImageTaskGuid, opcode: 3, version: 2, pointerSize: 8,
            eventTimestampQpc: 100_000, imgPayload, qpcFreq, collector);

        // DPC payload (x64): InitialTime@0 (8B), Routine@8 (8B), elapsed = 2.5 ms
        var dpcPayload = new byte[16];
        BinaryPrimitives.WriteInt64LittleEndian(dpcPayload.AsSpan(0, 8), 200_000);
        BinaryPrimitives.WriteUInt64LittleEndian(dpcPayload.AsSpan(8, 8), 0xFFFFF800_10001234UL);
        DpcLatencyService.ProcessEventRecord(DpcLatencyService.PerfInfoTaskGuid, opcode: 68, version: 2, pointerSize: 8,
            eventTimestampQpc: 225_000, dpcPayload, qpcFreq, collector);

        // TimerDPC (opcode 69): elapsed = 0.5 ms
        BinaryPrimitives.WriteInt64LittleEndian(dpcPayload.AsSpan(0, 8), 300_000);
        DpcLatencyService.ProcessEventRecord(DpcLatencyService.PerfInfoTaskGuid, opcode: 69, version: 2, pointerSize: 8,
            eventTimestampQpc: 305_000, dpcPayload, qpcFreq, collector);

        // ISR (opcode 67): elapsed = 1.25 ms
        var isrPayload = new byte[19];
        BinaryPrimitives.WriteInt64LittleEndian(isrPayload.AsSpan(0, 8), 400_000);
        BinaryPrimitives.WriteUInt64LittleEndian(isrPayload.AsSpan(8, 8), 0xFFFFF800_10005678UL);
        DpcLatencyService.ProcessEventRecord(DpcLatencyService.PerfInfoTaskGuid, opcode: 67, version: 2, pointerSize: 8,
            eventTimestampQpc: 412_500, isrPayload, qpcFreq, collector);

        var report = collector.Build(10, 10);
        Assert.True(report.Ok);
        Assert.Equal(2, report.DpcCount);
        Assert.Equal(1, report.IsrCount);
        Assert.Equal(3.0, report.DpcTotalMs, 2);
        Assert.Equal(2.5, report.DpcMaxMs, 2);
        Assert.Equal(1.25, report.IsrTotalMs, 2);
        var driver = Assert.Single(report.Drivers);
        Assert.Equal("nvlddmkm.sys", driver.Module);
        Assert.Equal(2, driver.DpcCount);
        Assert.Equal(1, driver.IsrCount);
    }

    [Fact]
    public void Native_etw_parser_ignores_truncated_or_reversed_timestamp_records()
    {
        const long qpcFreq = 10_000_000;
        var collector = new DpcLatencyService.SampleCollector(Array.Empty<DpcLatencyService.KernelModule>());

        // Truncated DPC payload (< 16 bytes on x64)
        DpcLatencyService.ProcessEventRecord(DpcLatencyService.PerfInfoTaskGuid, opcode: 68, version: 2, pointerSize: 8,
            eventTimestampQpc: 200_000, new byte[12], qpcFreq, collector);

        // Reversed timestamp (eventTimestampQpc < initialQpc)
        var reversed = new byte[16];
        BinaryPrimitives.WriteInt64LittleEndian(reversed.AsSpan(0, 8), 500_000);
        BinaryPrimitives.WriteUInt64LittleEndian(reversed.AsSpan(8, 8), 0x1000UL);
        DpcLatencyService.ProcessEventRecord(DpcLatencyService.PerfInfoTaskGuid, opcode: 68, version: 2, pointerSize: 8,
            eventTimestampQpc: 400_000, reversed, qpcFreq, collector);

        // Truncated ImageLoad payload
        DpcLatencyService.ProcessEventRecord(DpcLatencyService.ImageTaskGuid, opcode: 10, version: 2, pointerSize: 8,
            eventTimestampQpc: 200_000, new byte[32], qpcFreq, collector);

        var report = collector.Build(10, 10);
        Assert.False(report.Ok);
        Assert.Equal(0, report.DpcCount);
        Assert.Equal(0, report.IsrCount);
    }
}
