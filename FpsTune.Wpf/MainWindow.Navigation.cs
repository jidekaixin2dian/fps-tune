using System.Windows;
using System.Windows.Controls;
using FpsTune.Wpf.Core;
using FpsTune.Wpf.Services;
using FpsTune.Wpf.Views;

namespace FpsTune.Wpf;

/// <summary>
/// 主窗口的导航宿主：页面按需创建并缓存、底部 6 钮 Dock 与顶部二级分段栏同步、路由键到页面的映射、以及各页面的入口方法。
/// <para>
/// 边界：页面清单与分组只有一处（<see cref="NavigationRegistry"/>，14 个路由键 + 6 个底部主分组）。
/// 这里不碰窗口装饰、热键、通知卡与托盘——那些分别是外壳、<c>MainWindow.Hotkeys</c>、
/// <c>MainWindow.Notifications</c> 与 <c>MainWindow.Lifetime</c> 的事。
/// </para>
/// </summary>
public partial class MainWindow
{
    /// <summary>
    /// 首页（控制台/经典概览）首批数据就绪信号：App 用它决定 splash 何时放行。
    /// 首帧渲染 ≠ 数据就绪——控制台概览首启会跑后台检测、经典概览要等 WMI 硬件信息，
    /// 首帧时页面仍是占位内容。页面对应工作完成后调用 <see cref="NotifyHomeDataReady"/>。
    /// </summary>
    public event EventHandler? HomeDataReady;

    internal event EventHandler? StartupNavigationRequested;

    internal void NotifyHomeDataReady() => HomeDataReady?.Invoke(this, EventArgs.Empty);

    // 页面按需创建、创建后缓存：启动只构建首页，显著降低冷启动时间与常驻内存。
    private readonly IReadOnlyDictionary<string, Func<UserControl>> _pageFactories = NavigationRegistry.Factories;
    private readonly Dictionary<string, UserControl> _pageCache = new();
    private readonly Dictionary<string, string> _lastSectionRoute = new(StringComparer.Ordinal);

    private Dictionary<string, RadioButton>? _dockButtons;
    private Dictionary<RadioButton, string>? _dockKeys;
    private string? _activeSectionKey;
    private string? _currentRoute;
    private bool _syncingNav;

    private UserControl GetPage(string key)
    {
        if (!_pageCache.TryGetValue(key, out var page))
        {
            page = _pageFactories[key]();
            _pageCache[key] = page;
        }
        return page;
    }

    private void InitializeDockNavigation()
    {
        _dockButtons = new Dictionary<string, RadioButton>(StringComparer.Ordinal)
        {
            ["home"] = DockHome,
            ["games"] = DockGames,
            ["system"] = DockSystem,
            ["visual"] = DockVisual,
            ["session"] = DockSession,
            ["maintain"] = DockMaintain,
        };
        _dockKeys = _dockButtons.ToDictionary(kv => kv.Value, kv => kv.Key);
    }

    public void NavigateTo(string key)
    {
        if (key == "tuning")
        {
            if (PageHost.Content is GameLibraryView library)
            {
                if (!library.OpenSelectedTuning()) OpenTuningSection("pick");
                return;
            }
            OpenTuningSection(null);
            return;
        }
        if (key is "deltafix" or "filters:delta-fix")
        {
            OpenDeltaFix(AppState.GamePath);
            return;
        }
        if (!_pageFactories.ContainsKey(key))
            return;
        if (TuningBusy()) return;
        var page = GetPage(key);
        if (_tuningReturnRoute != key) _tuningReturnRoute = null;
        SwitchPage(key, page);
        if (key == "opt" && page is OptimizeView opt)
            opt.ReloadFromState();
    }

    private void Dock_Checked(object sender, RoutedEventArgs e)
    {
        if (_syncingNav || _dockKeys is null || sender is not RadioButton radio)
            return;
        if (!_dockKeys.TryGetValue(radio, out var sectionKey) || !NavigationRegistry.DockByKey.TryGetValue(sectionKey, out var section))
            return;
        var target = _lastSectionRoute.GetValueOrDefault(sectionKey, section.DefaultRoute);
        NavigateTo(target);
    }

    private void Dock_Click(object sender, RoutedEventArgs e)
    {
        if (_syncingNav || _dockKeys is null || sender is not RadioButton radio)
            return;
        if (_dockKeys.TryGetValue(radio, out var sectionKey) && sectionKey == "home" && _currentRoute == "home" && PageHost.Content is ConsoleView console)
            console.FocusTop();
    }

    private void SubNav_Checked(object sender, RoutedEventArgs e)
    {
        if (_syncingNav || sender is not RadioButton { Tag: string route })
            return;
        NavigateTo(route);
    }

    private void SwitchPage(string key, UserControl page)
    {
        _currentRoute = key;
        SyncNavigationState(key);
        if (ReferenceEquals(PageHost.Content, page))
            return;

        // Present cached content immediately; whole-page fades delayed every navigation
        // and repeatedly rasterized CJK text at fractional translated positions.
        var onHome = page is ConsoleView;
        var focusHome = onHome && GlobalDockBar.IsKeyboardFocusWithin;
        PageHost.MaxWidth = onHome ? double.PositiveInfinity : 1720;
        PageHost.Content = page;
        Views.Controls.UiMotion.AnimatePageEnter(page);
        RefreshPageTip(key);
        if (focusHome)
            page.MoveFocus(new System.Windows.Input.TraversalRequest(System.Windows.Input.FocusNavigationDirection.First));
        if (!string.IsNullOrEmpty(key)) RememberRecentPage(key);
        if (!onHome) StartupNavigationRequested?.Invoke(this, EventArgs.Empty);
    }

    private void SyncNavigationState(string route)
    {
        if (_dockButtons is null) return;
        _syncingNav = true;
        try
        {
            var hasSection = NavigationRegistry.DockByRoute.TryGetValue(route, out var section);
            if (hasSection && section is not null)
                _lastSectionRoute[section.Key] = route;

            foreach (var (sectionKey, button) in _dockButtons)
            {
                var shouldCheck = hasSection && section is not null && string.Equals(sectionKey, section.Key, StringComparison.Ordinal);
                if (button.IsChecked != shouldCheck)
                    button.IsChecked = shouldCheck;
            }

            UpdateSettingsChrome(string.Equals(route, "settings", StringComparison.Ordinal));
            SyncSubNavigation(hasSection ? section : null, route);
        }
        finally
        {
            _syncingNav = false;
        }
    }

    private void SyncSubNavigation(DockSection? section, string activeRoute)
    {
        if (section is null || section.SubItems.Count == 0)
        {
            _activeSectionKey = section?.Key;
            SubNavTabs.Children.Clear();
            SubNavBar.Visibility = SubNavActions.Visibility = _tuningReturnRoute == activeRoute
                ? Visibility.Visible : Visibility.Collapsed;
            return;
        }

        if (!string.Equals(_activeSectionKey, section.Key, StringComparison.Ordinal))
        {
            _activeSectionKey = section.Key;
            SubNavTabs.Children.Clear();
            var tabStyle = (Style)FindResource("ConsoleSubTabStyle");
            foreach (var item in section.SubItems)
            {
                var tab = new RadioButton
                {
                    GroupName = "SectionSubNav",
                    Tag = item.Route,
                    Style = tabStyle,
                };
                tab.Checked += SubNav_Checked;
                SubNavTabs.Children.Add(tab);
            }
            RefreshSubNavigationLabels();
        }

        foreach (var tab in SubNavTabs.Children.OfType<RadioButton>())
        {
            var isCurrent = string.Equals(tab.Tag as string, activeRoute, StringComparison.Ordinal);
            if (tab.IsChecked != isCurrent)
                tab.IsChecked = isCurrent;
        }

        SubNavActions.Visibility = _tuningReturnRoute == activeRoute ? Visibility.Visible : Visibility.Collapsed;
        SubNavBar.Visibility = Visibility.Visible;
    }

    private void RefreshSubNavigationLabels()
    {
        if (_activeSectionKey is not { } key || !NavigationRegistry.DockByKey.TryGetValue(key, out var section)) return;
        for (var i = 0; i < section.SubItems.Count && i < SubNavTabs.Children.Count; i++)
        {
            var item = section.SubItems[i];
            var tab = (RadioButton)SubNavTabs.Children[i];
            if (item.IncludeCatalogCount) tab.Content = Str.T(item.LabelKey, OptimizationCatalog.ItemOrder.Count);
            else tab.SetResourceReference(ContentControl.ContentProperty, item.LabelKey);
        }
    }

    /// <summary>首页"继续使用"：记录最近访问页面（首页本身除外），最多保留 6 个。</summary>
    private void RememberRecentPage(string key)
    {
        if (key == "home") return;
        var settings = SettingsService.Current;
        var recent = settings.RecentPages ??= [];
        recent.Remove(key);
        recent.Insert(0, key);
        if (recent.Count > 6) recent.RemoveRange(6, recent.Count - 6);
        try { SettingsService.Save(settings); }
        catch (Exception) { /* 最近访问记录失败不阻断导航。 */ }
    }

    private void More_Click(object sender, RoutedEventArgs e)
    {
        MoreMenu.PlacementTarget = MoreButton;
        MoreMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        MoreMenu.IsOpen = !MoreMenu.IsOpen;
    }

    public void ShowOptimizePage()
    {
        NavigateTo("opt");
        if (GetPage("opt") is OptimizeView opt)
            opt.ReloadFromState();
    }

    /// <summary>审查类页面挑好优化项后，直接带进优化页的审阅流程（写入仍由用户在审阅窗确认）。</summary>
    internal void ReviewOptimizationItems(IEnumerable<string> ids)
    {
        var selected = ids.Distinct(StringComparer.Ordinal).ToArray();
        if (selected.Length == 0) return;
        ShowOptimizePage();
        if (GetPage("opt") is OptimizeView opt)
            opt.SelectForReview(selected);
    }

    internal void ReviewSelection(IEnumerable<string> ids)
    {
        ShowOptimizePage();
        ((OptimizeView)GetPage("opt")).SelectForReview(ids);
    }

    internal Task<bool> RefreshDetectionAsync() => ((DetectView)GetPage("detect")).RunDetectionAsync();

    /// <summary>切换游戏只同步已打开过的检测页，保持首次访问按需加载。</summary>
    internal void NotifyGameSwitched()
    {
        if (_tuningReturnRoute is not null && !string.Equals(_returnGame, AppState.GamePath, StringComparison.OrdinalIgnoreCase))
        {
            _tuningReturnRoute = null;
            if (_currentRoute is not null) SyncNavigationState(_currentRoute);
        }
        if (PageHost.Content is GameTuningWorkspace workspace) workspace.Synchronize();
        if (_pageCache.TryGetValue("detect", out var page) && page is DetectView detect)
            detect.OnGameSwitched();
    }

    /// <summary>0.2.2 M2 收尾：接入游戏上下文服务（忙检数据源 + 自动补检测）。</summary>
    private void HookGameContextService()
    {
        GameContextService.IsBusyProvider = () => PageHost.Content is GameTuningWorkspace { IsBusy: true }
            || PageHost.Content is GameLibraryView { Retesting: true }
            || _pageCache.TryGetValue("detect", out var page)
            && page is DetectView d && d.DetectionInFlight;
        GameContextService.GameSwitched += () =>
        {
            NotifyGameSwitched();
            if (GameContextService.NeedsDetection)
            {
                GameContextService.ClearNeedsDetection();
                _ = RefreshDetectionAsync();
            }
        };
    }

    internal void OpenDeltaSession()
    {
        NavigateTo("session");
        ((SessionView)GetPage("session")).PrepareDeltaSession();
    }

    internal async Task OpenPreparationSettingsAsync()
    {
        NavigateTo("home");
        await ((ConsoleView)GetPage("home")).ConfigurePreparationAsync();
    }

    internal void OpenRecordingOptions(string? targetPath = null)
    {
        NavigateTo("session");
        var session = (SessionView)GetPage("session");
        session.OpenAutomationOptions(targetPath);
    }

    internal void OpenDeltaFixFromHome() => OpenDeltaFix(AppState.GamePath);

    internal void OpenDeltaFix(string? gameExe) => OpenTuningSection("cache", gameExe);

    /// <summary>
    /// 控制台概览首次「基础建议」（P3-9）：先到检测页做一次只读体检建立信任与基线，
    /// 成功后再带着建议项进优化页审阅。检测失败不标记引导已见——下次点击仍会先体检。
    /// </summary>
    internal async Task ReviewSelectionWithIntroAsync(IReadOnlyList<string> ids)
    {
        NavigateTo("detect");
        if (GetPage("detect") is DetectView detect)
        {
            var ok = await detect.RunOnboardingDetectionAsync();
            if (!ok)
            {
                DialogService.Warning(Str.T("Str.DetectAndOptimize"), Str.T("Str.DetectIncomplete"));
                return;
            }
        }
        StateStore.MarkOnboardingSeen();
        ReviewSelection(ids.Count == 0 ? DeltaPreparation.PendingItems(AppState.Items, true) : ids);
    }

    public async Task RunOnboardingAsync()
    {
        // 第一步：先去检测页完成一次检测。
        NavigateTo("detect");
        if (GetPage("detect") is DetectView detect)
        {
            var ok = await detect.RunOnboardingDetectionAsync();
            if (!ok)
            {
                DialogService.Warning(Str.T("Str.DetectAndOptimize"), Str.T("Str.DetectIncomplete"));
                return;
            }
        }

        // 第二步：检测完成后引导用户进入优化页。
        ShowOptimizePage();
        DialogService.Info(Str.T("Str.DetectAndOptimize"), Str.T("Str.DetectDoneHint"));
    }

    public void RefreshHomeContacts()
    {
        // Legacy contact fields remain readable; community feedback is now a global entry.
    }
}
