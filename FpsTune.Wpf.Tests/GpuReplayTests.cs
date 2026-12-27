using System.Runtime.InteropServices;
using FpsTune.Wpf.Core;
using FpsTune.Wpf.Services;
using Xunit;

namespace FpsTune.Wpf.Tests;

[Collection("BackupService serial")]
public sealed class GpuReplayTests
{
    internal static CaptureRun Capture(string root, CaptureRequest request)
    {
        var csv = Path.Combine(root, "fixture-frames.csv");
        File.WriteAllLines(csv, new[] { "ProcessID,SwapChainAddress,CPUStartTimeInMs,FrameTime" }
            .Concat(Enumerable.Range(1, 6000).Select(i => $"42,0x1,{i * 10},10")));
        return new CaptureRun("capture-1", DateTimeOffset.Now, 60, "comparison", 6000, 100, 100,
            10, 0, null, null, csv, Path.ChangeExtension(csv, ".json"), null, null)
        {
            GameKey = ConsoleDashboardData.GameKey(request.GamePath), Conditions = request.Conditions,
            TargetProcessId = 42, SampleElapsedMs = 60000, ForegroundInterrupted = false
        };
    }

    private const string Uuid = "GPU-01ed9414-55fe-4aa3-a61c-641bae0b2189";
    private const string Other = "GPU-9dd32927-0efe-4049-aa62-30d9275dce33";
    private const string Csv = "Adapter, 42, 2048, 8192, 62, 100, 220, 1700, 8000, [N/A], [N/A], " + Uuid;

    internal sealed class Replay(bool ok = true, bool ambiguous = false, bool switched = false) : INvidiaReader
    {
        internal int AdapterLookups { get; private set; }
        internal Action? OnRead { get; init; }
        internal Func<bool>? AdapterMoved { get; init; }
        internal string? LastAdapter { get; private set; }

        public bool TryRead(string? adapter, out GpuReading? reading)
        {
            LastAdapter = adapter;
            OnRead?.Invoke();
            reading = ambiguous ? null : GpuTelemetry.Parse(Csv[..Csv.LastIndexOf(',')]);
            return ok;
        }

        public bool TryGraphicsAdapter(int pid, out NvidiaAdapterMatch? adapter)
        {
            AdapterLookups++;
            adapter = ambiguous ? null : new(switched && AdapterLookups > 1 || AdapterMoved?.Invoke() == true ? Other : Uuid, 1);
            return ok;
        }

        public bool TryPcie(out string? link)
        {
            if (!ok) throw new EntryPointNotFoundException();
            link = ambiguous ? null : "PCIe 4.0 x16";
            return true;
        }
    }

    [Fact]
    public void Nvml_has_v3_structure_layout_and_uses_only_system_directory()
    {
        Assert.Equal(24, Marshal.SizeOf<NvmlReader.ProcessInfo>());
        Assert.Equal((nint)8, Marshal.OffsetOf<NvmlReader.ProcessInfo>("UsedGpuMemory"));
        var native = typeof(NvmlReader).GetMethods(System.Reflection.BindingFlags.NonPublic |
            System.Reflection.BindingFlags.Static).Where(m => m.IsDefined(typeof(DllImportAttribute), false)).ToList();
        Assert.NotEmpty(native);
        Assert.All(native, method =>
        {
            Assert.Equal(DllImportSearchPath.System32,
                Assert.Single(method.GetCustomAttributes(typeof(DefaultDllImportSearchPathsAttribute), false)
                    .Cast<DefaultDllImportSearchPathsAttribute>()).Paths);
            Assert.True(method.Name.StartsWith("nvmlDeviceGet", StringComparison.Ordinal)
                        || method.Name is "nvmlInit_v2" or "nvmlShutdown");
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Successful_driver_queries_even_ambiguous_results_never_start_a_command(bool ambiguous)
    {
        var calls = 0;
        var reader = new NvidiaTelemetry(new Replay(ambiguous: ambiguous), _ =>
        {
            calls++;
            return new(0, Csv, "");
        }, _ => true);
        Assert.Equal(ambiguous ? null : Uuid, reader.GraphicsAdapter(42));
        Assert.Equal(ambiguous ? null : "Adapter", reader.Read(null)?.Name);
        Assert.Equal(ambiguous ? null : "PCIe 4.0 x16", reader.Pcie());
        Assert.Equal(0, calls);
    }

    [Fact]
    public void Fallback_verifies_uuid_rejects_multiple_adapters_and_preserves_unknown_mask()
    {
        var calls = new List<string[]>();
        var reader = new NvidiaTelemetry(new Replay(ok: false), args =>
        {
            calls.Add(args);
            return new(0, args[0] switch
            {
                "-q" => $"<nvidia_smi_log><gpu><uuid>{Uuid}</uuid><processes><process_info><pid>42</pid><type>G</type></process_info></processes></gpu></nvidia_smi_log>",
                "--query-gpu=pcie.link.gen.current,pcie.link.width.current" => "4, 16",
                "--id=" + Uuid or "--id=" + Other => Csv,
                _ => Csv + "\n" + Csv
            }, "");
        }, _ => true);
        Assert.Equal(Uuid, reader.GraphicsAdapter(42));
        Assert.Equal("PCIe 4.0 x16", reader.Pcie());
        Assert.Null(reader.Read(null));
        Assert.Null(reader.Read(Other));
        var selected = reader.Read(Uuid);
        Assert.NotNull(selected);
        Assert.Equal(42, selected.UtilizationPercent);
        Assert.False(selected.HasThrottleData);
        Assert.Null(selected.FanPercent);
        Assert.Null(reader.Read("--bad"));
        Assert.Equal(5, calls.Count);
        Assert.Contains("--id=" + Uuid, calls[^1]);
    }

    [Fact]
    public void Fallback_rejects_shifted_columns_even_when_the_last_uuid_matches()
    {
        var reader = new NvidiaTelemetry(new Replay(ok: false), _ => new(0, "Extra, " + Csv, ""), _ => true);
        Assert.Null(reader.Read(Uuid));
    }

    [Fact]
    public void Inconsistent_memory_fields_cannot_trigger_a_capacity_warning()
    {
        var reader = new NvidiaTelemetry(new Replay(ok: false), _ => new(0, Csv.Replace("2048", "9000"), ""), _ => true);
        var reading = Assert.IsType<GpuReading>(reader.Read(Uuid));
        Assert.Equal(42, reading.UtilizationPercent);
        Assert.Null(reading.MemoryUsedMb);
        Assert.Null(reading.MemoryPercent);
        Assert.NotEqual(GpuVerdict.VramCritical, GpuTelemetry.Evaluate(reading));
        Assert.Null((reading with { MemoryUsedMb = 9000 }).MemoryPercent);
    }

    [Fact]
    public void Failed_commands_and_incomplete_process_lists_never_attribute_a_game()
    {
        var reader = new NvidiaTelemetry(new Replay(ok: false), _ => new(-1, Csv, "timeout"), _ => true);
        Assert.Null(reader.Read(Uuid));
        Assert.Null(reader.Pcie());
        Assert.Null(reader.GraphicsAdapter(42));
        var xml = $"<nvidia_smi_log><gpu><uuid>{Uuid}</uuid><processes><process_info><pid>42</pid><type>G</type></process_info></processes></gpu><gpu><processes>N/A</processes></gpu></nvidia_smi_log>";
        Assert.Null(GpuTelemetryService.FindGraphicsAdapter(xml, 42));
        Assert.Null(NvidiaTelemetry.NormalizeUuid("GPU-00000000-0000-0000-0000-000000000000"));
        Assert.Null(NvidiaTelemetry.Link(0, 16));
    }

    [Fact]
    public void Nvidia_cannot_prove_graphics_ownership_on_unseen_adapters()
    {
        const string first = @"PCI\VEN_10DE&DEV_A";
        Assert.True(HardwareInfoService.NvidiaCovers([first, @"PCI\VEN_10DE&DEV_B"]));
        Assert.False(HardwareInfoService.NvidiaCovers([first, @"PCI\VEN_8086&DEV_B"]));
        Assert.False(HardwareInfoService.NvidiaCovers([first, @"PCI\VEN_1002&DEV_B"]));
        Assert.False(HardwareInfoService.NvidiaCovers([first, ""]));
        Assert.False(HardwareInfoService.NvidiaCovers([]));
        var reader = new NvidiaTelemetry(new Replay(), _ => throw new InvalidOperationException(), _ => false);
        Assert.Null(reader.GraphicsAdapter(42));
    }

    [Theory]
    [InlineData("incomplete")]
    [InlineData("duplicate-count")]
    [InlineData("bad-count")]
    [InlineData("duplicate-uuid")]
    [InlineData("same-device")]
    [InlineData("duplicate-pid")]
    [InlineData("duplicate-type")]
    [InlineData("duplicate-list")]
    [InlineData("unknown-process")]
    [InlineData("unknown-type")]
    [InlineData("invalid-uuid")]
    [InlineData("invalid-pid")]
    [InlineData("mixed-content")]
    public void Incomplete_or_ambiguous_inventory_never_identifies_the_game_device(string damage)
    {
        const string process = "<process_info><pid>42</pid><type>G</type></process_info>";
        var primary = $"<gpu><uuid>{Uuid}</uuid><processes>{process}</processes></gpu>";
        var secondary = $"<gpu><uuid>{Other}</uuid><processes></processes></gpu>";
        var inventory = "<attached_gpus>2</attached_gpus>";
        switch (damage)
        {
            case "incomplete": secondary = ""; break;
            case "duplicate-count": inventory += inventory; break;
            case "bad-count": inventory = inventory.Replace("2", "N/A"); break;
            case "duplicate-uuid": primary = primary.Replace("<uuid>", $"<uuid>{Other}</uuid><uuid>"); break;
            case "same-device": secondary = secondary.Replace(Other, Uuid.ToUpperInvariant()); break;
            case "duplicate-pid": primary = primary.Replace("<pid>", "<pid>42</pid><pid>"); break;
            case "duplicate-type": primary = primary.Replace("</type>", "</type><type>C</type>"); break;
            case "duplicate-list": primary = primary.Replace("</gpu>", "<processes>N/A</processes></gpu>"); break;
            case "unknown-process": secondary = secondary.Replace("</processes>", "<error/></processes>"); break;
            case "unknown-type": secondary = secondary.Replace("</processes>", process.Replace(">G<", ">?<") + "</processes>"); break;
            case "invalid-uuid": secondary = secondary.Replace(Other, "N/A"); break;
            case "invalid-pid": secondary = secondary.Replace("</processes>", process.Replace(">42<", ">0<") + "</processes>"); break;
            case "mixed-content": primary = primary.Replace("</processes>", "N/A</processes>"); break;
        }
        var xml = $"<nvidia_smi_log>{inventory}{primary}{secondary}</nvidia_smi_log>";
        Assert.Null(GpuTelemetryService.FindGraphicsAdapter(xml, 42));
    }

    [Fact]
    public void Repeated_device_ids_are_not_independent_inventory_evidence()
    {
        const string first = @"PCI\VEN_10DE&DEV_A";
        Assert.False(HardwareInfoService.NvidiaCovers([first, first.ToLowerInvariant()]));
        Assert.False(HardwareInfoService.NvidiaCovers([first, @"PCI\VEN_10DE&DEV_B"], 1));
        Assert.False(HardwareInfoService.NvidiaCovers([first], 2));
        Assert.True(HardwareInfoService.NvidiaCovers([first, @"PCI\VEN_10DE&DEV_B"], 2));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_hidden_second_adapter_blocks_native_and_fallback_ownership_and_unscoped_samples(bool native)
    {
        var probes = new List<int>();
        var xml = $"<nvidia_smi_log><attached_gpus>1</attached_gpus><gpu><uuid>{Uuid}</uuid><processes>" +
            "<process_info><pid>42</pid><type>G</type></process_info></processes></gpu></nvidia_smi_log>";
        var reader = new NvidiaTelemetry(new Replay(ok: native),
            args => new(0, args[0] == "-q" ? xml : Csv, ""),
            count =>
            {
                probes.Add(count);
                return HardwareInfoService.NvidiaCovers([@"PCI\VEN_10DE&DEV_A", @"PCI\VEN_10DE&DEV_B"], count);
            });
        Assert.Null(reader.GraphicsAdapter(42));
        Assert.Null(reader.Read(null));
        Assert.Null(reader.Pcie());
        Assert.Equal([1, 1], probes);
        Assert.Null(reader.GraphicsAdapter(42));
        Assert.Equal(3, probes.Count);
    }

    [Fact]
    public void Generic_readings_keep_scope_and_never_imply_per_game_limits_or_capacity()
    {
        var sample = new MetricSample(DateTime.Now, null, null, 100, 2048d * 1048576, 2048d * 1048576);
        var reading = GpuTelemetryService.FromCounters(sample).Reading!;
        Assert.Equal(GpuVerdict.SystemWide, GpuTelemetry.Evaluate(reading));
        Assert.Null(reading.MemoryPercent);
        Assert.Null(reading.TemperatureC);
        Assert.Null(reading.PowerW);
        Assert.False(reading.HasThrottleData);
        Assert.Equal("2048 MiB", GpuTelemetryService.FormatMemory(reading));
        Assert.Null(GpuTelemetryService.FromCounters(sample with { GpuPercent = double.NaN, VramUsedBytes = -1 }).Reading);
        var one = Assert.Single(CaptureOrchestrator.SystemReadings([
            new(1, null, null, 120, double.PositiveInfinity, null, null, null),
            new(2, null, null, 0, null, null, null, null)
        ]));
        Assert.Equal(2, one.OffsetMs);
        Assert.True(one.Reading.SystemWide);
        Assert.Equal(0, one.Reading.UtilizationPercent);
    }
}
