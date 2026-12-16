using System.Text;
using System.Text.RegularExpressions;
using Xunit;

namespace FpsTune.Wpf.Tests;

/// <summary>
/// 文档契约守卫：把「文档里已经说过、但只能靠人记」的约定变成会失败的测试。
///
/// 起因（本守卫首次运行就抓到两条）：<c>Directory.Build.props</c> 升到 0.9.3 后 README 仍写 0.9.2
/// 却没人核对；<c>TESTING.md</c> 一直在教 <c>FpsTune.exe -Experiment</c>，而 A/B 实验自 0.6.0 起
/// 已从 CLI 退休（只剩 GUI 的「对照一下」），照文档敲命令只会得到「未知动词」。
/// 两条都靠人读、靠人记，于是都没人发现。
///
/// 本文件只做静态检查：读仓库里的文本与源码，不启动进程、不联网，任何机器上都能跑。
/// </summary>
public class DocsContractTests
{
    private static IEnumerable<string> CommandDocs()
    {
        foreach (var file in ReadmeFiles) yield return file;
        yield return "SKILL.md";
        if (File.Exists(Path.Combine(RepoRoot(), "TESTING.md"))) yield return "TESTING.md";
    }

    private static readonly string[] ReadmeFiles = { "README.md", "README.en.md" };

    /// <summary>
    /// 产品版本在文档里只有两种出现形态：发布标签 <c>v0.9.2</c>（含 <c>**v0.9.2**</c> 与 release 链接），
    /// 和产物文件名 <c>FpsTune-Setup-0.9.2.exe</c> / <c>SHA256SUMS-v0.9.2.txt</c>。
    /// 只认这两种形态是故意的：无差别抓 X.Y.Z 会把第三方版本（<c>.NET 10</c> 运行时的 10.0.12、
    /// <c>PresentMon</c> 的 2.5.1）误判成产品版本，守卫就会在每次升级依赖时假红。
    /// </summary>
    private static readonly Regex ReleaseTag =
        new(@"(?<![\w.])v(?<ver>\d+\.\d+\.\d+)(?![\w.])", RegexOptions.Compiled);

    private static readonly Regex ArtifactName =
        new(@"(?:FpsTune-[A-Za-z0-9.-]*?|SHA256SUMS-v?)(?<ver>\d+\.\d+\.\d+)\.(?:exe|zip|txt)",
            RegexOptions.Compiled);

    /// <summary>文档里的 <c>FpsTune.exe -动词</c>；动词只在紧跟 exe 的位置，后面的是选项。</summary>
    private static readonly Regex CliInvocation =
        new(@"FpsTune\.exe\s+-(?<verb>[A-Za-z_?]+)", RegexOptions.Compiled);

    /// <summary>文档里的 PowerShell 脚本引用（<c>tools\x.ps1</c> 或 <c>tools/x.ps1</c>）。</summary>
    private static readonly Regex ToolScript =
        new(@"tools[\\/](?<name>[\w.-]+\.ps1)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>
    /// 已知的历史脚本：文件本体已删，文档里只保留一条「已移除」的墓碑说明。
    /// 白名单只容忍这种历史残留，不能拿来给新写的引用开路。
    /// </summary>
    private static readonly HashSet<string> RemovedToolScripts = new(StringComparer.OrdinalIgnoreCase)
    {
        // friend-test.ps1 —— 2026-09-25 随「朋友测试」页一起移除，文档不应再提它的用法。
        "friend-test.ps1",
    };

    /// <summary>仓库根：从测试输出目录向上找 <c>Directory.Build.props</c>（与 CatalogConsistencyTests 同一套定位方式）。</summary>
    private static string RepoRoot()
    {
        var dir = AppContext.BaseDirectory;
        for (var i = 0; i < 10; i++)
        {
            if (File.Exists(Path.Combine(dir, "Directory.Build.props")))
                return dir;
            dir = Path.GetDirectoryName(dir.TrimEnd(Path.DirectorySeparatorChar))!;
        }
        throw new InvalidOperationException("未定位到仓库根（向上找不到 Directory.Build.props）");
    }

    private static string RepoFile(params string[] parts)
    {
        var path = Path.Combine(new[] { RepoRoot() }.Concat(parts).ToArray());
        Assert.True(File.Exists(path), "缺少文件: " + path);
        return path;
    }

    private static string RepoText(params string[] parts) => File.ReadAllText(RepoFile(parts), Encoding.UTF8);

    /// <summary>产品版本只从 <c>Directory.Build.props</c> 读，不在测试里写死会过期的常量。</summary>
    private static Version ProductVersion()
    {
        var m = Regex.Match(RepoText("Directory.Build.props"), "<VersionPrefix>([^<]+)</VersionPrefix>");
        Assert.True(m.Success, "Directory.Build.props 缺少 <VersionPrefix>");
        var text = m.Groups[1].Value.Trim();
        Assert.True(Version.TryParse(text, out var version), "Directory.Build.props 的 VersionPrefix 不是三段数字: " + text);
        return version!;
    }

    /// <summary>一行里出现过的产品版本（已去重）。</summary>
    private static IEnumerable<string> VersionsOnLine(string line)
    {
        var found = new List<string>();
        foreach (var regex in new[] { ReleaseTag, ArtifactName })
        {
            foreach (Match m in regex.Matches(line))
            {
                var version = m.Groups["ver"].Value;
                if (!found.Contains(version))
                    found.Add(version);
            }
        }
        return found;
    }

    /// <summary>
    /// README 记的是「已经发布的那一版」，所以它 ≤ VersionPrefix 是对的（本地候选版本号还没发布时，
    /// README 不该提前变）。真正要守的是两件事：不许写出超过产品的版本，也不许引用 CHANGELOG 里不存在的版本。
    /// </summary>
    [Fact]
    public void Readme_versions_do_not_exceed_product_version()
    {
        var product = ProductVersion();
        var changelog = RepoText("CHANGELOG.md");
        var offenders = new List<string>();
        var scanned = 0;

        foreach (var file in ReadmeFiles)
        {
            var lines = File.ReadAllLines(RepoFile(file), Encoding.UTF8);
            for (var i = 0; i < lines.Length; i++)
            {
                var versions = VersionsOnLine(lines[i]).ToList();
                scanned += versions.Count;
                foreach (var version in versions)
                {
                    if (Version.Parse(version) > product)
                    {
                        offenders.Add($"{file}:{i + 1} → v{version} 高于 Directory.Build.props 的 {product}"
                                      + "（README 只能记已发布版本）");
                        continue;
                    }

                    // 版本号必须在 CHANGELOG 里有对应小节，否则读者按 README 找不到那一版改了什么。
                    if (!Regex.IsMatch(changelog, $"(?<![\\d.]){Regex.Escape(version)}(?![\\d.])"))
                        offenders.Add($"{file}:{i + 1} → v{version} 在 CHANGELOG.md 里没有对应小节");
                }
            }
        }

        Assert.True(scanned > 0, "README 里一个产品版本都没扫到——版本正则已经对不上文档的写法，守卫成了摆设");
        Assert.True(offenders.Count == 0,
            "README 版本与产品版本 / CHANGELOG 不一致：" + Environment.NewLine + string.Join(Environment.NewLine, offenders));
    }

    /// <summary>
    /// 合法动词从 <c>CliHost.Verbs</c> 现场解析（抓字符串字面量），不在测试里抄一份列表：
    /// 抄的那份一旦漏跟，文档就会继续教一个程序不认识的动词——这正是 <c>-Experiment</c> 的翻车方式。
    /// </summary>
    private static HashSet<string> CliVerbs()
    {
        var source = RepoText("FpsTune.Wpf", "Services", "CliHost.cs");
        var array = Regex.Match(source, @"static\s+readonly\s+string\[\]\s+Verbs\s*=\s*\{(?<body>[^}]*)\}");
        Assert.True(array.Success, "CliHost.cs 里找不到 Verbs 数组（改了名字或换了容器，本守卫要跟着改）");

        var verbs = Regex.Matches(array.Groups["body"].Value, "\"(?<verb>[^\"]+)\"")
            .Select(m => m.Groups["verb"].Value)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.NotEmpty(verbs);
        return verbs;
    }

    [Fact]
    public void Docs_only_use_existing_cli_verbs()
    {
        var verbs = CliVerbs();
        var offenders = new List<string>();
        var scanned = 0;

        foreach (var file in CommandDocs())
        {
            var lines = File.ReadAllLines(RepoFile(file), Encoding.UTF8);
            for (var i = 0; i < lines.Length; i++)
            {
                foreach (Match m in CliInvocation.Matches(lines[i]))
                {
                    scanned++;
                    var verb = m.Groups["verb"].Value;
                    if (verbs.Contains(verb))
                        continue;
                    offenders.Add($"{file}:{i + 1} → FpsTune.exe -{verb}（CliHost.Verbs 里没有这个动词）");
                }
            }
        }

        Assert.True(scanned > 0, "受检文件里一个 FpsTune.exe -动词 都没扫到——命令正则已经对不上文档写法，守卫成了摆设");
        Assert.True(offenders.Count == 0,
            "文档教了程序不认识的 CLI 动词，照抄只会得到「未知动词」：" + Environment.NewLine
            + string.Join(Environment.NewLine, offenders));
    }

    /// <summary>
    /// 文档里的脚本路径必须真的存在。<c>tools\</c> 下的脚本会被单独删掉（如 friend-test.ps1），
    /// 而文档引用不会跟着编译失败——只有人点开那个路径才会发现 404。
    /// </summary>
    [Fact]
    public void Docs_only_reference_existing_tool_scripts()
    {
        var toolsDir = Path.Combine(RepoRoot(), "tools");
        var offenders = new List<string>();
        var scanned = 0;

        foreach (var file in CommandDocs().Append(".github/workflows/build.yml"))
        {
            var lines = File.ReadAllLines(RepoFile(file), Encoding.UTF8);
            for (var i = 0; i < lines.Length; i++)
            {
                foreach (Match m in ToolScript.Matches(lines[i]))
                {
                    scanned++;
                    var name = m.Groups["name"].Value;
                    if (RemovedToolScripts.Contains(name))
                        continue;
                    if (File.Exists(Path.Combine(toolsDir, name)))
                        continue;
                    offenders.Add($"{file}:{i + 1} → tools\\{name}（tools/ 下没有这个脚本）");
                }
            }
        }

        Assert.True(scanned > 0, "受检文件里一个 tools\\*.ps1 引用都没扫到——脚本正则已经对不上文档写法，守卫成了摆设");
        Assert.True(offenders.Count == 0,
            "文档引用了不存在的脚本：" + Environment.NewLine + string.Join(Environment.NewLine, offenders));
    }
}
