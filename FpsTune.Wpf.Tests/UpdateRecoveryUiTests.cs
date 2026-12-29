using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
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
public sealed class UpdateRecoveryUiTests
{
    [Fact]
    public void Upgrading_preserves_tour_dismissal_and_allows_manual_replay()
    {
        if (Environment.GetEnvironmentVariable("FPSTUNE_DLSS_UI_TEST_CHILD") != "1")
        {
            DlssFeedbackTests.RunIsolated(testType: typeof(UpdateRecoveryUiTests));
            return;
        }
        ReadabilityAndFramesUiTests.RunUi((application, _) =>
        {
            var owner = new MainWindow { Width = 1180, Height = 720 };
            application.MainWindow = owner;
            DlssFeedbackTests.PrepareBackgroundWindow(owner);
            owner.Show();
            try
            {
                var tour = Assert.IsType<OnboardingTourOverlay>(owner.FindName("TourOverlay"));
                owner.ShowStartupVersionIntro();
                Assert.True(tour.IsActive);
                var skip = Assert.IsType<Button>(tour.FindName("SkipButton"));
                skip.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                SettingsService.Load();
                Assert.Equal(UpdateService.DisplayVersion, SettingsService.Current.TourSeenVersion);

                // Simulate an upgrade from a profile that already dismissed the tutorial.
                SettingsService.Current.TourSeenVersion = "0.9.4";
                SettingsService.Save(SettingsService.Current);
                SettingsService.Load();
                owner.ShowStartupVersionIntro();
                Assert.False(tour.IsActive);
                Assert.Equal("0.9.4", SettingsService.Current.TourSeenVersion);

                var replay = Assert.IsType<MenuItem>(owner.FindName("GuideMenuItem"));
                replay.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                Assert.True(tour.IsActive);
                var next = Assert.IsType<Button>(tour.FindName("NextButton"));
                for (var i = 0; i < 7; i++) next.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.False(tour.IsActive);
                SettingsService.Load();
                Assert.Equal(UpdateService.DisplayVersion, SettingsService.Current.TourSeenVersion);
                owner.ShowStartupVersionIntro();
                Assert.False(tour.IsActive);
            }
            finally { owner.Close(); }
        });
    }

    [Fact]
    public void Startup_version_notes_close_before_the_tour_and_english_uses_chinese_for_new_keys()
    {
        if (Environment.GetEnvironmentVariable("FPSTUNE_DLSS_UI_TEST_CHILD") != "1")
        {
            DlssFeedbackTests.RunIsolated(testType: typeof(UpdateRecoveryUiTests));
            return;
        }
        ReadabilityAndFramesUiTests.RunUi((application, _) =>
        {
            var owner = new MainWindow { Width = 1180, Height = 720 };
            application.MainWindow = owner;
            DlssFeedbackTests.PrepareBackgroundWindow(owner);
            owner.Show();
            try
            {
                var newKeyInChinese = Str.T("Str.TourStep1Title");
                var closeInChinese = Str.T("Str.WhatsNewClose");
                owner.NavigateTo("quick");
                var tabs = Assert.IsType<StackPanel>(owner.FindName("SubNavTabs"));
                var quickTab = tabs.Children.OfType<RadioButton>().Single(tab => Equals(tab.Tag, "quick"));
                var quickInChinese = quickTab.Content;
                LangService.Apply(LangService.EnUs);
                Assert.Equal(newKeyInChinese, Str.T("Str.TourStep1Title"));
                Assert.DoesNotContain("!Str.", newKeyInChinese);
                Assert.NotEqual(closeInChinese, Str.T("Str.WhatsNewClose"));
                Assert.NotEqual(quickInChinese, quickTab.Content);
                Assert.Equal(Str.T("Str.NavQuickOpt"), quickTab.Content);

                WhatsNewService.Record("v" + UpdateService.DisplayVersion + "+test", "Offline release notes");
                var tour = Assert.IsType<OnboardingTourOverlay>(owner.FindName("TourOverlay"));
                var dialogObserved = false;
                var tourDuringDialog = false;
                DispatcherTimer? timer = null;
                DialogService.PrepareWindowForTest = dialog =>
                {
                    DlssFeedbackTests.PrepareBackgroundWindow(dialog);
                    if (dialog is not WhatsNewWindow) return;
                    timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
                    timer.Tick += (_, _) =>
                    {
                        timer.Stop();
                        dialogObserved = dialog.IsVisible;
                        tourDuringDialog = tour.IsActive;
                        dialog.Close();
                    };
                    timer.Start();
                };
                owner.OpenCommandPalette();
                owner.ShowStartupVersionIntro();
                Assert.False(tour.IsActive);
                Assert.Null(timer);
                var commandHost = Assert.IsType<ContentControl>(owner.FindName("CommandHost"));
                var palette = Assert.IsType<CommandPaletteView>(commandHost.Content);
                var dismiss = Assert.IsType<Button>(palette.FindName("DismissButton"));
                dismiss.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                DlssFeedbackTests.PumpUntil(() => tour.IsActive);
                timer?.Stop();
                Assert.True(dialogObserved);
                Assert.False(tourDuringDialog);
                Assert.True(tour.IsActive);
                Assert.Equal(UpdateService.DisplayVersion, SettingsService.Current.WhatsNewSeenVersion);
                Assert.Null(WhatsNewService.Pending());
            }
            finally { owner.Close(); }
        });
    }

    [Fact]
    public void Actual_recovery_card_retries_without_losing_failure_actions_and_renders_both_languages()
    {
        if (Environment.GetEnvironmentVariable("FPSTUNE_DLSS_UI_TEST_CHILD") != "1")
        {
            DlssFeedbackTests.RunIsolated(testType: typeof(UpdateRecoveryUiTests));
            return;
        }
        Exception? error = null;
        var thread = new Thread(() =>
        {
            Application? application = null;
            Window? window = null;
            using var fixture = new UpdateRecoveryTests();
            try
            {
                UpdateInstaller.InstallAsync(UpdateRecoveryTests.Info(), _ => { }, default).GetAwaiter().GetResult();
                var attempt = UpdateRecovery.Recent()!;
                application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown, Resources = DlssFeedbackTests.LoadResources() };
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(application.Dispatcher));
                var card = new UpdateCard(attempt);
                window = new Window { Content = card, Width = 440, SizeToContent = SizeToContent.Height,
                    Background = (Brush)application.FindResource("ConsoleBackgroundBrush") };
                application.MainWindow = window;
                DlssFeedbackTests.PrepareBackgroundWindow(window);
                window.Show();
                Assert.Equal(Str.T("Str.UpdateRecovery"), card.Notification.NotificationTitle);
                Assert.True(((Button)card.FindName("RollbackButton")).IsEnabled);
                Assert.True(((Button)card.FindName("ProtectedCopyButton")).IsEnabled);
                Assert.Equal(Visibility.Visible, ((FrameworkElement)card.FindName("RecoveryActions")).Visibility);
                var status = (TextBlock)card.FindName("StatusText");
                Assert.Contains("4", status.Text);
                UpdateRecovery.WorkerOverride = (_, _) => throw new IOException("fixture handover failure");
                ((Button)card.FindName("InstallButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                DlssFeedbackTests.PumpUntil(() => !card.IsRunning && status.Text.Contains("fixture handover failure"));
                Assert.True(window.IsVisible);
                Assert.True(((Button)card.FindName("InstallButton")).IsEnabled);
                Assert.True(((Button)card.FindName("ProtectedCopyButton")).IsEnabled);
                Assert.True(((Button)card.FindName("RollbackButton")).IsEnabled);
                Assert.Equal("failed", UpdateRecovery.Recent()!.Status);
                Assert.NotNull(UpdateRecovery.ProtectedCopy(attempt));
                foreach (var language in new[] { LangService.ZhCn, LangService.EnUs })
                {
                    LangService.Apply(language);
                    card = new UpdateCard(attempt);
                    window.Content = card;
                    window.UpdateLayout();
                    Assert.Equal(Str.T("Str.UpdateRetry"), ((Button)card.FindName("InstallButton")).Content);
                    Assert.DoesNotContain("!Str.", ((TextBlock)card.FindName("NotesText")).Text);
                    Render(card, "recovery-" + language + ".png");
                }
                var missing = new UpdateCard(attempt with { PreviousPackageId = null });
                Assert.False(((Button)missing.FindName("RollbackButton")).IsEnabled);
                Assert.Contains(Str.T("Str.UpdateRollbackUnavailable"), ((TextBlock)missing.FindName("NotesText")).Text);
                var success = new UpdateCard(attempt with { Status = "succeeded" });
                Assert.Equal(Visibility.Collapsed, ((Button)success.FindName("InstallButton")).Visibility);
            }
            catch (Exception ex) { error = ex; }
            finally { window?.Close(); application?.Shutdown(); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)), "Update recovery UI did not finish.");
        if (error is not null) ExceptionDispatchInfo.Capture(error).Throw();
    }
    private static void Render(FrameworkElement element, string name)
    {
        var dpi = VisualTreeHelper.GetDpi(element);
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(element.ActualWidth * dpi.DpiScaleX),
            (int)Math.Ceiling(element.ActualHeight * dpi.DpiScaleY), dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        bitmap.Render(element);
        var output = Path.Combine(DlssFeedbackTests.RepoRoot(), "work", "update-recovery", "ui");
        Directory.CreateDirectory(output);
        using var stream = File.Create(Path.Combine(output, name));
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        encoder.Save(stream);
    }
}
