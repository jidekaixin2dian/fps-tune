using FpsTune.Wpf.Core;

namespace FpsTune.Wpf.Services;

public sealed record WorkspaceCommand(string Id, string Title, string Description, string Group,
    string Route, string? Target, string SearchText);

// Navigation only: no shell text, system writes, background polling or network queries.
public sealed class WorkspaceCommands
{
    private readonly List<string> _recent = [];
    public static IReadOnlyList<WorkspaceCommand> Build()
    {
        var entries = new List<WorkspaceCommand>();
        foreach (var page in NavigationRegistry.Pages)
        {
            if (page.TitleKey is { } title)
                Add("page:" + page.Key, title, "Str.CommandPage", page.Key, null,
                    page.SearchAlias.StartsWith("Str.", StringComparison.Ordinal) ? Str.T(page.SearchAlias) : page.SearchAlias);
        }
        foreach (var (target, title, aliases) in new[] {
            ("dlss", "Str.CommandDlss", "DLSS NVIDIA RTX K J M preset"),
            ("drs", "Str.CommandDrs", "NVIDIA DRS 3D VSync texture shader cache"),
            ("advice", "Str.CommandAdvice", "AMD Intel NVIDIA driver checklist advice") })
            Add("display:" + target, title, "Str.NavDisplay", "display", target, aliases);
        Add("filters:color", "Str.CommandColor", "Str.NavFilters", "filters", "color",
            "ICC ICM digital vibrance saturation color monitor");
        Add("filters:delta-fix", "Str.TuneDeltaCache", "Str.TunePage", "tuning", "cache", Str.T("Str.TuneDeltaAliases"));
        Add("tuning:delta", "Str.TuneDeltaTitle", "Str.TunePage", "tuning", "delta", Str.T("Str.TuneDeltaAliases"));
        Add("tuning:valorant", "Str.TuneValorant", "Str.TunePage", "tuning", "valorant", Str.T("Str.TuneValorantAliases"));
        Add("tuning:cpu", "Str.TuneValCpu", "Str.TunePage", "tuning", "cpu", Str.T("Str.TuneCpuAliases"));
        Add("tuning:dpc", "Str.TuneValDpc", "Str.TunePage", "tuning", "dpc", Str.T("Str.TuneDpcAliases"));
        Add("tuning:config", "Str.TuneCheck", "Str.TunePage", "tuning", "config", Str.T("Str.TuneConfigAliases"));
        Add("tuning:benchmark", "Str.TuneBenchTab", "Str.TunePage", "tuning", "bench", Str.T("Str.TuneBenchmarkAliases"));
        foreach (var (target, title, alias) in new[] {
            ("appearance", "Str.SettingsAppearance", "Str.CommandAliasAppearance"), ("startup", "Str.SettingsStartup", "Str.CommandAliasStartup"), ("game", "Str.SettingsGame", "Str.CommandAliasGames"),
            ("data", "Str.SettingsData", "Str.CommandAliasData"), ("wallpaper", "Str.Wallpaper", "Str.CommandAliasWallpaper"), ("about", "Str.SectionAbout", "Str.CommandAliasUpdate") })
            Add("settings:" + target, title, "Str.NavSettings", "settings", target,
                Str.T(alias));
        foreach (var item in OptimizationCatalog.Metadata)
            entries.Add(new("item:" + item.Id, item.DisplayName, item.DisplayDescription, Str.T("Str.ItemsTitle"),
                "opt", item.Id, string.Join(" ", item.Id, item.Name, item.NameEn, item.Description, item.DescriptionEn, item.Group)));
        Add("tools:health", "Str.HealthTitle", "Str.NavTools", "tools", "health", Str.T("Str.HealthKeywords"));
        Add("tools:memory", "Str.MemoryTitle", "Str.NavTools", "tools", "memory", Str.T("Str.MemoryUsage"));
        Add("display:resolution", "Str.ScreenTestName", "Str.NavDisplay", "display", "resolution", Str.T("Str.ScreenTestKeywords"));
        entries.Add(new("tools:network", Str.T("Str.NetworkProbeTitle"), Str.T("Str.NetworkProbeDescription"), Str.T("Str.NavTools"), "tools", "network", Str.T("Str.NetworkProbeKeywords")));
        entries.Add(new("tools:ports", Str.T("Str.NetworkPortsTitle"), Str.T("Str.NetworkPortsDescription"), Str.T("Str.NavTools"), "tools", "ports", Str.T("Str.NetworkPortsKeywords")));
        return entries;

        void Add(string id, string title, string group, string route, string? target, string aliases)
        {
            var name = Str.T(title); var category = Str.T(group);
            entries.Add(new(id, name, Str.T("Str.CommandOpenHint", category), category, route, target, name + " " + category + " " + aliases));
        }
    }

    public IReadOnlyList<WorkspaceCommand> Search(string? query)
    {
        var all = Build();
        var terms = (query ?? "").Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (terms.Length == 0)
            return _recent.Select(id => all.FirstOrDefault(c => c.Id == id)).OfType<WorkspaceCommand>()
                .Concat(all.Where(c => c.Id.StartsWith("page:", StringComparison.Ordinal)))
                .DistinctBy(c => c.Id).Take(14).ToArray();
        return all.Where(c => terms.All(t => Contains(c.Title, t) || Contains(c.SearchText, t)))
            .OrderBy(c => c.Id.Equals("item:" + query!.Trim(), StringComparison.OrdinalIgnoreCase) ? 0
                : c.Title.StartsWith(query!.Trim(), StringComparison.OrdinalIgnoreCase) ? 1
                : terms.All(t => Contains(c.Title, t)) ? 2 : 3)
            .ThenBy(c => c.Id.StartsWith("item:", StringComparison.Ordinal) ? 1 : 0)
            .ThenBy(c => c.Target is null ? 1 : 0)
            .ThenBy(c => c.Title, StringComparer.CurrentCultureIgnoreCase).Take(40).ToArray();
    }
    public void Remember(string id)
    {
        if (!Build().Any(c => c.Id == id)) return;
        _recent.Remove(id); _recent.Insert(0, id);
        if (_recent.Count > 6) _recent.RemoveRange(6, _recent.Count - 6);
    }
    private static bool Contains(string value, string term) => value.Contains(term, StringComparison.OrdinalIgnoreCase);
}
