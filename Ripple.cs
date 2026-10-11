using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace SimpleRollCall;

/// <summary>
/// Material / UWP style ripple on every click: a soft highlight blooms from the point
/// wherever the user presses - buttons, list rows, text, empty background, flyouts and
/// menus alike - and fades away when the mouse is released. It deliberately has NO hard
/// boundary: the highlight is a radial gradient that fades to fully transparent before
/// the ellipse rim, and adorners are never clipped by the adorned element, so nothing
/// is ever cut off by a border or a corner.
///
/// Attach <c>local:Ripple.Enabled="True"</c> to a container (the Window is enough).
/// Presses are picked up through the container's tunneling preview events and,
/// additionally, through the global input pipeline - the latter reaches controls that
/// live in a popup (flyout, menu), which never route through the window.
///
/// The ripple is pure feedback: it is hit-test invisible and never intercepts or
/// changes any input behaviour. The highlight colour is the theme's foreground brush
/// at low opacity, so it reads the same on the light and the dark theme and follows
/// runtime theme switches.
/// </summary>
public static class Ripple
{
    public static readonly DependencyProperty EnabledProperty = DependencyProperty.RegisterAttached(
        "Enabled",
        typeof(bool),
        typeof(Ripple),
        new PropertyMetadata(false, OnEnabledChanged));

    public static bool GetEnabled(DependencyObject obj) => (bool)obj.GetValue(EnabledProperty);

    public static void SetEnabled(DependencyObject obj, bool value) => obj.SetValue(EnabledProperty, value);

    /// <summary>Peak opacity of the highlight at the press point. Kept low on purpose
    /// so the ripple reads as a soft glow, not a solid disc.</summary>
    private const double PeakOpacity = 0.35;

    /// <summary>The gradient reaches zero opacity at this fraction of the ellipse, so
    /// the outer part is already invisible - that is what removes the hard edge.</summary>
    private const double FadeStart = 0.45;

    /// <summary>How far the highlight grows past the clicked element, as a fraction of
    /// its size. Generous, so the bloom is not cut off by the element bounds.</summary>
    private const double Overshoot = 0.5;

    /// <summary>Upper limit for the bloom radius. Clicks on large surfaces (the window
    /// background, the draw display) would otherwise wash the whole window in glow.</summary>
    private const double MaxRadius = 240;

    /// <summary>How long a ripple may stay at full bloom while the button is held down.
    /// Acts as a safety net for presses whose release never reaches the app (the user
    /// releases outside the window or alt-tabs away mid-press).</summary>
    private static readonly TimeSpan HoldLimit = TimeSpan.FromMilliseconds(1000);

    private static readonly Duration BloomDuration = new(TimeSpan.FromMilliseconds(220));
    private static readonly Duration FadeDuration = new(TimeSpan.FromMilliseconds(260));

    /// <summary>Ripples that are still playing, keyed by the element they belong to.</summary>
    private static readonly Dictionary<FrameworkElement, RippleAnimation> Active = new();

    /// <summary>Retires ripples whose press never ended (shared, started lazily).</summary>
    private static readonly DispatcherTimer Watchdog = new() { Interval = TimeSpan.FromMilliseconds(200) };

    /// <summary>Number of containers the property is enabled on (the global input hook is shared).</summary>
    private static int _attachedCount;

    static Ripple()
    {
        Watchdog.Tick += (_, _) => RetireStaleRipples();
    }

    private static void OnEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not UIElement element)
        {
            return;
        }

        if ((bool)e.NewValue)
        {
            element.PreviewMouseLeftButtonDown += OnContainerMouseDown;
            element.PreviewMouseLeftButtonUp += OnContainerMouseUp;
            if (_attachedCount++ == 0)
            {
                InputManager.Current.PostProcessInput += OnPostProcessInput;
            }
        }
        else
        {
            element.PreviewMouseLeftButtonDown -= OnContainerMouseDown;
            element.PreviewMouseLeftButtonUp -= OnContainerMouseUp;
            if (_attachedCount > 0 && --_attachedCount == 0)
            {
                InputManager.Current.PostProcessInput -= OnPostProcessInput;
            }
        }
    }

    // ---------- press detection (mirrors PressScale) ----------

    private static void OnContainerMouseDown(object sender, MouseButtonEventArgs e) => HandlePress(e);

    private static void OnContainerMouseUp(object sender, MouseButtonEventArgs e) => ReleaseAll();

    /// <summary>
    /// Fires for every input of the UI thread, including events inside popups, so
    /// buttons in flyouts and menus ripple too. The container handlers above may
    /// already have run - <see cref="Start"/> and <see cref="Release"/> are idempotent
    /// per control, so the second call is harmless.
    /// </summary>
    private static void OnPostProcessInput(object sender, ProcessInputEventArgs e)
    {
        if (e.StagingItem.Input is not MouseButtonEventArgs mouse || mouse.ChangedButton != MouseButton.Left)
        {
            return;
        }

        if (ReferenceEquals(mouse.RoutedEvent, UIElement.PreviewMouseLeftButtonDownEvent) ||
            ReferenceEquals(mouse.RoutedEvent, UIElement.MouseLeftButtonDownEvent) ||
            ReferenceEquals(mouse.RoutedEvent, Mouse.PreviewMouseDownEvent) ||
            ReferenceEquals(mouse.RoutedEvent, Mouse.MouseDownEvent))
        {
            HandlePress(mouse);
        }
        else if (ReferenceEquals(mouse.RoutedEvent, UIElement.PreviewMouseLeftButtonUpEvent) ||
                 ReferenceEquals(mouse.RoutedEvent, UIElement.MouseLeftButtonUpEvent) ||
                 ReferenceEquals(mouse.RoutedEvent, Mouse.PreviewMouseUpEvent) ||
                 ReferenceEquals(mouse.RoutedEvent, Mouse.MouseUpEvent))
        {
            ReleaseAll();
        }
    }

    private static void HandlePress(MouseButtonEventArgs e)
    {
        if (FindRippleTarget(e.OriginalSource as DependencyObject) is { } target)
        {
            Start(target, e.GetPosition(target));
        }
    }

    private static void ReleaseAll()
    {
        foreach (RippleAnimation ripple in Active.Values.ToArray())
        {
            Fade(ripple);
        }
    }

    /// <summary>
    /// The element a click blooms on: the hit element itself, or the nearest ancestor
    /// with a non-zero size. Everything is eligible - buttons, text, backgrounds, popup
    /// content - so a click anywhere produces feedback.
    /// </summary>
    private static FrameworkElement? FindRippleTarget(DependencyObject? source)
    {
        for (var current = source; current is not null; current = GetParent(current))
        {
            if (current is FrameworkElement fe && fe.ActualWidth > 0 && fe.ActualHeight > 0)
            {
                return fe;
            }
        }

        return null;
    }

    private static DependencyObject? GetParent(DependencyObject obj)
    {
        if (obj is Visual or System.Windows.Media.Media3D.Visual3D)
        {
            return VisualTreeHelper.GetParent(obj);
        }

        return obj is FrameworkContentElement content ? content.Parent : LogicalTreeHelper.GetParent(obj);
    }

    // ---------- ripple rendering ----------

    /// <summary>
    /// Starts a ripple on <paramref name="target"/> at <paramref name="center"/>
    /// (coordinates of the target element). A ripple that is still fading from a
    /// previous press is dropped immediately so rapid clicks never stack up.
    /// </summary>
    private static void Start(FrameworkElement target, Point center)
    {
        if (Active.TryGetValue(target, out RippleAnimation? previous))
        {
            Drop(previous);
        }

        double w = target.ActualWidth;
        double h = target.ActualHeight;
        if (w <= 0 || h <= 0)
        {
            return; // not measured yet - nothing to size the bloom against
        }

        AdornerLayer? layer = AdornerLayer.GetAdornerLayer(target);
        if (layer is null)
        {
            return; // no adorner host in this tree - skip quietly
        }

        // Grow far enough to cover the whole element from the press point, plus a
        // little extra; the gradient is fully transparent at the rim, so the extra
        // size never shows a boundary. Capped so clicks on big surfaces (window
        // background, draw display) stay a bloom instead of washing the window.
        double farthestCorner = Math.Max(
            Math.Max(center.X, w - center.X),
            Math.Max(center.Y, h - center.Y));
        double radius = Math.Min(farthestCorner * (1 + Overshoot), MaxRadius);

        var adorner = new RippleAdorner(target, CreateBrush(target), center, radius);
        layer.Add(adorner);

        var ripple = new RippleAnimation(target, layer, adorner);
        Active[target] = ripple;

        // Safety net, same as PressScale: a release that never reaches the other
        // handlers still ends the ripple (buttons capture the mouse while pressed).
        target.PreviewMouseLeftButtonUp += OnTargetMouseUp;
        target.LostMouseCapture += OnTargetLostCapture;

        // Arbitrary surfaces (a Grid, the window itself) do not raise a release at
        // all when the mouse is let go elsewhere, so a watchdog retires ripples
        // whose press outlives the hold limit.
        if (Active.Count == 1)
        {
            Watchdog.Start();
        }

        adorner.Bloom();
    }

    /// <summary>
    /// The highlight colour is the theme's "base high" foreground - white on the dark
    /// theme, black on the light theme - so the bloom reads the same way the pressed
    /// text does and needs no per-theme handling.
    /// </summary>
    private static Brush CreateBrush(FrameworkElement target)
    {
        Color color = Colors.White;
        if (target.TryFindResource("SystemControlForegroundBaseHighBrush") is SolidColorBrush theme &&
            theme.Color.A > 0)
        {
            color = theme.Color;
        }

        // A radial gradient that is fully transparent at the rim: the bloom has no
        // edge of its own, and the part spilling over the button border blends into
        // the background instead of drawing a line.
        var brush = new RadialGradientBrush
        {
            GradientOrigin = new Point(0.5, 0.5),
            Center = new Point(0.5, 0.5)
        };
        brush.GradientStops.Add(new GradientStop(
            Color.FromArgb((byte)(PeakOpacity * 255), color.R, color.G, color.B), 0));
        brush.GradientStops.Add(new GradientStop(
            Color.FromArgb((byte)(PeakOpacity * 0.4 * 255), color.R, color.G, color.B), FadeStart));
        brush.GradientStops.Add(new GradientStop(
            Color.FromArgb(0, color.R, color.G, color.B), 1));
        brush.Freeze();
        return brush;
    }

    private static void OnTargetMouseUp(object sender, MouseButtonEventArgs e) => FadeFor(sender as FrameworkElement);

    private static void OnTargetLostCapture(object sender, MouseEventArgs e) => FadeFor(sender as FrameworkElement);

    private static void FadeFor(FrameworkElement? target)
    {
        if (target is not null && Active.TryGetValue(target, out RippleAnimation? ripple))
        {
            Fade(ripple);
        }
    }

    /// <summary>Fades a running ripple out and removes it when the fade completes.</summary>
    private static void Fade(RippleAnimation ripple)
    {
        if (ripple.IsFading)
        {
            return;
        }

        ripple.IsFading = true;
        ripple.Target.PreviewMouseLeftButtonUp -= OnTargetMouseUp;
        ripple.Target.LostMouseCapture -= OnTargetLostCapture;

        if (Active.TryGetValue(ripple.Target, out RippleAnimation? current) && ReferenceEquals(current, ripple))
        {
            Active.Remove(ripple.Target);
        }

        if (Active.Count == 0)
        {
            Watchdog.Stop();
        }

        ripple.Adorner.FadeOut(() => ripple.Layer.Remove(ripple.Adorner));
    }

    /// <summary>
    /// Fades out ripples whose press never ended (mouse released off-window, alt-tab,
    /// etc.). Without this a bloom held on a plain surface would stay lit forever.
    /// </summary>
    private static void RetireStaleRipples()
    {
        if (Active.Count == 0)
        {
            Watchdog.Stop();
            return;
        }

        DateTime cutoff = DateTime.UtcNow - HoldLimit;
        foreach (RippleAnimation ripple in Active.Values.ToArray())
        {
            if (ripple.StartedAt <= cutoff)
            {
                Fade(ripple);
            }
        }
    }

    /// <summary>Drops a ripple without fading (only used when a new press replaces it).</summary>
    private static void Drop(RippleAnimation ripple)
    {
        if (ripple.IsFading)
        {
            return;
        }

        ripple.IsFading = true;
        ripple.Target.PreviewMouseLeftButtonUp -= OnTargetMouseUp;
        ripple.Target.LostMouseCapture -= OnTargetLostCapture;
        ripple.Layer.Remove(ripple.Adorner);

        if (Active.TryGetValue(ripple.Target, out RippleAnimation? current) && ReferenceEquals(current, ripple))
        {
            Active.Remove(ripple.Target);
        }

        if (Active.Count == 0)
        {
            Watchdog.Stop();
        }
    }

    private sealed class RippleAnimation
    {
        public RippleAnimation(FrameworkElement target, AdornerLayer layer, RippleAdorner adorner)
        {
            Target = target;
            Layer = layer;
            Adorner = adorner;
            StartedAt = DateTime.UtcNow;
        }

        public FrameworkElement Target { get; }
        public AdornerLayer Layer { get; }
        public RippleAdorner Adorner { get; }
        public bool IsFading { get; set; }
        public DateTime StartedAt { get; }
    }

    /// <summary>
    /// Draws the bloom as a single ellipse. Adorners are not clipped by the adorned
    /// element, so the soft-edged highlight may spill over the button border without
    /// ever showing a cut-off line. The scale animation grows the ellipse from the
    /// press point outwards; the fade animation dissolves it again.
    /// </summary>
    private sealed class RippleAdorner : Adorner
    {
        private readonly Ellipse _ellipse;
        private readonly ScaleTransform _scale;

        public RippleAdorner(UIElement adornedElement, Brush brush, Point center, double radius)
            : base(adornedElement)
        {
            _scale = new ScaleTransform(0.01, 0.01) { CenterX = center.X, CenterY = center.Y };
            _ellipse = new Ellipse
            {
                Width = radius * 2,
                Height = radius * 2,
                Fill = brush,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(center.X - radius, center.Y - radius, 0, 0),
                IsHitTestVisible = false,
                RenderTransform = _scale
            };
            IsHitTestVisible = false;
        }

        public void Bloom()
        {
            _ellipse.Opacity = 0;

            var grow = new DoubleAnimation(1, BloomDuration)
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
            };
            _scale.BeginAnimation(ScaleTransform.ScaleXProperty, grow);
            _scale.BeginAnimation(ScaleTransform.ScaleYProperty, grow);

            var appear = new DoubleAnimation(1, BloomDuration)
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
            };
            _ellipse.BeginAnimation(OpacityProperty, appear);
        }

        public void FadeOut(Action onCompleted)
        {
            var fade = new DoubleAnimation(0, FadeDuration)
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn }
            };
            fade.Completed += (_, _) => onCompleted();
            _ellipse.BeginAnimation(OpacityProperty, fade);
        }

        protected override int VisualChildrenCount => 1;

        protected override Visual GetVisualChild(int index) =>
            index == 0 ? _ellipse : throw new ArgumentOutOfRangeException(nameof(index));

        protected override Size MeasureOverride(Size availableSize)
        {
            _ellipse.Measure(availableSize);
            return _ellipse.DesiredSize;
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            _ellipse.Arrange(new Rect(finalSize));
            return finalSize;
        }
    }
}
