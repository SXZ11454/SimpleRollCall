using System.Windows;
using ModernWpf;

namespace SimpleRollCall;

/// <summary>
/// Square corners for the theme radii ModernWpf hands out to elements itself.
///
/// SquareCorners.xaml already replaces every radius key at application level, but a
/// few templates carry their own resource dictionary with theme dictionaries and
/// resolve those keys *inside the element* - the NumberBox spin popup is one (its
/// root Grid declares <c>ui:ThemeManager.HasThemeResources="True"</c>). Those element
/// dictionaries are filled from the ModernWpf theme resources and keep the stock 4 / 2
/// radii, which is why the floating up/down box of the number input was still round.
///
/// Two hooks close that gap:
/// - every framework element that comes alive with such a dictionary is patched right
///   away (the values are looked up through the dictionary at run time, so a later
///   change is picked up by whatever is already on screen),
/// - the known elements are patched again whenever the application theme changes,
///   because the switch copies fresh radii into the dictionaries that already exist.
/// </summary>
internal static class ThemeRadiusFix
{
    /// <summary>The keys SquareCorners.xaml defines as 0 - everything else is left alone
    /// (SliderThumbCornerRadius, for example, keeps the round slider knob).</summary>
    private static readonly string[] RadiusKeys =
    {
        "ControlCornerRadius",
        "OverlayCornerRadius",
        "PopupCornerRadius",
        "GridViewItemCornerRadius",
        "SliderTrackCornerRadius"
    };

    private static readonly CornerRadius Zero = new(0, 0, 0, 0);

    /// <summary>Elements carrying a patched dictionary (weak: the settings page is rebuilt
    /// on every language switch and the old instances must not be kept alive).</summary>
    private static readonly List<WeakReference<FrameworkElement>> Patched = new();

    private static bool _hooked;

    /// <summary>Installs the element hook. Called once, before the first window is shown.</summary>
    internal static void Hook()
    {
        if (_hooked)
        {
            return;
        }

        _hooked = true;
        EventManager.RegisterClassHandler(
            typeof(FrameworkElement),
            FrameworkElement.LoadedEvent,
            new RoutedEventHandler(OnElementLoaded));
        Apply();
    }

    /// <summary>
    /// Patches the application resources and every element that was patched before -
    /// run after a theme switch, which refills those dictionaries with fresh values.
    /// </summary>
    internal static void Apply()
    {
        if (Application.Current is null)
        {
            return;
        }

        Patch(Application.Current.Resources);

        for (int i = Patched.Count - 1; i >= 0; i--)
        {
            if (!Patched[i].TryGetTarget(out var element))
            {
                Patched.RemoveAt(i); // collected: drop the reference
            }
            else if (element.Resources is { } dictionary)
            {
                Patch(dictionary);
            }
        }
    }

    private static void OnElementLoaded(object sender, RoutedEventArgs e)
    {
        // Only the elements ModernWpf hands theme resources to can carry the stock
        // radii: they are the ones flagged with ThemeManager.HasThemeResources (the
        // root Grid of the number box spin popup is one) plus the popup roots. Every
        // other element resolves the keys from the application resources, which are
        // square already - and reading Resources on it would build an empty dictionary
        // that was never there.
        if (e.OriginalSource is not FrameworkElement element)
        {
            return;
        }

        if (!ThemeManager.GetHasThemeResources(element) && !IsPopupRoot(element))
        {
            return;
        }

        // Remember the element when it carries radius keys at all - even if they are
        // square right now, because a theme switch may refill them later.
        if (element.Resources is { } dictionary && Patch(dictionary))
        {
            if (Patched.Count >= 256)
            {
                // rare (only ModernWpf templates declaring their own theme resources):
                // forget the entries that are gone before adding another one
                for (int i = Patched.Count - 1; i >= 0; i--)
                    if (!Patched[i].TryGetTarget(out _))
                        Patched.RemoveAt(i);
            }

            Patched.Add(new WeakReference<FrameworkElement>(element));
        }
    }

    /// <summary>The popup root (it may carry the theme resources of the popup as well;
    /// the WPF class itself is not public, so it is recognized by name).</summary>
    private static bool IsPopupRoot(DependencyObject element) => element.GetType().Name == "PopupRoot";

    /// <summary>
    /// Sets every non-zero corner radius of one dictionary (and its parts) to 0.
    /// Returns true when the dictionary holds radius keys, whatever their value is.
    /// </summary>
    private static bool Patch(ResourceDictionary dictionary)
    {
        var hasRadiusKeys = false;

        foreach (var key in RadiusKeys)
        {
            if (dictionary.Contains(key))
            {
                hasRadiusKeys = true;
                if (dictionary[key] is CornerRadius radius && radius != Zero)
                {
                    dictionary[key] = Zero;
                }
            }
        }

        foreach (var merged in dictionary.MergedDictionaries)
        {
            hasRadiusKeys |= Patch(merged);
        }

        // The theme dictionaries of ModernWpf's ResourceDictionaryEx are not part of
        // MergedDictionaries - they are the Light / Dark / HighContrast variants that
        // ThemeManager swaps while the app runs.
        if (dictionary is ResourceDictionaryEx themed)
        {
            foreach (var pair in themed.ThemeDictionaries)
            {
                hasRadiusKeys |= Patch(pair.Value);
            }
        }

        return hasRadiusKeys;
    }
}
