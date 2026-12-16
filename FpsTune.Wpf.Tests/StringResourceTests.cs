using System.Text.RegularExpressions;
using Xunit;

namespace FpsTune.Wpf.Tests;

/// <summary>
/// 界面字符串资源（<c>Resources/Strings.*.xaml</c>）一致性守卫。
///
/// 缺键在运行时只会显示 <c>!key!</c>（见 <c>Services/Str.cs</c>），编译与单测都不报错，
/// 所以静态守两道：
/// 1. 英文兼容字典的键必须也存在于中文。新增键由中文提供回退；
/// 2. 界面里**引用过的键**（XAML 的 <c>DynamicResource Str.*</c>、code-behind 的
///    <c>Str.T("Str.*")</c>）必须在字典里存在——删键/改名时别处还引用着，只有这道能拦住。
/// </summary>
public class StringResourceTests
{
    private static readonly Regex KeyDecl = new(@"<s:String\s+x:Key=""(Str\.[A-Za-z0-9_.]+)""");
    private static readonly Regex DynamicRef = new(@"DynamicResource\s+(Str\.[A-Za-z0-9_.]+)");
    private static readonly Regex CodeRef = new(@"Str\.T\(\s*""(Str\.[A-Za-z0-9_.]+)""");

    /// <summary>剥掉整行注释，避免把文档注释里的示例键当成真实引用（与 I18nGuardTests 同规则）。</summary>
    private static string StripCommentLines(string source)
        => string.Join("\n", source.Split('\n')
            .Select(l => l.TrimStart())
            .Where(l => !l.StartsWith("//", StringComparison.Ordinal)
                        && !l.StartsWith("*", StringComparison.Ordinal)
                        && !l.StartsWith("/*", StringComparison.Ordinal)));

    private static string RepoRoot()
    {
        var dir = AppContext.BaseDirectory;
        for (var i = 0; i < 10; i++)
        {
            if (File.Exists(Path.Combine(dir, "catalog", "catalog.json")))
                return dir;
            dir = Path.GetDirectoryName(dir.TrimEnd(Path.DirectorySeparatorChar))!;
        }
        throw new InvalidOperationException("未定位到仓库根");
    }

    [Theory]
    [InlineData("Regular")]
    [InlineData("Medium")]
    [InlineData("SemiBold")]
    public void Bundled_font_covers_localized_text_and_catalog(string weight)
    {
        var root = RepoRoot();
        var app = Path.Combine(root, "FpsTune.Wpf");
        var font = new System.Windows.Media.GlyphTypeface(
            new Uri(Path.Combine(app, "Assets", "Fonts", $"FpsTuneText-{weight}.ttf")));
        var strings = System.Xml.Linq.XDocument.Load(Path.Combine(app, "Resources", "Strings.zh-CN.xaml"))
            .Root!.Elements().Select(element => element.Value);
        using var catalog = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "catalog", "catalog.json")));
        var labels = catalog.RootElement.GetProperty("items").EnumerateArray()
            .SelectMany(item => item.EnumerateObject())
            .Where(p => p.Name is "name" or "description" or "sideEffect")
            .Select(p => p.Value.GetString() ?? "");
        var codes = string.Concat(strings.Concat(labels)).EnumerateRunes()
            .Select(r => r.Value).Where(c => c >= 0x2E80).Distinct().ToArray();
        Assert.NotEmpty(codes);
        var missing = codes.Where(c => !font.CharacterToGlyphMap.ContainsKey(c)).Select(c => $"U+{c:X4}");
        Assert.Empty(missing);
    }

    private static SortedSet<string> ReadKeys(string locale)
        => new(KeyDecl.Matches(
                   File.ReadAllText(Path.Combine(RepoRoot(), "FpsTune.Wpf", "Resources", $"Strings.{locale}.xaml")))
               .Select(m => m.Groups[1].Value));

    [Fact]
    public void Driver_badge_count_can_be_formatted_in_both_locales()
    {
        foreach (var locale in new[] { "zh-CN", "en-US" })
        {
            var xml = System.Xml.Linq.XDocument.Load(Path.Combine(RepoRoot(), "FpsTune.Wpf", "Resources", $"Strings.{locale}.xaml"));
            var key = System.Xml.Linq.XName.Get("Key", "http://schemas.microsoft.com/winfx/2006/xaml");
            var template = xml.Descendants().Single(e => (string?)e.Attribute(key) == "Str.BadgeCustomCount").Value;
            var formatted = string.Format(template, 4);
            Assert.StartsWith("4 ", formatted);
            Assert.DoesNotContain("{", formatted);
        }
    }

    [Fact]
    public void No_duplicate_keys_within_a_dictionary()
    {
        // 0.2.0-beta.1 教训：同字典内重复键不报编译错，但 WPF 启动加载合并字典时
        // 直接 XamlParseException 崩溃（Str.ReportGenerated 撞诊断报告旧键踩中过）。
        foreach (var locale in new[] { "zh-CN", "en-US" })
        {
            var matches = KeyDecl.Matches(
                File.ReadAllText(Path.Combine(RepoRoot(), "FpsTune.Wpf", "Resources", $"Strings.{locale}.xaml")));
            var dupes = matches.Select(m => m.Groups[1].Value)
                .GroupBy(k => k, StringComparer.Ordinal)
                .Where(g => g.Count() > 1)
                .Select(g => g.Key)
                .ToList();
            Assert.True(dupes.Count == 0, $"Strings.{locale}.xaml 存在重复键（启动即崩）：{string.Join(", ", dupes)}");
        }
    }

    [Fact]
    public void En_keys_are_subset_of_zh_keys()
    {
        var zh = ReadKeys("zh-CN");
        var en = ReadKeys("en-US");

        // 语言策略（2026-11-17 起）：产品界面集中维护中文，英文入口隐藏但设施保留。
        // 因此只要求「英文不得有中文没有的键」（否则英文侧出现孤儿键，说明有人只加了半边），
        // 允许「中文有、英文没有」——新文案只写中文，英文按需再补。
        var onlyEn = en.Except(zh).ToList();
        Assert.True(onlyEn.Count == 0,
            "英文词典出现了中文没有的键（新增文案必须先有中文）。\n" +
            $"仅 en-US 有: {string.Join(", ", onlyEn)}");

        // 中文是默认语言，缺键会直接显示 !key!，所以中文侧不允许缺引用——由 Referenced_keys_exist_in_dictionaries 守住。
        Assert.True(zh.Count >= en.Count, $"中文字典规模不应少于英文（zh={zh.Count}, en={en.Count}）");
    }

    [Fact]
    public void Data_driven_icc_choices_have_localized_titles_and_descriptions()
    {
        foreach (var language in new[] { "zh-CN", "en-US" })
        {
            var keys = ReadKeys(language);
            foreach (var preset in Enum.GetValues<FpsTune.Wpf.Services.IccFilterPreset>())
            {
                var resource = FpsTune.Wpf.Services.IccProfileGenerator.ResourceKeysFor(preset);
                Assert.Contains(resource.Title, keys);
                Assert.Contains(resource.Description, keys);
            }
        }
    }

    [Fact]
    public void Referenced_keys_exist_in_dictionaries()
    {
        var zh = ReadKeys("zh-CN");
        var root = Path.Combine(RepoRoot(), "FpsTune.Wpf");

        static IEnumerable<string> SourceFiles(string root, string pattern)
            => Directory.EnumerateFiles(root, pattern, SearchOption.AllDirectories)
                .Where(p => !p.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                            && !p.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"));

        var referenced = SourceFiles(root, "*.xaml").SelectMany(f => DynamicRef.Matches(File.ReadAllText(f))
                .Select(m => (file: f, key: m.Groups[1].Value)))
            .Concat(SourceFiles(root, "*.cs").SelectMany(f => CodeRef.Matches(StripCommentLines(File.ReadAllText(f)))
                .Select(m => (file: f, key: m.Groups[1].Value))))
            .ToList();

        // code-behind / XAML 都可能只引 zh 里没有的键；字典键必须覆盖全部引用
        var missing = referenced.Where(r => !zh.Contains(r.key)).Distinct().ToList();

        Assert.True(missing.Count == 0,
            "界面引用了字典里不存在的 Str.* 键（运行时显示 !key!）：\n  " +
            string.Join("\n  ", missing.Select(m => $"{m.key}  <-  {Path.GetFileName(m.file)}")));
    }
}
