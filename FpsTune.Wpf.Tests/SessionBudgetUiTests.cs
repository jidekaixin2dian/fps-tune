using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using FpsTune.Wpf.Core;
using FpsTune.Wpf.Services;
using FpsTune.Wpf.Views;
using Xunit;

namespace FpsTune.Wpf.Tests;

/// <summary>
/// 会话页「延迟预算」卡的真渲染：无采样数据时的空态与有采样数据时的三段数值，深/浅主题。
/// 截图存 work/readability-frames/ui/session-budget-*.png。
/// </summary>
[Collection("DLSS feedback UI")]
[Trait("Speed", "Slow")]
public sealed class SessionBudgetUiTests
{
    private static bool Child => Environment.GetEnvironmentVariable("FPSTUNE_DLSS_UI_TEST_CHILD") == "1";

    private static void WriteCaptureCsv(string root)
    {
        var dir = Path.Combine(root, "captures", "capture-ui-test");
        Directory.CreateDirectory(dir);
        var lines = new List<string>
        {
            "Application,ProcessID,SwapChainAddress,PresentRuntime,SyncInterval,PresentFlags,AllowsTearing,PresentMode,CPUStartTime,FrameTime,CPUBusy,CPUWait,GPULatency,GPUTime,GPUBusy,GPUWait,DisplayLatency,DisplayedTime,AnimationError,ClickToPhotonLatency",
        };
        for (var i = 0; i < 120; i++)
            lines.Add(FormattableString.Invariant($"game.exe,1,0x1,DXGI,0,0,0,Composed: Flip,{10 + 16 * i},{16.0 + (i % 3) * 0.4:0.000},2.5,3.0,1.0,14.0,{15.5:0.000},1.0,{4.0 + (i % 2):0.000},16.5,0.4,25.0"));
        var csv = Path.Combine(dir, "frames.csv");
        var json = Path.Combine(dir, "run.json");
        File.WriteAllLines(csv, lines);
        Assert.Null(SessionView.LoadLatestCaptureSeries());
        var run = new CaptureRun(Path.GetFileName(dir), DateTimeOffset.Now, 2, null, 120, 61, 59, 16.8, 0,
            null, null, csv, json, null, null) { TargetProcessId = 1 };
        File.WriteAllText(json, System.Text.Json.JsonSerializer.Serialize(run with
        {
            Frames = 0, Error = Str.T("Str.TuneTooFewRendered"), ReasonCode = CaptureGuidance.DisplayOnly
        }, CaptureOrchestrator.JsonOpts));
        Assert.Null(SessionView.LoadLatestCaptureSeries());
        File.WriteAllText(json, System.Text.Json.JsonSerializer.Serialize(run, CaptureOrchestrator.JsonOpts));
        Assert.NotNull(SessionView.LoadLatestCaptureSeries());
    }

    private static void OpenSessionPage(Application app, MainWindow main, out SessionView page, out ListBox games)
    {
        main.Show();
        main.NavigateTo("session");
        page = (SessionView)((ContentControl)main.FindName("PageHost")).Content;
        games = (ListBox)page.FindName("HistoryList")!;
    }

    [Fact]
    public void Session_budget_card_renders_empty_and_measured_states()
    {
        if (!Child) { DlssFeedbackTests.RunIsolated(testType: typeof(SessionBudgetUiTests)); return; }
        ReadabilityAndFramesUiTests.RunUi((app, root) =>
        {
            var main = new MainWindow { Width = 1180, Height = 780 };
            app.MainWindow = main;
            DlssFeedbackTests.PrepareBackgroundWindow(main);
            try
            {
                // 1) 空数据态。
                OpenSessionPage(app, main, out var page, out _);
                var summary = (TextBlock)page.FindName("BudgetSummaryText")!;
                var refresh = (Button)page.FindName("BudgetRefreshButton")!;
                // NavigateTo 只替换宿主内容。同一 STA 上同步触发点击可能早于 Loaded，刷新会被忽略。
                DlssFeedbackTests.PumpUntil(() => page.IsLoaded && refresh.IsLoaded);
                Assert.True(refresh.IsEnabled);
                refresh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                DlssFeedbackTests.PumpUntil(() => !string.IsNullOrEmpty(summary.Text));
                Assert.Contains("还没有可用的采样数据", summary.Text);
                Assert.True(refresh.IsEnabled);
                foreach (var theme in new[] { "light", "dark" })
                {
                    ThemeManager.SetMode(theme); main.UpdateLayout();
                    ReadabilityAndFramesUiTests.Render((FrameworkElement)main.FindName("ChromeRoot"), "session-budget-empty-" + theme);
                }

                // 2) CSV 与成功回执配对后，刷新才会出现三段数值。
                WriteCaptureCsv(root);
                SettingsService.Current.MouseQueueDepth = 64;
                refresh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                DlssFeedbackTests.PumpUntil(() => summary.Text.Contains("输入段"));
                Assert.True(refresh.IsEnabled);
                Assert.Contains("帧生成段", summary.Text);
                Assert.Contains("显示段", summary.Text);
                Assert.Contains("GPU 忙", summary.Text);
                Assert.Contains("缓冲深度 64", summary.Text);
                Assert.Contains("应用帧 120 帧", summary.Text);
                Assert.Equal(64, SettingsService.Current.MouseQueueDepth);
                foreach (var theme in new[] { "light", "dark" })
                {
                    ThemeManager.SetMode(theme); main.UpdateLayout();
                    ReadabilityAndFramesUiTests.Render((FrameworkElement)main.FindName("ChromeRoot"), "session-budget-data-" + theme);
                }
            }
            finally
            {
                main.Close();
            }
        });
    }
}
