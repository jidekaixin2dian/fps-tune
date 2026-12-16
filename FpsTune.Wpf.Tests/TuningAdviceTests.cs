using System.Windows;
using System.Windows.Controls;
using System.Text.Json;
using FpsTune.Wpf.Services;
using FpsTune.Wpf.Views;
using Xunit;

namespace FpsTune.Wpf.Tests;

[Collection("BackupService serial")]
public sealed class TuningAdviceTests
{
    private static CaptureRun Capture() => new("sample", DateTimeOffset.Now, 60, null, 6000, 100, 100, 10, 2,
        null, null, "frames.csv", "run.json", null, null)
    {
        GameKey = "game", TargetProcessId = 37, SampleElapsedMs = 60_000, ForegroundInterrupted = false
    };

    private static FrameCaptureParseResult Trace(double? cpu = 2, double? gpu = 9, bool estimated = false)
    {
        var items = Enumerable.Range(1, 6000).Select(i =>
            new CapturedFrame(i * 10, i is 2000 or 4000 ? 55 : 10, cpu, gpu, 10, CapturedFrameKind.Application)).ToArray();
        return new(new(items, estimated, 60_000, 37, "0x1") { QpcOriginMs = 1_000_000 },
            null, items.Length, ["ProcessID", "SwapChainAddress"]);
    }

    [Fact]
    public void Suggests_gpu_or_cpu_work_only_with_sustained_valid_frame_evidence()
    {
        var capture = Capture();
        var result = TuningAdvice.Evaluate(capture, Trace());
        var gpu = Assert.Single(result.Findings);
        Assert.Equal(TuningAdviceKind.Gpu, gpu.Kind);
        Assert.Null(result.RenderedFps);
        Assert.Null(result.DisplayedFps);
        var cpu = Assert.Single(TuningAdvice.Evaluate(capture, Trace(cpu: 9, gpu: 2)).Findings);
        Assert.Equal(TuningAdviceKind.Cpu, cpu.Kind);
        Assert.Empty(TuningAdvice.Evaluate(capture, Trace(gpu: null)).Findings);
        Assert.Empty(TuningAdvice.Evaluate(capture with { EventsLost = 2 }, Trace()).Findings);
        Assert.Empty(TuningAdvice.Evaluate(capture with { ForegroundInterrupted = true }, Trace()).Findings);
        Assert.Empty(TuningAdvice.Evaluate(capture with { TargetProcessId = 38 }, Trace()).Findings);
        Assert.Empty(TuningAdvice.Evaluate(capture, Trace(estimated: true)).Findings);
    }

    [Fact]
    public void Short_new_record_does_not_hide_the_latest_usable_trace()
    {
        var root = Path.Combine(Path.GetTempPath(), "fpstune-advice-history-" + Guid.NewGuid().ToString("N"));
        var previous = UserDataPaths.RootOverride;
        UserDataPaths.RootOverride = root;
        try
        {
            WriteCapture("capture-20261130-140000", 60_000);
            WriteCapture("capture-20261130-140100", 2000);

            var advice = Assert.IsType<TuningAdviceResult>(TuningAdvice.FindLatestResult("game", CancellationToken.None));
            Assert.Equal("capture-20261130-140000", advice.Run.Id);
            Assert.Equal(TuningAdviceKind.Gpu, Assert.Single(advice.Findings).Kind);
        }
        finally
        {
            UserDataPaths.RootOverride = previous;
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }

        static void WriteCapture(string id, int spanMs)
        {
            var dir = Path.Combine(CaptureOrchestrator.CapturesRoot, id);
            Directory.CreateDirectory(dir);
            var csv = Path.Combine(dir, "frames.csv");
            var json = Path.Combine(dir, "run.json");
            var rows = new[] { "ProcessID,SwapChainAddress,CPUStartQPCTimeInMs,FrameTime,CPUBusy,GPUBusy,DisplayedTime" }
                .Concat(Enumerable.Range(1, spanMs / 10).Select(i => $"37,0x20,{1_000_000 + i * 10},10,3,9,10"));
            File.WriteAllLines(csv, rows);
            File.WriteAllText(json, JsonSerializer.Serialize(Capture() with
            {
                Id = id, CsvPath = csv, JsonPath = json, Frames = spanMs / 10, ResourceTimelineAligned = true
            }, CaptureOrchestrator.JsonOpts));
        }
    }

    [Fact]
    public void Timeline_findings_require_two_nearby_samples_and_gpu_identity()
    {
        var reason = Str.T("Str.GpuThrottleThermal");
        var capture = Capture() with
        {
            ResourceTimelineAligned = true,
            GpuTimeline = [new(20_500, 90, 96, 85, 120, 2400, [reason]), new(40_500, 90, 95, 87, 121, 2370, [reason])],
            ResourceTimeline =
            [
                new(20_250, 47, 94, 92, null, null, 800 * 1024 * 1024, 20, 18),
                new(39_900, 51, 95, 90, null, null, 720 * 1024 * 1024, 18, 17),
                new(55_000, 70, 95, 91, null, null, 712 * 1024 * 1024, 50, 20),
            ],
        };
        var unknown = TuningAdvice.Evaluate(capture, Trace()).Findings.Select(finding => finding.Kind).ToArray();
        Assert.Contains(TuningAdviceKind.Memory, unknown);
        Assert.Contains(TuningAdviceKind.OtherCpu, unknown);
        Assert.DoesNotContain(TuningAdviceKind.Thermal, unknown);
        Assert.DoesNotContain(TuningAdviceKind.Vram, unknown);

        var known = TuningAdvice.Evaluate(capture with { GpuTelemetryMatchesTarget = true }, Trace()).Findings;
        Assert.Contains(known, finding => finding.Kind == TuningAdviceKind.Thermal);
        Assert.Contains(known, finding => finding.Kind == TuningAdviceKind.Vram);
        var unaligned = TuningAdvice.Evaluate(capture with { ResourceTimelineAligned = null }, Trace()).Findings;
        Assert.DoesNotContain(unaligned, finding => finding.Kind == TuningAdviceKind.Memory);
    }

    [Fact]
    public void Cap_reading_distinguishes_unlimited_unknown_inherited_and_a_real_overlap()
    {
        var saved = new GameVideoConfig("config.ini", DateTime.Now, "sha", new() { ["fps"] = "120", ["vsync"] = "1" });
        var driver = new DisplayQualityService.DrsAdvancedSnapshot(true,
            [new(DisplayQualityService.FrameRateLimitId, NvdrsSettingState.Inherited, 90, 0)]);
        var settings = TuningLimitSnapshot.Read(saved, driver);
        Assert.Equal(120, settings.KnownGameFps);
        Assert.Equal(90, settings.KnownDriverFps);
        Assert.True(settings.PossibleConflict);
        Assert.Equal(Str.T("Str.TuningUnknown"), settings.DriverSync);

        Assert.False(TuningLimitSnapshot.Read(saved with { Values = new() { ["fps"] = "0" } }, driver).PossibleConflict);
        Assert.Null(TuningLimitSnapshot.Read(saved, null).KnownDriverFps);
        Assert.Equal(Str.T("Str.TuningAdviceInherited"),
            TuningLimitSnapshot.Read(saved, new(false, [])).DriverCap);
    }
}

[Collection("DLSS feedback UI")]
[Trait("Speed", "Slow")]
public sealed class TuningAdviceUiTests
{
    [Fact]
    public void Delta_default_advice_tab_renders_both_themes_and_driver_is_reachable()
    {
        if (Environment.GetEnvironmentVariable("FPSTUNE_DLSS_UI_TEST_CHILD") != "1")
        {
            DlssFeedbackTests.RunIsolated(testType: typeof(TuningAdviceUiTests));
            return;
        }
        ReadabilityAndFramesUiTests.RunUi((app, root) =>
        {
            var previousApi = DisplayQualityService.ApiOverride;
            var previousPath = AppState.GamePath;
            var exe = Path.Combine(root, "DeltaForceClient-Win64-Shipping.exe");
            var ini = Path.Combine(root, "GameUserSettings.ini");
            File.WriteAllText(exe, "dummy");
            File.WriteAllText(ini, "[/Script/Engine.GameUserSettings]\nFrameRateLimit=120\nbUseVSync=false\n");
            AppState.GamePath = exe;
            DisplayQualityService.ApiOverride = () =>
            {
                var api = new DisplayQualityTests.FakeNvdrsApi();
                var profile = api.AddProfile("Delta", Path.GetFileName(exe));
                profile.Settings[DisplayQualityService.FrameRateLimitId] = 90;
                return api;
            };
            var view = new GameTuningView(exe, [ini]);
            var window = new Window { Content = view, Width = 860, Height = 580 };
            app.MainWindow = window;
            DlssFeedbackTests.PrepareBackgroundWindow(window);
            window.Show();
            try
            {
                var settings = (TextBlock)view.FindName("AdviceGameSettings");
                var driver = (TextBlock)view.FindName("AdviceDriverSettings");
                DlssFeedbackTests.PumpUntil(() => settings.Text.Contains("120") && driver.Text.Contains("90"));
                Assert.Equal(Visibility.Visible, ((FrameworkElement)view.FindName("AdvicePanel")).Visibility);
                Assert.Single((System.Collections.IEnumerable)((ItemsControl)view.FindName("AdviceFindings")).ItemsSource);
                foreach (var theme in new[] { "light", "dark" })
                {
                    ThemeManager.SetMode(theme);
                    ReadabilityAndFramesUiTests.Render(window, "tuning-advice-" + theme);
                }
                ((Button)view.FindName("AdviceDriverButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal(Visibility.Visible, ((FrameworkElement)view.FindName("DriverPanel")).Visibility);
            }
            finally
            {
                window.Close();
                DisplayQualityService.ApiOverride = previousApi;
                AppState.GamePath = previousPath;
            }
        });
    }
}
