using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Runtime.CompilerServices;
using Microsoft.Win32;

namespace FpsTune.Wpf.Services;

public static class ThemeManager
{
    public static string CurrentMode { get; private set; } = "dark";
    public static bool IsDarkResolved => (CurrentMode == "system" ? ResolveSystemTheme() : CurrentMode) != "light";
    internal static event Action? ThemeApplied;

    private static bool _hooked;
    private static readonly ConditionalWeakTable<SolidColorBrush, SolidColorBrush> ColorSources = new();

    public static void Initialize()
    {
        if (_hooked)
            return;
        _hooked = true;

        // 监听系统主题变更事件（代替轮询注册表）；事件在后台线程触发，需回到 UI 线程。
        SystemEvents.UserPreferenceChanged += (_, e) =>
        {
            if (e.Category != UserPreferenceCategory.General || CurrentMode != "system")
                return;

            var app = Application.Current;
            if (app is null)
                return;
            app.Dispatcher.Invoke(() => Apply("system", animate: true));
        };
    }

    public static void SetMode(string mode)
    {
        CurrentMode = mode;
        Apply(mode, animate: true);
    }

    /// <summary>
    /// 立刻换主题、不做逐笔颜色过渡。圆形揭示动画要的是"新旧两张画面"，
    /// 逐笔过渡会和揭示叠在一起变成一团糊；普通切换仍用 <see cref="SetMode"/>。
    /// </summary>
    internal static void SetModeInstant(string mode)
    {
        CurrentMode = mode;
        Apply(mode, animate: false);
    }

    public static void Apply(string mode, bool animate = false)
    {
        Application.Current.Resources["ComboPopupAnimation"] = !UiPerformance.LowSpec && SystemParameters.ClientAreaAnimation
            ? System.Windows.Controls.Primitives.PopupAnimation.Fade : System.Windows.Controls.Primitives.PopupAnimation.None;
        animate = animate && !UiPerformance.LowSpec && SystemParameters.ClientAreaAnimation
            && Application.Current.MainWindow is { IsLoaded: true, IsVisible: true };
        void SetBrush(string key, Color target) => UpdateResourceBrush(key, target, animate);
        var resolved = mode == "system" ? ResolveSystemTheme() : mode;
        var t = resolved == "light" ? LightPalette : DarkPalette;
        Application.Current.Resources["SmallEmphasisWeight"] = resolved == "light" ? FontWeights.Medium : FontWeights.Normal;
        Application.Current.Resources["StrongEmphasisWeight"] = resolved == "light" ? FontWeights.SemiBold : FontWeights.Medium;
        Application.Current.Resources["HeavyEmphasisWeight"] = resolved == "light" ? FontWeights.Bold : FontWeights.SemiBold;
        // 只有一套视觉风格：强调色由调色板给出（工作台绿），不再按界面模式切成两套配色。
        var accent = t.Accent;
        var backdrop = t.AppBackground;

        SetBrush("ConsoleBackgroundBrush", backdrop);
        foreach (var (key, dark, light) in ConsoleColors)
            SetBrush(key, resolved == "light" ? light : dark);
        Application.Current.Resources["ConsoleHaloColor"] = Parse(resolved == "light" ? "#1C2563EB" : "#282563EB");
        // 卡片与输入表面改实色通透面板，与首页 ConsolePanelBrush 视觉完全一致。
        SetBrush("SidebarBackgroundBrush", WithAlpha(t.Sidebar, resolved == "light" ? (byte)0x90 : (byte)0x72));
        SetBrush("SurfaceBrush", t.Surface);
        SetBrush("SurfaceAltBrush", t.SurfaceAlt);
        SetBrush("ElevatedBrush", t.Elevated);
        SetBrush("NotificationBackgroundBrush", t.Elevated);
        SetBrush("InputBackgroundBrush", t.Input);
        SetBrush("BorderBrush", t.Border);
        SetBrush("BorderHoverBrush", t.BorderHover);
        // 窗口外框专用: 比卡片边框深一档, 保证圆角描边在两种主题下都清晰可辨
        SetBrush("WindowBorderBrush", t.WindowBorder);
        SetBrush("TextPrimaryBrush", t.TextPrimary);
        SetBrush("TextSecondaryBrush", t.TextSecondary);
        SetBrush("TextMutedBrush", t.TextMuted);
        SetBrush("PrimaryBrush", t.Primary);
        SetBrush("ChartSecondaryBrush", t.Secondary);
        SetBrush("PrimaryHoverBrush", t.PrimaryHover);
        SetBrush("OnPrimaryBrush", t.OnPrimary);
        SetBrush("AccentBrush", accent);
        // 选中态软底：强调色 12–14% 透明铺底，深/浅主题下都刚好托住文字不抢层级
        SetBrush("AccentSoftBrush", WithAlpha(accent, resolved == "light" ? (byte)0x20 : (byte)0x24));
        SetBrush("DangerBrush", t.Danger);
        SetBrush("OnDangerBrush", Parse("#FFFFFF"));
        // 模态遮罩：浅色主题下用深墨色而不是纯黑，深色主题保持 60% 黑。
        SetBrush("ScrimBrush", Parse(resolved == "light" ? "#B30A0E14" : "#99000000"));
        SetBrush("WarningBrush", t.Warning);
        SetBrush("OkBrush", t.Ok);
        Application.Current.Resources["PrimaryColor"] = t.Primary;
        Application.Current.Resources["AccentColor"] = t.Accent;
        CornerPreferences.Apply();
        ApplyBackdrop(t.AppBackground, animate);
        ThemeApplied?.Invoke();
    }

    // 精密钴蓝（Cobalt Blueprint）：纸白底 + 钴蓝动作（浅色），深蓝黑底 + 提亮钴蓝（深色）。
    private static readonly (string Key, Color Dark, Color Light)[] ConsoleColors =
    [
        ConsoleColor("Canvas", "#0E131D", "#F7F9FC"),
        ConsoleColor("Bar", "#121826", "#FFFFFF"),
        ConsoleColor("Panel", "#131A29", "#FFFFFF"),
        ConsoleColor("Strip", "#131A29", "#F1F5FB"),
        ConsoleColor("Text", "#EEF3FC", "#111B33"),
        ConsoleColor("Label", "#B7C4DC", "#3A4766"),
        ConsoleColor("Muted", "#7E90B0", "#5E6D8C"),
        ConsoleColor("Line", "#1E283D", "#E2E8F3"),
        ConsoleColor("Rule", "#283652", "#CFD9EA"),
        ConsoleColor("Action", "#172033", "#FFFFFF"),
        ConsoleColor("ActionBorder", "#2D3E60", "#C8D4E8"),
        ConsoleColor("Hover", "#1E2A42", "#EDF2FC"),
        ConsoleColor("Pressed", "#141D2F", "#E2EBF9"),
        ConsoleColor("Accent", "#5B92FF", "#183FB9"),
        ConsoleColor("Selected", "#192A4D", "#E7EFFE"),
        ConsoleColor("Focus", "#78A7FF", "#183FB9"),
        ConsoleColor("Danger", "#F89B9B", "#C23535"),
        ConsoleColor("DangerBorder", "#6E3B3B", "#E4B3B3"),
        ConsoleColor("DangerAction", "#2A1A1F", "#FDF2F2"),
        ConsoleColor("DangerHover", "#382027", "#FAE2E2"),
        ConsoleColor("Start", "#2557E5", "#183FB9"),
        ConsoleColor("StartHover", "#3267F6", "#1E4ED8"),
        ConsoleColor("StartPressed", "#1B45BE", "#123299"),
        ConsoleColor("StartBorder", "#4B7DFF", "#1436A3"),
        ConsoleColor("StartText", "#FFFFFF", "#FFFFFF"),
        ConsoleColor("Key", "#26FFFFFF", "#24FFFFFF"),
        ConsoleColor("KeyInk", "#FFFFFF", "#FFFFFF"),
        ConsoleColor("CpuTrace", "#5B92FF", "#183FB9"),
        ConsoleColor("GpuTrace", "#38BDF8", "#0D8A72"),
    ];

    private static (string Key, Color Dark, Color Light) ConsoleColor(string name, string dark, string light) =>
        ($"Console{name}Brush", Parse(dark), Parse(light));

    // 页面底色只提供基础对比（纯平底色铺在主窗口层），
    // 不放进页面背景——否则会随页面滑入动画平移。
    private static void ApplyBackdrop(Color backdrop, bool animate)
    {
        var app = Application.Current;
        if (app is null)
            return;

        // 纯平风格（用户决策）：去掉渐变底，窗口层与页面层用同一颜色，
        // 透明页与不透明页在任何主题下观感完全一致。
        // 一套风格：不做投影，靠平面 + 发丝分割线分层；资源键保留，低配与否都置空
        app.Resources["CardShadowEffect"] = null;

        UpdateResourceBrush("AppBackdropBrush", backdrop, animate);
        // 页面根全部引用 Transparent 版 AppBackgroundBrush(App.xaml), 窗口层背景透出
        app.Resources["AppBackgroundBrush"] = TransparentBrush();
    }

    private static Brush TransparentBrush()
    {
        var b = new SolidColorBrush(Colors.Transparent);
        b.Freeze();
        return b;
    }

    private static Color WithAlpha(Color color, byte alpha) =>
        Color.FromArgb(alpha, color.R, color.G, color.B);

    private static void UpdateResourceBrush(string key, Color target, bool animate)
    {
        var resources = Application.Current.Resources;
        if (resources[key] is not SolidColorBrush { IsFrozen: false } brush)
        {
            resources[key] = CreateThemeBrush(target);
            return;
        }
        TransitionBrush(brush, target, animate);
    }

    internal static SolidColorBrush CreateThemeBrush(Color initial)
    {
        // ResourceDictionary seals ordinary brushes on lookup. A live color
        // binding keeps the shared brush animatable without dummy animation clocks.
        var source = new SolidColorBrush(initial);
        var brush = new SolidColorBrush();
        BindingOperations.SetBinding(brush, SolidColorBrush.ColorProperty,
            new Binding(nameof(SolidColorBrush.Color)) { Source = source, Mode = BindingMode.OneWay });
        ColorSources.Add(brush, source);
        return brush;
    }

    internal static void TransitionBrush(SolidColorBrush brush, Color target, bool animate)
    {
        // Read the displayed color before replacing the previous animation. Rapid
        // switches continue from the current frame, replacing rather than stacking clocks.
        var from = brush.Color;
        brush.BeginAnimation(SolidColorBrush.ColorProperty, null);
        if (ColorSources.TryGetValue(brush, out var source)) source.Color = target;
        else brush.Color = target;
        if (!animate || from == target) return;
        brush.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(from, target, TimeSpan.FromMilliseconds(180))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop
        }, HandoffBehavior.SnapshotAndReplace);
    }

    private static string ResolveSystemTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            var value = key?.GetValue("AppsUseLightTheme");
            if (value is int i && i == 1)
                return "light";
            return "dark";
        }
        catch
        {
            return "dark";
        }
    }

    private static Color Parse(string hex) => (Color)ColorConverter.ConvertFromString(hex)!;

    private sealed class Palette
    {
        public Color AppBackground { get; }
        public Color Sidebar { get; }
        public Color Surface { get; }
        public Color SurfaceAlt { get; }
        public Color Elevated { get; }
        public Color Input { get; }
        public Color Border { get; }
        public Color BorderHover { get; }
        public Color WindowBorder { get; }
        public Color TextPrimary { get; }
        public Color TextSecondary { get; }
        public Color TextMuted { get; }
        public Color Primary { get; }
        public Color PrimaryHover { get; }
        public Color OnPrimary { get; }
        public Color Accent { get; }
        /// <summary>图表副色：不与强调色抢层级，只在多序列里区分。</summary>
        public Color Secondary { get; }
        public Color Danger { get; }
        public Color Warning { get; }
        public Color Ok { get; }

        public Palette(
            string appBackground, string sidebar, string surface, string surfaceAlt,
            string elevated, string input, string border, string borderHover, string windowBorder,
            string textPrimary, string textSecondary, string textMuted,
            string primary, string primaryHover, string onPrimary, string accent,
            string danger, string warning, string ok, string? secondary = null)
        {
            AppBackground = Parse(appBackground);
            Sidebar = Parse(sidebar);
            Surface = Parse(surface);
            SurfaceAlt = Parse(surfaceAlt);
            Elevated = Parse(elevated);
            Input = Parse(input);
            Border = Parse(border);
            BorderHover = Parse(borderHover);
            WindowBorder = Parse(windowBorder);
            TextPrimary = Parse(textPrimary);
            TextSecondary = Parse(textSecondary);
            TextMuted = Parse(textMuted);
            Primary = Parse(primary);
            PrimaryHover = Parse(primaryHover);
            OnPrimary = Parse(onPrimary);
            Accent = Parse(accent);
            Secondary = Parse(secondary ?? accent);
            Danger = Parse(danger);
            Warning = Parse(warning);
            Ok = Parse(ok);
        }
    }

    // 全站统一精密钴蓝（Cobalt Blueprint）：深蓝黑底 + 提亮钴蓝（深色）；纸白底 + 钴蓝动作（浅色）。
    private static readonly Palette DarkPalette = new(
        "#0E131D", "#121826", "#131A29", "#182134", "#1C273D", "#101724",
        "#1F2B42", "#314468", "#283652", "#EEF3FC", "#B7C4DC", "#7E90B0",
        "#2557E5", "#3267F6", "#FFFFFF", "#5B92FF", "#F87171", "#F2B75C", "#34D399",
        secondary: "#38BDF8");

    private static readonly Palette LightPalette = new(
        "#F7F9FC", "#FFFFFF", "#FFFFFF", "#F1F5FB", "#EDF2FA", "#FFFFFF",
        "#E2E8F3", "#C8D4E8", "#CFD9EA", "#111B33", "#3A4766", "#5E6D8C",
        "#183FB9", "#1E4ED8", "#FFFFFF", "#183FB9", "#DC2626", "#B45309", "#059669",
        secondary: "#0D8A72");
}
