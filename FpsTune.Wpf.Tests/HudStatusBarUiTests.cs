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
[Trait("Speed", "Slow")]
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

    /// <summary>
    /// 两个只在非 card 布局才露状态的边界：
    /// 1) strip 布局下出现交互错误，状态句必须留下（旧代码 ApplyAppearance 会把它按布局强制收起，
    ///    每秒刷新再翻回来，错误句会闪一下就读不到）；
    /// 2) 拍下现场的结果带完整路径，必须落在独立第三行，不能挤进右对齐列把状态句压没。
    /// </summary>
    [Fact]
    public void Strip_layout_keeps_interaction_error_and_evidence_has_its_own_row()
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
                hud.ApplyAppearance(new HudAppearance("strip", 0, "top-right"));
                DlssFeedbackTests.PumpUntil(() => ((FrameworkElement)hud.FindName("StatusBar")!).ActualWidth > 20);

                var scope = (TextBlock)hud.FindName("ScopeText")!;
                var status = (TextBlock)hud.FindName("CaptureStatus")!;
                var note = (TextBlock)hud.FindName("CaptureNote")!;
                var grid = (Grid)VisualTreeHelper.GetParent(scope)!;

                // strip 平时不显示状态句（窄条只留读数与细节）。
                Assert.Equal(Visibility.Collapsed, scope.Visibility);

                // 取证结果自带一行：第三行、跨三列、换行，默认收起。
                Assert.Same(grid, VisualTreeHelper.GetParent(note));
                Assert.Equal(2, Grid.GetRow(note));
                Assert.Equal(3, Grid.GetColumnSpan(note));
                Assert.Equal(TextWrapping.Wrap, note.TextWrapping);
                Assert.Equal(Visibility.Collapsed, note.Visibility);

                // 造一个真实的交互错误：点穿透但没有任何恢复入口。
                hud.RecoveryAvailableOverride = () => false;
                Assert.False(hud.SetClickThrough(true));
                hud.ApplyAppearance(new HudAppearance("strip", 0, "top-right"));
                hud.Refresh();
                Assert.False(string.IsNullOrWhiteSpace(scope.Text));
                Assert.Equal(Visibility.Visible, scope.Visibility);
                // 错误句占的是第一行的状态句，不是右对齐的细节列。
                Assert.Equal(1, Grid.GetColumn(scope));
                Assert.Equal("", status.Text);

                ThemeManager.SetMode("dark"); hud.UpdateLayout(); hud.Refresh();
                ReadabilityAndFramesUiTests.Render(hud, "hud-status-strip-error-dark");
            }
            finally
            {
                hud.Close();
                session.Dispose();
            }
        });
    }

    [Fact]
    public void Compact_hud_labels_desktop_present_fps_and_session_view_reads_live_fps_without_hud()
    {
        if (!Child) { DlssFeedbackTests.RunIsolated(testType: typeof(HudStatusBarUiTests)); return; }
        ReadabilityAndFramesUiTests.RunUi((app, _) =>
        {
            var fakeDesktop = new DesktopPresentFakeMonitor();
            SessionFpsRecorder? createdRecorder = null;
            var rows = new[] { "FrameTime" }.Concat(Enumerable.Repeat("8", 40)).ToArray();
            var session = new PerformanceSessionService(
                (interval, capacity) => new MetricsSampler(interval, capacity,
                    () => new MetricSample(DateTime.Now, 30, 50, 70, 2UL << 30, 8UL << 30)),
                () =>
                {
                    createdRecorder = new SessionFpsRecorder(
                        findPresentMon: () => "pm.exe",
                        findGameProcess: _ => System.Diagnostics.Process.GetCurrentProcess(),
                        startProcess: _ => new System.Diagnostics.Process(),
                        readOutput: _ => Task.FromResult(rows),
                        kill: _ => { });
                    return createdRecorder;
                },
                () => fakeDesktop,
                autoAttachEnabled: false);
            using var metrics = new MetricsSampler(TimeSpan.FromSeconds(1), 60,
                () => new MetricSample(DateTime.Now, 30, 50, 70, 2UL << 30, 8UL << 30));

            // 1. Compact click-through HUD must clearly label desktop-present FPS beside the number and omit synthetic 1% Low.
            var hud = new PerformanceHudWindow(session, metrics);
            DlssFeedbackTests.PrepareBackgroundWindow(hud);
            try
            {
                hud.RecoveryAvailableOverride = () => true;
                hud.Show();
                hud.ApplyAppearance(new HudAppearance("compact", 100, "top-right"));
                Assert.True(hud.SetClickThrough(true));
                hud.Refresh();
                Assert.Equal(Str.T("Str.HudDesktopFpsCompact"), ((TextBlock)hud.FindName("FpsLabel")!).Text);
                Assert.Equal("120", ((TextBlock)hud.FindName("FpsText")!).Text);
                Assert.Equal("—", ((TextBlock)hud.FindName("LowText")!).Text);
            }
            finally
            {
                hud.Close();
            }

            // 2. With HUD closed, SessionView holds its own session live-FPS subscription, exposes accessible toggle name,
            //    has no hidden 60s default limit, and wraps VramTotalText cleanly.
            var page = new SessionView(session);
            var host = new Window { Width = 1180, Height = 720, Content = page };
            app.MainWindow = host;
            DlssFeedbackTests.PrepareBackgroundWindow(host);
            try
            {
                host.Show();
                host.UpdateLayout();
                var toggle = (System.Windows.Controls.Primitives.ToggleButton)page.FindName("ConditionsExpander")!;
                var peer = new System.Windows.Automation.Peers.ToggleButtonAutomationPeer(toggle);
                Assert.False(string.IsNullOrWhiteSpace(peer.GetName()));
                Assert.Equal("", ((TextBox)page.FindName("TargetSecondsBox")!).Text);
                Assert.Equal(TextWrapping.Wrap, ((TextBlock)page.FindName("VramTotalText")!).TextWrapping);

                Assert.True(session.Start("HUD 关闭实时帧率"));
                Assert.NotNull(createdRecorder);
                for (var i = 0; i < 40; i++)
                    createdRecorder!.ObserveFrame(8.0);
                DlssFeedbackTests.PumpUntil(() => ((TextBlock)page.FindName("LiveFpsNowText")!).Text == "125");
                Assert.Equal("125", ((TextBlock)page.FindName("LiveFpsNowText")!).Text);
                session.Stop(save: false);
            }
            finally
            {
                host.Close();
                session.Dispose();
            }
        });
    }

    private sealed class DesktopPresentFakeMonitor : ILiveHudFpsMonitor
    {
        public bool Running { get; private set; }
        public LiveFpsSource Source => Running ? LiveFpsSource.DesktopPresent : LiveFpsSource.None;
        public string? TargetName => null;
        public string? UnavailableReasonKey => null;
        public event Action<double>? FrameObserved;
        public event Action? SourceReset;
        public event Action? StateChanged;
        public void Start() { Running = true; StateChanged?.Invoke(); }
        public void Stop() { Running = false; SourceReset?.Invoke(); StateChanged?.Invoke(); }
        public LiveFpsSnapshot? ReadLive() => Running ? new LiveFpsSnapshot(60, 0.5, 120, 0, HasPerFrameMetrics: false) : null;
        public void Dispose() { Running = false; _ = FrameObserved; }
    }
}
