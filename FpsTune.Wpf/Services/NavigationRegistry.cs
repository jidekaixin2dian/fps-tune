using System.Windows.Controls;
using FpsTune.Wpf.Views;

namespace FpsTune.Wpf.Services;

// 具名委托保留页面返回类型，读取路由和搜索元数据时无需初始化 WPF 泛型参数。
internal delegate UserControl PageFactory();

/// <summary>页面构造、搜索入口与底部 6 钮 Dock 分组。</summary>
internal sealed record NavPage(string Key, PageFactory Create, string? TitleKey = null, string SearchAlias = "");

internal sealed record SubNavItem(string Route, string LabelKey, bool IncludeCatalogCount = false);

internal sealed record DockSection(string Key, string DefaultRoute, IReadOnlyList<SubNavItem> SubItems);

internal static class NavigationRegistry
{
    internal static readonly IReadOnlyList<NavPage> Pages =
    [
        new("home", () => new ConsoleView(), "Str.NavHome", "Str.CommandAliasHome"),
        new("games", () => new GameLibraryView(), "Str.NavGames", "Str.LibrarySearch"),
        new("quick", () => new QuickOptimizeView(), "Str.NavQuickOpt", "Str.QuickOptTitle"),
        new("detect", () => new DetectView(), "Str.NavDetect", "Str.CommandAliasDetect"),
        new("opt", () => new OptimizeView(), "Str.NavOpt", "Str.CommandAliasOptimize"),
        new("display", () => new DisplayQualityView(), "Str.NavDisplay", "Str.CommandAliasDisplay"),
        new("filters", () => new FilterView(), "Str.NavFilters", "Str.CommandAliasFilters"),
        new("crosshair", () => new CrosshairView(), "Str.CrosshairTitle", "crosshair overlay reticle"),
        new("tuning", () => new GameTuningWorkspace(), "Str.TunePage", "Str.TuneSearch"),
        new("session", () => new SessionView(), "Str.NavSession", "Str.CommandAliasSession"),
        new("backup", () => new BackupLogView(), "Str.NavBackup", "Str.CommandAliasBackup"),
        new("tools", () => new MaintenanceView(), "Str.NavTools", "Str.CommandAliasTools"),
        new("startup", () => new StartupAuditView()),
        new("settings", () => new SettingsView(), "Str.NavSettings", "Str.CommandAliasSettings"),
    ];

    internal static readonly IReadOnlyList<DockSection> DockSections =
    [
        new("home", "home", []),
        new("games", "games",
        [
            new("games", "Str.SubNavGameList"),
            new("tuning", "Str.TunePage"),
        ]),
        new("system", "quick",
        [
            new("quick", "Str.NavQuickOpt"),
            new("detect", "Str.SubNavBottleneck"),
            new("opt", "Str.SubNavAllOptCount", IncludeCatalogCount: true),
            new("startup", "Str.NavStartup"),
        ]),
        new("visual", "display",
        [
            new("display", "Str.SubNavDisplayGpu"),
            new("filters", "Str.SubNavFilters"),
            new("crosshair", "Str.CrosshairTitle"),
        ]),
        new("session", "session", []),
        new("maintain", "backup",
        [
            new("backup", "Str.SubNavBackupRestore"),
            new("tools", "Str.SubNavTools"),
        ]),
    ];

    internal static IReadOnlyDictionary<string, DockSection> DockByKey { get; } =
        DockSections.ToDictionary(s => s.Key, StringComparer.Ordinal);

    internal static IReadOnlyDictionary<string, DockSection> DockByRoute { get; } = BuildDockByRoute();

    internal static IReadOnlyDictionary<string, PageFactory> Factories { get; } =
        Pages.ToDictionary(p => p.Key, p => p.Create, StringComparer.Ordinal);

    private static Dictionary<string, DockSection> BuildDockByRoute()
    {
        var map = new Dictionary<string, DockSection>(StringComparer.Ordinal);
        foreach (var section in DockSections)
        {
            map[section.DefaultRoute] = section;
            foreach (var item in section.SubItems)
                map[item.Route] = section;
        }
        return map;
    }
}
