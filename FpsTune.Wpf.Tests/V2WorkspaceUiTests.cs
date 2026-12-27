using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using FpsTune.Wpf.Core;
using FpsTune.Wpf.Services;
using FpsTune.Wpf.Views;
using Microsoft.Win32;
using Xunit;
using static FpsTune.Wpf.Tests.DlssFeedbackTests;

namespace FpsTune.Wpf.Tests;

[Collection("DLSS feedback UI")]
[Trait("Speed", "Slow")]
public sealed class V2WorkspaceUiTests
{
    [Fact] public void Compact_dark() => Render("dark", 1180, 720);
    [Fact] public void Compact_light() => Render("light", 1180, 720);
    [Fact] public void Full_dark() => Render("dark", 1360, 860);
    [Fact] public void Full_light() => Render("light", 1360, 860);

    private static void Render(string theme, int width, int height,
        [System.Runtime.CompilerServices.CallerMemberName] string test = "")
    {
        if (Environment.GetEnvironmentVariable("FPSTUNE_DLSS_UI_TEST_CHILD") != "1")
        {
            RunIsolated(test, typeof(V2WorkspaceUiTests));
            return;
        }
        ReadabilityAndFramesUiTests.RunUi((app, _) =>
        {
            using var displays = new MultiDisplayColorTests();
            var writes = 0;
            RegistryHelper.SnapshotOverride = (_, _, _) => new(false, null, RegistryValueKind.None);
            RegistryHelper.SetOverride = (_, _, _, _, _) => writes++;
            RegistryHelper.DeleteOverride = (_, _, _) => writes++;
            AudioEqualizerService.EngineProbeOverride = () => null;
            AudioEqualizerService.OutputsOverride = () => [];
            AudioEqualizerService.DefaultOutputOverride = () => null;
            IccAppRuleStore.Invalidate();
            IccAppRuleStore.Save([new("FixtureGame.exe", "generated:Vivid", 60, true)]);
            var game = StateStore.AddGame(AppState.GamePath!);
            StateStore.SaveDetectForGame(game.Id, GameContextStoreTests.CurrentSnapshot(AppState.GamePath!));
            StateStore.SaveDetectMetaForGame(game.Id, StateStore.CurrentDetectMeta(DateTime.Now, 120));
            var window = new MainWindow { MinWidth = width, MinHeight = height, Width = width, Height = height };
            app.MainWindow = window;
            PrepareBackgroundWindow(window);
            ThemeManager.SetModeInstant(theme);
            var host = (ContentControl)window.FindName("PageHost");
            T Visit<T>(string route) where T : FrameworkElement
            {
                window.NavigateTo(route);
                Flush();
                return Assert.IsType<T>(host.Content);
            }
            void Flush()
            {
                window.UpdateLayout();
                window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                window.UpdateLayout();
            }
            void Snap(string name, FrameworkElement? focus = null)
            {
                Flush();
                if (focus != null)
                {
                    focus.BringIntoView();
                    Flush();
                    Assert.True(focus.IsVisible, name);
                    var point = focus.TranslatePoint(new Point(focus.ActualWidth / 2, focus.ActualHeight / 2), window);
                    Assert.InRange(point.X, 0, width);
                    Assert.InRange(point.Y, 0, height);
                }
                var root = (FrameworkElement)window.Content;
                Assert.Equal(width, (int)Math.Round(window.ActualWidth));
                Assert.Equal(height, (int)Math.Round(window.ActualHeight));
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
                var dir = Path.Combine(RepoRoot(), "work", "astra-p2-v2", "screens");
                Directory.CreateDirectory(dir);
                using var output = File.Create(Path.Combine(dir, $"{name}-{theme}-{width}x{height}.png"));
                var png = new PngBitmapEncoder();
                png.Frames.Add(BitmapFrame.Create(bitmap));
                png.Save(output);
            }
            try
            {
                window.Show();
                var home = Visit<ConsoleView>("home");
                PumpUntil(() => home.GameReadyText.Text.Contains(Str.T("Str.GuardOff"), StringComparison.Ordinal));
                Snap("home", home.GuardAction);
                Visit<OptimizeView>("opt");
                Snap("opt");
                var settings = Visit<SettingsView>("settings");
                settings.SelectSection("game");
                Flush();
                Assert.False(settings.AutoEcoQosCheck.IsChecked);
                Assert.False(settings.AutoAffinityCheck.IsChecked);
                Snap("guard", (FrameworkElement)((FrameworkElement)settings.AutoPreparationCheck.Parent).Parent);
                var sessions = Visit<SessionView>("session");
                sessions.AutoRecordOptions.IsExpanded = true;
                Assert.False(sessions.AutoRecordEnabled.IsChecked);
                Snap("record", sessions.AutoRecordOptions);
                var filters = Visit<FilterView>("filters");
                var panel = filters.ColorPanel;
                PumpUntil(() => panel.IsEnabled && panel.ColorApplyButton.IsEnabled);
                panel.SelectGeneratedPreset(IccFilterPreset.Vivid);
                Assert.Equal(ScreenColorPanel.ColorPhase.Preview, panel.Phase);
                PumpUntil(() => panel.ColorPreview.RenderedSource is not null &&
                    panel.ColorPreview.RenderedGeneration == panel.ColorPreview.CurrentGeneration);
                Snap("filters", panel.ColorApplyButton);
                panel.AutomationExpander.IsExpanded = true;
                Flush();
                Snap("fullscreen", filters.FullscreenCheck);
                filters.ModePerApp.IsChecked = true;
                Snap("per-app");
                window.NavigateTo("tools");
                var api = new MemoryCleanupTests.FakeMemory();
                var processes = new PreparationMemoryIntegrationTests.Apps();
                var tools = new MaintenanceView(new MemoryCleanupService(api, () => false, () => false),
                    new BackgroundMemoryService(processes, () => false));
                host.Content = tools;
                tools.ProcessesNav.IsChecked = true;
                PumpUntil(() => tools.MemoryApps.Items.Count == 2);
                Snap("background", tools.MemoryApps);
                Assert.Equal(0, api.Purges);
                Assert.Equal(0, processes.Trimmed);
                Assert.Empty(displays.Writes);
                Assert.Equal(0, writes);
            }
            finally
            {
                window.Close();
                RegistryHelper.SnapshotOverride = null;
                RegistryHelper.SetOverride = null;
                RegistryHelper.DeleteOverride = null;
                AudioEqualizerService.EngineProbeOverride = null;
                AudioEqualizerService.OutputsOverride = null;
                AudioEqualizerService.DefaultOutputOverride = null;
            }
        });
    }

    [Fact]
    public void Preview_keeps_drafts_and_fresh_readback_wins_over_an_earlier_success()
    {
        if (Environment.GetEnvironmentVariable("FPSTUNE_DLSS_UI_TEST_CHILD") != "1")
        {
            RunIsolated(testType: typeof(V2WorkspaceUiTests));
            return;
        }
        ReadabilityAndFramesUiTests.RunUi((app, _) =>
        {
            using var fake = new MultiDisplayColorTests();
            var panel = new ScreenColorPanel();
            var window = new Window { Content = panel, Width = 960, Height = 640 };
            app.MainWindow = window;
            PrepareBackgroundWindow(window);
            window.Show();
            try
            {
                void Read() => panel.AcceptReadback("A", ScreenColorService.GetState("A"), IccFilterService.GetState("A"));
                Read();
                panel.SelectGeneratedPreset(IccFilterPreset.Vivid);
                panel.SetVibrance(72, draft: true);
                panel.SetVibrance(30);
                Read();
                Assert.Equal(72, panel.TargetVibranceDraft);
                Assert.Equal(Str.T("Str.ColorPreviewPending"), panel.ColorStatus.Text);
                Assert.Empty(fake.Writes);
                using var commit = new ManualResetEventSlim();
                var write = panel.Run(() =>
                {
                    if (!commit.Wait(3000)) throw new TimeoutException();
                    return ColorWorkspaceService.Apply("A", ScreenColorSettings.ForPreset(IccFilterPreset.Vivid),
                        true, IccFilterPreset.Vivid, null, 72);
                });
                Assert.Equal(ScreenColorPanel.ColorPhase.Writing, panel.Phase);
                Assert.False(panel.IsEnabled);
                commit.Set();
                PumpUntil(() => write.IsCompleted);
                write.GetAwaiter().GetResult();
                Read();
                Assert.Null(panel.TargetVibranceDraft);
                Assert.Equal(ScreenColorPanel.ColorPhase.Readback, panel.Phase);
                Assert.True(ScreenColorService.GetState("A").MatchesReceipt);
                Assert.True(IccFilterService.GetState("A").MatchesReceipt);
                fake.Ramps["A"] = MultiDisplayColorTests.LinearRamp();
                Read();
                Assert.Equal(Str.T("Str.ColorOverwritten"), panel.ColorStatus.Text);
                Assert.True(panel.ColorRestoreButton.IsEnabled);
                panel.PauseForTargetChange();
                panel.AcceptReadback("B", ScreenColorService.GetState("B"), IccFilterService.GetState("B"));
                Assert.False(panel.ColorRestoreButton.IsEnabled);
                Assert.False(panel.IccEnabledCheck.IsChecked);
            }
            finally { window.Close(); }
        });
    }
}
