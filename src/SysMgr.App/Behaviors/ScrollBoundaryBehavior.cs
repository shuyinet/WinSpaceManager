using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace SysMgr.App.Behaviors;

/// <summary>Transfer wheel input to an ancestor when a nested scrolling region reaches its boundary.</summary>
public static class ScrollBoundaryBehavior
{
    public static readonly DependencyProperty TransferWheelAtBoundaryProperty = DependencyProperty.RegisterAttached(
        "TransferWheelAtBoundary", typeof(bool), typeof(ScrollBoundaryBehavior), new PropertyMetadata(false, OnChanged));

    public static bool GetTransferWheelAtBoundary(DependencyObject element) => (bool)element.GetValue(TransferWheelAtBoundaryProperty);
    public static void SetTransferWheelAtBoundary(DependencyObject element, bool value) => element.SetValue(TransferWheelAtBoundaryProperty, value);

    private static void OnChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        if (sender is not FrameworkElement element) return;
        element.PreviewMouseWheel -= OnPreviewMouseWheel;
        if ((bool)args.NewValue) element.PreviewMouseWheel += OnPreviewMouseWheel;
    }

    private static void OnPreviewMouseWheel(object sender, MouseWheelEventArgs args)
    {
        if (args.Handled || args.Delta == 0 || sender is not FrameworkElement element) return;
        var inner = FindScrollViewer(element);
        if (inner is null || CanMove(inner, args.Delta)) return;
        for (var parent = VisualTreeHelper.GetParent(element); parent is not null; parent = VisualTreeHelper.GetParent(parent))
        {
            if (parent is not ScrollViewer outer || !CanMove(outer, args.Delta)) continue;
            args.Handled = true;
            outer.RaiseEvent(new MouseWheelEventArgs(args.MouseDevice, args.Timestamp, args.Delta)
            { RoutedEvent = Mouse.MouseWheelEvent, Source = outer });
            return;
        }
    }

    private static bool CanMove(ScrollViewer viewer, int delta) => delta > 0
        ? viewer.VerticalOffset > 0 : viewer.VerticalOffset < viewer.ScrollableHeight;

    private static ScrollViewer? FindScrollViewer(DependencyObject element)
    {
        if (element is ScrollViewer viewer) return viewer;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(element); i++)
            if (FindScrollViewer(VisualTreeHelper.GetChild(element, i)) is { } child) return child;
        return null;
    }
}
