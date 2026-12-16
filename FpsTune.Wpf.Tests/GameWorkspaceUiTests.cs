using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using FpsTune.Wpf.Core;
using FpsTune.Wpf.Services;
using FpsTune.Wpf.Views;
using FpsTune.Wpf.Views.Controls;
using Microsoft.Win32;
using Xunit;
using static FpsTune.Wpf.Tests.DlssFeedbackTests;

namespace FpsTune.Wpf.Tests;

[Collection("DLSS feedback UI")]
[Trait("Speed", "Slow")]
public sealed class GameWorkspaceUiTests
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
            RunIsolated(test, typeof(GameWorkspaceUiTests));
            return;
        }
        ReadabilityAndFramesUiTests.RunUi((app, root) =>
        {
            using var displays = new MultiDisplayColorTests();
            var writes = 0;
            var previousGpu = GpuTelemetryService.ReadOverride;
            var gpu = new GpuReading("NVIDIA GeForce RTX 4060", 42, 2450, 8192, 54, 48, 115, 1575, 8500, 30, 0);
            GpuTelemetryService.ReadOverride = () => new(gpu, GpuTelemetry.Evaluate(gpu), DateTimeOffset.Now, null);
            RegistryHelper.SnapshotOverride = (_, _, _) => new(false, null, RegistryValueKind.None);
            RegistryHelper.KeyExistsOverride = (_, _) => true;
            RegistryHelper.SetOverride = (_, _, _, _, _) => Interlocked.Increment(ref writes);
            RegistryHelper.DeleteOverride = (_, _, _) => Interlocked.Increment(ref writes);
            AudioEqualizerService.EngineProbeOverride = () => null;
            AudioEqualizerService.OutputsOverride = () => [];
            AudioEqualizerService.DefaultOutputOverride = () => null;
            DeltaFrameFixService.GameRunningOverride = () => false;
            DeltaFrameFixService.DxCacheDirOverride = Path.Combine(root, "DXCache");
            GameTuningChecks.ReadOverride = MockChecks;
            var data = new GameData(root);
            // 小桌面会把初始窗口缩到默认最小宽度。离屏渲染按用例指定的尺寸布局。
            var window = new MainWindow { MinWidth = width, MinHeight = height, Width = width, Height = height };
            app.MainWindow = window;
            PrepareBackgroundWindow(window);
            try
            {
                ThemeManager.SetMode(theme);
                window.Show();
                window.UpdateLayout();
                var suite = new Journey(window, data, theme, width, height);
                suite.VerifyFlow();
                Assert.Equal(0, writes);
                Assert.Empty(displays.Writes);
                data.Unchanged();
            }
            finally
            {
                window.Close();
                GameTuningChecks.ReadOverride = null;
                GpuTelemetryService.ReadOverride = previousGpu;
                DeltaFrameFixService.GameRunningOverride = null;
                DeltaFrameFixService.DxCacheDirOverride = null;
                AudioEqualizerService.EngineProbeOverride = null;
                AudioEqualizerService.OutputsOverride = null;
                AudioEqualizerService.DefaultOutputOverride = null;
                RegistryHelper.SnapshotOverride = null;
                RegistryHelper.KeyExistsOverride = null;
                RegistryHelper.SetOverride = null;
                RegistryHelper.DeleteOverride = null;
            }
        });
    }

    private static TuningSystemChecks MockChecks(string path, CompetitiveGame game)
    {
        var val = game == CompetitiveGame.Valorant;
        TuningSystemItem Item(string id, string key, bool ready = false) => new(id,
            OptimizationCatalog.Items.Single(x => x.Id == id).DisplayName, Str.T(key), ready);
        List<TuningSystemItem> items = [Item("game-mode", "Str.TuneGameMode", true),
            Item("gpu-pref", "Str.TuneGpuPreference"), Item("dvr-off", "Str.TuneRecording")];
        if (val) items.Add(Item("cpu-max-ac", "Str.TuneMaxPercent"));
        return new(165, items, val ? new(true, 85, 0, true, 5, SecureBootReading.Enabled) : null,
            Str.T("Str.PreparePressureEnoughMemory", 2048));
    }

    private sealed class GameData
    {
        internal readonly string Delta, Val, Cs, First, Second, Ini, Shared;
        private readonly Dictionary<string, byte[]> _digests = [];
        internal GameData(string root)
        {
            var api = (DisplayQualityTests.FakeNvdrsApi)DisplayQualityService.ApiOverride!();
            string FileAt(string relative, string content)
            {
                var path = Path.GetFullPath(Path.Combine(root, relative));
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, content);
                _digests[path] = SHA256.HashData(File.ReadAllBytes(path));
                return path;
            }
            Delta = FileAt("DeltaForce/Binaries/Win64/" + DeltaFrameFixService.GameExecutable, "fixture");
            Val = FileAt("VALORANT/VALORANT-Win64-Shipping.exe", "fixture");
            Cs = FileAt("cs2/cs2.exe", "fixture");
            Shared = FileAt("DXCache/shared", "cache");
            FileAt("DeltaForce/Saved/PSOCache/first", "shader");
            FileAt("DXCache.bak-20261210-120000/old", "previous");
            Ini = FileAt("DeltaForce/Saved/Config/WindowsClient/GameUserSettings.ini", Settings(false, 2560, 1440));
            First = FileAt("VALORANT/Saved/Config/a/WindowsClient/GameUserSettings.ini", Settings(true, 1920, 1080));
            Second = FileAt("VALORANT/Saved/Config/b/WindowsClient/ShooterGameUserSettings.ini", Settings(true, 2560, 1440));
            foreach (var path in new[] { Delta, Val, Cs })
            {
                var profile = api.AddProfile(Path.GetFileNameWithoutExtension(path), Path.GetFileName(path));
                profile.Settings[DisplayQualityService.FrameRateLimitId] = path == Delta ? 165u : 0u;
            }
        }

        internal void Register()
        {
            foreach (var path in new[] { Delta, Val, Cs }) StateStore.AddGame(path);
            BackupService.Capture(["gpu-pref"], Val);
            BackupService.Capture(["gpu-pref"], Delta);
            SaveSample(First, 3, 185);
            SaveSample(Second, 1, 128);
            SaveSample(Second, 2, 136);
        }

        private void SaveSample(string file, int minute, double average)
        {
            var id = $"capture-20261210-120{minute}00";
            var dir = Path.Combine(CaptureOrchestrator.CapturesRoot, id);
            Directory.CreateDirectory(dir);
            var csv = Path.Combine(dir, "frames.csv");
            var json = Path.Combine(dir, "run.json");
            var game = CompetitiveGame.Valorant;
            var config = GameVideoConfig.Read(file, game);
            var conditions = GameBenchmark.Request(Val, game, config, true, ComparisonFrameGeneration.Off).Conditions;
            const string header = "ProcessID,SwapChainAddress,CPUStartQPCTimeInMs,FrameTime,CPUBusy,GPUBusy,DisplayedTime";
            var count = (int)(average * 60);
            File.WriteAllLines(csv, new[] { header }.Concat(Enumerable.Range(1, count).Select(i =>
                FormattableString.Invariant($"37,0x20,{1000000 + i * 1000d / average:0.00},{1000 / average:0.00},3,4,7"))));
            var sample = new CaptureRun(id, DateTimeOffset.Now.AddMinutes(minute - 10), 60, null, count,
                average, 95, 10.5, 0, null, null, csv, json, null, null)
            {
                GameKey = SessionConditionRules.CaptureGame(Val, null).GameKey, Conditions = conditions,
                SampleElapsedMs = 60000, TargetProcessId = 37, ForegroundInterrupted = false
            };
            File.WriteAllText(json, System.Text.Json.JsonSerializer.Serialize(sample, CaptureOrchestrator.JsonOpts));
        }
        internal IReadOnlyList<string> Configs(string path) =>
            path == Val ? [First, Second] : path == Delta ? [Ini] : [];
        internal void Unchanged()
        {
            foreach (var (file, bytes) in _digests) Assert.Equal(bytes, SHA256.HashData(File.ReadAllBytes(file)));
        }
        private static string Settings(bool val, int w, int h) =>
            (val ? "[/Script/ShooterGame.ShooterGameUserSettings]" : "[/Script/Engine.GameUserSettings]") +
            $"\nResolutionSizeX={w}\nResolutionSizeY={h}\nFullscreenMode=0\nbUseVSync=False\nFrameRateLimit=144\n" +
            (val ? "bLimitFPSAlways=True\nMaxFPSAlways=240\nbLimitFPSInMenus=True\nMaxFPSInMenus=60\nbLimitFPSInBackground=True\nMaxFPSInBackground=30\n" : "") +
            "[ScalabilityGroups]\nsg.ResolutionQuality=100\nsg.ShadowQuality=1\nsg.EffectsQuality=2\nsg.TextureQuality=2\nsg.PostProcessQuality=1\nsg.AntiAliasingQuality=1\n";
    }

    private sealed class Journey(MainWindow window, GameData data, string theme, int width, int height)
    {
        private T Page<T>() where T : FrameworkElement =>
            Assert.IsType<T>(Get<ContentControl>(window, "PageHost").Content);
        private GameTuningWorkspace Workspace => Page<GameTuningWorkspace>();
        private GameTuningView View => Assert.IsType<GameTuningView>(Workspace.Current);
        private static T Get<T>(FrameworkElement root, string name) where T : FrameworkElement =>
            Assert.IsAssignableFrom<T>(root.FindName(name));
        private static void Click(FrameworkElement parent, string name) => Click(Get<Button>(parent, name));
        private static void Click(Button button)
        {
            Assert.True(button.IsEnabled && button.IsVisible, button.Name);
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }
        private void Command(string id)
        {
            window.ExecuteWorkspaceCommand(WorkspaceCommands.Build().Single(x => x.Id == id));
            Flush();
        }
        private void Tab(string tab)
        {
            var option = Get<RadioButton>(View, tab + "Tab");
            Assert.True(option.IsVisible && option.IsEnabled, tab);
            option.IsChecked = true;
            Flush();
            Assert.True(Get<FrameworkElement>(View, tab + "Panel").IsVisible);
        }
        private void Back(string tab)
        {
            Click(window, "TuningReturnButton");
            Flush();
            Assert.True(Get<RadioButton>(View, tab + "Tab").IsChecked);
            Assert.Equal(AppState.GamePath, View.GamePath);
        }
        private void Flush()
        {
            window.UpdateLayout();
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
            window.UpdateLayout();
        }
        private void Choose(string game)
        {
            Flush();
            var choices = Get<ItemsControl>(Workspace, "GameChoices");
            var target = Assert.Single(ReadabilityAndFramesUiTests.Descendants(choices).OfType<Button>(),
                b => Equals(b.Tag, game));
            Click(target);
            Flush();
            Assert.Equal(game, AppState.GamePath);
            Assert.Equal(game, View.GamePath);
        }
        private void Tagged(string tag, string key)
        {
            Flush();
            Click(Assert.Single(ReadabilityAndFramesUiTests.Descendants(View).OfType<Button>(),
                b => b.IsVisible && Equals(b.Tag, tag) && Equals(b.Content, Str.T(key))));
            Flush();
        }
        private void Snap(string page)
        {
            Flush();
            var root = (FrameworkElement)window.Content;
            Assert.Equal(width, (int)Math.Round(window.ActualWidth));
            Assert.Equal(height, (int)Math.Round(window.ActualHeight));
            var dir = Path.Combine(RepoRoot(), "work", "astra-big-update", "screens");
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, $"{page}-{theme}-{width}x{height}.png");
            var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen())
            {
                var bounds = new Rect(0, 0, width, height);
                dc.DrawRectangle((Brush)root.FindResource("AppBackdropBrush"), null, bounds);
                dc.DrawRectangle(new VisualBrush(root) { ViewboxUnits = BrushMappingMode.Absolute,
                    Viewbox = new Rect(0, 0, root.ActualWidth, root.ActualHeight), Stretch = Stretch.Fill }, null, bounds);
            }
            bitmap.Render(visual);
            using var stream = File.Create(path);
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(bitmap));
            png.Save(stream);
        }

        internal void VerifyFlow()
        {
            window.NavigateTo("home");
            Flush();
            Click(Page<ConsoleView>(), "QuickTuningButton");
            Flush();
            Assert.Null(Workspace.Current);
            Assert.Empty(Get<ItemsControl>(Workspace, "GameChoices").Items);
            Snap("01-empty");
            Workspace.ConfigurationFiles = data.Configs;
            data.Register();
            window.NavigateTo("home");
            Flush();
            Click(Page<ConsoleView>(), "QuickTuningButton");
            Snap("02-picker");
            StateStore.SaveDetect(GameContextStoreTests.CurrentSnapshot(data.Val));
            StateStore.SaveDetectMeta(DateTime.Now, 200);
            Choose(data.Delta);
            Assert.Null(AppState.DetectJson);
            Assert.Empty(AppState.Items);
            var pending = new DetectView();
            Assert.Equal(data.Delta, AppState.GamePath);
            Assert.Equal(Str.T("Str.NeverDetected"), Get<TextBlock>(pending, "LastDetectText").Text);
            Assert.Null(AppState.DetectJson);
            window.NavigateTo("home");
            Snap("03-home");
            Click(Page<ConsoleView>(), "QuickTuningButton");
            Flush();
            Assert.Equal(data.Delta, View.GamePath);
            PumpUntil(() => Get<TextBlock>(View, "OverviewResolution").Text.Contains("2560") &&
                Get<TextBlock>(View, "AdviceDriverSettings").Text.Contains("165"));
            Snap("04-delta");
            Tab("Config");
            Snap("05-delta-config");
            Get<ScrollViewer>(View, "ContentScroll").ScrollToEnd();
            Snap("06-delta-details");
            Tab("FrameFix");
            var cache = Get<DeltaFixView>(View, "FrameFixPanel");
            PumpUntil(() => Get<Button>(cache, "SharedFixButton").IsEnabled);
            Assert.True(Get<Button>(cache, "SharedRestoreButton").IsEnabled);
            Snap("07-cache");
            Tab("System");
            PumpUntil(() => Get<ItemsControl>(View, "SystemRows").Items.Count > 0 &&
                Get<Button>(View, "RefreshTuningButton").IsEnabled);
            Snap("08-system");
            Tagged("gpu-pref", "Str.TuneReviewBackup");
            var backup = Page<BackupLogView>();
            PumpUntil(() => Get<TextBlock>(backup, "AuditFeedback").IsVisible);
            var audit = Get<TextBlock>(backup, "AuditFeedback").Text;
            Assert.Contains(Path.GetFileName(data.Delta), audit);
            Assert.DoesNotContain(Path.GetFileName(data.Val), audit);
            Snap("09-restore");
            Back("System");
            PumpUntil(() => Get<Button>(View, "RefreshTuningButton").IsEnabled);
            Tagged("gpu-pref", "Str.TuneReview");
            var opt = Page<OptimizeView>();
            PumpUntil(() => opt.Items.Any(x => x.IsChecked));
            Assert.Equal("gpu-pref", Assert.Single(opt.Items.Where(x => x.IsChecked)).Id);
            Snap("10-review");
            Back("System");
            Tab("Driver");
            var driver = Get<GameDriverSettings>(View, "DriverSettings");
            PumpUntil(() => Get<Button>(driver, "ApplyDriverButton").IsEnabled);
            Snap("11-driver");
            InsideViewport(Get<ScrollViewer>(View, "ContentScroll"), Get<Button>(driver, "ApplyDriverButton"));
            InsideViewport(Get<ScrollViewer>(View, "ContentScroll"), Get<Button>(driver, "RestoreDriverButton"));
            Get<ScrollViewer>(View, "ContentScroll").ScrollToEnd();
            Snap("27-driver-restore");
            Tab("Extras");
            Snap("12-delta-extras");
            Tagged("filters", "Str.TunePreview");
            var color = Get<ScreenColorPanel>(Page<FilterView>(), "ColorPanel");
            VerifyPreview(color, IccFilterPreset.ShadowBoost);
            Snap("13-filter");
            Back("Extras");
            Tagged("filters", "Str.TuneColorRestore");
            PumpUntil(() => color.IsEnabled);
            Assert.True(Get<Button>(color, "ColorRestoreButton").IsVisible);
            Back("Extras");
            Tagged("tools", "Str.TuneAudioRestore");
            var maintenance = Page<MaintenanceView>();
            PumpUntil(() => Get<RadioButton>(maintenance, "AudioNav").IsChecked == true);
            var eq = Get<AudioEqualizerPanel>(maintenance, "TuningAudio");
            var audioScroll = Get<ScrollViewer>(maintenance, "AudioSection");
            Snap("14-audio");
            InsideViewport(audioScroll, Get<Button>(eq, "EqRestoreButton"));
            InsideViewport(audioScroll, Get<FrameworkElement>(eq, "BandsGrid"));
            Back("Extras");
            Tab("Bench");
            Snap("15-benchmark");
            Assert.True(Get<Button>(View, "PrepareRecordButton").IsEnabled);
            Click(View, "PrepareRecordButton");
            Flush();
            var session = Page<SessionView>();
            Assert.Equal("2560", Get<TextBox>(session, "ResolutionWidthBox").Text);
            Assert.False(App.SessionService.IsRunning);
            Snap("16-session");
            Back("Bench");
            VerifyValorant();
        }

        private static void InsideViewport(ScrollViewer scroll, FrameworkElement target)
        {
            Assert.True(target.IsVisible && target.ActualHeight > 0, target.Name);
            var y = target.TranslatePoint(new Point(), scroll).Y;
            Assert.True(y >= 1 && y + target.ActualHeight <= scroll.ViewportHeight - 1,
                $"{target.Name} {y}..{y + target.ActualHeight} / {scroll.ViewportHeight}");
        }

        private void VerifyPreview(ScreenColorPanel panel, IccFilterPreset preset)
        {
            var status = Get<TextBlock>(panel, "ColorStatus");
            var preview = Get<ColorPreviewControl>(panel, "ColorPreview");
            var before = Get<Image>(preview, "BeforeImage");
            var after = Get<Image>(preview, "AfterImage");
            var scene = Get<ComboBox>(preview, "ScreenshotCombo");
            var name = Get<FileNameLabel>(preview, "ImageNameText");
            var valorant = preset == IccFilterPreset.GameValorant;
            var expectedName = Str.T(valorant ? "Str.ColorPreviewValorant" : "Str.ColorPreviewDelta");
            PumpUntil(() => panel.IsEnabled && status.Text.Contains(ScreenColorSettings.TitleFor(preset)) &&
                name.Text == expectedName && before.Source is not null && after.Source is not null &&
                ReferenceEquals(before.Source, preview.RenderedSource) && preview.RenderedGeneration == preview.CurrentGeneration);
            Flush();
            Assert.Equal(valorant ? 1 : 0, scene.SelectedIndex);
            Assert.Equal(expectedName, name.Text);
            Assert.Same(before.Source, preview.RenderedSource);
            Assert.NotSame(before.Source, after.Source);
            var primary = Assert.IsType<SolidColorBrush>(panel.FindResource("TextPrimaryBrush"));
            foreach (var label in new[] { "ColorApplyTargetLabel", "ColorSchemeLabel" })
            {
                var text = Get<TextBlock>(panel, label);
                Assert.True(text.IsVisible);
                Assert.Equal(primary.Color, Assert.IsType<SolidColorBrush>(text.Foreground).Color);
            }
            var scroll = Get<ScrollViewer>(panel, "ControlsScroll");
            var box = Get<Viewbox>(preview, "ComparisonViewbox");
            var center = box.TranslatePoint(new Point(0, box.ActualHeight / 2), scroll);
            Assert.InRange(center.Y, scroll.ViewportHeight / 3, scroll.ViewportHeight * 2 / 3);
        }

        private static async Task<T> NeverFinish<T>(CancellationToken token)
        {
            await Task.Delay(Timeout.Infinite, token);
            throw new InvalidOperationException();
        }

        private void AssertBlocked()
        {
            Assert.True(Workspace.IsBusy);
            Assert.False(Get<Button>(View, "SwitchButton").IsEnabled);
            Assert.False(GameContextService.SwitchTo(data.Delta));
            window.NavigateTo("home");
            Command("filters:delta-fix");
            Assert.Equal(data.Val, View.GamePath);
            Assert.Equal(data.Val, AppState.GamePath);
        }

        private void VerifyValorant()
        {
            var search = new WorkspaceCommands();
            Assert.Contains(search.Search(Str.T("Str.TuneValDpc")), x => x.Id == "tuning:dpc");
            Command("tuning:valorant");
            Assert.Equal(data.Delta, AppState.GamePath);
            Assert.Null(Workspace.Current);
            Choose(data.Val);
            PumpUntil(() => Get<ComboBox>(View, "SourceBox").Items.Count == 2);
            Assert.Equal(-1, Get<ComboBox>(View, "SourceBox").SelectedIndex);
            Tab("Bench");
            PumpUntil(() => Get<Button>(View, "AdviceCaptureButton").IsEnabled);
            Click(View, "AdviceCaptureButton");
            Assert.True(Get<RadioButton>(View, "ConfigTab").IsChecked);
            Snap("17-account");
            var source = Get<ComboBox>(View, "SourceBox");
            source.SelectedIndex = 0;
            PumpUntil(() => Get<Button>(View, "SaveBaselineButton").IsEnabled);
            PumpUntil(() => Get<TextBlock>(View, "OverviewSample").Text.Contains("185.0"));
            Click(View, "SaveBaselineButton");
            Assert.NotNull(GameConfigBaselines.Load(data.Val, data.First));
            Assert.Null(GameConfigBaselines.Load(data.Val, data.Second));
            source.SelectedIndex = 1;
            PumpUntil(() => Get<Button>(View, "SaveBaselineButton").IsEnabled);
            Assert.Contains("2560", Get<TextBlock>(View, "OverviewResolution").Text);
            PumpUntil(() => Get<TextBlock>(View, "OverviewSample").Text.Contains("136.0"));
            Assert.DoesNotContain("185.0", Get<TextBlock>(View, "OverviewSample").Text);
            Assert.Contains("+8.0", Get<TextBlock>(View, "AdviceDifference").Text);
            Snap("18-val-config");
            Get<ScrollViewer>(View, "ContentScroll").ScrollToEnd();
            Snap("19-val-details");
            Tab("Advice");
            PumpUntil(() => Get<TextBlock>(View, "PriorityEvidence").Text.Contains("85"));
            Snap("20-val");
            Click(View, "SpecialButton");
            Flush();
            Assert.True(Get<RadioButton>(View, "CpuTab").IsChecked);
            Assert.Equal(Str.T("Str.TuneBootOn"), Get<TextBlock>(View, "SecureState").Text);
            Snap("21-cpu");
            Command("tuning:dpc");
            Assert.True(Get<DpcLatencyPanel>(View, "LatencyPanel").IsVisible);
            Assert.False(View.IsBusy);
            var latency = Get<DpcLatencyPanel>(View, "LatencyPanel");
            latency.MeasureLatency = (_, token) => NeverFinish<DpcLatencyReport>(token);
            Click(latency, "DpcRunButton");
            AssertBlocked();
            Click(latency, "DpcStopButton");
            PumpUntil(() => !View.IsBusy);
            Assert.Equal(Str.T("Str.TuningAdviceCaptureStopped"), Get<TextBlock>(latency, "DpcStatusText").Text);
            latency.DisplayReport(new DpcLatencyReport(true, DateTimeOffset.Now, 30, 16,
                102, 1.25, 10, .1, 1502, 230, .02, .002,
                [new DpcDriverSample("sample.sys", 1502, 230, 102, 1.25, 10, .1)],
                Str.T("Str.DpcVerdictWatch"), "watch", null));
            Get<ScrollViewer>(View, "ContentScroll").ScrollToEnd();
            Snap("22-dpc");
            Tab("Bench");
            PumpUntil(() => Get<Button>(View, "AdviceCaptureButton").IsEnabled);
            Snap("26-comparison");
            View.Capture = (request, _) =>
            {
                var dir = Path.Combine(CaptureOrchestrator.CapturesRoot, "partial");
                var csv = Path.Combine(dir, "frames.csv");
                CaptureOrchestratorTests.WriteGeneratedCsv(csv, 37);
                return Task.FromResult(CaptureRun.Fail(request, dir, "partial",
                    Str.T("Str.TuneTooFewRendered"), CaptureGuidance.DisplayOnly) with
                {
                    GameKey = SessionConditionRules.CaptureGame(data.Val, null).GameKey, TargetProcessId = 37,
                    SampleElapsedMs = 60_000, Conditions = request.Conditions, ForegroundInterrupted = false
                });
            };
            Click(View, "AdviceCaptureButton");
            PumpUntil(() => !View.IsBusy && Get<TextBlock>(View, "AdviceFrameSplit").IsVisible);
            Assert.Equal(Str.T("Str.TuneDisplayOnly", 100d), Get<TextBlock>(View, "AdviceFrameSplit").Text);
            Assert.False(Get<TextBlock>(View, "AdviceSampleSummary").IsVisible);
            Assert.False(Get<TextBlock>(View, "AdviceDifference").IsVisible);
            Assert.Equal(Str.T("Str.TuneTooFewRendered"), Get<TextBlock>(View, "AdviceEvidence").Text);
            Snap("30-display-only");
            View.Capture = (_, token) => NeverFinish<CaptureRun>(token);
            Click(View, "AdviceCaptureButton");
            AssertBlocked();
            Click(View, "AdviceStopButton");
            PumpUntil(() => !View.IsBusy);
            Assert.Equal(Str.T("Str.TuningAdviceCaptureStopped"), Get<TextBlock>(View, "StatusText").Text);
            Tab("Extras");
            Snap("23-val-extras");
            Tagged("filters", "Str.TunePreview");
            var color = Get<ScreenColorPanel>(Page<FilterView>(), "ColorPanel");
            VerifyPreview(color, IccFilterPreset.GameValorant);
            Snap("28-val-filter");
            Back("Extras");
            Tagged("tools", "Str.TuneListen");
            Assert.True(Get<RadioButton>(Page<MaintenanceView>(), "AudioNav").IsChecked);
            Back("Extras");
            Assert.Equal(1, Get<ComboBox>(View, "SourceBox").SelectedIndex);
            PumpUntil(() => Get<TextBlock>(View, "OverviewResolution").Text.Contains("2560"));
            window.NavigateTo("games");
            var library = Page<GameLibraryView>();
            var list = Get<ListBox>(library, "GameList");
            PumpUntil(() => list.Items.Count == 3 && list.IsEnabled);
            Assert.NotNull(list.SelectedItem);
            Snap("24-library");
            Click(library, "TuningButton");
            Flush();
            Assert.Equal(data.Val, View.GamePath);
            Command("filters:delta-fix");
            Assert.Null(Workspace.Current);
            Assert.Equal(data.Val, AppState.GamePath);
            Choose(data.Delta);
            Assert.True(Get<RadioButton>(View, "FrameFixTab").IsChecked);
            Assert.True(GameContextService.SwitchTo(data.Cs));
            Flush();
            Assert.Equal(data.Cs, View.GamePath);
            Assert.False(Get<RadioButton>(View, "FrameFixTab").IsVisible);
            Assert.Equal(Str.T("Str.TuneNoCsConfig"), Get<TextBlock>(View, "ConfigStatus").Text);
            Snap("29-no-config");
            Get<RadioButton>(View, "Cs2Tab").IsChecked = true;
            Assert.True(Get<Button>(View, "CopyCommandButton").IsVisible);
            Snap("25-cs2");
            VerifyDetection();
        }

        private void VerifyDetection()
        {
            var game = StateStore.FindGameByPath(data.Delta)!;
            var rows = OptimizationCatalog.Items.Select(d => new OptimizationItem(d.Id, d.DisplayName, d.DisplayDescription,
                d.DisplaySideEffect, d.Admin, d.Reboot, false, Str.T("Str.StatusNotDetected"), d.Default, d.Group)).ToArray();
            var saved = DetectionService.CreateSnapshot(new(new HardwareInfo("Intel Core i7", "NVIDIA GeForce RTX 4060",
                32, "Windows 11", false, false), game.ExePath, rows, []));
            StateStore.SaveDetectForGame(game.Id, saved);
            StateStore.SaveDetectMetaForGame(game.Id, StateStore.CurrentDetectMeta(DateTime.Now, 410));
            Assert.True(GameContextService.SwitchTo(game.ExePath));
            window.NavigateTo("detect");
            var page = Page<DetectView>();
            var selector = Get<ComboBox>(page, "GameSwitcher");
            PumpUntil(() => page.IsLoaded && Equals((selector.SelectedItem as ComboBoxItem)?.Tag, game.ExePath));
            Assert.Equal(OptimizationCatalog.Items.Count, AppState.Items.Count);
            Assert.Equal("Intel Core i7", Get<TextBlock>(page, "CpuText").Text);
            Assert.Contains(GameContextService.DisplayNameFor(data.Delta), Get<TextBlock>(page, "DetectHeading").Text);
            var live = Assert.Single(ReadabilityAndFramesUiTests.Descendants(page).OfType<GpuLivePanel>());
            PumpUntil(() => live.GpuNameText.Text == Get<TextBlock>(page, "GpuText").Text);
            Assert.False(page.DetectionInFlight);
            Snap("31-detect");
            Assert.True(GameContextService.SwitchTo(data.Val));
            Flush();
            Assert.Equal(data.Val, AppState.GamePath);
            Assert.Equal(data.Val, (selector.SelectedItem as ComboBoxItem)?.Tag);
            Assert.Contains(GameContextService.DisplayNameFor(data.Val), Get<TextBlock>(page, "DetectHeading").Text);
            Assert.Empty(AppState.Items);
            Assert.Null(AppState.DetectJson);
            Assert.Equal("--", Get<TextBlock>(page, "CpuText").Text);
            Assert.Equal("--", Get<TextBlock>(page, "GpuText").Text);
            Assert.Equal(Str.T("Str.NeverDetected"), Get<TextBlock>(page, "LastDetectText").Text);
            Snap("32-pending");
        }
    }
}
