using System.Diagnostics;
using System.Text.Json;
using FpsTune.Wpf.Core;
using FpsTune.Wpf.Services;
using Xunit;

namespace FpsTune.Wpf.Tests;

/// <summary>
/// CaptureOrchestrator：统一采样入口的产物落盘、失败分类（采样器缺失 / 目标缺失 / 采样失败 /
/// 列名不兼容 / 帧不足）、并发闸、遥测开关，以及 CLI -Capture 的参数校验。
/// 采样执行与目标进程全部注入，真机三场景在部署验收环节另行覆盖。
/// The production exclusion gate and the native NVIDIA replay still require serial execution.
/// </summary>
[Collection("BackupService serial")]
public sealed class CaptureOrchestratorTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "fpstune-capture-tests-" + Guid.NewGuid().ToString("N"));

    private CaptureOrchestrator.Sources _sources;

    public CaptureOrchestratorTests()
    {
        Directory.CreateDirectory(_root);
        _sources = new(_root)
        {
            LocateSampler = () => Path.Combine(_root, "pm.exe"),
            OpenMetrics = () => new(null, 1, () => new(DateTime.Now, null, null, null, null, null)),
            GpuDurationSeconds = 0.04
        };
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private static GpuTelemetrySnapshot GpuSnapshot() => new(
        new GpuReading("Test GPU", 55, 4096, 8192, 60, 120, 240, 1800, 5000, 50, 0),
        GpuVerdict.GpuBusy, DateTimeOffset.Now, null);

    /// <summary>写一份最小可解析的 PresentMon CSV（msBetweenPresents 列，60 FPS）。</summary>
    private static void WriteFrameCsv(string path, int frames = 90, string header = "msBetweenPresents,msInPresentAPI")
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var lines = new List<string> { header };
        for (var i = 0; i < frames; i++)
            lines.Add((1000d / 60).ToString("0.000", System.Globalization.CultureInfo.InvariantCulture) + ",1.0");
        File.WriteAllLines(path, lines);
    }

    private void UseReplay(string exe = "test-target.exe", bool nativeGpu = false)
    {
        _sources = _sources with
        {
            FindTarget = _ => (Process.GetCurrentProcess(), ""),
            ReadInstance = pid => pid == Environment.ProcessId ? (Path.Combine(_root, exe), 42L, 1u) : null,
            UnboundGpu = nativeGpu ? null : () => GpuTelemetrySnapshot.Unavailable("offline")
        };
    }

    private Task<CaptureRun> CaptureAsync(CaptureRequest request, CancellationToken ct) =>
        CaptureOrchestrator.CaptureAsync(request, ct, _sources);

    private void UseFrameSampler(int frames = 90, string header = "msBetweenPresents,msInPresentAPI") =>
        _sources = _sources with
        {
            CaptureFrames = (_, _, _, _, csv, _) =>
            {
                WriteFrameCsv(csv, frames, header);
                return Task.FromResult(new PresentMonSampler.CaptureOutcome(true));
            }
        };

    internal static void WriteGeneratedCsv(string path, int pid, int rendered = 0)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var header = "ProcessID,SwapChainAddress,CPUStartQPCTimeInMs,FrameTime,FrameType,DisplayedTime,Dropped";
        File.WriteAllLines(path, new[] { header }.Concat(Enumerable.Range(1, 6000).Select(i =>
            $"{pid},0xAA,{1_000_000 + i * 10},10,{(i <= rendered ? "Application" : "Generated")},10,0")));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(20)]
    [InlineData(99)]
    public async Task Benchmark_keeps_display_only_evidence_but_never_reports_a_rendered_average(int rendered)
    {
        UseReplay("VALORANT-Win64-Shipping.exe");
        var path = Path.Combine(_root, "VALORANT-Win64-Shipping.exe");
        File.WriteAllText(path, "fixture");
        _sources = _sources with
        {
            IsForeground = _ => true,
            CaptureFrames = (_, pid, _, _, csv, _) =>
            {
                WriteGeneratedCsv(csv, pid!.Value, rendered);
                return Task.FromResult(new PresentMonSampler.CaptureOutcome(true) { SampleElapsedMs = 60_000 });
            }
        };
        var request = GameBenchmark.Request(path, CompetitiveGame.Valorant, null, true,
            ComparisonFrameGeneration.On) with { IncludeGpu = false, IncludeBackground = false };
        var run = await CaptureAsync(request, CancellationToken.None);
        Assert.Equal(CaptureGuidance.DisplayOnly, run.ReasonCode);
        Assert.NotNull(run.Error);
        Assert.True(run.IsDisplayOnly);
        Assert.Equal(0, run.Frames);
        Assert.Equal(0, run.AvgFps);
        var key = SessionConditionRules.CaptureGame(path, null).GameKey!;
        Assert.Equal(key, run.GameKey);
        var sample = TuningAdvice.FromCapture(run, key, CancellationToken.None);
        Assert.Equal(100d, sample.DisplayedFps);
        Assert.Null(sample.RenderedFps);
        Assert.NotNull(sample.EvidenceNote);
        Assert.Empty(sample.Findings);
        Assert.Null(GameBenchmark.Compare(sample, sample with
            { Run = run with { Id = "later", StartedAt = run.StartedAt.AddMinutes(1) } }, out _));
        var previous = UserDataPaths.RootOverride;
        try
        {
            UserDataPaths.RootOverride = _root;
            Assert.Equal(sample.DisplayedFps, TuningAdvice.FindLatestResult(key, CancellationToken.None)!.DisplayedFps);
        }
        finally { UserDataPaths.RootOverride = previous; }
        Assert.Null(TuningAdvice.FromCapture(run, "different", CancellationToken.None).DisplayedFps);
        Assert.Null(TuningAdvice.FromCapture(run with { EventsLost = 1 }, key, CancellationToken.None).DisplayedFps);
        Assert.Null(TuningAdvice.FromCapture(run with { ForegroundInterrupted = true }, key, CancellationToken.None).DisplayedFps);
        Assert.Null(TuningAdvice.FromCapture(run with { SampleElapsedMs = 900 }, key, CancellationToken.None).DisplayedFps);
        WriteGeneratedCsv(run.CsvPath, run.TargetProcessId!.Value + 1);
        Assert.Null(TuningAdvice.FromCapture(run, key, CancellationToken.None).DisplayedFps);
        if (rendered < 30)
        {
            var ordinary = await CaptureAsync(request with { KeepDisplayOnly = false }, CancellationToken.None);
            Assert.Equal(CaptureGuidance.ParseFailed, ordinary.ReasonCode);
        }
    }

    [Fact]
    public async Task Native_graphics_queries_check_both_ends_without_starting_the_command()
    {
        UseReplay("fixture.exe", nativeGpu: true);
        UseFrameSampler();
        var commands = 0;
        try
        {
            foreach (var switched in new[] { false, true })
            {
                var driver = new GpuReplayTests.Replay(switched: switched);
                NvidiaTelemetry.Override = new(driver, _ =>
                {
                    commands++;
                    return new(-1, "", "");
                }, _ => true);
                Assert.Equal("PCIe 4.0 x16", HardwareInfoService.GetPcieLinkText());
                var run = await CaptureAsync(
                    new CaptureRequest("fixture", DurationSec: 1, IncludeBackground: false), CancellationToken.None);
                Assert.Null(run.Error);
                Assert.Equal(2, driver.AdapterLookups);
                Assert.NotNull(driver.LastAdapter);
                Assert.Equal(!switched, run.GpuTelemetryMatchesTarget == true);
                Assert.Equal(!switched, run.Gpu is { SystemWide: false, UtilizationPercent: 42 });
                Assert.Equal("Adapter", GpuTelemetryService.Read(allowCache: false).Reading?.Name);
            }
            Assert.Equal(0, commands);
        }
        finally { NvidiaTelemetry.Override = null; }
    }

    [Theory]
    [InlineData("before")]
    [InlineData("start-time")]
    [InlineData("session")]
    [InlineData("path")]
    [InlineData("gone")]
    public async Task Reused_or_unverifiable_capture_target_cannot_inherit_a_graphics_match(string damage)
    {
        UseReplay("arena.exe", nativeGpu: true);
        var path = Path.GetFullPath(@"C:\fixture\arena.exe");
        var changed = false;
        var sampled = false;
        _sources = _sources with
        {
            ReadInstance = _ => !changed ? (path, 10L, 1u) : damage switch
            {
                "path" => (@"C:\different\arena.exe", 10L, 1u),
                "session" => (path, 10L, 2u),
                "gone" => null,
                _ => (path, 20L, 1u)
            },
            IsForeground = _ => { if (damage == "before") changed = true; return true; },
            CaptureFrames = (_, pid, _, _, csv, _) =>
            {
                sampled = true;
                changed = true;
                WriteGeneratedCsv(csv, pid!.Value, 60);
                return Task.FromResult(new PresentMonSampler.CaptureOutcome(true));
            }
        };
        NvidiaTelemetry.Override = new(new GpuReplayTests.Replay(), _ => throw new InvalidOperationException(), _ => true);
        try
        {
            var run = await CaptureAsync(new("arena", GamePath: path, DurationSec: 1,
                IncludeBackground: false, RequireForeground: true), CancellationToken.None);
            Assert.Equal(damage != "before", sampled);
            Assert.Equal("process-changed", run.ReasonCode);
            Assert.Null(run.GpuTelemetryMatchesTarget);
            Assert.False(File.Exists(run.JsonPath));
        }
        finally { NvidiaTelemetry.Override = null; }
    }

    [Fact]
    public async Task End_probe_waits_for_the_actual_trace_even_without_resource_timeline()
    {
        UseReplay("fixture.exe", nativeGpu: true);
        var read = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var moved = false;
        var driver = new GpuReplayTests.Replay
        {
            OnRead = () => read.TrySetResult(),
            AdapterMoved = () => Volatile.Read(ref moved)
        };
        NvidiaTelemetry.Override = new(driver, _ => throw new InvalidOperationException(), _ => true);
        try
        {
            _sources = _sources with
            {
                CaptureFrames = async (_, _, _, _, csv, ct) =>
                {
                    await read.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                    await Task.Delay(160, ct);
                    Volatile.Write(ref moved, true);
                    WriteFrameCsv(csv);
                    return new(true);
                }
            };
            var run = await CaptureAsync(
                new("fixture", DurationSec: 1, IncludeBackground: false), CancellationToken.None);
            Assert.Null(run.Error);
            Assert.Equal(2, driver.AdapterLookups);
            Assert.Null(run.GpuTelemetryMatchesTarget);
            Assert.Null(run.Gpu);
        }
        finally { NvidiaTelemetry.Override = null; }
    }

    [Fact]
    public async Task Capture_success_persists_run_json_and_roundtrips()
    {
        UseReplay();
        var gpu = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cpu = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _sources = _sources with
        {
            CaptureFrames = async (_, _, _, _, csv, ct) =>
            {
                WriteFrameCsv(csv);
                await Task.WhenAll(gpu.Task, cpu.Task).WaitAsync(TimeSpan.FromSeconds(5), ct);
                return new(true);
            },
            UnboundGpu = () => { gpu.TrySetResult(); return GpuSnapshot(); },
            OpenMetrics = () =>
                new MetricsSampler(TimeSpan.FromMilliseconds(20), capacity: 64,
                    readOverride: () => { cpu.TrySetResult(); return new(DateTime.Now, 12.5, null, null, null, null); })
        };

        var run = await CaptureAsync(
            new CaptureRequest("test-target", DurationSec: 1, Label: "idle"), CancellationToken.None);

        Assert.Null(run.Error);
        Assert.Null(run.ReasonCode);
        Assert.Equal(90, run.Frames);
        Assert.Equal(60, run.AvgFps, 1);
        Assert.StartsWith("capture-", run.Id);
        Assert.Equal("idle", run.Label);
        Assert.EndsWith("frames.csv", run.CsvPath, StringComparison.Ordinal);
        Assert.True(File.Exists(run.CsvPath), "原始帧 CSV 应落盘");
        Assert.True(File.Exists(run.JsonPath), "run.json 应落盘");
        Assert.NotNull(run.Gpu);
        Assert.True(run.Gpu!.Samples >= 1, "采样窗口内应有显卡读数");
        Assert.Equal("Test GPU", run.Gpu.Name);
        Assert.Equal(55, run.Gpu.UtilizationPercent);
        Assert.NotNull(run.Background);
        Assert.True(run.Background!.Samples > 0, "后台负载应有读数");
        Assert.Equal(12.5, run.Background.AvgCpuPercent);

        var restored = JsonSerializer.Deserialize<CaptureRun>(
            File.ReadAllText(run.JsonPath), CaptureOrchestrator.JsonOpts);
        Assert.NotNull(restored);
        Assert.Equal(run.Id, restored!.Id);
        Assert.Equal(run.Frames, restored.Frames);
        Assert.Equal(run.AvgFps, restored.AvgFps);
        Assert.Equal(run.Label, restored.Label);
        Assert.Equal(run.Gpu.Samples, restored.Gpu!.Samples);
    }

    [Fact]
    public async Task Capture_success_persists_loss_timing_and_target_identity_with_optional_context()
    {
        UseReplay("DeltaForceClient-Win64-Shipping.exe");
        var observedAt = DateTimeOffset.UtcNow;
        var gpuReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bgReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _sources = _sources with
        {
            UnboundGpu = () =>
            {
                gpuReady.TrySetResult();
                return GpuSnapshot();
            },
            OpenMetrics = () =>
                new MetricsSampler(TimeSpan.FromMilliseconds(20), capacity: 64,
                    readOverride: () =>
                    {
                        bgReady.TrySetResult();
                        return new MetricSample(DateTime.Now, 15, 50, 90, 1000, 2000);
                    }),
            IsForeground = _ => true,
            CaptureFrames = async (_, _, _, _, csv, ct) =>
            {
                WriteFrameCsv(csv);
                // Deterministically wait for both independent GPU and background probes to record their first sample.
                await Task.WhenAll(gpuReady.Task, bgReady.Task).WaitAsync(TimeSpan.FromSeconds(5), ct);
                return new PresentMonSampler.CaptureOutcome(true, LostEvents: 21)
                {
                    SampleStartedAt = observedAt,
                    SampleElapsedMs = 1010
                };
            }
        };
        var game = Path.Combine(_root, "DeltaForceClient-Win64-Shipping.exe");

        var run = await CaptureAsync(new("delta", GamePath: game, DurationSec: 2,
            IncludeResourceTimeline: true, RequireForeground: true), CancellationToken.None);

        Assert.Null(run.Error);
        Assert.Equal(SessionConditionRules.CaptureGame(game, null).GameKey, run.GameKey);
        Assert.Equal(Environment.ProcessId, run.TargetProcessId);
        Assert.Equal(observedAt, run.SampleStartedAt);
        Assert.Equal(1010, run.SampleElapsedMs);
        Assert.Equal(21, run.EventsLost);
        Assert.False(run.ForegroundInterrupted);
        Assert.Null(run.GpuTelemetryMatchesTarget);
        Assert.Null(run.ResourceTimelineAligned);
        Assert.NotEmpty(run.ResourceTimeline!);
        Assert.NotEmpty(run.GpuTimeline!);
        using var json = JsonDocument.Parse(File.ReadAllText(run.JsonPath));
        Assert.Equal(21, json.RootElement.GetProperty("eventsLost").GetInt64());
        Assert.Equal(Environment.ProcessId, json.RootElement.GetProperty("targetProcessId").GetInt32());
    }

    [Fact]
    public async Task Context_offsets_follow_the_csv_clock_even_when_wall_clock_start_differs()
    {
        UseReplay("delta.exe");
        var read = new TaskCompletionSource<double>(TaskCreationOptions.RunContinuationsAsynchronously);
        _sources = _sources with
        {
            UnboundGpu = () =>
            {
                read.TrySetResult(Stopwatch.GetTimestamp() * (1000d / Stopwatch.Frequency));
                return GpuSnapshot();
            },
            CaptureFrames = async (_, pid, _, _, csv, ct) =>
            {
                var at = await read.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                var origin = Math.Round(at) - 80;
                var frames = new[] { "ProcessID,SwapChainAddress,CPUStartQPCTimeInMs,MsBetweenPresents,DisplayedTime" }
                    .Concat(Enumerable.Range(1, 60).Select(i =>
                        FormattableString.Invariant($"{pid},0x20,{origin + i * 2},2,2")));
                await File.WriteAllLinesAsync(csv, frames, ct);
                await Task.Delay(100, ct);
                return new(true) { SampleStartedAt = DateTimeOffset.UtcNow.AddHours(-1) };
            }
        };

        var run = await CaptureAsync(new("delta", DurationSec: 1,
            IncludeBackground: false, IncludeResourceTimeline: true), CancellationToken.None);

        Assert.Null(run.Error);
        Assert.True(run.ResourceTimelineAligned);
        // v2 samples the GPU repeatedly during the trace, so a fast injected clock
        // can legitimately produce more than one reading. Check the first reading
        // against the CSV-derived origin and keep every reading inside that trace.
        var timeline = run.GpuTimeline!;
        Assert.NotEmpty(timeline);
        Assert.InRange(timeline[0].OffsetMs, 50, 110);
        Assert.All(timeline, sample => Assert.InRange(sample.OffsetMs, 50, 120));
    }

    [Fact]
    public async Task Named_cli_capture_keeps_multichain_totals_while_game_capture_refuses_ambiguity()
    {
        UseReplay("fixture.exe");
        _sources = _sources with
        {
            CaptureFrames = (_, pid, _, _, csv, _) =>
            {
                var rows = new[] { "ProcessID,SwapChainAddress,TimeInMs,FrameTime,DisplayedTime" }
                    .Concat(Enumerable.Range(1, 60).SelectMany(i => new[]
                        { $"{pid},0x20,{i * 10},10,10", $"{pid},0x21,{i * 10},10,10" }));
                File.WriteAllLines(csv, rows);
                return Task.FromResult(new PresentMonSampler.CaptureOutcome(true));
            }
        };
        var named = new CaptureRequest("fixture", DurationSec: 1, IncludeBackground: false, IncludeGpu: false);

        var raw = await CaptureAsync(named, CancellationToken.None);
        Assert.Null(raw.Error);
        Assert.Equal(120, raw.Frames);

        var game = await CaptureAsync(named with { GamePath = Path.Combine(_root, "fixture.exe") },
            CancellationToken.None);
        Assert.NotNull(game.Error);
        Assert.Equal(0, game.Frames);
    }

    [Fact]
    public async Task Replay_cannot_bypass_the_same_identity_check_as_a_live_capture()
    {
        UseReplay("other.exe");
        _sources = _sources with { CaptureFrames = (_, _, _, _, _, _) => throw new InvalidOperationException() };

        var run = await CaptureAsync(new("fixture", GamePath: Path.Combine(_root, "fixture.exe")), default);

        Assert.Equal("process-changed", run.ReasonCode);
        Assert.False(File.Exists(run.CsvPath));
        Assert.False(File.Exists(run.JsonPath));
    }

    [Fact]
    public async Task Adapter_lookup_failure_reuses_one_background_sample_without_game_attribution()
    {
        UseReplay("fixture.exe");
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        _sources = _sources with
        {
            UnboundGpu = null,
            FindAdapter = _ => throw new IOException("adapter unavailable"),
            OpenMetrics = () => new(null, 1, () =>
            {
                Interlocked.Increment(ref reads);
                ready.TrySetResult();
                return new(DateTime.Now, 20, 40, 75, 3 * 1048576, null);
            }),
            CaptureFrames = async (_, _, _, _, csv, token) =>
            {
                WriteFrameCsv(csv);
                await ready.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
                return new(true);
            }
        };
        var run = await CaptureAsync(new("fixture", DurationSec: 1, IncludeResourceTimeline: true), default);

        Assert.Null(run.Error);
        Assert.Equal(1, reads);
        Assert.Null(run.GpuTelemetryMatchesTarget);
        Assert.True(run.Gpu is { SystemWide: true, UtilizationPercent: 75, MemoryUsedMb: 3, Samples: 1 });
        Assert.Equal(Assert.Single(run.ResourceTimeline!).OffsetMs, Assert.Single(run.GpuTimeline!).OffsetMs);
        Assert.Contains(Assert.Single(OperationDiagnostics.Read(_root).Operations).Items!,
            item => item.Id == "adapter" && item.Outcome == "skipped");
    }

    [Fact]
    public async Task A_single_same_named_process_with_the_wrong_path_is_rejected()
    {
        _sources = _sources with { CaptureFrames = (_, _, _, _, _, _) => throw new InvalidOperationException("Must not capture") };
        using var self = Process.GetCurrentProcess();
        var target = Path.Combine(_root, self.ProcessName + ".exe");

        var run = await CaptureAsync(new(self.ProcessName, GamePath: target, DurationSec: 1),
            CancellationToken.None);

        Assert.Equal("no-process", run.ReasonCode);
        Assert.Equal(CaptureGuidance.Describe(CaptureGuidance.NoProcess), run.Error);
    }

    [Fact]
    public void Other_cpu_is_normalized_and_unknown_without_a_process_baseline()
    {
        Assert.Equal(35, CaptureOrchestrator.EstimateOtherCpu(60, TimeSpan.FromSeconds(3),
            TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(2), 4));
        Assert.Null(CaptureOrchestrator.EstimateOtherCpu(60, null, TimeSpan.FromSeconds(5),
            TimeSpan.FromSeconds(2), 4));
        Assert.Null(CaptureOrchestrator.EstimateOtherCpu(60, TimeSpan.FromSeconds(6),
            TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(2), 4));
    }

    [Fact]
    public async Task Capture_without_sampler_fails_with_clear_reason()
    {
        _sources = _sources with { LocateSampler = () => null };

        var run = await CaptureAsync(
            new CaptureRequest("test-target", DurationSec: 1), CancellationToken.None);

        Assert.Equal("no-sampler", run.ReasonCode);
        Assert.NotNull(run.Error);
        Assert.Contains("采样器", run.Error);
        Assert.Equal(0, run.Frames);
        Assert.False(File.Exists(run.JsonPath), "失败路径不落 run.json（诊断走 operations 回执）");
    }

    [Fact]
    public async Task Capture_without_target_process_reports_reason()
    {
        _sources = _sources with { FindTarget = _ => (null, "没有找到正在运行的 test-target。") };

        var run = await CaptureAsync(
            new CaptureRequest("test-target", DurationSec: 1), CancellationToken.None);

        Assert.Equal("no-process", run.ReasonCode);
        Assert.Equal("没有找到正在运行的 test-target。", run.Error);
    }

    [Fact]
    public async Task Capture_sampler_failure_is_classified()
    {
        UseReplay();
        _sources = _sources with
        {
            CaptureFrames = (_, _, _, _, _, _) =>
                Task.FromResult(new PresentMonSampler.CaptureOutcome(false))
        };

        var run = await CaptureAsync(
            new CaptureRequest("test-target", DurationSec: 1), CancellationToken.None);

        Assert.Equal("sample-failed", run.ReasonCode);
        Assert.NotNull(run.Error);
    }

    /// <summary>
    /// 真机形态：采样会话建立成功、PresentMon 退出码 0、丢 13 万条 ETW 事件、0 行 CSV。
    /// 这种情况必须与「目标进程没在渲染」分开说，否则用户拿到的建议是错的（换机器而不是换会话）。
    /// </summary>
    [Fact]
    public async Task Capture_with_lost_etw_events_is_reported_as_blocked()
    {
        UseReplay();
        _sources = _sources with
        {
            CaptureFrames = (_, _, _, _, _, _) =>
                Task.FromResult(new PresentMonSampler.CaptureOutcome(false, CaptureGuidance.EventsLost, 139655))
        };

        var run = await CaptureAsync(
            new CaptureRequest("test-target", DurationSec: 1), CancellationToken.None);

        Assert.Equal("etw-events-lost", run.ReasonCode);
        Assert.NotNull(run.Error);
        Assert.Contains("139,655", run.Error!);
        Assert.Contains("一帧都没拿到", run.Error!);
        Assert.Contains("反作弊", run.Error!);
        Assert.NotEqual(CaptureGuidance.Describe(CaptureGuidance.SampleFailed), run.Error);
    }

    [Fact]
    public async Task Capture_permission_denied_keeps_its_own_reason()
    {
        UseReplay();
        _sources = _sources with
        {
            CaptureFrames = (_, _, _, _, _, _) =>
                Task.FromResult(new PresentMonSampler.CaptureOutcome(false, CaptureGuidance.NoPermission))
        };

        var run = await CaptureAsync(
            new CaptureRequest("test-target", DurationSec: 1), CancellationToken.None);

        Assert.Equal("no-permission", run.ReasonCode);
        Assert.Contains("管理员", run.Error!);
    }

    [Fact]
    public async Task Capture_unknown_columns_report_sampler_incompatible()
    {
        UseReplay();
        UseFrameSampler(header: "foo,bar");

        var run = await CaptureAsync(
            new CaptureRequest("test-target", DurationSec: 1), CancellationToken.None);

        Assert.Equal("incompatible-sampler", run.ReasonCode);
        Assert.Contains("不兼容", run.Error);
        Assert.True(File.Exists(run.CsvPath), "列名不兼容时原始 CSV 应保留供排查");
    }

    [Fact]
    public async Task Capture_too_few_frames_is_parse_failure()
    {
        UseReplay();
        UseFrameSampler(frames: 3);

        var run = await CaptureAsync(
            new CaptureRequest("test-target", DurationSec: 1), CancellationToken.None);

        Assert.Equal("parse-failed", run.ReasonCode);
        Assert.Contains("不足", run.Error);
    }

    [Fact]
    public async Task Capture_rejects_second_concurrent_capture()
    {
        UseReplay();
        var inGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _sources = _sources with
        {
            CaptureFrames = async (_, _, _, _, csv, _) =>
            {
                WriteFrameCsv(csv);
                inGate.SetResult();
                await release.Task;
                return new PresentMonSampler.CaptureOutcome(true);
            }
        };

        _sources = _sources with
        {
            UnboundGpu = GpuSnapshot,
            OpenMetrics = () => new(null, 1,
                () => new(DateTime.Now, 10, 20, null, null, null))
        };
        var request = new CaptureRequest("test-target", DurationSec: 1);
        var first = CaptureAsync(request, CancellationToken.None);
        try
        {
            // Preparation can fail before the sampler is entered. Surface that failure immediately.
            if (await Task.WhenAny(inGate.Task, first).WaitAsync(TimeSpan.FromSeconds(5)) == first)
                Assert.Fail("First capture ended before entering the sampler: " + (await first).Error);
            var second = await CaptureAsync(request, CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("busy", second.ReasonCode);
        }
        finally { release.TrySetResult(); }
        var firstResult = await first.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(firstResult.Error);
    }

    [Fact]
    public async Task Fallback_context_cannot_extend_past_actual_trace_duration()
    {
        UseReplay("fixture.exe");
        var start = DateTimeOffset.UtcNow;
        _sources = _sources with
        {
            UnboundGpu = () => GpuSnapshot() with { At = start.AddMilliseconds(750) },
            CaptureFrames = (_, _, _, _, csv, _) =>
            {
                WriteFrameCsv(csv);
                return Task.FromResult(new PresentMonSampler.CaptureOutcome(true)
                    { SampleStartedAt = start, SampleElapsedMs = 500 });
            }
        };
        var run = await CaptureAsync(
            new("fixture", DurationSec: 1, IncludeBackground: false, IncludeResourceTimeline: true), default);

        Assert.Null(run.Error);
        Assert.Equal(500, run.SampleElapsedMs);
        Assert.Null(run.ResourceTimelineAligned);
        Assert.Null(run.Gpu);
        Assert.Null(run.GpuTimeline);
    }

    [Fact]
    public async Task Gpu_probes_continue_into_a_successful_retry_after_the_requested_duration()
    {
        UseReplay("retry.exe");
        var second = new TaskCompletionSource<double>(TaskCreationOptions.RunContinuationsAsynchronously);
        int probes = 0;
        _sources = _sources with
        {
            GpuDurationSeconds = null,
            UnboundGpu = () =>
            {
                var number = Interlocked.Increment(ref probes);
                if (number == 2) second.TrySetResult(Stopwatch.GetTimestamp() * (1000d / Stopwatch.Frequency));
                var snapshot = GpuSnapshot();
                return snapshot with { Reading = snapshot.Reading! with { UtilizationPercent = number * 10 } };
            },
            CaptureFrames = async (_, _, _, _, csv, ct) =>
            {
                // One second was spent on an empty first attempt. Only the second read is in the retry.
                var at = await second.Task.WaitAsync(TimeSpan.FromSeconds(6), ct);
                WriteFrameCsv(csv);
                return new(true) { AttemptStartQpcMs = at - 200, SampleElapsedMs = 500 };
            }
        };

        var run = await CaptureAsync(new("retry", DurationSec: 1,
            IncludeBackground: false, IncludeResourceTimeline: true), default);
        Assert.Null(run.Error);
        var sample = Assert.Single(run.GpuTimeline!);
        Assert.Equal(20, sample.UtilizationPercent);
        Assert.InRange(sample.OffsetMs, 150, 250);
        Assert.Null(run.ResourceTimelineAligned);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Csv_origin_tolerance_must_not_admit_probes_outside_the_successful_attempt(bool before)
    {
        UseReplay("clip.exe");
        var read = new TaskCompletionSource<double>(TaskCreationOptions.RunContinuationsAsynchronously);
        int probes = 0;
        _sources = _sources with
        {
            UnboundGpu = () =>
            {
                Interlocked.Increment(ref probes);
                read.TrySetResult(Stopwatch.GetTimestamp() * (1000d / Stopwatch.Frequency));
                return GpuSnapshot();
            },
            CaptureFrames = async (_, pid, _, _, csv, ct) =>
            {
                var at = await read.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                var origin = Math.Round(at) - 80;
                var frames = new[] { "ProcessID,SwapChainAddress,CPUStartQPCTimeInMs,MsBetweenPresents,DisplayedTime" }
                    .Concat(Enumerable.Range(1, 60).Select(i =>
                        FormattableString.Invariant($"{pid},0x20,{origin + i * 2},2,2")));
                await File.WriteAllLinesAsync(csv, frames, ct);
                await Task.Delay(100, ct);
                return new(true) { AttemptStartQpcMs = before ? at + 30 : at - 100, SampleElapsedMs = 60 };
            }
        };
        var run = await CaptureAsync(new("clip", DurationSec: 1,
            IncludeBackground: false, IncludeResourceTimeline: true), default);
        Assert.Null(run.Error);
        Assert.Equal(1, probes); // A 40 ms probe budget is shorter than the two-second cadence.
        Assert.Null(run.GpuTimeline);
        Assert.Null(run.Gpu);
        Assert.Null(run.ResourceTimelineAligned);
    }

    [Fact]
    public async Task Relative_trace_uses_the_successful_attempt_clock_without_claiming_frame_alignment()
    {
        UseReplay("fixture.exe");
        var reading = new TaskCompletionSource<double>(TaskCreationOptions.RunContinuationsAsynchronously);
        _sources = _sources with
        {
            UnboundGpu = () =>
            {
                reading.TrySetResult(Stopwatch.GetTimestamp() * (1000d / Stopwatch.Frequency));
                return GpuSnapshot();
            },
            CaptureFrames = async (_, _, _, _, csv, ct) =>
            {
                var at = await reading.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                WriteFrameCsv(csv);
                return new(true)
                {
                    SampleStartedAt = DateTimeOffset.UtcNow.AddHours(-1),
                    SampleElapsedMs = 1000,
                    AttemptStartQpcMs = at - 200
                };
            }
        };

        var run = await CaptureAsync(new("fixture", DurationSec: 1,
            IncludeResourceTimeline: true, IncludeBackground: false), default);
        Assert.Null(run.Error);
        Assert.Null(run.ResourceTimelineAligned);
        Assert.InRange(Assert.Single(run.GpuTimeline!).OffsetMs, 150, 250);
    }

    [Fact]
    public async Task Cancellation_at_the_end_of_a_noncooperative_sampler_cannot_publish_success()
    {
        UseReplay("fixture.exe");
        using var cancellation = new CancellationTokenSource();
        _sources = _sources with
        {
            CaptureFrames = (_, _, _, _, csv, _) =>
            {
                WriteFrameCsv(csv);
                cancellation.Cancel();
                return Task.FromResult(new PresentMonSampler.CaptureOutcome(true));
            }
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CaptureAsync(
            new("fixture", DurationSec: 1, IncludeBackground: false, IncludeGpu: false), cancellation.Token));
        Assert.Empty(Directory.EnumerateFiles(_root, "run.json", SearchOption.AllDirectories));
        Assert.Equal("cancelled", Assert.Single(OperationDiagnostics.Read(_root).Operations).Outcome);
    }

    [Fact]
    public async Task Optional_gpu_failure_keeps_render_evidence_without_fabricated_readings()
    {
        UseReplay("fixture.exe");
        UseFrameSampler();
        _sources = _sources with { UnboundGpu = () => throw new IOException("driver offline") };
        var run = await CaptureAsync(new("fixture", DurationSec: 1,
            IncludeBackground: false, IncludeResourceTimeline: true), default);

        Assert.Null(run.Error);
        Assert.Equal(90, run.Frames);
        Assert.Null(run.Gpu);
        Assert.Null(run.GpuTimeline);
        Assert.Null(run.GpuTelemetryMatchesTarget);
        Assert.True(File.Exists(run.JsonPath));
        var receipt = Assert.Single(OperationDiagnostics.Read(_root).Operations);
        Assert.Contains(receipt.Items!, item => item.Id == "gpu" && item.Outcome == "skipped");
    }

    [Fact]
    public async Task Cancellation_does_not_publish_a_trace_or_poison_the_next_capture()
    {
        UseReplay("fixture.exe");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _sources = _sources with
        {
            CaptureFrames = async (_, _, _, _, _, token) =>
            {
                started.TrySetResult();
                await Task.Delay(Timeout.Infinite, token);
                return new(true);
            },
            UnboundGpu = GpuSnapshot
        };
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var request = new CaptureRequest("fixture", DurationSec: 1, IncludeBackground: false);
        var task = CaptureAsync(request, cancellation.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Empty(Directory.EnumerateFiles(_sources.CapturesRoot, "run.json", SearchOption.AllDirectories));
        Assert.Equal("cancelled", Assert.Single(OperationDiagnostics.Read(_root).Operations).Outcome);

        UseFrameSampler();
        Assert.Null((await CaptureAsync(request, default)).Error);
    }

    [Fact]
    public async Task Disabled_gpu_also_omits_gpu_fields_from_the_resource_timeline()
    {
        UseReplay("fixture.exe");
        var sampled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _sources = _sources with
        {
            OpenMetrics = () => new(null, 2, () =>
            {
                sampled.TrySetResult();
                return new(DateTime.Now, 30, 60, 75, 1024, 2048);
            }),
            CaptureFrames = async (_, _, _, _, csv, token) =>
            {
                WriteFrameCsv(csv);
                await sampled.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
                return new(true);
            }
        };
        var run = await CaptureAsync(new("fixture", DurationSec: 1,
            IncludeGpu: false, IncludeResourceTimeline: true), default);

        Assert.Null(run.Error);
        var row = Assert.Single(run.ResourceTimeline!);
        Assert.Equal(30, row.CpuPercent);
        Assert.Null(row.GpuPercent);
        Assert.Null(row.VramTotalBytes);
        Assert.Null(row.VramUsedBytes);
    }

    [Fact]
    public async Task Capture_gpu_disabled_skips_telemetry()
    {
        UseReplay();
        UseFrameSampler();
        var gpuReads = 0;
        _sources = _sources with { UnboundGpu = () => { gpuReads++; return GpuSnapshot(); } };

        var run = await CaptureAsync(
            new CaptureRequest("test-target", DurationSec: 1, IncludeGpu: false), CancellationToken.None);

        Assert.Null(run.Error);
        Assert.Null(run.Gpu);
        Assert.Equal(0, gpuReads);
        Assert.NotNull(run.Background);
    }

    [Fact]
    public async Task Capture_gpu_with_no_readings_is_null_not_zero_mean()
    {
        UseReplay();
        UseFrameSampler();
        _sources = _sources with
        {
            UnboundGpu = () => new GpuTelemetrySnapshot(
                null, GpuVerdict.Unavailable, DateTimeOffset.Now, "no nvidia-smi")
        };

        var run = await CaptureAsync(
            new CaptureRequest("test-target", DurationSec: 1), CancellationToken.None);

        Assert.Null(run.Error);
        Assert.Null(run.Gpu);
    }

    [Fact]
    public async Task PresentMonSampler_returns_false_when_executable_is_untrusted()
    {
        // cmd.exe 有 Microsoft 签名但不在 Intel/NVIDIA 白名单：OpenVerified 拒绝 → 全部参数组合失败。
        var csv = Path.Combine(_root, "out", "frames.csv");
        var outcome = await PresentMonSampler.CaptureAsync(
            Environment.ProcessPath is { } self ? self : "cmd.exe", null, "test-target", 1, csv, CancellationToken.None);

        Assert.False(outcome.Sampled);
        Assert.Null(outcome.FailureReason); // 验签失败不属于 ETW 权限拒绝
        Assert.False(File.Exists(csv));
    }
}

/// <summary>CLI -Capture 的参数校验（不触发真实采样）。</summary>
public sealed class CaptureCliTests
{
    [Fact]
    public void Capture_requires_target()
    {
        using var writer = new StringWriter();
        var exit = CliHost.Run(["-Capture", "-Json"], writer);
        Assert.Equal(1, exit);
        Assert.Contains("-Game", writer.ToString());
    }

    [Fact]
    public void Capture_rejects_game_and_process_name_together()
    {
        using var writer = new StringWriter();
        var exit = CliHost.Run(["-Capture", "-Game", @"C:\fake\game.exe", "-ProcessName", "game", "-Json"], writer);
        Assert.Equal(1, exit);
        Assert.Contains("二选一", writer.ToString());
    }

    [Fact]
    public void Capture_rejects_apply_only_options()
    {
        using var writer = new StringWriter();
        var exit = CliHost.Run(["-Capture", "-ProcessName", "dwm", "-Items", "a,b", "-Json"], writer);
        Assert.Equal(1, exit);
        Assert.Contains("只接受", writer.ToString());
    }
}
