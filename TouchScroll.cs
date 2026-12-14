using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace SimpleRollCall;

/// <summary>
/// Finger scrolling for every scroll container: dragging over the content scrolls it
/// (with a little glide once the finger lifts), which is what a touch screen needs -
/// a plain mouse wheel or the thin scrollbar alone are hard to use without a mouse.
///
/// Attach <c>local:TouchScroll.Enabled="True"</c>; the implicit ScrollViewer style in
/// SquareCorners.xaml does that for all scroll containers at once (settings page,
/// drop-downs, menus, list boxes), so nothing has to be wired up per control.
///
/// Deliberate details:
/// - the gesture only starts after the finger has moved away from its starting point,
///   so taps on buttons, rows and links keep working;
/// - the text box scroll view (the one hosting the caret) stays out of it: dragging
///   there has to keep selecting text, and a caret would become impossible to place;
/// - a second finger is ignored - no pinch, no zoom, one finger scrolls;
/// - item scrolling (drop-down lists, whose offsets count items rather than pixels)
///   converts the finger distance with the size of one visible item;
/// - combo box drop-downs are left to the ScrollViewer's built-in touch panning
///   instead: the combo box manages its open drop-down with a mouse capture of its
///   own, and the capture handling of this class (needed so a drag never ends in a
///   click) breaks that - taps then never reach the items and the drop-down gets
///   stuck. The built-in panning pans with the finger and leaves taps alone.
/// </summary>
public static class TouchScroll
{
    public static readonly DependencyProperty EnabledProperty = DependencyProperty.RegisterAttached(
        "Enabled",
        typeof(bool),
        typeof(TouchScroll),
        new PropertyMetadata(false, OnEnabledChanged));

    public static bool GetEnabled(DependencyObject obj) => (bool)obj.GetValue(EnabledProperty);

    public static void SetEnabled(DependencyObject obj, bool value) => obj.SetValue(EnabledProperty, value);

    /// <summary>Distance the finger travels (device independent pixels) before the touch becomes a scroll.</summary>
    private const double DragThreshold = 8.0;

    /// <summary>Slowest fling (pixels per millisecond) that is still worth gliding on.</summary>
    private const double MinFlingSpeed = 0.15;

    /// <summary>Share of the fling speed left after one second - 0.05 stops it quickly.</summary>
    private const double FlingDecayPerSecond = 0.05;

    /// <summary>Glide timer interval; one tick per display frame.</summary>
    private static readonly TimeSpan TickInterval = TimeSpan.FromMilliseconds(16);

    private static readonly DependencyProperty StateProperty = DependencyProperty.RegisterAttached(
        "State",
        typeof(ScrollState),
        typeof(TouchScroll),
        new PropertyMetadata(null));

    /// <summary>One gesture at a time per scroll viewer (UI thread only).</summary>
    private sealed class ScrollState
    {
        public TouchDevice? Touch;
        public Point Start;
        public Point Last;
        public DateTime LastTime;
        public double VelocityX; // pixels per millisecond
        public double VelocityY;
        public bool Dragging;
        public bool ScrollAllowed = true;
        public DispatcherTimer? Glide;
    }

    private static void OnEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ScrollViewer viewer)
        {
            return;
        }

        if ((bool)e.NewValue)
        {
            if (IsComboBoxDropDown(viewer))
            {
                // The combo box keeps a mouse capture while its drop-down is open; the
                // gesture below would have to break that capture to scroll, which is
                // what froze drop-downs on touch screens. The built-in panning does
                // the same job without touching the mouse at all.
                viewer.PanningMode = PanningMode.VerticalOnly;
                return;
            }

            viewer.PreviewTouchDown += OnTouchDown;
            viewer.PreviewTouchMove += OnTouchMove;
            viewer.PreviewTouchUp += OnTouchUp;
            viewer.LostTouchCapture += OnLostTouchCapture;
            viewer.Unloaded += OnUnloaded;
        }
        else
        {
            viewer.PreviewTouchDown -= OnTouchDown;
            viewer.PreviewTouchMove -= OnTouchMove;
            viewer.PreviewTouchUp -= OnTouchUp;
            viewer.LostTouchCapture -= OnLostTouchCapture;
            viewer.Unloaded -= OnUnloaded;

            var state = GetState(viewer);
            StopGlide(state);
            state.Touch?.Capture(null);
            state.Touch = null;
        }
    }

    /// <summary>
    /// The scroll host of an open combo box drop-down: it is instantiated from the
    /// combo box's control template, so its TemplatedParent is the combo box. The
    /// other scroll containers (page, menus, text hosts) never have one.
    /// </summary>
    private static bool IsComboBoxDropDown(ScrollViewer viewer) => viewer.TemplatedParent is ComboBox;

    /// <summary>The finger position, in the coordinate space of the scroll view (does not move).</summary>
    private static Point PositionOf(TouchEventArgs e, ScrollViewer viewer) =>
        e.GetTouchPoint(viewer).Position;

    private static ScrollState GetState(ScrollViewer viewer)
    {
        if (viewer.GetValue(StateProperty) is not ScrollState state)
        {
            state = new ScrollState();
            viewer.SetValue(StateProperty, state);
        }

        return state;
    }

    // ---------- gesture ----------

    private static void OnTouchDown(object? sender, TouchEventArgs e)
    {
        var viewer = (ScrollViewer)sender!;
        var state = GetState(viewer);

        // A second finger is not part of the gesture; it never stops the first one.
        if (state.Touch is not null)
        {
            return;
        }

        StopGlide(state); // touching the content also cancels a running fling
        state.Touch = e.TouchDevice;
        state.Start = state.Last = PositionOf(e, viewer);
        state.LastTime = DateTime.UtcNow;
        state.VelocityX = state.VelocityY = 0;
        state.Dragging = false;

        // The scroll view inside a text box carries the caret and the selection:
        // scrolling there would steal both, so it keeps its normal touch behaviour.
        state.ScrollAllowed = FindAncestor<TextBoxBase>(viewer) is null;
    }

    private static void OnTouchMove(object? sender, TouchEventArgs e)
    {
        var viewer = (ScrollViewer)sender!;
        var state = GetState(viewer);

        if (!state.ScrollAllowed || !ReferenceEquals(state.Touch, e.TouchDevice))
        {
            return;
        }

        var point = PositionOf(e, viewer);
        var now = DateTime.UtcNow;

        if (!state.Dragging)
        {
            if (Math.Abs(point.X - state.Start.X) < DragThreshold &&
                Math.Abs(point.Y - state.Start.Y) < DragThreshold)
            {
                return; // still a plain tap
            }

            // Past the threshold the gesture turns into a scroll: claim the finger so
            // it keeps arriving here even after the content has moved away underneath,
            // and drop the mouse capture a pressed button below the finger may have
            // taken - otherwise lifting the finger would still click it. a capture
            // that belongs to an open pop-up (combo drop-down, menu) is load-bearing
            // though - it is what closes the pop-up on an outside click - so it is
            // left alone; stealing it leaves the pop-up without its close logic.
            state.Dragging = true;
            if (Mouse.Captured is IInputElement held && !StaleCaptureFix.BelongsToOpenPopUp(held))
            {
                held.ReleaseMouseCapture();
            }

            state.Touch.Capture(viewer);
            e.Handled = true;
        }

        var milliseconds = Math.Max((now - state.LastTime).TotalMilliseconds, 1.0);
        var dx = point.X - state.Last.X;
        var dy = point.Y - state.Last.Y;

        ScrollBy(viewer, dx, dy);

        // Speed for the fling, smoothed so a shaky finger does not shoot the page off
        state.VelocityX = 0.65 * (dx / milliseconds) + 0.35 * state.VelocityX;
        state.VelocityY = 0.65 * (dy / milliseconds) + 0.35 * state.VelocityY;
        state.Last = point;
        state.LastTime = now;
        e.Handled = true;
    }

    private static void OnTouchUp(object? sender, TouchEventArgs e)
    {
        var viewer = (ScrollViewer)sender!;
        var state = GetState(viewer);

        if (!ReferenceEquals(state.Touch, e.TouchDevice))
        {
            return;
        }

        var wasDragging = state.Dragging;
        state.Touch = null;
        state.Dragging = false;
        e.TouchDevice.Capture(null); // raises LostTouchCapture, which now sees no gesture

        if (wasDragging)
        {
            e.Handled = true; // a scroll never ends in a click
            StartGlide(viewer, state);
        }
    }

    /// <summary>
    /// The finger went away without an up event (capture stolen, element replaced):
    /// end the gesture, but let the fling continue like a normal release.
    /// </summary>
    private static void OnLostTouchCapture(object? sender, TouchEventArgs e)
    {
        var viewer = (ScrollViewer)sender!;
        var state = GetState(viewer);

        if (!ReferenceEquals(state.Touch, e.TouchDevice))
        {
            return;
        }

        var wasDragging = state.Dragging;
        state.Touch = null;
        state.Dragging = false;

        if (wasDragging)
        {
            StartGlide(viewer, state);
        }
    }

    /// <summary>A scroll view that leaves the tree (page switch, closed drop-down) stops everything.</summary>
    private static void OnUnloaded(object sender, RoutedEventArgs e)
    {
        var state = GetState((ScrollViewer)sender);
        StopGlide(state);
        state.Touch?.Capture(null);
        state.Touch = null;
        state.Dragging = false;
    }

    // ---------- fling ----------

    private static void StartGlide(ScrollViewer viewer, ScrollState state)
    {
        if (Math.Abs(state.VelocityX) < MinFlingSpeed && Math.Abs(state.VelocityY) < MinFlingSpeed)
        {
            return;
        }

        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TickInterval };
        var previous = DateTime.UtcNow;
        state.Glide = timer;

        timer.Tick += (_, _) =>
        {
            var now = DateTime.UtcNow;
            // a stalled frame must not teleport the page
            var milliseconds = Math.Min((now - previous).TotalMilliseconds, 100);
            previous = now;

            var decay = Math.Pow(FlingDecayPerSecond, milliseconds / 1000.0);
            state.VelocityX *= decay;
            state.VelocityY *= decay;

            var beforeX = viewer.HorizontalOffset;
            var beforeY = viewer.VerticalOffset;
            ScrollBy(viewer, state.VelocityX * milliseconds, state.VelocityY * milliseconds);

            var stuck = Math.Abs(viewer.HorizontalOffset - beforeX) < 0.01 &&
                        Math.Abs(viewer.VerticalOffset - beforeY) < 0.01;
            var slow = Math.Abs(state.VelocityX) < MinFlingSpeed &&
                       Math.Abs(state.VelocityY) < MinFlingSpeed;

            if (stuck || slow || !viewer.IsLoaded)
            {
                StopGlide(state);
            }
        };

        timer.Start();
    }

    private static void StopGlide(ScrollState state)
    {
        if (state.Glide is { } timer)
        {
            state.Glide = null;
            timer.Stop();
        }

        state.VelocityX = state.VelocityY = 0;
    }

    // ---------- scrolling ----------

    /// <summary>
    /// Moves the content with the finger: dragging down brings the part above into
    /// view, so the offsets change against the finger distance (fling included - the
    /// velocity comes from the same deltas).
    /// </summary>
    private static void ScrollBy(ScrollViewer viewer, double dx, double dy)
    {
        if (dx != 0 && viewer.ScrollableWidth > 0)
            viewer.ScrollToHorizontalOffset(viewer.HorizontalOffset - ToUnits(viewer, dx, horizontal: true));

        if (dy != 0 && viewer.ScrollableHeight > 0)
            viewer.ScrollToVerticalOffset(viewer.VerticalOffset - ToUnits(viewer, dy, horizontal: false));
    }

    /// <summary>
    /// A pixel scroll view counts pixels, an item scroll view (drop-down list) counts
    /// items - so a finger distance is turned into units of the view: the same share
    /// of the viewport, pixels * visible items / viewport pixels.
    /// </summary>
    private static double ToUnits(ScrollViewer viewer, double pixels, bool horizontal)
    {
        if (!viewer.CanContentScroll)
        {
            return pixels;
        }

        var presenter = viewer.Template?.FindName("PART_ScrollContentPresenter", viewer) as ScrollContentPresenter;
        var screen = presenter is null
            ? (horizontal ? viewer.ActualWidth : viewer.ActualHeight)
            : (horizontal ? presenter.ActualWidth : presenter.ActualHeight);
        var items = horizontal ? viewer.ViewportWidth : viewer.ViewportHeight;

        if (screen <= 0 || items <= 0)
        {
            return pixels;
        }

        return pixels * items / screen;
    }

    // ---------- tree helpers (same shape as PressScale) ----------

    private static T? FindAncestor<T>(DependencyObject? element) where T : DependencyObject
    {
        for (var current = element; current is not null; current = GetParent(current))
        {
            if (current is T match)
            {
                return match;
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
}
