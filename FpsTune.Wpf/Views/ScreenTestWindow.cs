using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using FpsTune.Wpf.Services;

namespace FpsTune.Wpf.Views;

/// <summary>A borderless test surface. Screen coordinates come from the current GDI mode in pixels.</summary>
internal sealed class ScreenTestWindow : Window
{
    internal const int PatternCount = 7;
    internal int Index { get; private set; }

    internal ScreenTestWindow()
    {
        Title = Str.T("Str.ScreenTestName");
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.Manual;
        ShowInTaskbar = false;
        Cursor = Cursors.None;
        Background = Pattern(0);
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) Close();
            else if (e.Key is Key.Left or Key.Up) Step(-1);
            else if (e.Key is Key.Space or Key.Right or Key.Down or Key.Enter) Step(1);
            else return;
            e.Handled = true;
        };
        MouseLeftButtonDown += (_, _) => Step(1);
        MouseRightButtonDown += (_, _) => Close();
    }

    internal void ShowOn(DisplayMode mode)
    {
        // SetWindowPos avoids treating a secondary screen's pixel origin as WPF DIPs.
        var handle = new WindowInteropHelper(this).EnsureHandle();
        if (!SetWindowPos(handle, 0, mode.X, mode.Y, mode.Width, mode.Height, 0x0014))
        {
            Close();
            throw new InvalidOperationException(Str.T("Str.ScreenTestError"));
        }
        ShowDialog();
    }

    internal void Step(int direction)
    {
        Index = (Index + PatternCount + direction) % PatternCount;
        Background = Pattern(Index);
    }

    internal static Brush Pattern(int index)
    {
        if (index is >= 0 and < 5)
            return index switch { 0 => Brushes.Black, 1 => Brushes.White, 2 => Brushes.Red, 3 => Brushes.Lime, _ => Brushes.Blue };
        var group = new DrawingGroup();
        using (var drawing = group.Open())
        {
            if (index == 5)
            {
                for (var i = 0; i < 16; i++)
                {
                    var level = (byte)(i * 17);
                    drawing.DrawRectangle(new SolidColorBrush(Color.FromRgb(level, level, level)), null, new Rect(i, 0, 1, 1));
                }
                drawing.DrawRectangle(new LinearGradientBrush(Colors.Black, Colors.White, 0d), null, new Rect(0, 1, 16, 1));
            }
            else
            {
                drawing.DrawRectangle(Brushes.Black, null, new Rect(0, 0, 64, 64));
                drawing.DrawRectangle(Brushes.White, null, new Rect(0, 0, 1, 64));
                drawing.DrawRectangle(Brushes.White, null, new Rect(0, 0, 64, 1));
            }
        }
        var pattern = new DrawingBrush(group);
        if (index == 6)
        {
            pattern.TileMode = TileMode.Tile;
            pattern.ViewportUnits = BrushMappingMode.Absolute;
            pattern.Viewport = new Rect(0, 0, 64, 64);
        }
        pattern.Freeze();
        return pattern;
    }

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
}
