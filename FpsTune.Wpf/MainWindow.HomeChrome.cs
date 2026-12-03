using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using FpsTune.Wpf.Services;
using FpsTune.Wpf.Views;
using FpsTune.Wpf.Views.Controls;

namespace FpsTune.Wpf;

public partial class MainWindow
{
    private void UpdateSettingsChrome(bool onSettings)
    {
        if (onSettings)
        {
            ConsoleSettingsButton.SetResourceReference(Control.BackgroundProperty, "ConsoleSelectedBrush");
            ConsoleSettingsButton.SetResourceReference(Control.ForegroundProperty, "ConsoleAccentBrush");
        }
        else
        {
            ConsoleSettingsButton.ClearValue(Control.BackgroundProperty);
            ConsoleSettingsButton.ClearValue(Control.ForegroundProperty);
        }
    }

    private void UpdateSubNavTuningState()
    {
        if (SubNavTuningButton is null) return;
        var supported = GameTuning.Identify(AppState.GamePath) is not null;
        SubNavTuningButton.IsEnabled = supported;
        SubNavTuningButton.ToolTip = supported ? Str.T("Str.TuningTitle") : Str.T("Str.SubNavTuningUnavailable");
    }

    private void SubNavTuning_Click(object sender, RoutedEventArgs e)
    {
        if (AppState.GamePath is { } path) OpenGameTuning(path);
    }

    private void ConsoleSettings_Click(object sender, RoutedEventArgs e) => NavigateTo("settings");

    private void ConsoleTheme_Click(object sender, RoutedEventArgs e)
    {
        ConsoleThemeMenu.PlacementTarget = ConsoleThemeButton;
        ConsoleThemeMenu.Placement = PlacementMode.Bottom;
        ConsoleThemeMenu.IsOpen = true;
    }

    private void ConsoleThemeMenu_Opened(object sender, RoutedEventArgs e)
    {
        foreach (var item in ConsoleThemeMenu.Items.OfType<MenuItem>())
            item.IsChecked = Equals(item.Tag, ThemeManager.CurrentMode);
    }

    private void ConsoleThemeMode_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string mode } || mode == ThemeManager.CurrentMode) return;
        var result = SettingBinder.PersistValue(s => s.ThemeMode, (s, v) => s.ThemeMode = v, mode);
        if (!result.Ok)
        {
            DialogService.Warning(Str.T("Str.SettingsAppearance"), Str.T("Str.SettingsSaveFailed", result.Detail!));
            return;
        }
        ThemeReveal.SwitchTheme(mode);
        if (result.MemoryOnly) DialogService.Warning(Str.T("Str.SettingsAppearance"), result.Message());
    }

    // ---------- 每页独立轻提示 ----------

    private readonly HashSet<string> _visitedPageTips = new(StringComparer.OrdinalIgnoreCase);

    internal static string? PageTipKeyFor(string? route) => route switch
    {
        "home" => "Str.PageTipHome",
        "games" => "Str.PageTipGames",
        "deltafix" => "Str.PageTipDeltaFix",
        "quick" => "Str.PageTipQuick",
        "detect" => "Str.PageTipDetect",
        "opt" => "Str.PageTipOpt",
        "startup" => "Str.PageTipStartup",
        "display" => "Str.PageTipDisplay",
        "filters" => "Str.PageTipFilters",
        "crosshair" => "Str.PageTipCrosshair",
        "session" => "Str.PageTipSession",
        "backup" => "Str.PageTipBackup",
        "tools" => "Str.PageTipTools",
        "settings" => "Str.PageTipSettings",
        _ => null,
    };

    private void RefreshPageTip(string? route)
    {
        var key = PageTipKeyFor(route);
        if (key is null)
        {
            PageTipBar.Visibility = Visibility.Collapsed;
            UpdatePageTipButtonChrome(false);
            return;
        }
        PageTipText.Text = Str.T(key);
        var dismissed = SettingsService.Current.DismissedPageTips ?? [];
        var autoShow = route != "home" && _visitedPageTips.Add(route!)
            && !dismissed.Contains(route!, StringComparer.OrdinalIgnoreCase);
        PageTipBar.Visibility = autoShow ? Visibility.Visible : Visibility.Collapsed;
        UpdatePageTipButtonChrome(autoShow);
    }

    private void UpdatePageTipButtonChrome(bool open)
    {
        if (open)
        {
            PageTipToggleButton.SetResourceReference(Control.BackgroundProperty, "ConsoleSelectedBrush");
            PageTipToggleButton.SetResourceReference(Control.ForegroundProperty, "ConsoleAccentBrush");
        }
        else
        {
            PageTipToggleButton.ClearValue(Control.BackgroundProperty);
            PageTipToggleButton.ClearValue(Control.ForegroundProperty);
        }
    }

    private void PageTipToggle_Click(object sender, RoutedEventArgs e)
    {
        var key = PageTipKeyFor(_currentRoute);
        if (key is null) return;
        PageTipText.Text = Str.T(key);
        var show = PageTipBar.Visibility != Visibility.Visible;
        PageTipBar.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        UpdatePageTipButtonChrome(show);
    }

    private void PageTipDismiss_Click(object sender, RoutedEventArgs e)
    {
        PageTipBar.Visibility = Visibility.Collapsed;
        UpdatePageTipButtonChrome(false);
        if (string.IsNullOrEmpty(_currentRoute)) return;
        var settings = SettingsService.Current;
        var list = settings.DismissedPageTips ??= [];
        if (!list.Contains(_currentRoute, StringComparer.OrdinalIgnoreCase))
        {
            list.Add(_currentRoute);
            try { SettingsService.Save(settings); } catch { }
        }
    }

    // ---------- 版本升级大新手引导（聚光灯高亮） ----------

    private Action? _deferredStartupVersionIntro;

    internal void ShowStartupVersionIntro(Action? showWarnings = null)
    {
        if (!IsLoaded || !IsVisible) return;
        if (StartupIntroBlocked())
        {
            _deferredStartupVersionIntro = () => ShowStartupVersionIntro(showWarnings);
            return;
        }
        try { WhatsNewWindow.ShowIfPending(this); }
        catch { /* 弹窗失败不影响主界面，下次启动还会再试。 */ }
        if (IsVisible) showWarnings?.Invoke();
        if (!IsLoaded || !IsVisible) return;
        if (!string.Equals(SettingsService.Current.TourSeenVersion, UpdateService.DisplayVersion, StringComparison.Ordinal))
            StartOnboardingTour(afterFinish: ContinueStartupChecks);
        else ContinueStartupChecks();

        void ContinueStartupChecks()
        {
            if (IsVisible && UserDataPaths.RootOverride is null) _ = CheckStartupUpdateAsync();
        }
    }

    private bool StartupIntroBlocked() => CommandOverlay.Visibility == Visibility.Visible || _productDialog is not null || TourOverlay.IsActive;

    private void ResumeStartupVersionIntro()
    {
        if (_deferredStartupVersionIntro is not { } resume || StartupIntroBlocked()) return;
        _deferredStartupVersionIntro = null;
        _ = Dispatcher.InvokeAsync(resume, DispatcherPriority.ApplicationIdle);
    }

    internal void StartOnboardingTour(bool markSeenOnFinish = true, Action? afterFinish = null)
    {
        ScrollViewer? homeScroll = null;
        var originalOffset = 0d;
        void OpenHome()
        {
            NavigateTo("home");
            if (homeScroll is null && PageHost.Content is ConsoleView console && console.FindName("ConsoleScroll") is ScrollViewer scroll)
            {
                homeScroll = scroll;
                originalOffset = scroll.VerticalOffset;
            }
        }

        var steps = new TourStep[]
        {
            new("Str.TourStep1Title", "Str.TourStep1Body",
                () => TitleBrandCluster,
                OpenHome,
                new Thickness(14, 10, 16, 10)),
            new("Str.TourStep2Title", "Str.TourStep2Body",
                () => PageHost.Content is ConsoleView console
                    ? ((console.FindName("ConsoleQuickDeck") as Border)?.Child as FrameworkElement ?? console)
                    : PageHost,
                OpenHome,
                new Thickness(12, 12, 12, 12)),
            new("Str.TourStep3Title", "Str.TourStep3Body", () => DockGames, Padding: new Thickness(12, 6, 12, 6)),
            new("Str.TourStep4Title", "Str.TourStep4Body", () => DockSystem, Padding: new Thickness(12, 6, 12, 6)),
            new("Str.TourStep5Title", "Str.TourStep5Body", () => DockVisual, Padding: new Thickness(12, 6, 12, 6)),
            new("Str.TourStep6Title", "Str.TourStep6Body", () => DockMaintain, Padding: new Thickness(12, 6, 12, 6)),
            new("Str.TourStep7Title", "Str.TourStep7Body", () => TitleActions, Padding: new Thickness(12, 8, 12, 8)),
        };
        TourOverlay.Start(steps, () =>
        {
            homeScroll?.ScrollToVerticalOffset(originalOffset);
            if (markSeenOnFinish)
            {
                var settings = SettingsService.Current;
                settings.TourSeenVersion = UpdateService.DisplayVersion;
                try { SettingsService.Save(settings); } catch { }
            }
            afterFinish?.Invoke();
            ResumeStartupVersionIntro();
        });
    }
}

