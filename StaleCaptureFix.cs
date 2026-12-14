using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace SimpleRollCall;

/// <summary>
/// Heals the input freeze a closed pop-up can leave behind: on touch screens,
/// closing a combo box drop-down (or any other pop-up) sometimes leaves a mouse
/// capture pointing into the pop-up's now dead subtree, and from then on every
/// click anywhere in the application is silently swallowed - the window keeps
/// rendering, the timers keep ticking, nothing responds.
///
/// Why that happens: combo boxes and menus take their capture with
/// <c>CaptureMode.SubTree</c>, and the mouse device resolves a click that misses
/// the captured subtree to the captured element itself. While the pop-up is open
/// that is exactly what makes an outside click close it; when the capture
/// outlives the pop-up, that same fallback routes every click into the dead
/// subtree instead. On a touch screen the closing events are promoted from the
/// touch and dispatched asynchronously, so they can arrive in an order that
/// skips the release - WPF tracks this defect class itself (the Calendar
/// capture leak, dotnet/wpf #11857, whose symptom is identical, and the touch
/// promotion races #11999/#12034), and the remedy used there is to release the
/// stale capture after the fact. That is what this class does, app wide.
///
/// A slow probe rather than close-event hooks, for three reasons: combo box
/// DropDownClosed and popup Closed are plain CLR events a class handler cannot
/// reach, pop-ups are created all over the framework (combo boxes, menus,
/// tooltips, template parts) so a hook list is never complete, and the probe is
/// exact - a capture is only released when its owner provably can no longer
/// receive input, so a healthy capture is never touched:
/// - the element is no longer hosted by any window (the pop-up window is gone),
/// - or it is a combo box without an open drop-down, which WPF itself asserts
///   must never hold a capture ("should not have capture after closing the
///   dropdown", ComboBox.cs).
/// </summary>
public static class StaleCaptureFix
{
    /// <summary>Probe interval; a leaked capture is healed within a blink of the close.</summary>
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(100);

    private static DispatcherTimer? Timer;

    public static void Hook()
    {
        if (Timer is not null)
        {
            return;
        }

        Timer = new DispatcherTimer(DispatcherPriority.Input) { Interval = Interval };
        Timer.Tick += (_, _) => ReleaseIfStale();
        Timer.Start();
    }

    private static void ReleaseIfStale()
    {
        if (Mouse.Captured is not DependencyObject captured || !IsStale(captured))
        {
            return;
        }

        Mouse.Capture(null);
    }

    /// <summary>
    /// A capture is stale when the element holding it can no longer receive
    /// input - the only state in which keeping it can only ever swallow clicks.
    /// </summary>
    private static bool IsStale(DependencyObject captured) =>
        captured is ComboBox { IsDropDownOpen: false } ||
        PresentationSource.FromDependencyObject(captured) is null;

    /// <summary>
    /// True when the mouse capture belongs to an open pop-up (combo drop-down,
    /// menu): that capture is load-bearing - it is what closes the pop-up on an
    /// outside click - and must never be dropped behind the pop-up's back.
    /// </summary>
    internal static bool BelongsToOpenPopUp(IInputElement captured)
    {
        if (captured is not DependencyObject element)
        {
            return false;
        }

        for (var current = element; current is not null; current = ParentOf(current))
        {
            switch (current)
            {
                case ComboBox { IsDropDownOpen: true }:
                case ContextMenu { IsOpen: true }:
                case MenuItem { IsSubmenuOpen: true }:
                case Popup { IsOpen: true }:
                    return true;
            }
        }

        return false;
    }

    /// <summary>The same parent walk TouchScroll and PressScale use.</summary>
    private static DependencyObject? ParentOf(DependencyObject obj) =>
        obj is Visual or System.Windows.Media.Media3D.Visual3D
            ? VisualTreeHelper.GetParent(obj)
            : obj is FrameworkContentElement content ? content.Parent : LogicalTreeHelper.GetParent(obj);
}
