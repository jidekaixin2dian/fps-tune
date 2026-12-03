using System.IO;
using System.Windows;

namespace FpsTune.Wpf.Services;

/// <summary>
/// 当前产品界面集中维护中文；保留语言资源设施供兼容与将来恢复。
/// </summary>
public static class LangService
{
    public static event Action? Changed;
    public const string ZhCn = "zh-CN";
    public const string EnUs = "en-US";

    private static string _current = ZhCn;

    public static string Current
    {
        get => _current;
        private set => _current = value;
    }

    private static string LangFile()
        => Path.Combine(UserDataPaths.Root, "lang.txt");

    public static string Load()
    {
        try
        {
            var path = LangFile();
            if (File.Exists(path))
            {
                var v = File.ReadAllText(path).Trim();
                if (v is EnUs or ZhCn)
                {
                    Current = v;
                    return v;
                }
            }
        }
        catch
        {
            // 读失败保持默认中文
        }
        Current = ZhCn;
        return ZhCn;
    }

    public static void Save(string lang)
    {
        var value = lang == EnUs ? EnUs : ZhCn;
        Current = value;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LangFile())!);
            File.WriteAllText(LangFile(), value);
        }
        catch
        {
            // 持久化失败不阻塞切换
        }
    }

    /// <summary>
    /// 测试专用：只改内存中的当前语言，**不落盘**。
    /// 生产代码请用 <see cref="Apply"/> / <see cref="Save"/>；
    /// 单测不得依赖、也不得污染本机 %LOCALAPPDATA%\FpsTune\lang.txt。
    /// </summary>
    internal static void SetCurrentForTest(string lang) => Current = lang == EnUs ? EnUs : ZhCn;

    /// <summary>切换界面语言并立刻刷新 DynamicResource 文案。</summary>
    public static void Apply(string lang)
    {
        var value = lang == EnUs ? EnUs : ZhCn;
        Save(value);
        var app = Application.Current;
        if (app is null)
            return;

        // 替换（或追加）语言字典；主题字典不动
        for (var i = app.Resources.MergedDictionaries.Count - 1; i >= 0; i--)
        {
            var d = app.Resources.MergedDictionaries[i];
            var s = d.Source?.OriginalString ?? "";
            if (s.Contains("Strings.zh-CN", StringComparison.OrdinalIgnoreCase)
                || s.Contains("Strings.en-US", StringComparison.OrdinalIgnoreCase))
                app.Resources.MergedDictionaries.RemoveAt(i);
        }
        app.Resources.MergedDictionaries.Add(LoadDictionary(ZhCn));
        // WPF looks up merged dictionaries in reverse order. Retain Chinese for keys added after the English freeze.
        if (value == EnUs) app.Resources.MergedDictionaries.Add(LoadDictionary(EnUs));
        Changed?.Invoke();
    }

    private static ResourceDictionary LoadDictionary(string language) => new()
    {
        Source = new Uri($"pack://application:,,,/FpsTune;component/Resources/Strings.{language}.xaml", UriKind.Absolute),
    };
}
