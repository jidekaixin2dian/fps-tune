using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using FpsTune.Wpf.Services;

namespace FpsTune.Wpf.Views.Controls;

internal sealed record TourStep(
    string TitleKey,
    string BodyKey,
    Func<FrameworkElement?> ResolveTarget,
    Action? BeforeShow = null,
    Thickness? Padding = null);

public partial class OnboardingTourOverlay : UserControl
{
    private static readonly Thickness DefaultPadding = new(12, 10, 12, 10);

    private IReadOnlyList<TourStep> _steps = [];
    private int _index;
    private Action? _onCompleted;
    private IInputElement? _previousFocus;
    private DispatcherOperation? _positionRequest;
    private RectangleGeometry? _outerGeom;
    private RectangleGeometry? _holeGeom;
    private CombinedGeometry? _scrimGeom;
    private bool _pulseRunning;
    private bool _closing;

    public bool IsActive => Visibility == Visibility.Visible;

    public OnboardingTourOverlay()
    {
        InitializeComponent();
    }

    internal void Start(IReadOnlyList<TourStep> steps, Action? onCompleted = null)
    {
        if (steps.Count == 0 || IsActive) return;
        _steps = steps;
        _index = 0;
        _onCompleted = onCompleted;
        _previousFocus = Keyboard.FocusedElement;
        Visibility = Visibility.Visible;
        Opacity = 1;
        PlayEntranceMotion();
        ShowStep(animate: false);
        NextButton.Focus();
        // 菜单入口触发时，等菜单退出后再接住键盘焦点。
        Dispatcher.BeginInvoke(() =>
        {
            if (IsActive && !_closing && !IsKeyboardFocusWithin) NextButton.Focus();
        }, DispatcherPriority.Input);
    }

    internal void Close(bool completed = true)
    {
        if (!IsActive || _closing) return;
        _closing = true;
        _positionRequest?.Abort();
        _positionRequest = null;
        StopPulse();
        var callback = completed ? _onCompleted : null;
        _onCompleted = null;
        if (UiMotion.Enabled && UserDataPaths.RootOverride is null)
        {
            var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(160))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            fade.Completed += (_, _) =>
            {
                BeginAnimation(OpacityProperty, null);
                Opacity = 1;
                FinalizeClose(callback);
            };
            BeginAnimation(OpacityProperty, fade);
        }
        else
        {
            FinalizeClose(callback);
        }
    }

    private void FinalizeClose(Action? callback)
    {
        var restoreFocus = IsKeyboardFocusWithin;
        Visibility = Visibility.Collapsed;
        HighlightRing.Visibility = Visibility.Collapsed;
        ScrimPath.Data = null;
        _outerGeom = null;
        _holeGeom = null;
        _scrimGeom = null;
        _steps = [];
        _closing = false;

        if (restoreFocus && Window.GetWindow(this) is { IsActive: true } owner)
        {
            var previous = _previousFocus as UIElement;
            if (previous is not { IsVisible: true, IsEnabled: true }
                || Window.GetWindow(previous) != owner || !previous.Focus())
                owner.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
        }
        _previousFocus = null;
        callback?.Invoke();
    }

    private void PlayEntranceMotion()
    {
        if (!UiMotion.Enabled) return;
        var dur = TimeSpan.FromMilliseconds(240);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        ScrimPath.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200)) { EasingFunction = ease });
        TourCard.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, dur) { EasingFunction = ease });
        CardLift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(14, 0, dur) { EasingFunction = ease });
        CardScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.96, 1, dur) { EasingFunction = ease });
        CardScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.96, 1, dur) { EasingFunction = ease });
        HighlightScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1.04, 1, dur) { EasingFunction = ease });
        HighlightScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1.04, 1, dur) { EasingFunction = ease });
    }

    private void EnsurePulse()
    {
        if (_pulseRunning || !UiMotion.Enabled || UserDataPaths.RootOverride is not null) return;
        _pulseRunning = true;
        HighlightRing.BeginAnimation(OpacityProperty, new DoubleAnimation(1.0, 0.78, TimeSpan.FromMilliseconds(1300))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        });
    }

    private void StopPulse()
    {
        if (!_pulseRunning) return;
        _pulseRunning = false;
        HighlightRing.BeginAnimation(OpacityProperty, null);
        HighlightRing.Opacity = 1;
    }

    private void ShowStep(bool animate)
    {
        if (_index < 0 || _index >= _steps.Count) { Close(); return; }
        var step = _steps[_index];
        step.BeforeShow?.Invoke();

        StepBadgeText.Text = Str.T("Str.TourBadge", _index + 1, _steps.Count);
        StepTitleText.Text = Str.T(step.TitleKey);
        StepBodyText.Text = Str.T(step.BodyKey);
        if (_index == 0 && PrevButton.IsKeyboardFocused) NextButton.Focus();
        PrevButton.Visibility = _index > 0 ? Visibility.Visible : Visibility.Collapsed;
        NextButton.Content = Str.T(_index == _steps.Count - 1 ? "Str.TourFinish" : "Str.TourNext");
        RebuildDots();

        if (animate && UiMotion.Enabled)
        {
            var dur = TimeSpan.FromMilliseconds(200);
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            StepContentPanel.BeginAnimation(OpacityProperty, new DoubleAnimation(0.2, 1, dur) { EasingFunction = ease });
            ContentSlide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(8, 0, dur) { EasingFunction = ease });
        }

        ScheduleSpotlight(animate);
    }

    private void ScheduleSpotlight(bool animate)
    {
        // 切页或缩放完成布局后，再读取目标的位置。
        _positionRequest?.Abort();
        _positionRequest = Dispatcher.BeginInvoke(() =>
        {
            _positionRequest = null;
            PositionSpotlight(animate);
        }, DispatcherPriority.Loaded);
    }

    private void RebuildDots()
    {
        StepDots.Children.Clear();
        for (var i = 0; i < _steps.Count; i++)
        {
            var active = i == _index;
            var dot = new Border
            {
                Width = active ? 20 : 6,
                Height = 6,
                CornerRadius = new CornerRadius(3),
                Margin = new Thickness(0, 0, 5, 0),
            };
            dot.SetResourceReference(Border.BackgroundProperty, active ? "ConsoleAccentBrush" : "ConsoleRuleBrush");
            StepDots.Children.Add(dot);
        }
    }

    private void PositionSpotlight(bool animate)
    {
        if (!IsActive || _closing || ActualWidth <= 8 || ActualHeight <= 8) return;
        var fullRect = new Rect(0, 0, ActualWidth, ActualHeight);
        var step = _steps[_index];
        var target = step.ResolveTarget();
        var spot = target is { IsVisible: true, ActualWidth: > 4, ActualHeight: > 4 }
            ? TargetSpotlight(target, step.Padding ?? DefaultPadding, revealTarget: true)
            : Rect.Empty;

        if (spot.IsEmpty)
        {
            StopPulse();
            ScrimPath.Data = new RectangleGeometry(fullRect);
            HighlightRing.Visibility = Visibility.Collapsed;
            PlaceCardCentered(fullRect);
            return;
        }

        var previousSpot = HighlightRing.Visibility == Visibility.Visible ? _holeGeom?.Rect ?? Rect.Empty : Rect.Empty;
        HighlightRing.Visibility = Visibility.Visible;
        EnsurePulse();

        if (_outerGeom is null || _holeGeom is null || _scrimGeom is null)
        {
            _outerGeom = new RectangleGeometry(fullRect);
            _holeGeom = new RectangleGeometry(spot, 12, 12);
            _scrimGeom = new CombinedGeometry(GeometryCombineMode.Exclude, _outerGeom, _holeGeom);
        }
        else
        {
            _outerGeom.Rect = fullRect;
        }
        ScrimPath.Data = _scrimGeom;

        if (animate && UiMotion.Enabled && !previousSpot.IsEmpty)
        {
            var dur = TimeSpan.FromMilliseconds(280);
            var ease = new CubicEase { EasingMode = EasingMode.EaseInOut };
            _holeGeom.BeginAnimation(RectangleGeometry.RectProperty, new RectAnimation(previousSpot, spot, dur) { EasingFunction = ease });
            HighlightRing.BeginAnimation(Canvas.LeftProperty, new DoubleAnimation(previousSpot.X, spot.X, dur) { EasingFunction = ease });
            HighlightRing.BeginAnimation(Canvas.TopProperty, new DoubleAnimation(previousSpot.Y, spot.Y, dur) { EasingFunction = ease });
            HighlightRing.BeginAnimation(FrameworkElement.WidthProperty, new DoubleAnimation(previousSpot.Width, spot.Width, dur) { EasingFunction = ease });
            HighlightRing.BeginAnimation(FrameworkElement.HeightProperty, new DoubleAnimation(previousSpot.Height, spot.Height, dur) { EasingFunction = ease });
        }
        else
        {
            _holeGeom.BeginAnimation(RectangleGeometry.RectProperty, null);
            _holeGeom.Rect = spot;
            HighlightRing.BeginAnimation(Canvas.LeftProperty, null);
            HighlightRing.BeginAnimation(Canvas.TopProperty, null);
            HighlightRing.BeginAnimation(FrameworkElement.WidthProperty, null);
            HighlightRing.BeginAnimation(FrameworkElement.HeightProperty, null);
            Canvas.SetLeft(HighlightRing, spot.X);
            Canvas.SetTop(HighlightRing, spot.Y);
            HighlightRing.Width = spot.Width;
            HighlightRing.Height = spot.Height;
        }
        PlaceCardNearSpotlight(fullRect, spot, animate);
    }

    private Rect TargetSpotlight(FrameworkElement target, Thickness padding, bool revealTarget)
    {
        try
        {
            Rect InOverlay(FrameworkElement element) => element.TransformToVisual(this).TransformBounds(new Rect(element.RenderSize));

            var bounds = InOverlay(target);
            var clip = new Rect(4, 4, ActualWidth - 8, ActualHeight - 8);
            var inScrollViewer = false;
            for (var parent = VisualTreeHelper.GetParent(target); parent is not null; parent = VisualTreeHelper.GetParent(parent))
            {
                if (parent is ScrollContentPresenter) inScrollViewer = true;
                if (parent is FrameworkElement element && (element is ScrollContentPresenter || element.ClipToBounds))
                    clip.Intersect(InOverlay(element));
            }

            if (revealTarget && inScrollViewer && !clip.Contains(bounds))
            {
                target.BringIntoView();
                UpdateLayout();
                return TargetSpotlight(target, padding, revealTarget: false);
            }

            var visible = Rect.Intersect(bounds, clip);
            if (visible.IsEmpty || visible.Width <= 0 || visible.Height <= 0) return Rect.Empty;
            var padded = new Rect(bounds.X - padding.Left, bounds.Y - padding.Top,
                bounds.Width + padding.Left + padding.Right, bounds.Height + padding.Top + padding.Bottom);
            padded.Intersect(clip);
            return padded.Width > 8 && padded.Height > 8 ? padded : Rect.Empty;
        }
        catch (InvalidOperationException)
        {
            return Rect.Empty; // 页面切换时，目标可能已离开当前视觉树。
        }
    }

    private void PlaceCardCentered(Rect bounds)
    {
        TourCard.Measure(new Size(TourCard.Width, double.PositiveInfinity));
        var cw = TourCard.Width;
        var ch = Math.Max(190, TourCard.DesiredSize.Height);
        SetCardPosition((bounds.Width - cw) / 2, (bounds.Height - ch) / 2, animate: false);
    }

    private void PlaceCardNearSpotlight(Rect bounds, Rect spot, bool animate)
    {
        TourCard.Measure(new Size(TourCard.Width, double.PositiveInfinity));
        var cw = TourCard.Width;
        var ch = Math.Max(190, TourCard.DesiredSize.Height);
        const double gap = 20;
        const double margin = 20;

        double y;
        if (spot.Bottom + gap + ch <= bounds.Height - margin)
            y = spot.Bottom + gap;
        else if (spot.Top - gap - ch >= margin)
            y = spot.Top - gap - ch;
        else
            y = Math.Clamp((bounds.Height - ch) / 2, margin, Math.Max(margin, bounds.Height - ch - margin));

        var idealX = spot.Left + (spot.Width - cw) / 2;
        var x = Math.Clamp(idealX, margin, Math.Max(margin, bounds.Width - cw - margin));
        SetCardPosition(x, y, animate);
    }

    private void SetCardPosition(double x, double y, bool animate)
    {
        var oldX = Canvas.GetLeft(TourCard);
        var oldY = Canvas.GetTop(TourCard);
        if (animate && UiMotion.Enabled && !double.IsNaN(oldX) && !double.IsNaN(oldY))
        {
            var dur = TimeSpan.FromMilliseconds(280);
            var ease = new CubicEase { EasingMode = EasingMode.EaseInOut };
            TourCard.BeginAnimation(Canvas.LeftProperty, new DoubleAnimation(oldX, x, dur) { EasingFunction = ease });
            TourCard.BeginAnimation(Canvas.TopProperty, new DoubleAnimation(oldY, y, dur) { EasingFunction = ease });
        }
        else
        {
            TourCard.BeginAnimation(Canvas.LeftProperty, null);
            TourCard.BeginAnimation(Canvas.TopProperty, null);
            Canvas.SetLeft(TourCard, x);
            Canvas.SetTop(TourCard, y);
        }
    }

    private void Prev_Click(object sender, RoutedEventArgs e)
    {
        if (!_closing && _index > 0) { _index--; ShowStep(animate: true); }
    }

    private void Next_Click(object sender, RoutedEventArgs e)
    {
        if (_closing) return;
        if (_index >= _steps.Count - 1) { Close(completed: true); return; }
        _index++;
        ShowStep(animate: true);
    }

    private void Skip_Click(object sender, RoutedEventArgs e) => Close(completed: true);

    private void Scrim_MouseDown(object sender, MouseButtonEventArgs e) => e.Handled = true;

    private void Overlay_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (IsActive && !_closing) ScheduleSpotlight(animate: false);
    }

    private void Overlay_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (!IsActive) return;
        if (_closing) { e.Handled = true; return; }
        if (e.Key == Key.Escape) { Close(completed: true); e.Handled = true; }
        else if (e.Key == Key.Right || e.Key == Key.Enter && e.OriginalSource is not ButtonBase)
        { Next_Click(this, new RoutedEventArgs()); e.Handled = true; }
        else if (e.Key == Key.Left && _index > 0) { Prev_Click(this, new RoutedEventArgs()); e.Handled = true; }
    }
}
