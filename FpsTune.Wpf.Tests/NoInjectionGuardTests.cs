using System.Text;
using System.Text.RegularExpressions;
using Xunit;

namespace FpsTune.Wpf.Tests;

/// <summary>
/// 不注入守卫：把「不注入游戏进程、不对抗反作弊」这条口头约定变成会失败的静态检查。
///
/// 起因：这条约定此前只写在人与人的对话里——评审时有人记得就守住了，换个人写代码就没人守。
/// 注入 API 一旦被引进产品源码，编译通过、单测通过、功能「看起来更准」，没有任何一步会拦住它；
/// 真正发现的时候是反作弊把用户号封了，或者杀软把安装包判了。
///
/// 本文件只做静态检查：读 <c>FpsTune.Wpf/</c> 下的 C# 源码，不启动进程、不联网、不读写注册表，
/// 任何机器上离线都能跑。命中时只报告位置，不修源码——判定权留给评审。
/// </summary>
public class NoInjectionGuardTests
{
    /// <summary>
    /// 明确禁止的进程注入 / 远程线程 / 全局钩子 API。
    /// 大小写敏感：Win32 导出名就是 PascalCase，写错大小写本身就是笔误，不该被放过。
    /// </summary>
    private static readonly string[] ForbiddenInjectionApis =
    {
        "WriteProcessMemory",   // 往别的进程里写数据
        "ReadProcessMemory",    // 读别的进程内存（读即等于能改，游戏内存读取是外挂的入口）
        "CreateRemoteThread",   // 在别的进程里起线程
        "VirtualAllocEx",       // 在别的进程里分配内存
        "SetWindowsHookEx",     // 全局钩子，可挂在目标进程的输入/消息链上
        "NtCreateThreadEx",     // CreateRemoteThread 的未文档化替代
        "QueueUserAPC",         // APC 注入
    };

    /// <summary>
    /// 三个「打开别人的进程来改它」的访问权限常量。它们单独出现不构成注入，
    /// 但产品里本来就不该有任何一处需要它们（见 <see cref="AllowedOccurrences"/> 的放行规则）。
    /// </summary>
    private static readonly string[] ForbiddenProcessAccessRights =
    {
        "PROCESS_VM_WRITE",       // 写对方内存
        "PROCESS_VM_OPERATION",   // 改对方内存保护属性（配合上面那个才能写得进去）
        "PROCESS_CREATE_THREAD",  // 在对方进程里创建线程
    };

    /// <summary>
    /// 按 <c>相对路径:行号</c> 放行的白名单（键必须与失败消息里打印的完全一致）。
    ///
    /// 放行的唯一正当理由是「这个常量作用在自身进程上」，例如：
    /// <code>
    /// // FpsTune.Wpf/Services/例子.cs:88
    /// var handle = NativeMethods.GetCurrentProcess();
    /// if (!NativeMethods.ReadProcessMemory(handle, addr, buffer, size, out _)) { ... }
    /// </code>
    /// 也就是说句柄来自 <c>GetCurrentProcess</c> / <c>GetCurrentProcessId</c>，读的是自己的内存。
    /// 这属于自查（例如统计自身工作集），不属于注入。
    ///
    /// 放行时必须补齐两件事：键写成 <c>相对路径:行号</c>，值写清楚「为什么这是自身进程」。
    /// 值留空、或理由写成「历史原因」「先放过」的，等于把这道闸拆了——评审该直接打回。
    ///
    /// 截至 2026-12-12 建此守卫时，本表**刻意为空**：产品源码里 7 个注入 API 与 3 个权限常量
    /// 一处都没有，所以没有任何一条需要放行。空表不是没写完，是当前事实。
    /// </summary>
    private static readonly Dictionary<string, string> AllowedOccurrences = new(StringComparer.Ordinal)
    {
    };

    /// <summary>
    /// 自检下限：<c>FpsTune.Wpf/</c> 下现有 300+ 个 <c>.cs</c> 文件。
    /// 门槛设 100 是为了「扫描根目录写错了要红」——路径拼错时 EnumerateFiles 只会返回 0 个文件，
    /// 0 违规 0 命中的「全绿」是最危险的假绿。
    /// </summary>
    private const int MinimumScannedFiles = 100;

    /// <summary>失败消息最多列这么多条，避免一处批量改动刷屏把真正的位置挤出屏幕。</summary>
    private const int MaxReportedOffenders = 10;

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

    /// <summary>
    /// 产品源码清单：<c>FpsTune.Wpf/**/*.cs</c>，跳过 <c>bin</c>、<c>obj</c>、<c>Resources</c>
    /// （前两个是构建产物，后者放的是随包资源，不是产品代码）。
    /// 返回相对仓库根、用 <c>/</c> 分隔的路径，保证失败消息在任何机器上都能直接粘给人看。
    /// </summary>
    private static List<string> ProductSourceFiles()
    {
        var root = Path.Combine(RepoRoot(), "FpsTune.Wpf");
        Assert.True(Directory.Exists(root), "缺少产品源码目录: " + root);

        var separator = Path.DirectorySeparatorChar;
        return Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories)
            .Where(file => !file.Contains($"{separator}bin{separator}", StringComparison.OrdinalIgnoreCase)
                           && !file.Contains($"{separator}obj{separator}", StringComparison.OrdinalIgnoreCase)
                           && !file.Contains($"{separator}Resources{separator}", StringComparison.OrdinalIgnoreCase))
            .Select(file => Path.GetRelativePath(RepoRoot(), file).Replace('\\', '/'))
            .OrderBy(file => file, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// 整词匹配：前后不能紧贴字母数字下划线，避免 <c>NtCreateThreadEx</c> 顺带命中 <c>NtCreateThreadEx2</c> 之类的变体。
    /// </summary>
    private static Regex WholeWordPattern(IEnumerable<string> identifiers)
    {
        var alternation = string.Join("|", identifiers.Select(Regex.Escape));
        return new Regex($"(?<![A-Za-z0-9_])(?:{alternation})(?![A-Za-z0-9_])",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);
    }

    /// <summary>
    /// 扫一批源码，返回 <c>相对路径:行号 → 标识符</c>。
    /// 先剥注释再匹配：注释里写「本项目不用 WriteProcessMemory」是正当说明，不该被判红。
    /// </summary>
    private static List<string> FindOffenders(IReadOnlyList<string> files, Regex pattern)
    {
        var root = RepoRoot();
        var offenders = new List<string>();

        foreach (var relative in files)
        {
            var source = File.ReadAllText(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)),
                Encoding.UTF8);
            var lines = StripComments(source).Split('\n');

            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i].TrimEnd('\r');
                foreach (Match m in pattern.Matches(line))
                {
                    // 白名单的键就是失败消息里打印的那串「相对路径:行号」，照着报错粘进去即可。
                    var location = $"{relative}:{i + 1}";
                    if (AllowedOccurrences.ContainsKey(location))
                        continue;
                    offenders.Add($"{location} → {m.Value}");
                }
            }
        }

        return offenders;
    }

    private static void AssertScannedEnough(IReadOnlyList<string> files)
    {
        Assert.True(files.Count >= MinimumScannedFiles,
            $"只扫到 {files.Count} 个 .cs 文件（下限 {MinimumScannedFiles}）——扫描根目录写错了，"
            + "这条守卫会 0 命中假绿。请检查 ProductSourceFiles() 拼的路径："
            + Path.Combine(RepoRoot(), "FpsTune.Wpf"));
    }

    private static void AssertNoOffenders(List<string> offenders, string header)
    {
        if (offenders.Count == 0)
            return;

        var listed = offenders.Take(MaxReportedOffenders).ToList();
        var tail = offenders.Count > MaxReportedOffenders
            ? Environment.NewLine + $"（共 {offenders.Count} 处，上面只列前 {MaxReportedOffenders} 处）"
            : string.Empty;

        Assert.Fail(header + Environment.NewLine + string.Join(Environment.NewLine, listed) + tail);
    }

    /// <summary>
    /// 剥掉 <c>//</c> 行注释与 <c>/* */</c> 块注释，注释字符换成空格、换行原样保留，
    /// 这样行号与原文一一对应（失败消息里报的行号能直接用编辑器跳过去）。
    ///
    /// 为什么不直接正则删注释：<c>"https://..."</c> 里的 <c>//</c> 会被当成行注释，
    /// 把该行后面的真代码一起吞掉——那才是真正的假绿。所以这里按 C# 字面量规则走一遍：
    /// 普通字符串（含转义）、逐字字符串 <c>@"..."</c>（<c>""</c> 转义）、
    /// 插值字符串 <c>$"..."</c>（花括号里再套字面量也认）、原始字符串 <c>"""..."""</c>、字符字面量 <c>'c'</c>。
    /// </summary>
    private static string StripComments(string source)
    {
        var result = new StringBuilder(source.Length);
        var index = 0;

        // 注释字符换成空格；换行照抄，保住行号。
        void Emit(char ch) => result.Append(ch is '\r' or '\n' ? ch : ' ');

        while (index < source.Length)
        {
            var ch = source[index];

            if (ch == '/' && index + 1 < source.Length && source[index + 1] == '/')
            {
                while (index < source.Length && source[index] != '\n')
                {
                    Emit(source[index]);
                    index++;
                }
                continue;
            }

            if (ch == '/' && index + 1 < source.Length && source[index + 1] == '*')
            {
                // C# 块注释不嵌套；未闭合就一路吃到文件尾（编译器报错比这里更重要）。
                Emit(' ');
                index++;
                Emit(' ');
                index++;
                while (index < source.Length)
                {
                    if (source[index] == '*' && index + 1 < source.Length && source[index + 1] == '/')
                    {
                        Emit(' ');
                        index++;
                        Emit(' ');
                        index++;
                        break;
                    }
                    Emit(source[index]);
                    index++;
                }
                continue;
            }

            if (ch == '\'')
            {
                var end = ScanCharLiteral(source, index);
                result.Append(source, index, end - index);
                index = end;
                continue;
            }

            if (ch == '"' || IsStringPrefix(source, index))
            {
                var end = ScanStringLike(source, index);
                result.Append(source, index, end - index);
                index = end;
                continue;
            }

            result.Append(ch);
            index++;
        }

        return result.ToString();
    }

    /// <summary><c>@</c>/<c>$</c> 打头的字符串前缀判定（<c>$@""</c>、<c>@$""</c>、<c>@""</c>、<c>$""</c>）。</summary>
    private static bool IsStringPrefix(string source, int index)
    {
        var ch = source[index];
        if (ch != '@' && ch != '$')
            return false;

        var p = index;
        while (p < source.Length && (source[p] == '@' || source[p] == '$') && p - index < 2)
            p++;
        return p < source.Length && source[p] == '"';
    }

    /// <summary>扫描一个字符串字面量，返回它之后的第一个位置。</summary>
    private static int ScanStringLike(string source, int start)
    {
        var p = start;
        var verbatim = false;
        var interpolated = false;
        while (p < source.Length && (source[p] == '@' || source[p] == '$'))
        {
            if (source[p] == '@') verbatim = true;
            else interpolated = true;
            p++;
        }

        var quotes = 0;
        while (p + quotes < source.Length && source[p + quotes] == '"')
            quotes++;

        if (quotes >= 3)
        {
            // 原始字符串：结尾是等量的引号
            var delimiter = new string('"', quotes);
            var close = source.IndexOf(delimiter, p + quotes, StringComparison.Ordinal);
            return close < 0 ? source.Length : close + quotes;
        }

        if (quotes == 0)
            return start + 1;

        var i = p + 1;
        while (i < source.Length)
        {
            var c = source[i];

            if (c == '"')
            {
                if (verbatim && i + 1 < source.Length && source[i + 1] == '"')
                {
                    i += 2;
                    continue;
                }
                return i + 1;
            }

            if (interpolated && c == '{')
            {
                if (i + 1 < source.Length && source[i + 1] == '{')
                {
                    i += 2;
                    continue;
                }
                i = ScanInterpolationHole(source, i + 1);
                continue;
            }

            if (interpolated && c == '}' && i + 1 < source.Length && source[i + 1] == '}')
            {
                i += 2;
                continue;
            }

            if (!verbatim && c == '\\')
            {
                i += 2;
                continue;
            }

            i++;
        }

        return source.Length;
    }

    /// <summary>插值字符串的 <c>{...}</c> 洞：跳过里面的嵌套字面量，返回 <c>}</c> 之后的位置。</summary>
    private static int ScanInterpolationHole(string source, int start)
    {
        var depth = 1;
        var i = start;
        while (i < source.Length)
        {
            var c = source[i];
            if (c == '\'')
            {
                i = ScanCharLiteral(source, i);
                continue;
            }
            if (c == '"' || IsStringPrefix(source, i))
            {
                i = ScanStringLike(source, i);
                continue;
            }
            if (c == '{')
            {
                depth++;
            }
            else if (c == '}')
            {
                depth--;
                if (depth == 0)
                    return i + 1;
            }
            i++;
        }
        return source.Length;
    }

    /// <summary>字符字面量 <c>'c'</c> / <c>'\n'</c> / <c>'\u0041'</c>，返回它之后的位置。</summary>
    private static int ScanCharLiteral(string source, int start)
    {
        var i = start + 1;
        while (i < source.Length)
        {
            if (source[i] == '\\')
            {
                i += 2;
                continue;
            }
            if (source[i] == '\'')
                return i + 1;
            if (source[i] == '\n')
                return i;
            i++;
        }
        return source.Length;
    }

    /// <summary>
    /// 守卫 1：产品源码不得出现进程注入 / 远程线程 / 全局钩子 API。
    /// 命中即说明「不注入游戏进程」这条约定被代码推翻了——只报位置，不改源码。
    /// </summary>
    [Fact]
    public void Product_source_does_not_use_process_injection_apis()
    {
        var files = ProductSourceFiles();
        AssertScannedEnough(files);

        var offenders = FindOffenders(files, WholeWordPattern(ForbiddenInjectionApis));

        AssertNoOffenders(offenders,
            $"扫描 {files.Count} 个产品源码文件，发现进程注入 / 远程线程 / 全局钩子 API。"
            + "这违反「不注入游戏进程、不对抗反作弊」的约定，反作弊会把这个进程判为外挂：");
    }

    /// <summary>
    /// 守卫 2：产品源码不得申请 <c>PROCESS_VM_WRITE</c> / <c>PROCESS_VM_OPERATION</c> /
    /// <c>PROCESS_CREATE_THREAD</c> 三个「打开别人进程去改它」的权限。
    /// 这一条比守卫 1 抓得早：注入 API 还没进来，光是申请这个权限就已经说明意图了。
    /// 确实只用于自身进程的，按 <see cref="AllowedOccurrences"/> 逐条放行并写清理由。
    /// </summary>
    [Fact]
    public void Product_source_does_not_request_write_access_to_other_processes()
    {
        var files = ProductSourceFiles();
        AssertScannedEnough(files);

        var offenders = FindOffenders(files, WholeWordPattern(ForbiddenProcessAccessRights));

        AssertNoOffenders(offenders,
            $"扫描 {files.Count} 个产品源码文件，发现申请他人进程写权限的常量。"
            + "这等于给「改别人内存」留了入口，违反「不注入游戏进程」的约定；"
            + "若确实只作用于自身进程（句柄来自 GetCurrentProcess），请加到 AllowedOccurrences 并写明理由：");
    }
}
