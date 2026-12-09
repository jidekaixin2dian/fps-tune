using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using FpsTune.Wpf.Services;

namespace FpsTune.Wpf.Views;

public partial class PerformanceHudWindow : Window
{
    private const int ExtendedStyle = -20, Transparent = 0x20, ToolWindow = 0x80, NoActivate = 0x08000000;
    private const int Hotkey = 0x4F02;
    private readonly PerformanceSessionService _session;
    private readonly MetricsSampler _metrics;
    private readonly DispatcherTimer _ticker;
    private readonly HudFrameTimeline _timeline = new();

    /// <summary>帧时间缓冲（测试注入逐帧用；生产路径走 FrameObserved 钩子）。</summary>
    internal HudFrameTimeline Timeline => _timeline;
    private MetricSample? _sample;
    private long _sampleReceived;
    private nint _handle;
    private bool _registered, _through;
    private bool _observing;
    private bool _closePressed;
    private string? _interactionError;
    private HudAppearance _appearance = new();
    internal Func<bool>? RecoveryAvailableOverride;
    // Physical pixels; an offscreen work area keeps native placement tests away from the user's apps.
    internal (int Left, int Top, int Right, int Bottom)? RecoveryWorkAreaOverride;
    internal bool IsClickThrough => _through;

    internal PerformanceHudWindow(PerformanceSessionService session, MetricsSampler metrics)
    {
        _session = session; _metrics = metrics;
        InitializeComponent();
        _ticker = new() { Interval = TimeSpan.FromSeconds(UiPerformance.LowSpec ? 3 : 1) };
        _ticker.Tick += (_, _) => Refresh();
        SourceInitialized += (_, _) =>
        {
            _handle = new WindowInteropHelper(this).Handle;
            SetWindowLongPtr(_handle, ExtendedStyle, GetWindowLongPtr(_handle, ExtendedStyle) | ToolWindow | NoActivate);
            HwndSource.FromHwnd(_handle)?.AddHook(WndProc);
            if (UserDataPaths.RootOverride is null) _registered = RegisterHotKey(_handle, Hotkey, 0x4003, 0x48); // Ctrl+Alt+H, no repeats.
        };
        Loaded += (_, _) =>
        {
            UpdateVisibility(); Refresh();
            if (UserDataPaths.RootOverride is null) PositionInWorkArea(true);
        };
        DpiChanged += (_, _) => { if (UserDataPaths.RootOverride is null) _ = Dispatcher.BeginInvoke(PlaceInWorkArea); };
        IsVisibleChanged += (_, _) => UpdateVisibility();
        StateChanged += (_, _) => UpdateVisibility();
        Closed += (_, _) =>
        {
            _ticker.Stop(); Observe(false);
            _session.RequestLiveFps(false);
            if (_registered) UnregisterHotKey(_handle, Hotkey);
            _handle = 0;
        };
    }
    private void UpdateVisibility()
    {
        var visible = IsLoaded && IsVisible && WindowState != WindowState.Minimized;
        Observe(visible);
        ObserveFrames(visible);
        _session.RequestLiveFps(visible);
        if (visible) _ticker.Start(); else _ticker.Stop();
        App.UpdateLiveMetrics();
    }

    /// <summary>折线数据流：HUD 可见时才订阅逐帧钩子（关闭即零采样），并在来源切换时清空旧缓冲。</summary>
    private void ObserveFrames(bool visible)
    {
        if (visible)
        {
            _session.FrameObserved += OnFrame;
            _session.LiveFpsReset += OnLiveFpsReset;
        }
        else
        {
            _session.FrameObserved -= OnFrame;
            _session.LiveFpsReset -= OnLiveFpsReset;
        }
        _timeline.Clear();
        RenderTimeline(null);
    }

    private void OnFrame(double ms) => _timeline.Append(ms);

    private void OnLiveFpsReset()
    {
        _timeline.Clear();
        if (!Dispatcher.CheckAccess()) { _ = Dispatcher.BeginInvoke(() => { RenderTimeline(null); Refresh(); }); return; }
        RenderTimeline(null);
        Refresh();
    }
    private void Observe(bool visible)
    {
        if (_observing == visible) return;
        _observing = visible;
        if (visible)
        {
            _metrics.Sampled += OnSample; _session.StateChanged += Refresh; ThemeManager.ThemeApplied += OnThemeApplied;
            if (_metrics.Buffer.LastOrDefault() is { } latest)
            {
                var age = DateTime.Now - latest.Timestamp;
                if (age >= TimeSpan.Zero && age.TotalMilliseconds <= Math.Max(5000, _metrics.Interval.TotalMilliseconds * 2)) OnSample(latest);
            }
        }
        else { _metrics.Sampled -= OnSample; _session.StateChanged -= Refresh; ThemeManager.ThemeApplied -= OnThemeApplied; _sample = null; }
    }

    private void OnThemeApplied()
    {
        if (!Dispatcher.CheckAccess()) { _ = Dispatcher.BeginInvoke(OnThemeApplied); return; }
        // Layered (AllowsTransparency=True) windows can retain stale visual caches when DynamicResource SolidColorBrush
        // mutates in-place without layout changes; force child visuals to re-rasterize with the updated theme brushes.
        InvalidateSubtree(HudRoot);
        Refresh();
    }

    private static void InvalidateSubtree(DependencyObject root)
    {
        if (root is UIElement ui) ui.InvalidateVisual();
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            InvalidateSubtree(VisualTreeHelper.GetChild(root, i));
    }
    private void OnSample(MetricSample sample)
    {
        if (!IsVisible || WindowState == WindowState.Minimized) return;
        _sample = sample; _sampleReceived = Environment.TickCount64; Refresh();
    }
    internal void Refresh()
    {
        if (!Dispatcher.CheckAccess()) { _ = Dispatcher.BeginInvoke(Refresh); return; }
        var current = Environment.TickCount64 - _sampleReceived <= Math.Max(5000, _metrics.Interval.TotalMilliseconds * 2) ? _sample : null;
        CpuText.Text = "CPU  " + Percent(current?.CpuPercent);
        GpuText.Text = "GPU  " + Percent(current?.GpuPercent);
        var vram = current?.VramUsedBytes is { } bytes ? $"{bytes / (1024d * 1024 * 1024):F1} GiB" : "—";
        MemoryText.Text = Str.T("Str.HudRam", Percent(current?.MemoryPercent));
        VramText.Text = Str.T("Str.HudVram", vram);
        var compact = HudLayout.For(_appearance.Layout).Compact;
        var fps = _session.CurrentLiveFps;
        var source = _session.CurrentLiveFpsSource;
        FpsLabel.Text = source switch
        {
            LiveFpsSource.DesktopPresent => Str.T(compact ? "Str.HudDesktopFpsCompact" : "Str.HudDesktopFpsLabel"),
            LiveFpsSource.LiveRender or LiveFpsSource.SessionRender => compact ? "FPS" : Str.T("Str.HudRenderFpsLabel"),
            _ => "FPS",
        };
        FpsText.Text = fps is null ? "—" : fps.Fps.ToString("F0");
        LowText.Text = fps is { HasPerFrameMetrics: true } ? fps.P1Low.ToString("F0") : "—";
        RenderTimeline(_timeline.Analyze());

        var waitingAttach = _session.IsWaitingForGameAttach;
        var noGameSelected = _session.IsRunning && !waitingAttach
            && string.IsNullOrWhiteSpace(_session.ActiveSessionGamePath)
            && _session.CurrentFpsUnavailableReasonKey == "Str.FpsReasonNoGameProcess";
        var reason = waitingAttach ? null : _session.CurrentFpsUnavailableReasonKey;

        if (_interactionError is not null)
            ScopeText.Text = _interactionError;
        else if (_through)
            ScopeText.Text = Str.T("Str.HudLocked");
        else if (_session.IsRunning)
            ScopeText.Text = Str.T("Str.HudRecording", _session.Conditions?.GameName ?? _session.SessionName);
        else if (source == LiveFpsSource.LiveRender)
            ScopeText.Text = Str.T("Str.HudLiveRender", _session.CurrentLiveFpsTargetName ?? Str.T("Str.AppNameShort"));
        else if (source == LiveFpsSource.DesktopPresent)
            ScopeText.Text = fps is not null ? Str.T("Str.HudLiveDesktop") : Str.T("Str.HudLiveDesktopIdle");
        else if (_session.CurrentStandaloneUnavailableReasonKey is { } unavailKey)
            ScopeText.Text = Str.T(unavailKey);
        else
            ScopeText.Text = Str.T("Str.HudIdle");

        ScopeText.Visibility = _appearance.Layout != "card" && _interactionError is null ? Visibility.Collapsed : Visibility.Visible;
        // 采样失败单独占一行（原因可能很长），第一行只留短细节；没录制且无独立监视时右侧不重复提示。
        CaptureReason.Text = noGameSelected
            ? Str.T("Str.SessionNoGameSelectedHint")
            : reason is { } reasonKey ? Str.T(reasonKey) : "";
        CaptureStatus.Text = _session.IsRunning
            ? (waitingAttach ? Str.T("Str.HudWaitingGameLaunch")
                : reason is not null ? ""
                : fps is null ? Str.T("Str.HudWaitingFrames")
                : Str.T("Str.HudWindowShort", fps.WindowSeconds, fps.Samples))
            : (source == LiveFpsSource.None ? ""
                : fps is not null ? Str.T("Str.HudWindowShort", fps.WindowSeconds, fps.Samples)
                : source == LiveFpsSource.LiveRender ? Str.T("Str.HudWaitingFrames") : "");

        CaptureStatus.Visibility = compact || CaptureStatus.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        CaptureReason.Visibility = compact || CaptureReason.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        // 状态点一眼区分三种状态：出错红、录制中或实时有帧为强调色、其余中性；配色跟随主题资源。
        var activeLive = _session.IsRunning || source == LiveFpsSource.LiveRender || (source == LiveFpsSource.DesktopPresent && fps is not null);
        StatusDot.Fill = (Brush)FindResource(
            _interactionError is not null || reason is not null ? "DangerBrush"
            : activeLive ? "AccentBrush" : "TextMutedBrush");
        HudRoot.ToolTip = _interactionError ?? (CaptureStatus.Text + "\n" + ScopeText.Text);
    }
    private static string Percent(double? value) => value is { } number && double.IsFinite(number) ? $"{number:F0}%" : "—";

    /// <summary>帧时间折线：最近 60 帧，超过 2× 中位数的点标红；低配降采样到 30 点。</summary>
    internal void RenderTimeline(HudTimelineSnapshot? snapshot)
    {
        if (snapshot is null || TimelineArea.Visibility != Visibility.Visible)
        {
            TimelineCanvas.Children.Clear();
            StutterText.Text = "";
            return;
        }
        var frames = snapshot.Frames;
        var step = UiPerformance.LowSpec && frames.Count > 30 ? 2 : 1;
        var width = TimelineCanvas.ActualWidth;
        var height = TimelineCanvas.ActualHeight;
        if (width < 20 || height < 10) return;
        var maxMs = Math.Max(frames.Max(), 1);
        var points = new List<Point>();
        for (var i = 0; i < frames.Count; i += step)
            points.Add(new Point(width * i / (frames.Count - 1d), height - 3 - (height - 6) * Math.Min(frames[i] / maxMs, 1)));
        TimelineCanvas.Children.Clear();
        var line = new System.Windows.Shapes.Polyline
        {
            Points = new PointCollection(points),
            Stroke = (Brush)FindResource("AccentBrush"),
            StrokeThickness = 1.6,
            StrokeLineJoin = PenLineJoin.Round,
        };
        TimelineCanvas.Children.Add(line);
        var danger = (Brush)FindResource("DangerBrush");
        // 卡顿点独立于降采样循环：降采样只为省绘制量，卡顿取证一个都不能丢；
        // 位置取该帧附近的采样点（钳到已画的最后一个点）。
        foreach (var index in snapshot.StutterIndices)
        {
            var point = points[Math.Min(index / step, points.Count - 1)];
            var dot = new System.Windows.Shapes.Ellipse
            {
                Width = 4, Height = 4,
                Fill = danger,
                Margin = new Thickness(point.X - 2, point.Y - 2, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
            };
            TimelineCanvas.Children.Add(dot);
        }
        StutterText.Text = snapshot.StutterIndices.Count == 0
            ? "" : Str.T("Str.HudStutter", snapshot.StutterIndices.Count);
    }

    /// <summary>拍下现场：把当前帧时间窗口与显卡/后台/HAGS/MPO 实况写成取证快照。</summary>
    private async void Evidence_Click(object sender, RoutedEventArgs e)
    {
        EvidenceButton.IsEnabled = false;
        try
        {
            var (gameName, sourceTag, targetProc, hasPerFrame) = _session.ResolveEvidenceAttribution();
            var live = _session.CurrentLiveFps;
            var snapshot = hasPerFrame ? _timeline.Analyze() : null;
            var stutters = snapshot is null
                ? Array.Empty<double>()
                : snapshot.StutterIndices.Select(i => snapshot.Frames[i]).ToArray();
            var path = await StutterEvidence.CaptureAsync(new StutterEvidenceContext(
                gameName,
                stutters,
                snapshot?.MedianMs ?? 0,
                live?.Fps ?? 0,
                live is { HasPerFrameMetrics: true } ? live.P1Low : 0,
                sourceTag,
                targetProc)).ConfigureAwait(true);
            CaptureNote.Text = path is null
                ? Str.T("Str.HudEvidenceFailed", "")
                : Str.T("Str.HudEvidenceTaken", path);
            CaptureNote.Visibility = Visibility.Visible;
        }
        catch (Exception ex)
        {
            CaptureNote.Text = Str.T("Str.HudEvidenceFailed", PrivacyScrub.Sanitize(ex.Message));
            CaptureNote.Visibility = Visibility.Visible;
        }
        finally
        {
            EvidenceButton.IsEnabled = true;
        }
    }
    internal void ApplyAppearance(HudAppearance appearance)
    {
        _appearance = appearance.Normalize();
        var layout = HudLayout.For(_appearance.Layout);
        Width = layout.Width; HudMetrics.Columns = layout.Columns;
        FpsText.FontSize = LowText.FontSize = layout.FpsSize;
        FpsPanel.Orientation = LowPanel.Orientation = layout.Compact ? System.Windows.Controls.Orientation.Horizontal : System.Windows.Controls.Orientation.Vertical;
        FpsText.Margin = LowText.Margin = layout.Compact ? new Thickness(5, 0, 0, 0) : default;
        MemoryText.Visibility = VramText.Visibility = layout.Compact ? Visibility.Collapsed : Visibility.Visible;
        CpuText.Margin = GpuText.Margin = layout.Compact ? default : new Thickness(0, 4, 0, 4);
        CaptureStatus.Visibility = layout.Compact || CaptureStatus.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        CaptureReason.Visibility = layout.Compact || CaptureReason.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        // 紧凑布局只有读数，状态条整体收起；card/strip 才露出状态点与状态句。
        StatusBar.Visibility = layout.Compact ? Visibility.Collapsed : Visibility.Visible;
        // 帧时间折线与「拍下现场」只在卡片布局露出：紧凑/条形布局以读数为主。
        TimelineArea.Visibility = layout.Compact ? Visibility.Collapsed : Visibility.Visible;
        EvidenceButton.Visibility = layout.Compact ? Visibility.Collapsed : Visibility.Visible;
        HudBody.Margin = new Thickness(layout.Compact ? 6 : 8);
        HudBackdrop.Opacity = 1 - _appearance.Transparency / 100;
        // 与 Refresh 里的规则保持一致：非 card 布局只在有交互错误时露出状态句，
        // 否则每秒刷新会把这里的 Collapsed 又翻回去，错误句会闪一下才消失。
        ScopeText.Visibility = _appearance.Layout != "card" && _interactionError is null
            ? Visibility.Collapsed : Visibility.Visible;
        ShowInteractionState();
        var clear = _appearance.Transparency >= 75;
        foreach (var text in MetricText(HudMetrics).Append(CaptureStatus).Append(ScopeText).Append(CaptureReason).Append(CaptureNote))
        {
            if (clear) text.Foreground = Brushes.White;
            else text.SetResourceReference(Control.ForegroundProperty,
                text == CaptureNote ? "TextMutedBrush"
                : text == CaptureStatus || text == ScopeText || text == CaptureReason ? "TextSecondaryBrush"
                : "TextPrimaryBrush");
        }
        HudMetrics.Effect = clear ? new DropShadowEffect { Color = Colors.Black, BlurRadius = 3, ShadowDepth = 1, Opacity = .9 } : null;
        if (IsLoaded)
        {
            UpdateLayout();
            if (UserDataPaths.RootOverride is null || RecoveryWorkAreaOverride is not null) PositionInWorkArea(true);
        }
    }
    private static IEnumerable<TextBlock> MetricText(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is TextBlock text) yield return text;
            foreach (var nested in MetricText(child)) yield return nested;
        }
    }
    private void ShowInteractionState()
    {
        HudActions.Visibility = _through ? Visibility.Collapsed : Visibility.Visible;
        LockedHint.Visibility = _through ? Visibility.Visible : Visibility.Collapsed;
        InteractionBar.Visibility = _through && _appearance.Layout == "compact" ? Visibility.Collapsed : Visibility.Visible;
    }
    internal bool SetClickThrough(bool enabled)
    {
        if (enabled && !(RecoveryAvailableOverride?.Invoke() ?? (_registered || TrayService.IsTrayVisible)))
        { _interactionError = Str.T("Str.HudRecoveryUnavailable"); Refresh(); return false; }
        if (_handle == 0) return false;
        var style = GetWindowLongPtr(_handle, ExtendedStyle);
        if (((style & Transparent) != 0) == enabled)
        { _interactionError = null; _through = enabled; ShowInteractionState(); Refresh(); return true; }
        SetWindowLongPtr(_handle, ExtendedStyle, enabled ? style | Transparent : style & ~Transparent);
        if (((GetWindowLongPtr(_handle, ExtendedStyle) & Transparent) != 0) != enabled)
        { _interactionError = Str.T("Str.HudThroughFailed"); Refresh(); return false; }
        _interactionError = null; _through = enabled; ShowInteractionState(); Refresh(); return true;
    }
    private void Through_Click(object sender, RoutedEventArgs e) => SetClickThrough(true);
    private void Close_Click(object sender, RoutedEventArgs e) => Close();
    private void Pin_Changed(object sender, RoutedEventArgs e) { if (Pin is not null) Topmost = Pin.IsChecked == true; }
    private void DragArea_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if ((ReferenceEquals(e.OriginalSource, HudCaption) || ReferenceEquals(e.OriginalSource, DragArea))
            && e.LeftButton == MouseButtonState.Pressed && !_through)
        { DragMove(); PlaceInWorkArea(); }
    }
    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == 0x0021) { handled = true; return 3; } // MA_NOACTIVATE: deliver the first click without taking focus.
        if (msg is 0x001f or 0x0215) _closePressed = false;
        if (msg == 0x0201) _closePressed = HitCloseButton(lParam);
        if (msg == 0x0202)
        {
            var close = _closePressed && HitCloseButton(lParam); _closePressed = false;
            if (close)
            {
                handled = true;
                _ = Dispatcher.BeginInvoke(() => { if (_handle != 0) Close(); });
                return 0;
            }
        }
        if (msg == 0x0312 && wParam == Hotkey) { SetClickThrough(!_through); handled = true; }
        if (msg == 0x007E && UserDataPaths.RootOverride is null) _ = Dispatcher.BeginInvoke(PlaceInWorkArea); // display topology changed
        return 0;
    }
    private bool HitCloseButton(nint coordinates)
    {
        if (_through || !CloseHudButton.IsVisible || !CloseHudButton.IsEnabled) return false;
        var point = new Point((short)(coordinates.ToInt64() & 0xffff), (short)((coordinates.ToInt64() >> 16) & 0xffff));
        if (HwndSource.FromHwnd(_handle)?.CompositionTarget is not { } target) return false;
        point = target.TransformFromDevice.Transform(point);
        return new Rect(CloseHudButton.TranslatePoint(new Point(), this), CloseHudButton.RenderSize).Contains(point);
    }
    internal bool RestoreForInteraction()
    {
        if (!SetClickThrough(false)) return false;
        if (UserDataPaths.RootOverride is not null && RecoveryWorkAreaOverride is null) return true;
        return PositionInWorkArea(true);
    }
    private void PlaceInWorkArea() => PositionInWorkArea(false);
    private bool PositionInWorkArea(bool restore)
    {
        if (_handle == 0 || !GetWindowRect(_handle, out var rect)) return false;
        RectI work;
        if (restore && RecoveryWorkAreaOverride is { } testArea)
            work = new() { Left = testArea.Left, Top = testArea.Top, Right = testArea.Right, Bottom = testArea.Bottom };
        else
        {
            var reference = restore && Application.Current.MainWindow is { } main
                ? new WindowInteropHelper(main).Handle : _handle;
            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            if (!GetMonitorInfo(MonitorFromWindow(reference, 2), ref info)) return false;
            work = info.Work;
        }
        var right = Math.Max(work.Left, work.Right - (rect.Right - rect.Left));
        var bottom = Math.Max(work.Top, work.Bottom - (rect.Bottom - rect.Top));
        var preferredX = _appearance.Position == "top-left" ? work.Left + 16
            : _appearance.Position == "top-right" ? right - 16 : work.Left + (right - work.Left) / 2;
        var x = Math.Clamp(restore ? preferredX : rect.Left, work.Left, right);
        var y = Math.Clamp(restore ? work.Top + 16 : rect.Top, work.Top, bottom);
        // Explicit recovery raises within the selected pin group without activation or resizing.
        return SetWindowPos(_handle, restore ? (Topmost ? -1 : -2) : 0, x, y, 0, 0, restore ? 0x51u : 0x15u);
    }
    [StructLayout(LayoutKind.Sequential)] private struct RectI { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct MonitorInfo { public int Size; public RectI Monitor, Work; public uint Flags; }
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern nint GetWindowLongPtr(nint window, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] private static extern nint SetWindowLongPtr(nint window, int index, nint value);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool RegisterHotKey(nint window, int id, uint modifiers, uint key);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool UnregisterHotKey(nint window, int id);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetWindowRect(nint window, out RectI rect);
    [DllImport("user32.dll")] private static extern nint MonitorFromWindow(nint window, uint flags);
    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
}
