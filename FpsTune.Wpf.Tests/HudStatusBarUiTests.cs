using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using FpsTune.Wpf.Core;
using FpsTune.Wpf.Services;
using FpsTune.Wpf.Views;
using Xunit;

namespace FpsTune.Wpf.Tests;

/// <summary>
/// HUD 底部状态条的真渲染：原来两行自由文本（状态句 + 采样细节）改成
/// 「状态点 + 状态句 + 右对齐细节」的一条，紧凑布局整条收起。
/// 截图存 work/readability-frames/ui/hud-status-*.png，深浅主题各一张。
/// </summary>
[Collection("DLSS feedback UI")]
public sealed class HudStatusBarUiTests
{
    private static bool Child => Environment.GetEnvironmentVariable("FPSTUNE_DLSS_UI_TEST_CHILD") == "1";

    [Fact]
    public void Hud_status_bar_shows_one_line_with_dot_and_hides_in_compact()
    {
        if (!Child) { DlssFeedbackTests.RunIsolated(testType: typeof(HudStatusBarUiTests)); return; }
        ReadabilityAndFramesUiTests.RunUi((app, _) =>
        {
            var session = new PerformanceSessionService(
                (interval, capacity) => new MetricsSampler(interval, capacity),
                () => new SessionFpsRecorder(findPresentMon: () => null));
            using var metrics = new MetricsSampler(TimeSpan.FromSeconds(1), 60,
                () => new MetricSample(DateTime.Now, 30, 50, 70, 2UL << 30, 8UL << 30));
            var hud = new PerformanceHudWindow(session, metrics);
            DlssFeedbackTests.PrepareBackgroundWindow(hud);
            try
            {
                hud.Show();
                hud.ApplyAppearance(new HudAppearance("card", 0, "top-right"));
                DlssFeedbackTests.PumpUntil(() => ((FrameworkElement)hud.FindName("StatusBar")!).ActualWidth > 20);

                var bar = (Border)hud.FindName("StatusBar")!;
                var dot = (Ellipse)hud.FindName("StatusDot")!;
                var scope = (TextBlock)hud.FindName("ScopeText")!;
                var status = (TextBlock)hud.FindName("CaptureStatus")!;

                Assert.Equal(Visibility.Visible, bar.Visibility);
                Assert.Equal(Visibility.Visible, scope.Visibility);
                Assert.NotNull(dot.Fill);
                // 空闲态：左侧状态句说明「只读硬件监视」，右侧不重复提示（收起）。
                Assert.False(string.IsNullOrWhiteSpace(scope.Text));
                Assert.Equal("", status.Text);
                Assert.Equal(Visibility.Collapsed, status.Visibility);
                var idleFill = ((SolidColorBrush)dot.Fill).Color;
                Assert.Equal(((SolidColorBrush)app.FindResource("TextMutedBrush")).Color, idleFill);
                // 同一行：状态句 13 号、细节 12 号，都落在状态点右边。
                Assert.Equal(13, scope.FontSize);
                Assert.Equal(12, status.FontSize);
                Assert.Equal("13:12", $"{scope.FontSize:0}:{status.FontSize:0}");
                var grid = (Grid)VisualTreeHelper.GetParent(scope)!;
                Assert.Same(grid, VisualTreeHelper.GetParent(status));
                Assert.Same(grid, VisualTreeHelper.GetParent(dot));
                Assert.Equal(0, Grid.GetColumn(dot));
                Assert.Equal(1, Grid.GetColumn(scope));
                Assert.Equal(2, Grid.GetColumn(status));

                foreach (var theme in new[] { "light", "dark" })
                {
                    ThemeManager.SetMode(theme); hud.UpdateLayout(); hud.Refresh();
                    ReadabilityAndFramesUiTests.Render(hud, "hud-status-card-" + theme);
                }

                // 采样失败态：原因单独一行，状态点转成危险色。
                Assert.True(session.Start("状态条验收"));
                hud.Refresh();
                var reasonLine = (TextBlock)hud.FindName("CaptureReason")!;
                Assert.False(string.IsNullOrWhiteSpace(reasonLine.Text));
                Assert.Equal(Visibility.Visible, reasonLine.Visibility);
                Assert.Equal(1, Grid.GetRow(reasonLine));
                Assert.NotEqual(((SolidColorBrush)app.FindResource("TextMutedBrush")).Color, ((SolidColorBrush)dot.Fill).Color);
                ThemeManager.SetMode("dark"); hud.UpdateLayout(); hud.Refresh();
                ReadabilityAndFramesUiTests.Render(hud, "hud-status-reason-dark");
                session.Stop();

                // 紧凑布局只有读数，整条状态区收起。
                hud.ApplyAppearance(new HudAppearance("compact", 0, "top-right"));
                Assert.Equal(Visibility.Collapsed, bar.Visibility);
            }
            finally
            {
                hud.Close();
                session.Dispose();
            }
        });
    }
}
