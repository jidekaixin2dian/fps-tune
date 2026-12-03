using System.IO;
using System.Text.Json;

namespace FpsTune.Wpf.Core;

/// <summary>
/// 优化项与预设的唯一数据源：catalog/catalog.json。
/// 检测/应用/还原引擎与 CLI 均消费同一份文件；
/// 引用 catalog 中不存在的 id 会在启动时立即失败。
/// </summary>
public static class OptimizationCatalog
{
    private static readonly object Gate = new();
    private static CatalogData? _cache;

    private sealed class CatalogData
    {
        public List<OptimizationItemDefinition> Items { get; init; } = new();
        public List<string> Order { get; init; } = new();
        public JsonElement Presets { get; init; }
        public int CatalogVersion { get; init; }
    }

    /// <summary>目录自身的版本号（catalog.json 的 catalogVersion），供锁文件与检测快照比对。</summary>
    public static int CatalogVersion
    {
        get { return Ensure().CatalogVersion; }
    }

    public static IReadOnlyList<OptimizationItemDefinition> Items
    {
        get { return Ensure().Items; }
    }

    public static IReadOnlyList<string> ItemOrder
    {
        get { return Ensure().Order; }
    }

    /// <summary>catalog 中定义的预设名（供 CLI 校验与帮助信息使用）。</summary>
    public static IReadOnlyList<string> PresetNames
    {
        get
        {
            var data = Ensure();
            var names = new List<string>();
            if (data.Presets.ValueKind == JsonValueKind.Object)
                names.AddRange(data.Presets.EnumerateObject().Select(p => p.Name));
            return names;
        }
    }

    /// <summary>按明确的预设解析项目；未知预设在系统写入前报错。</summary>
    public static IReadOnlyList<string> ResolvePreset(string name)
    {
        return ResolveFrom(Ensure(), name);
    }

    /// <summary>测试入口：直接解析给定的 catalog JSON，绕过单例缓存。</summary>
    internal static IReadOnlyList<string> ResolvePresetFromJson(string json, string name)
    {
        return ResolveFrom(Parse(json), name);
    }

    private static IReadOnlyList<string> ResolveFrom(CatalogData data, string name)
    {
        if (name == "full")
            return data.Order.ToList();

        // 不以默认方案替代未知输入。
        return ResolveNamed(data, name)
               ?? throw new InvalidOperationException(
                   "catalog.json 预设无法解析: " + name);
    }

    /// <summary>解析具名预设；不存在或格式非法（无 include/exclude）返回 null。</summary>
    private static IReadOnlyList<string>? ResolveNamed(CatalogData data, string name)
    {
        if (data.Presets.ValueKind != JsonValueKind.Object)
            return null;

        foreach (var p in data.Presets.EnumerateObject())
        {
            if (!string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
                continue;

            if (p.Value.ValueKind != JsonValueKind.Object)
                return null;

            var obj = p.Value;
            if (obj.TryGetProperty("include", out var inc) && inc.ValueKind == JsonValueKind.Array)
            {
                var ids = inc.EnumerateArray().Select(x => x.GetString() ?? "").ToList();
                if (ids.Count == 0 || ids.Distinct(StringComparer.Ordinal).Count() != ids.Count ||
                    ids.Any(id => !data.Order.Contains(id, StringComparer.Ordinal)))
                    throw new InvalidOperationException("catalog.json 预设包含空、重复或未知优化项: " + name);
                return ids;
            }

            if (obj.TryGetProperty("exclude", out var exc) && exc.ValueKind == JsonValueKind.Array)
            {
                var exclude = exc.EnumerateArray().Select(x => x.GetString() ?? "").ToHashSet(StringComparer.Ordinal);
                return data.Order.Where(id => !exclude.Contains(id)).ToList();
            }

            return null;
        }

        return null;
    }

    /// <summary>
    /// 丢掉缓存：<c>Available</c> 依赖运行时能力（例如系统是否提供现代电源模式），
    /// 能力或注入状态变化后必须重建，否则拿到的还是旧目录。
    /// </summary>
    internal static void Invalidate()
    {
        lock (Gate)
        {
            _cache = null;
        }
    }

    private static CatalogData Ensure()
    {
        if (_cache is not null)
            return _cache;
        lock (Gate)
        {
            if (_cache is not null)
                return _cache;

            var data = Parse(LoadJson());
            // 按机器能力收敛可用性：不支持的项目置灰保留在列表里而不是消失，
            // 避免备份/预设引用凭空失效。
            var supportsOverlay = NativePowerOverlay.IsSupported();
            var supportsWindowedGames = WindowsVersionHelper.IsBuildAtLeast(22621);
            var supportsHybridScheduling = CpuTopology.HasHybridCores() == true;
            if (!supportsOverlay || !supportsWindowedGames || !supportsHybridScheduling)
                data = new CatalogData
                {
                    Items = data.Items.Select(i => i switch
                    {
                        _ when i.Id == "power-overlay-perf" && !supportsOverlay => i with { Available = false },
                        _ when i.Id == "windowed-games-opt" && !supportsWindowedGames => i with { Available = false },
                        _ when i.Id == "cpu-pcore-sched" && !supportsHybridScheduling => i with { Available = false },
                        _ => i,
                    }).ToList(),
                    Order = data.Order,
                    Presets = data.Presets,
                    CatalogVersion = data.CatalogVersion
                };
            _cache = data;
            return _cache;
        }
    }

    private static CatalogData Parse(string json)
    {
        var opts = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        var parsed = JsonSerializer.Deserialize<CatalogFile>(json, opts)
                     ?? throw new InvalidOperationException("catalog.json 解析结果为空");

        if (parsed.Items is null || parsed.Items.Count == 0)
            throw new InvalidOperationException("catalog.json 未包含任何优化项");

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var it in parsed.Items)
        {
            if (string.IsNullOrWhiteSpace(it.Id))
                throw new InvalidOperationException("catalog.json 存在空 id");
            if (!seen.Add(it.Id))
                throw new InvalidOperationException($"catalog.json 中 id 重复: {it.Id}");
        }

        // 预设名是 GUI/CLI 的固定契约，
        // 这两个名字缺失说明 catalog 被改坏，启动即报错比静默回退更诚实。
        var presetNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (parsed.Presets is { ValueKind: JsonValueKind.Object } presets)
            presetNames.UnionWith(presets.EnumerateObject().Select(p => p.Name));
        foreach (var required in new[] { "balanced", "safe-only" })
        {
            if (!presetNames.Contains(required))
                throw new InvalidOperationException($"catalog.json 缺少必需预设: {required}");
        }

        return new CatalogData
        {
            Items = parsed.Items,
            Order = parsed.Items.Select(x => x.Id).ToList(),
            Presets = parsed.Presets ?? default,
            CatalogVersion = parsed.CatalogVersion,
        };
    }

    private static string LoadJson()
    {
        // 1) 外部文件（绿色目录 / 开发输出），便于不重编译即可调整文案
        var external = Path.Combine(AppContext.BaseDirectory, "catalog.json");
        if (File.Exists(external))
            return File.ReadAllText(external);

        // 2) 嵌入资源（单文件发布）
        var asm = typeof(OptimizationCatalog).Assembly;
        using var stream = asm.GetManifestResourceStream("FpsTune.Wpf.Catalog.catalog.json");
        if (stream is null)
            throw new FileNotFoundException(
                "未找到 catalog.json：既无外部文件也无嵌入资源 " +
                "(FpsTune.Wpf.Catalog.catalog.json)");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private sealed class CatalogFile
    {
        public List<OptimizationItemDefinition>? Items { get; set; }
        public JsonElement? Presets { get; set; }
        /// <summary>
        /// 目录自身的版本号（不是程序版本）。只在「目录语义发生变化」时递增，
        /// 由 <see cref="CatalogLock"/> 与 catalog.lock.json 一起守门；
        /// 旧的外部 catalog.json 没这个字段时按 0 处理，不报错。
        /// </summary>
        public int CatalogVersion { get; set; }
    }
}
