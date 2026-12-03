using System.Windows;

namespace FpsTune.Wpf.Services;

public sealed record CornerPreferences(string Preset = "blueprint", double Card = 10, double Control = 8, double Nav = 8, double Chip = 6)
{
    public CornerPreferences Normalize() => this with
    {
        Preset = Preset is "classic" or "large" or "blueprint" or "custom" ? Preset : "blueprint",
        Card = Clamp(Card, 32, 10), Control = Clamp(Control, 24, 8),
        Nav = Clamp(Nav, 24, 8), Chip = Clamp(Chip, 16, 6)
    };
    private static double Clamp(double value, double max, double fallback)
        => double.IsFinite(value) ? Math.Round(Math.Clamp(value, 0, max)) : fallback;
    /// <summary>
    /// 全站圆角与首页蓝图风格统一：卡片 10 / 控件 8 / 导航 8 / 胶囊 6（焦点环 7）。
    /// </summary>
    internal static void Apply()
    {
        if (Application.Current is not { } app) return;
        var p = new CornerPreferences();
        app.Resources["RadiusCard"] = new CornerRadius(p.Card);
        app.Resources["RadiusControl"] = new CornerRadius(p.Control);
        app.Resources["RadiusFocus"] = new CornerRadius(Math.Max(0, p.Control - 1));
        app.Resources["RadiusNav"] = new CornerRadius(p.Nav);
        app.Resources["RadiusChip"] = new CornerRadius(p.Chip);
    }
}
