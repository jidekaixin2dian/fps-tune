using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using FpsTune.Wpf.Services;
using FpsTune.Wpf.Views;
using Xunit;

namespace FpsTune.Wpf.Tests;

/// <summary>
/// 「游戏听声」三个旋钮的真渲染验收：预览折线要画得出来、生成后十段滑块要真的被写进去、
/// 深浅主题下都能看清，以及「只拖旋钮不动曲线」这条交互契约。
/// 引擎与设备全部注入，写入落在临时目录；窗口在屏幕外，不进任务栏。
/// </summary>
[Collection("DLSS feedback UI")]
[Trait("Speed", "Slow")]
public sealed class GameAudioPanelUiTests
{
    private static bool IsChild() => Environment.GetEnvironmentVariable("FPSTUNE_DLSS_UI_TEST_CHILD") == "1";

    [Fact]
    public void Game_audio_knobs_preview_then_generate_a_curve_and_render_in_both_themes()
    {
        if (!IsChild()) { DlssFeedbackTests.RunIsolated(testType: typeof(GameAudioPanelUiTests)); return; }
        ReadabilityAndFramesUiTests.RunUi((app, root) =>
        {
            var engineDir = Path.Combine(root, "engine");
            Directory.CreateDirectory(engineDir);
            File.WriteAllText(Path.Combine(engineDir, "config.txt"), "# 用户原有配置\n");
            AudioEqualizerService.EngineOverride = new(engineDir, engineDir, "unused");
            AudioEqualizerService.OutputsOverride = () => [];
            AudioEqualizerService.DefaultOutputOverride = () => null;
            AudioEqualizerService.ResetDefaultOutputTracking();
            Window? window = null;
            try
            {
                var panel = new AudioEqualizerPanel();
                window = new Window { Width = 900, Height = 1700, Content = panel };
                app.MainWindow = window;
                DlssFeedbackTests.PrepareBackgroundWindow(window);
                window.Show();
                DlssFeedbackTests.PumpUntil(() => panel.IsLoaded && panel.ResponseLine.Points.Count > 0);

                // 1) 三个旋钮摆出来了，自动化名取自文案（没解析出来就会是 !Str.Xxx!）。
                var knobs = new Slider[] { panel.WindSlider, panel.StepSlider, panel.TamerSlider };
                foreach (var knob in knobs)
                {
                    Assert.Equal(0, knob.Value);
                    Assert.Equal(0, knob.Minimum);
                    Assert.Equal(100, knob.Maximum);
                    var name = AutomationProperties.GetName(knob);
                    Assert.False(string.IsNullOrWhiteSpace(name), "旋钮缺少自动化名");
                    Assert.DoesNotContain("!Str.", name);
                }
                Assert.Equal(Str.T("Str.GameAudioGenerate"), (string)panel.GameAudioGenerateButton.Content);

                // 2) 预览只画线，不许偷偷改十段滑块。
                var bands = Bands(panel);
                Assert.Equal(10, bands.Count);
                Assert.All(bands, b => Assert.Equal(0, b.Value));
                panel.WindSlider.Value = 100;
                panel.StepSlider.Value = 60;
                panel.TamerSlider.Value = 30;
                DlssFeedbackTests.PumpUntil(() => panel.ResponseLine.Points.Count == 10);
                Assert.All(bands, b => Assert.Equal(0, b.Value));
                Assert.Equal("100%", panel.WindValueText.Text);
                Assert.Equal("60%", panel.StepValueText.Text);
                Assert.Equal("30%", panel.TamerValueText.Text);
                Assert.DoesNotContain("!Str.", panel.GameAudioSummaryText.Text);

                // 3) 折线按 -12..+12 的固定刻度落点：增益越高，Y 越小。
                var points = panel.ResponseLine.Points;
                Assert.Equal(10, points.Count);
                var height = panel.ResponseCanvas.ActualHeight;
                Assert.True(height > 10, $"预览画布没有高度：{height}");
                Assert.All(points, p => Assert.InRange(p.Y, 0, height));

                // 4) 生成曲线：十段与预级和计算结果逐位对上。
                var expected = GameAudioProfile.Compute(new GameAudioTuning(100, 60, 30));
                panel.GameAudioGenerateButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                for (var i = 0; i < 10; i++)
                    Assert.Equal(expected.Gains[i], bands[i].Value, 6);
                Assert.Equal(expected.Preamp, panel.PreampSlider.Value, 6);
                Assert.Equal(Str.T("Str.GameAudioGenerated"), panel.EqStatus.Text);

                // 5) 恢复推荐曲线：旋钮回零、曲线回推荐值。
                panel.GameAudioResetButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.All(knobs, k => Assert.Equal(0, k.Value));
                var recommended = GameAudioProfile.Compute(GameAudioTuning.Off);
                for (var i = 0; i < 10; i++)
                    Assert.Equal(recommended.Gains[i], bands[i].Value, 6);
                Assert.Equal(Str.T("Str.GameAudioResetDone"), panel.EqStatus.Text);

                // 5b) 离线试听交互 + 只读 APO 体检文案（等初次 RefreshAsync 写回 AuditStatusText）。
                DlssFeedbackTests.PumpUntil(() => !string.IsNullOrWhiteSpace(panel.AuditStatusText.Text));
                Assert.DoesNotContain("!Str.", panel.AuditStatusText.Text);
                var played = new List<int?>();
                AudioPreviewPlayer.PlayOverride = bytes => played.Add(bytes?.Length);
                panel.AuditionTunedButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                DlssFeedbackTests.PumpUntil(() => played.Count >= 1);
                panel.AuditionOriginalButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                DlssFeedbackTests.PumpUntil(() => played.Count >= 2);
                panel.AuditionStopButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal(3, played.Count);
                Assert.True(played[0] > 44 && played[1] == AudioPreviewDsp.ReferenceWav.Length && played[2] is null);
                Assert.DoesNotContain("!Str.", panel.AuditionStatusText.Text);

                // 6) 深浅主题各截一张，两图必须不同（否则说明主题没换上去）。
                var light = Screenshot(panel, "game-audio-light", "light");
                var dark = Screenshot(panel, "game-audio-dark", "dark");
                Assert.NotEqual(light, dark);
                Assert.DoesNotContain("!Str.", panel.GameAudioSummaryText.Text + panel.EqStatus.Text + panel.AuditStatusText.Text);
            }
            finally
            {
                AudioPreviewPlayer.PlayOverride = null;
                AudioPreviewPlayer.Stop();
                window?.Close();
                AudioEqualizerService.EngineOverride = null;
                AudioEqualizerService.OutputsOverride = null;
                AudioEqualizerService.DefaultOutputOverride = null;
                AudioEqualizerService.ResetDefaultOutputTracking();
            }
        });
    }

    private static List<Slider> Bands(AudioEqualizerPanel panel)
    {
        var found = new List<Slider>();
        Collect(panel, found);
        return found;

        static void Collect(DependencyObject node, List<Slider> into)
        {
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
            {
                var child = VisualTreeHelper.GetChild(node, i);
                if (child is Slider { Orientation: Orientation.Vertical } vertical) into.Add(vertical);
                Collect(child, into);
            }
        }
    }

    private static string Screenshot(FrameworkElement element, string name, string theme)
    {
        ThemeManager.SetMode(theme);
        var expected = (Color)ColorConverter.ConvertFromString(theme == "light" ? "#F7F9FC" : "#0E131D")!;
        DlssFeedbackTests.PumpUntil(() => ((SolidColorBrush)Application.Current.FindResource("AppBackdropBrush")).Color == expected);

        var frame = new DispatcherFrame();
        element.Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
        element.UpdateLayout();

        var dpi = VisualTreeHelper.GetDpi(element);
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(element.ActualWidth * dpi.DpiScaleX),
            (int)Math.Ceiling(element.ActualHeight * dpi.DpiScaleY), dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        var visual = new DrawingVisual();
        using (var drawing = visual.RenderOpen())
        {
            var bounds = new Rect(0, 0, element.ActualWidth, element.ActualHeight);
            drawing.DrawRectangle((Brush)Application.Current.FindResource("AppBackdropBrush"), null, bounds);
            drawing.DrawRectangle(new VisualBrush(element), null, bounds);
        }
        bitmap.Render(visual);

        var dir = Path.Combine(DlssFeedbackTests.RepoRoot(), "work", "verify-game-audio-061", "shots");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, name + ".png");
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var buffer = new MemoryStream();
        encoder.Save(buffer);
        var bytes = buffer.ToArray();
        File.WriteAllBytes(path, bytes);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
    }
}
