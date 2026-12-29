using System.IO;
using System.Xml.Linq;
using FpsTune.Wpf.Services;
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
    private static volatile CatalogData? _cache;

    private sealed class CatalogData
    {
        public required IReadOnlyList<OptimizationItemDefinition> Items { get; init; }
        public required IReadOnlyList<string> Order { get; init; }
        public JsonElement Presets { get; init; }
        public int CatalogVersion { get; init; }

        private readonly object _capabilityGate = new();
        private volatile IReadOnlyList<OptimizationItemDefinition>? _machineItems;
        private volatile bool _displayProbeFailed;

        // Keep capability probes out of asset validation and preset/backup lookups.
        // Publish only a complete result. A transient I/O failure must be retryable.
        public IReadOnlyList<OptimizationItemDefinition> ForCurrentMachine()
        {
            if (_machineItems is { } cached) return cached;
            lock (_capabilityGate) return _machineItems ??= CheckAvailability(Items);
        }

        // Never retry a failed probe once per binding. A fresh Detect/Apply uses
        // ForCurrentMachine directly and can repopulate the live result.
        public IReadOnlyList<OptimizationItemDefinition>? ForDisplay()
        {
            if (_machineItems is { } cached) return cached;
            lock (_capabilityGate)
            {
                if (_displayProbeFailed || _machineItems is not null) return _machineItems;
                try { return _machineItems = CheckAvailability(Items); }
                catch (Exception ex) when (ex is not AssetIntegrityException && (ex is IOException or InvalidOperationException))
                {
                    _displayProbeFailed = true;
                    FailureLog.Record("catalog.display-probe", ex);
                    return null;
                }
            }
        }
    }

    /// <summary>目录自身的版本号（catalog.json 的 catalogVersion），供锁文件与检测快照比对。</summary>
    public static int CatalogVersion
    {
        get { return Ensure().CatalogVersion; }
    }

    public static IReadOnlyList<OptimizationItemDefinition> Items
    {
        get { return Ensure().ForCurrentMachine(); }
    }

    // Parse and verify the bundled asset before attempting the optional display probe.
    internal static IReadOnlyList<OptimizationItemDefinition>? DisplayItems => Ensure().ForDisplay();

    public static IReadOnlyList<string> ItemOrder
    {
        get { return Ensure().Order; }
    }

    internal static string Fingerprint => CatalogLock.ComputeFingerprint(Ensure().Items);

    /// <summary>
    /// 仅用于静态目标校验、历史记录与展示。当前机器可用性由 Items 提供，检测和写入仍须经过能力检查。
    /// </summary>
    internal static IReadOnlyList<OptimizationItemDefinition> Metadata => Ensure().Items;

    internal static OptimizationItemDefinition? MetadataFor(string id)
        => Metadata.FirstOrDefault(i => i.Id == id);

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
            return data.Items.Where(i => !i.ManualOnly).Select(i => i.Id).ToList();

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
                    ids.Any(id => !data.Items.Any(i => i.Id == id && !i.ManualOnly)))
                    throw new InvalidOperationException("catalog.json 预设包含空、重复或未知优化项: " + name);
                return ids;
            }

            if (obj.TryGetProperty("exclude", out var exc) && exc.ValueKind == JsonValueKind.Array)
            {
                var exclude = exc.EnumerateArray().Select(x => x.GetString() ?? "").ToHashSet(StringComparer.Ordinal);
                return data.Items.Where(i => !i.ManualOnly && !exclude.Contains(i.Id)).Select(i => i.Id).ToList();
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
        if (_cache is { } cached) return cached;
        lock (Gate) return _cache ??= Parse(LoadJson());
    }

    private static IReadOnlyList<OptimizationItemDefinition> CheckAvailability(
        IReadOnlyList<OptimizationItemDefinition> items)
    {
        // 不支持的项目置灰保留，避免备份/预设引用凭空失效。
        var supportsOverlay = NativePowerOverlay.IsSupported();
        var supportsWindowedGames = WindowsVersionHelper.IsBuildAtLeast(22621);
        var supportsHybridScheduling = CpuTopology.HasHybridCores() == true;
        if (supportsOverlay && supportsWindowedGames && supportsHybridScheduling) return items;
        return items.Select(i => i switch
        {
            _ when i.Id == "power-overlay-perf" && !supportsOverlay => i with { Available = false },
            _ when i.Id == "windowed-games-opt" && !supportsWindowedGames => i with { Available = false },
            _ when i.Id == "cpu-pcore-sched" && !supportsHybridScheduling => i with { Available = false },
            _ => i,
        }).ToList().AsReadOnly();
    }

    private static CatalogData Parse(string json)
    {
        var opts = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        var parsed = JsonSerializer.Deserialize<CatalogFile>(json, opts)
                     ?? throw new InvalidOperationException("catalog.json 解析结果为空");

        if (parsed.Items is null || parsed.Items.Count == 0)
            throw new InvalidOperationException("catalog.json 未包含任何优化项");

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < parsed.Items.Count; index++)
        {
            var it = parsed.Items[index];
            if (it.Targets is not null)
            {
                if (it.Targets is not [ { } target ]) throw new InvalidDataException(Str.T("Str.AssetUntrusted"));
                target.Validate(it, targets);
                _ = CatalogText(target.AppliedMessageKey);
            }
            if (it.ManualOnly)
            {
                if (it.Targets is null) throw new InvalidDataException(Str.T("Str.AssetUntrusted"));
                parsed.Items[index] = it with
                {
                    Name = CatalogText(it.Name), Description = CatalogText(it.Description), SideEffect = CatalogText(it.SideEffect)
                };
            }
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
            Items = parsed.Items.AsReadOnly(),
            Order = parsed.Items.Select(x => x.Id).ToList().AsReadOnly(),
            Presets = parsed.Presets ?? default,
            CatalogVersion = parsed.CatalogVersion,
        };
    }

    private static string LoadJson() => System.Text.Encoding.UTF8.GetString(BundledAssets.ReadCatalog("catalog.json"));

    // The CLI and background workers can load the catalog before a WPF Application exists.
    private static readonly Lazy<Dictionary<string, string>> Text = new(() =>
    {
        using var stream = typeof(OptimizationCatalog).Assembly.GetManifestResourceStream("FpsTune.ChineseText")
            ?? throw new AssetIntegrityException();
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        return XDocument.Load(stream).Root!.Elements().Where(e => e.Attribute(x + "Key") is not null)
            .ToDictionary(e => e.Attribute(x + "Key")!.Value, e => e.Value, StringComparer.Ordinal);
    });

    internal static string? TryChinese(string key) => Text.Value.GetValueOrDefault(key);

    internal static string CatalogText(string key) =>
        key is not null && Text.Value.TryGetValue(key, out var text) && !string.IsNullOrWhiteSpace(text)
            ? text : throw new InvalidDataException(Str.T("Str.AssetUntrusted"));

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
