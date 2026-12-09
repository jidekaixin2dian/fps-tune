using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using FpsTune.Wpf.Services;
using FpsTune.Wpf.Views;
using FpsTune.Wpf.Views.Controls;
using Xunit;

namespace FpsTune.Wpf.Tests;

[Collection("DLSS feedback UI")]
[Trait("Speed", "Slow")]
public sealed class Round2PolishUiTests
{
    private static bool Child => Environment.GetEnvironmentVariable("FPSTUNE_DLSS_UI_TEST_CHILD") == "1";
    private static string Output => Path.Combine(DlssFeedbackTests.RepoRoot(), "work", "round2-polish", "ui");

    [Fact]
    public void Bottom_dock_keeps_exact_fixed_height_and_position_across_all_routes()
    {
        if (!Child) { DlssFeedbackTests.RunIsolated(testType: typeof(Round2PolishUiTests)); return; }
        ReadabilityAndFramesUiTests.RunUi((app, _) =>
        {
            var main = new MainWindow { Width = 1360, Height = 860 };
            app.MainWindow = main;
            DlssFeedbackTests.PrepareBackgroundWindow(main);
            main.Show();
            try
            {
                ThemeManager.SetMode("light");
                var dockBar = (Border)main.FindName("GlobalDockBar");
                double? baselineHeight = null;
                double? baselineTop = null;

                foreach (var route in new[] { "home", "games", "deltafix", "quick", "detect", "opt", "startup", "display", "filters", "crosshair", "session", "backup", "tools", "settings" })
                {
                    main.NavigateTo(route);
                    Pump(30);
                    main.UpdateLayout();

                    var height = dockBar.ActualHeight;
                    var top = dockBar.TransformToVisual(main).Transform(new Point(0, 0)).Y;
                    Assert.Equal(56, height, 0.25);

                    baselineHeight ??= height;
                    baselineTop ??= top;
                    Assert.Equal(baselineHeight.Value, height, 0.25);
                    Assert.Equal(baselineTop.Value, top, 0.25);

                    if (route is "games" or "quick" or "detect" or "opt" or "display" or "filters" or "crosshair" or "session" or "backup" or "tools" or "settings")
                        Render((FrameworkElement)main.Content, $"{route}-light");
                }

                ThemeManager.SetMode("dark");
                foreach (var route in new[] { "games", "quick", "detect", "opt", "display", "filters", "crosshair", "session", "backup", "tools", "settings" })
                {
                    main.NavigateTo(route);
                    Pump(30);
                    main.UpdateLayout();
                    Render((FrameworkElement)main.Content, $"{route}-dark");
                }
            }
            finally { main.Close(); }
        });
    }

    [Fact]
    public void Console_homepage_scales_with_quick_deck_at_standard_and_fullscreen_sizes()
    {
        if (!Child) { DlssFeedbackTests.RunIsolated(testType: typeof(Round2PolishUiTests)); return; }
        ReadabilityAndFramesUiTests.RunUi((app, _) =>
        {
            var main = new MainWindow { Width = 1360, Height = 860 };
            app.MainWindow = main;
            DlssFeedbackTests.PrepareBackgroundWindow(main);
            main.Show();
            try
            {
                foreach (var (w, h, tag) in new[] { (1360, 860, "std"), (1920, 1080, "full"), (2560, 1440, "2k") })
                {
                    main.NavigateTo("home");
                    var root = Assert.IsType<Border>(main.Content);
                    // Fix the size of the layout surface, not the HWND, which can be clamped by the runner's display.
                    root.Width = w;
                    root.Height = h;
                    main.UpdateLayout();
                    Assert.Equal(w, root.ActualWidth, 1);
                    Assert.Equal(h, root.ActualHeight, 1);

                    var console = Assert.IsType<ConsoleView>(((ContentControl)main.FindName("PageHost")).Content);
                    var deck = Assert.IsType<Border>(console.FindName("ConsoleQuickDeck"));
                    var cleanBtn = Assert.IsType<Button>(console.FindName("QuickCleanMemoryButton"));
                    var summary = Assert.IsType<TextBlock>(console.FindName("QuickBottleneckSummary"));
                    var title = Assert.IsType<TextBlock>(console.FindName("ConsoleTitleText"));
                    var deckTitle = Assert.IsType<TextBlock>(console.FindName("DeckMemoryTitle"));
                    var hwCpu = Assert.IsType<TextBlock>(console.FindName("HardwareCpu"));
                    var workspace = Assert.IsType<Grid>(console.FindName("Workspace"));

                    Assert.Equal(Visibility.Visible, deck.Visibility);
                    Assert.Equal(Visibility.Visible, cleanBtn.Visibility);
                    Assert.False(string.IsNullOrWhiteSpace(summary.Text));

                    if (tag is "full" or "2k")
                    {
                        Assert.True(title.FontSize >= 32, $"Expected larger fullscreen title at {w}x{h}, got {title.FontSize}");
                        Assert.True(hwCpu.FontSize >= 21, $"Expected larger hardware title at {w}x{h}, got {hwCpu.FontSize}");
                        Assert.True(deckTitle.FontSize >= 17, $"Expected larger deck title at {w}x{h}, got {deckTitle.FontSize}");
                        Assert.True(cleanBtn.Height >= 40, $"Expected larger deck buttons at {w}x{h}, got {cleanBtn.Height}");
                    }

                    var bottom = workspace.TransformToVisual(console).Transform(new Point(0, 0)).Y + workspace.ActualHeight;
                    Assert.True(bottom <= console.ActualHeight + 2, $"Console overflowed at {w}x{h}: bottom={bottom}, height={console.ActualHeight}");

                    foreach (var theme in new[] { "light", "dark" })
                    {
                        ThemeManager.SetMode(theme);
                        Pump(30);
                        main.UpdateLayout();
                        Render((FrameworkElement)main.Content, $"home-{tag}-{theme}");
                    }
                }
            }
            finally { main.Close(); }
        });
    }

    [Fact]
    public void Spotlight_onboarding_tour_and_per_page_tips_work_end_to_end()
    {
        if (!Child) { DlssFeedbackTests.RunIsolated(testType: typeof(Round2PolishUiTests)); return; }
        ReadabilityAndFramesUiTests.RunUi((app, _) =>
        {
            var main = new MainWindow { Width = 1360, Height = 860 };
            app.MainWindow = main;
            DlssFeedbackTests.PrepareBackgroundWindow(main);
            main.Show();
            try
            {
                ThemeManager.SetMode("light");
                main.NavigateTo("home");
                Pump(40);
                main.StartOnboardingTour(markSeenOnFinish: true);
                Pump(60);
                main.UpdateLayout();

                var tour = Assert.IsType<OnboardingTourOverlay>(main.FindName("TourOverlay"));
                var highlight = Assert.IsType<Border>(tour.FindName("HighlightRing"));
                var nextBtn = Assert.IsType<Button>(tour.FindName("NextButton"));
                var skipBtn = Assert.IsType<Button>(tour.FindName("SkipButton"));
                var prevBtn = Assert.IsType<Button>(tour.FindName("PrevButton"));
                var badge = Assert.IsType<TextBlock>(tour.FindName("StepBadgeText"));

                Assert.True(tour.IsActive);
                Assert.Equal(KeyboardNavigationMode.Cycle, KeyboardNavigation.GetTabNavigation(tour));
                Assert.Equal(KeyboardNavigationMode.Cycle, KeyboardNavigation.GetControlTabNavigation(tour));
                MainWindow.QuickAccessCommand.Execute(null, main);
                Assert.Equal(Visibility.Collapsed, Assert.IsType<Grid>(main.FindName("CommandOverlay")).Visibility);
                Assert.False(PressPreviewKey(skipBtn, Key.Enter).Handled);
                Assert.Equal(Str.T("Str.TourBadge", 1, 7), badge.Text);
                Assert.Equal(Visibility.Visible, highlight.Visibility);
                Assert.True(highlight.ActualWidth > 20 && highlight.ActualHeight > 20);
                Render((FrameworkElement)main.Content, "tour-step1-light");

                // Step 2 highlights ConsoleQuickDeck in dark mode.
                ThemeManager.SetMode("dark");
                nextBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Pump(80);
                main.UpdateLayout();
                Assert.Equal(Visibility.Visible, highlight.Visibility);
                Assert.False(PressPreviewKey(prevBtn, Key.Enter).Handled);
                Assert.Equal(Str.T("Str.TourBadge", 2, 7), badge.Text);
                Render((FrameworkElement)main.Content, "tour-step2-dark");

                main.Width = 1180;
                main.Height = 720;
                var zoom = Assert.IsType<ScaleTransform>(main.FindName("UiZoom"));
                zoom.ScaleX = zoom.ScaleY = 1.25;
                Pump(40);
                var dock = Assert.IsType<Border>(main.FindName("GlobalDockBar"));
                Assert.Equal(Visibility.Visible, highlight.Visibility);
                var highlightBottom = Canvas.GetTop(highlight) + highlight.ActualHeight;
                Assert.True(highlightBottom <= dock.TransformToVisual(tour).Transform(new Point()).Y + 1);
                Render((FrameworkElement)main.Content, "tour-step2-minimum-zoom-dark");

                skipBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Pump(30);
                Assert.False(tour.IsActive);
                Assert.Equal(UpdateService.DisplayVersion, SettingsService.Current.TourSeenVersion);

                zoom.ScaleX = zoom.ScaleY = 1;
                ThemeManager.SetMode("light");
                main.NavigateTo("games");
                Pump(30);
                var tipToggle = Assert.IsType<Button>(main.FindName("PageTipToggleButton"));
                var tipBar = Assert.IsType<Border>(main.FindName("PageTipBar"));
                var tipText = Assert.IsType<TextBlock>(main.FindName("PageTipText"));
                var tipDismiss = Assert.IsType<Button>(main.FindName("PageTipDismissButton"));

                Assert.Equal(Visibility.Visible, tipBar.Visibility);
                tipToggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal(Visibility.Collapsed, tipBar.Visibility);
                main.NavigateTo("home");
                main.NavigateTo("games");
                Assert.Equal(Visibility.Collapsed, tipBar.Visibility);
                tipToggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Pump(30);
                main.UpdateLayout();
                Assert.Equal(Visibility.Visible, tipBar.Visibility);
                Assert.Equal(Str.T("Str.PageTipGames"), tipText.Text);
                Render((FrameworkElement)main.Content, "page-tip-games-light");

                tipDismiss.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Pump(30);
                Assert.Equal(Visibility.Collapsed, tipBar.Visibility);
                Assert.Contains("games", SettingsService.Current.DismissedPageTips, StringComparer.OrdinalIgnoreCase);
                SettingsService.Load();
                Assert.Contains("games", SettingsService.Current.DismissedPageTips, StringComparer.OrdinalIgnoreCase);

                // Verify all 14 routes have non-empty page tip copy.
                foreach (var route in new[] { "home", "games", "deltafix", "quick", "detect", "opt", "startup", "display", "filters", "crosshair", "session", "backup", "tools", "settings" })
                {
                    var key = MainWindow.PageTipKeyFor(route);
                    Assert.NotNull(key);
                    Assert.NotEqual($"!{key}!", Str.T(key!));
                }
            }
            finally { main.Close(); }
        });
    }

    [Fact]
    public void Spotlight_recovers_its_cutout_and_reveals_targets_inside_scroll_viewports()
    {
        if (!Child) { DlssFeedbackTests.RunIsolated(testType: typeof(Round2PolishUiTests)); return; }
        ReadabilityAndFramesUiTests.RunUi((app, _) =>
        {
            var content = new Grid();
            var firstTarget = new Border { Width = 90, Height = 30, HorizontalAlignment = HorizontalAlignment.Left };
            var scrollTarget = new Border { Width = 220, Height = 34, HorizontalAlignment = HorizontalAlignment.Left };
            var stack = new StackPanel();
            stack.Children.Add(new Border { Height = 500 });
            stack.Children.Add(scrollTarget);
            stack.Children.Add(new Border { Height = 200 });
            var scroll = new ScrollViewer { Content = stack, Height = 160, VerticalAlignment = VerticalAlignment.Bottom };
            var tour = new OnboardingTourOverlay();
            content.Children.Add(firstTarget);
            content.Children.Add(scroll);
            content.Children.Add(tour);
            var window = new Window { Width = 680, Height = 460, Content = content };
            app.MainWindow = window;
            DlssFeedbackTests.PrepareBackgroundWindow(window);
            window.Show();
            try
            {
                var next = Assert.IsType<Button>(tour.FindName("NextButton"));
                var previous = Assert.IsType<Button>(tour.FindName("PrevButton"));
                var highlight = Assert.IsType<Border>(tour.FindName("HighlightRing"));
                var scrim = Assert.IsType<System.Windows.Shapes.Path>(tour.FindName("ScrimPath"));
                tour.Start([
                    new("Str.TourStep1Title", "Str.TourStep1Body", () => firstTarget),
                    new("Str.TourStep2Title", "Str.TourStep2Body", () => null),
                    new("Str.TourStep3Title", "Str.TourStep3Body", () => scrollTarget),
                ]);
                Pump(40);
                Assert.IsType<CombinedGeometry>(scrim.Data);
                next.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Pump(40);
                Assert.IsType<RectangleGeometry>(scrim.Data);
                Assert.Equal(Visibility.Collapsed, highlight.Visibility);
                Assert.Equal(0, scroll.VerticalOffset);

                next.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Pump(40);
                Assert.True(scroll.VerticalOffset > 0);
                var viewport = Assert.IsType<ScrollContentPresenter>(scroll.Template.FindName("PART_ScrollContentPresenter", scroll));
                var viewportBounds = viewport.TransformToVisual(tour).TransformBounds(new Rect(viewport.RenderSize));
                var cutout = Assert.IsType<RectangleGeometry>(Assert.IsType<CombinedGeometry>(scrim.Data).Geometry2).Rect;
                Assert.True(viewportBounds.Contains(cutout));
                var targetCenter = scrollTarget.TransformToVisual(tour).Transform(new Point(scrollTarget.ActualWidth / 2, scrollTarget.ActualHeight / 2));
                Assert.True(cutout.Contains(targetCenter));
                Assert.False(scrim.Data.FillContains(targetCenter));

                previous.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                previous.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Pump(40);
                Assert.IsType<CombinedGeometry>(scrim.Data);
                Assert.True(PressPreviewKey(next, Key.Escape).Handled);
                Assert.False(tour.IsActive);
            }
            finally { window.Close(); }
        });
    }

    private static KeyEventArgs PressPreviewKey(UIElement element, Key key)
    {
        var e = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(element)!, Environment.TickCount, key)
        { RoutedEvent = Keyboard.PreviewKeyDownEvent };
        element.RaiseEvent(e);
        return e;
    }

    private static void Pump(int milliseconds)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(milliseconds) };
        timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    private static void Render(FrameworkElement element, string name)
    {
        element.UpdateLayout();
        Assert.True(element.ActualWidth > 0 && element.ActualHeight > 0);
        var dpi = VisualTreeHelper.GetDpi(element);
        var bitmap = new RenderTargetBitmap(
            (int)Math.Ceiling(element.ActualWidth * dpi.DpiScaleX),
            (int)Math.Ceiling(element.ActualHeight * dpi.DpiScaleY),
            dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle((Brush)Application.Current.FindResource("AppBackdropBrush"), null, new Rect(0, 0, element.ActualWidth, element.ActualHeight));
            dc.DrawRectangle(new VisualBrush(element) { ViewboxUnits = BrushMappingMode.Absolute, Viewbox = new Rect(0, 0, element.ActualWidth, element.ActualHeight) }, null, new Rect(0, 0, element.ActualWidth, element.ActualHeight));
        }
        bitmap.Render(visual);
        Directory.CreateDirectory(Output);
        using var stream = File.Create(Path.Combine(Output, name + ".png"));
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        encoder.Save(stream);
    }
}
