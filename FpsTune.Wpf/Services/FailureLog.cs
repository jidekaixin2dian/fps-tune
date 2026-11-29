using System.Collections.Concurrent;
using System.IO;
using System.Text;
using System.Text.Json;

namespace FpsTune.Wpf.Services;

/// <summary>
/// 被吞掉的异常的去处。
///
/// 项目里有一批评测下来「合理降级」的空 catch（硬件读不到就显示 --、游戏路径探测失败就当没找到）。
/// 合理归合理，但出问题时用户能给的只有一句「就是不好使」，我们手上什么都没有。
/// 这里把这些异常记成一条条短记录：内存里留最近的，落盘最多保留 MaxDiskEntries 行，
/// 导出诊断包时一并带上（已经过 PrivacyScrub 脱敏）。
///
/// 刻意做得很小：不加依赖、不弹窗、不重试，写失败就当没写——
/// 记录失败本身绝不能变成新的失败来源。
/// </summary>
public static class FailureLog
{
    public sealed record Entry(DateTime At, string Area, string Message);

    /// <summary>内存里保留的条数（设置页显示的数字取自这里）。</summary>
    public const int MaxMemoryEntries = 50;

    /// <summary>落盘上限，超过就轮转——日志不能变成磁盘泄漏。</summary>
    public const int MaxDiskEntries = 200;

    private static readonly ConcurrentQueue<Entry> Memory = new();
    private static readonly object DiskGate = new();

    internal static string? BaseDirOverride { get; set; }

    /// <summary>测试注入：不落盘，只收集。</summary>
    internal static Action<Entry>? SinkOverride { get; set; }

    private static string BaseDir => BaseDirOverride ?? UserDataPaths.Root;

    internal static string LogPath => Path.Combine(BaseDir, "failure-log.jsonl");

    /// <summary>
    /// 记一条被降级处理的异常。area 用「模块.动作」的短标签（如 state.detect-meta），
    /// 便于在诊断包里按模块过滤。消息一律脱敏后入库。
    /// </summary>
    public static void Record(string area, Exception ex)
    {
        try
        {
            var entry = new Entry(
                DateTime.Now,
                area,
                PrivacyScrub.Sanitize(ex.GetType().Name + ": " + ex.Message));

            Memory.Enqueue(entry);
            while (Memory.Count > MaxMemoryEntries && Memory.TryDequeue(out _)) { }

            if (SinkOverride is { } sink)
            {
                sink(entry);
                return;
            }

            AppendToDisk(entry);
        }
        catch
        {
            // 记录失败不能反过来影响调用方——这里真的什么都不做。
        }
    }

    /// <summary>最近的记录，最新的在前。</summary>
    public static IReadOnlyList<Entry> Recent(int max = 20)
    {
        var all = Memory.ToArray();
        Array.Reverse(all);
        return max <= 0 ? all : all.Take(max).ToArray();
    }

    /// <summary>
    /// 读落盘记录（最多 max 条，最新在后）。诊断包用它——导出时未必是同一次运行，
    /// 内存里那几条通常早就轮转掉了。坏行跳过，不因为一行坏了整份为空。
    /// </summary>
    public static IReadOnlyList<Entry> FromDisk(int max = MaxDiskEntries)
    {
        var result = new List<Entry>();
        try
        {
            if (!File.Exists(LogPath))
                return result;

            foreach (var line in File.ReadLines(LogPath))
            {
                if (string.IsNullOrWhiteSpace(line))
                    continue;
                try
                {
                    if (JsonSerializer.Deserialize<Entry>(line) is { } entry)
                        result.Add(entry);
                }
                catch (JsonException)
                {
                    // 单行损坏（写到一半断电）跳过即可。
                }
            }
        }
        catch (Exception ex)
        {
            Record("failure-log.read", ex);
        }

        return result.Count <= max ? result : result.Skip(result.Count - max).ToArray();
    }

    /// <summary>诊断包用：落盘优先，落盘为空时退回内存里的本次会话记录。</summary>
    public static string DumpForDiagnostics()
    {
        var entries = FromDisk();
        if (entries.Count == 0)
            entries = Recent(MaxMemoryEntries).Reverse().ToArray();
        if (entries.Count == 0)
            return string.Empty;
        return string.Join('\n', entries.Select(e => JsonSerializer.Serialize(e)));
    }

    public static int Count => Memory.Count;

    /// <summary>清空内存与落盘记录（设置页「清空记录」用）。</summary>
    public static void Clear()
    {
        while (Memory.TryDequeue(out _)) { }
        try
        {
            if (File.Exists(LogPath))
                File.Delete(LogPath);
        }
        catch (Exception ex)
        {
            Record("failure-log.clear", ex);
        }
    }

    internal static void ResetForTests()
    {
        while (Memory.TryDequeue(out _)) { }
        SinkOverride = null;
        BaseDirOverride = null;
    }

    private static void AppendToDisk(Entry entry)
    {
        lock (DiskGate)
        {
            try
            {
                Directory.CreateDirectory(BaseDir);
                File.AppendAllText(LogPath, JsonSerializer.Serialize(entry) + "\n", new UTF8Encoding(false));

                // 简单轮转：超过上限就只留最新的一半。刻意不用「读全部再截断」以外的技巧。
                var lines = File.ReadAllLines(LogPath);
                if (lines.Length > MaxDiskEntries)
                {
                    var keep = lines.Skip(lines.Length - MaxDiskEntries / 2).ToArray();
                    File.WriteAllLines(LogPath, keep, new UTF8Encoding(false));
                }
            }
            catch
            {
                // 磁盘不可写（只读介质、权限）时放弃落盘，内存里那条仍然在。
            }
        }
    }
}
