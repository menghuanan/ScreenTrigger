using Microsoft.UI.Content;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Foundation;

namespace ScreenTrigger.User;

// Keep the native ComboBox, including its editable mode, keyboard handling and UIA peer.
public sealed class ComboBoxDropDown : DependencyObject
{
    public static readonly DependencyProperty EnabledProperty = DependencyProperty.RegisterAttached(
        "Enabled", typeof(bool), typeof(ComboBoxDropDown), new PropertyMetadata(false, EnabledChanged));

    public static bool GetEnabled(DependencyObject target) => (bool)target.GetValue(EnabledProperty);
    public static void SetEnabled(DependencyObject target, bool value) => target.SetValue(EnabledProperty, value);

    private static void EnabledChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        if (sender is not ComboBox box) return;
        if ((bool)args.NewValue) box.DropDownOpened += Opened;
        else box.DropDownOpened -= Opened;
    }

    private static void Opened(object? sender, object args)
    {
        if (sender is not ComboBox box) return;

        // WinUI clears the selection presenter before measuring the open control.
        // Keep auto-sized fields from shrinking without freezing responsive grid columns.
        if (box.HorizontalAlignment != HorizontalAlignment.Stretch && double.IsNaN(box.Width))
            box.MinWidth = Math.Max(box.MinWidth, box.ActualWidth);
        if (VisualTreeHelper.GetChildrenCount(box) == 0 ||
            VisualTreeHelper.GetChild(box, 0) is not FrameworkElement root ||
            root.FindName("Popup") is not Popup popup) return;
        if (!box.IsEditable && root.FindName("ContentPresenter") is ContentPresenter presenter)
        {
            var content = box.SelectedItem is ComboBoxItem item ? item.Content : box.SelectedItem;
            if (content is not null and not UIElement) presenter.Content = content;
        }

        ConfigureAnimation(root);
        const double gap = 4;
        double offset = box.ActualHeight + gap;
        double originalHeight = box.MaxDropDownHeight;
        double available = Math.Max(36, SpaceBelow(box, popup) - gap - 12);
        box.MaxDropDownHeight = Math.Min(originalHeight, available);
        // WinUI rounds the popup to item boundaries. Keep the scroll viewport on screen.
        var scroll = root.FindName("ScrollViewer") as ScrollViewer;
        if (scroll != null) scroll.MaxHeight = box.MaxDropDownHeight;

        // Native layout re-centers the popup again when item containers are realized.
        void Align(DependencyObject _, DependencyProperty __)
        {
            if (Math.Abs(popup.VerticalOffset - offset) > 0.01) popup.VerticalOffset = offset;
        }
        long token = popup.RegisterPropertyChangedCallback(Popup.VerticalOffsetProperty, Align);
        popup.VerticalOffset = offset;
        box.DropDownClosed += Closed;
        box.Unloaded += Closed;

        void Closed(object? sender, object args)
        {
            box.DropDownClosed -= Closed;
            box.Unloaded -= Closed;
            popup.UnregisterPropertyChangedCallback(Popup.VerticalOffsetProperty, token);
            scroll?.ClearValue(FrameworkElement.MaxHeightProperty);
            box.MaxDropDownHeight = originalHeight;
        }
    }

    private static double SpaceBelow(ComboBox box, Popup popup)
    {
        var root = box.XamlRoot;
        var bottom = box.TransformToVisual(root.Content).TransformPoint(new Point(0, box.ActualHeight));
        if (popup.IsConstrainedToRootBounds) return root.Size.Height - bottom.Y;

        var converter = ContentCoordinateConverter.CreateForWindowId(root.ContentIslandEnvironment.AppWindowId);
        var screen = converter.ConvertLocalToScreen(bottom);
        var workArea = DisplayArea.GetFromPoint(screen, DisplayAreaFallback.Nearest).WorkArea;
        return (workArea.Y + workArea.Height - screen.Y) / root.RasterizationScale;
    }

    private static void ConfigureAnimation(FrameworkElement root)
    {
        // Preserve the storyboards: ComboBox waits for the Closed storyboard to finish.
        var states = VisualStateManager.GetVisualStateGroups(root).FirstOrDefault(g => g.Name == "DropDownStates");
        if (states == null || root.FindName("PopupBorder") is not Border border) return;
        foreach (var state in states.States)
        {
            var animations = state.Storyboard?.Children;
            if (animations?.Count != 1 || animations[0] is not (SplitOpenThemeAnimation or SplitCloseThemeAnimation)) continue;
            bool opening = state.Name == "Opened";
            animations.Clear();
            animations.Add(Animate(border, "Opacity", opening ? 0 : 1, opening ? 1 : 0, opening ? 120 : 80));
            if (opening)
            {
                var slide = new TranslateTransform();
                border.RenderTransform = slide;
                animations.Add(Animate(slide, "Y", -4, 0, 140));
            }
        }
    }

    private static DoubleAnimation Animate(DependencyObject target, string property, double from, double to, int ms)
    {
        var animation = new DoubleAnimation
        {
            From = from, To = to, Duration = TimeSpan.FromMilliseconds(ms),
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
        };
        Storyboard.SetTarget(animation, target);
        Storyboard.SetTargetProperty(animation, property);
        return animation;
    }
}
