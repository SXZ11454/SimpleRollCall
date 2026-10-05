using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace SimpleRollCall
{
    /// <summary>
    /// Drop-down entrance animation for combo box items: every item slides down
    /// (-12 to 0) and fades in over 150 ms (ease out) whenever it is loaded,
    /// which happens every time the drop-down opens because the popup content
    /// leaves the visual tree when it closes. Set
    /// <c>local:DropInAnimation.Enabled="True"</c> on the item style (see the
    /// ComboBoxItem style in SquareCorners.xaml).
    ///
    /// The animation targets this template's root border through a direct object
    /// reference on purpose. A Storyboard.TargetName inside the template could
    /// not be used: name resolution goes through FrameworkTemplate's own name
    /// scope, which is not populated for the names of this dictionary's template
    /// content, so the first drop-down open threw "Cannot find the name
    /// 'LayoutRoot' in the name scope of ControlTemplate" and killed the app.
    /// Storyboard.SetTarget bypasses name resolution entirely.
    ///
    /// The template keeps an identity TranslateTransform (Y = 0) so the property
    /// path always has a real transform to write to; if the animation ever fails,
    /// the item simply stays at its normal position instead of being stuck
    /// off-screen or invisible.
    /// </summary>
    public static class DropInAnimation
    {
        public static readonly DependencyProperty EnabledProperty =
            DependencyProperty.RegisterAttached(
                "Enabled",
                typeof(bool),
                typeof(DropInAnimation),
                new PropertyMetadata(false, OnEnabledChanged));

        public static bool GetEnabled(DependencyObject obj) => (bool)obj.GetValue(EnabledProperty);

        public static void SetEnabled(DependencyObject obj, bool value) => obj.SetValue(EnabledProperty, value);

        private static void OnEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is not ComboBoxItem item)
            {
                return;
            }

            if ((bool)e.NewValue)
            {
                item.Loaded += OnLoaded;
            }
            else
            {
                item.Loaded -= OnLoaded;
            }
        }

        private static void OnLoaded(object sender, RoutedEventArgs e)
        {
            // Template root of the ComboBoxItem style: the Border named LayoutRoot.
            if (sender is not ComboBoxItem item
                || VisualTreeHelper.GetChildrenCount(item) == 0
                || VisualTreeHelper.GetChild(item, 0) is not Border root
                || root.RenderTransform is not TranslateTransform slide)
            {
                return;
            }

            try
            {
                DoubleAnimation slideY = new()
                {
                    From = -12,
                    To = 0,
                    Duration = TimeSpan.FromMilliseconds(150),
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                };
                Storyboard.SetTarget(slideY, root);
                Storyboard.SetTargetProperty(slideY, new PropertyPath("(UIElement.RenderTransform).(TranslateTransform.Y)"));

                DoubleAnimation fade = new()
                {
                    From = 0,
                    To = 1,
                    Duration = TimeSpan.FromMilliseconds(150),
                };
                Storyboard.SetTarget(fade, root);
                Storyboard.SetTargetProperty(fade, new PropertyPath(UIElement.OpacityProperty));

                Storyboard storyboard = new();
                storyboard.Children.Add(slideY);
                storyboard.Children.Add(fade);
                storyboard.Begin();
            }
            catch (Exception)
            {
                // Animation failed for any reason: keep the item usable.
                slide.Y = 0;
                root.Opacity = 1;
            }
        }
    }
}
