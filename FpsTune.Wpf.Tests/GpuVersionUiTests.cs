using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using FpsTune.Wpf.Core;
using FpsTune.Wpf.Services;
using FpsTune.Wpf.Views;
using Xunit;
using static FpsTune.Wpf.Tests.DlssFeedbackTests;

namespace FpsTune.Wpf.Tests;

[Collection("DLSS feedback UI")]
[Trait("Speed", "Slow")]
public sealed class GpuVersionUiTests
{
    [Fact] public void Compact_dark() => Verify("dark", 1180, 720);
    [Fact] public void Compact_light() => Verify("light", 1180, 720);
    [Fact] public void Full_dark() => Verify("dark", 1360, 860);
    [Fact] public void Full_light() => Verify("light", 1360, 860);

    private static void Verify(string theme, int width, int height,
        [System.Runtime.CompilerServices.CallerMemberName] string test = "")
    {
        if (Environment.GetEnvironmentVariable("FPSTUNE_DLSS_UI_TEST_CHILD") != "1")
        {
            RunIsolated(test, typeof(GpuVersionUiTests));
            return;
        }
        ReadabilityAndFramesUiTests.RunUi((app, root) =>
        {
            var path = AppState.GamePath!;
            var profile = StateStore.AddGame(path);
            var gameKey = ConsoleDashboardData.GameKey(path);
            var data = GameContextStoreTests.CurrentSnapshot(path);
            data["hardware"] = JsonNode.Parse("""
                {"cpu":"8 Core CPU","gpu":"AMD Radeon Graphics","ramGB":32,"os":"Windows 11","isLaptop":false,"isAdmin":false}
                """);
            StateStore.SaveDetectForGame(profile.Id, data);
            StateStore.SaveDetectMetaForGame(profile.Id, StateStore.CurrentDetectMeta(DateTime.Now, 100));
            Assert.NotNull(StateStore.LoadCurrentDetection(path));
            var counters = new MetricSample(DateTime.Now, 15, 33, 57, 2048d * 1048576, null);
            GpuTelemetryService.ReadOverride = () => GpuTelemetryService.FromCounters(counters);
            GpuIdentityService.DeviceIdsOverride = () => [];
            GainArchiveService.FingerprintOverride = () => "gpu|32.0.4|cpu|16";
            GainArchiveService.MachineKeyOverride = () => "local-test";
            GainEnvironment.ReadOverride = _ => new("32.0.4", "1.3.0", "26100.500");
            var entry = new GainArchiveEntry(Path.GetFileNameWithoutExtension(path), DateTimeOffset.Now.AddDays(-2),
                ["sysmain"], "keep", 144, 150, 4.17, 1.5, 6.8, 3, -3, 6, 6, 60, null, false, "gpu|32.0.3|cpu|16")
            {
                MachineKey = "local-test", GameKey = gameKey, P1Base = 102, P1Test = 105,
                Environment = new("32.0.3", "1.2.0", "26100.410"),
                Setup = new("训练场", "高画质", ComparisonFrameGeneration.Off)
            };
            GainArchiveService.Append(entry);
            var captures = 0;
            ComparisonPlanner.CaptureOverride = (request, _) =>
            {
                Interlocked.Increment(ref captures);
                Assert.True(request.RequireForeground);
                Assert.Equal(path, request.GamePath);
                Assert.Equal(60, request.DurationSec);
                return Task.FromResult(GpuReplayTests.Capture(root, request));
            };
            var writes = 0;
            RegistryHelper.SetOverride = (_, _, _, _, _) => Interlocked.Increment(ref writes);
            RegistryHelper.DeleteOverride = (_, _, _) => Interlocked.Increment(ref writes);
            var window = new MainWindow { MinWidth = width, Width = width, MinHeight = height, Height = height };
            app.MainWindow = window;
            PrepareBackgroundWindow(window);
            try
            {
                ThemeManager.SetModeInstant(theme);
                window.Show();
                window.NavigateTo("games");
                var library = Assert.IsType<GameLibraryView>(window.PageHost.Content);
                PumpUntil(() => library.RetestButton.IsVisible && library.RetestButton.IsEnabled);
                Assert.Contains("32.0.4", library.VersionChanges.Text);
                Assert.Contains("1.3.0", library.VersionChanges.Text);
                Assert.Contains("26100.500", library.VersionChanges.Text);
                library.RetestButton.BringIntoView();
                Snap(window, "games");
                library.RetestButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                PumpUntil(() => !library.Retesting);
                Assert.Equal(1, captures);
                Assert.Contains(Str.T("Str.GainRetestLower"), library.VersionDetail.Text);
                Assert.False(library.RetestButton.IsVisible);
                Snap(window, "retest");
                Assert.Equal(0, writes);

                window.NavigateTo("detect");
                window.UpdateLayout();
                var detect = Assert.IsType<DetectView>(window.PageHost.Content);
                var panel = Assert.Single(ReadabilityAndFramesUiTests.Descendants(detect).OfType<GpuLivePanel>());
                PumpUntil(() => panel.UtilText.Text == "57%");
                App.LiveMetrics.Stop();
                App.LiveMetrics.PublishExternal(counters, new Dictionary<string, string>());
                Assert.Equal("2048 MiB", panel.MemoryText.Text);
                Assert.Equal("—", panel.ThrottleText.Text);
                Assert.Equal("—", panel.TempText.Text);
                Assert.Equal(Str.T("Str.GpuVerdictSystemWide"), panel.GpuVerdictText.Text);
                panel.BringIntoView();
                Snap(window, "detect");

                Directory.CreateDirectory(StutterEvidence.EvidenceRoot);
                File.WriteAllText(Path.Combine(StutterEvidence.EvidenceRoot, "stutter-replay.json"), """
                    {"gameName":"训练场","at":"2026-06-18T14:20:00+08:00","stutterFramesMs":[61.2,55.4],"medianMs":8.3,
                    "fps":120,"p1Low":88,"gpuName":"整机显卡","gpuSystemWide":true,"gpuUtilizationPercent":57,
                    "gpuMemoryUsedMb":2048,"backgroundTop":[]}
                    """);
                var history = new StutterHistoryWindow
                    { Owner = window, MinWidth = width, MinHeight = height, Width = width, Height = height };
                PrepareBackgroundWindow(history);
                history.Show();
                try
                {
                    PumpUntil(() => history.HistoryList.SelectedItem is not null);
                    Assert.Contains("2048 MiB", history.GpuText.Text);
                    Snap(history, "stutter");
                }
                finally { history.Close(); }
            }
            finally
            {
                window.Close();
                ComparisonPlanner.CaptureOverride = null;
                GainEnvironment.ReadOverride = null;
                GainArchiveService.MachineKeyOverride = null;
                GainArchiveService.FingerprintOverride = null;
                GpuIdentityService.DeviceIdsOverride = null;
                GpuTelemetryService.ReadOverride = null;
                RegistryHelper.SetOverride = null;
                RegistryHelper.DeleteOverride = null;
            }
        });

        void Snap(Window host, string page)
        {
            host.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
            host.UpdateLayout();
            Assert.Equal(width, (int)Math.Round(host.ActualWidth));
            Assert.Equal(height, (int)Math.Round(host.ActualHeight));
            var root = (FrameworkElement)host.Content;
            var visual = new DrawingVisual();
            var bounds = new Rect(0, 0, width, height);
            using (var drawing = visual.RenderOpen())
            {
                drawing.DrawRectangle((Brush)root.FindResource("AppBackdropBrush"), null, bounds);
                drawing.DrawRectangle(new VisualBrush(root) { ViewboxUnits = BrushMappingMode.Absolute,
                    Viewbox = new Rect(0, 0, root.ActualWidth, root.ActualHeight), Stretch = Stretch.Fill }, null, bounds);
            }
            var target = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            target.Render(visual);
            var folder = Path.Combine(RepoRoot(), "work", "astra-p2-v2", "screens");
            Directory.CreateDirectory(folder);
            using var stream = File.Create(Path.Combine(folder, $"gpu-{page}-{theme}-{width}x{height}.png"));
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(target));
            png.Save(stream);
        }
    }
}
