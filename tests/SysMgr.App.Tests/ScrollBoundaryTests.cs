using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using SysMgr.App.Behaviors;
using Xunit;

namespace SysMgr.App.Tests;

public sealed class ScrollBoundaryTests
{
    [Theory]
    [InlineData(120)]
    [InlineData(-120)]
    public Task DataGridTemplateTransfersBoundaryWheelWithoutChangingSelectedRow(int delta) => OnStaAsync(() =>
    {
        var grid = new DataGrid
        {
            Height = 100, RowHeight = 20, AutoGenerateColumns = false, CanUserAddRows = false,
            ItemsSource = Enumerable.Range(0, 100).ToArray(), SelectedIndex = 3
        };
        grid.Columns.Add(new DataGridTextColumn { Binding = new System.Windows.Data.Binding(".") });
        ScrollBoundaryBehavior.SetTransferWheelAtBoundary(grid, true);
        var content = new StackPanel();
        content.Children.Add(grid);
        content.Children.Add(new Border { Height = 1000 });
        var outer = new ScrollViewer { Width = 400, Height = 200, Content = content };
        outer.Measure(new Size(400, 200));
        outer.Arrange(new Rect(0, 0, 400, 200));
        outer.UpdateLayout();
        var inner = FindInner(grid) ?? throw new InvalidOperationException("DataGrid template has no scroll viewer");
        Assert.True(inner.ScrollableHeight > 0);
        inner.ScrollToVerticalOffset(delta > 0 ? 0 : inner.ScrollableHeight);
        outer.ScrollToVerticalOffset(200);
        outer.UpdateLayout();
        var before = outer.VerticalOffset;
        Assert.True(Wheel(grid, delta).Handled);
        outer.UpdateLayout();
        Assert.True(delta > 0 ? outer.VerticalOffset < before : outer.VerticalOffset > before);
        Assert.Equal(3, grid.SelectedIndex);
        Assert.Equal(100, grid.Items.Count);
    });

    [Theory]
    [InlineData(120)]
    [InlineData(-120)]
    public Task ListBoxTemplateTransfersBoundaryWheelWithoutChangingSelection(int delta) => OnStaAsync(() =>
    {
        var list = new ListBox { Height = 100, ItemsSource = Enumerable.Range(0, 100).ToArray(), SelectedIndex = 3 };
        ScrollBoundaryBehavior.SetTransferWheelAtBoundary(list, true);
        var content = new StackPanel();
        content.Children.Add(list);
        content.Children.Add(new Border { Height = 1000 });
        var outer = new ScrollViewer { Width = 400, Height = 200, Content = content };
        outer.Measure(new Size(400, 200));
        outer.Arrange(new Rect(0, 0, 400, 200));
        outer.UpdateLayout();
        var inner = FindInner(list) ?? throw new InvalidOperationException("List template has no scroll viewer");
        Assert.True(inner.ScrollableHeight > 0);
        inner.ScrollToVerticalOffset(delta > 0 ? 0 : inner.ScrollableHeight);
        outer.ScrollToVerticalOffset(200);
        outer.UpdateLayout();
        var before = outer.VerticalOffset;
        Assert.True(Wheel(list, delta).Handled);
        outer.UpdateLayout();
        Assert.True(delta > 0 ? outer.VerticalOffset < before : outer.VerticalOffset > before);
        Assert.Equal(3, list.SelectedIndex);
        Assert.Equal(100, list.Items.Count);
    });

    private static ScrollViewer? FindInner(DependencyObject parent)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is ScrollViewer viewer) return viewer;
            if (FindInner(child) is { } nested) return nested;
        }
        return null;
    }

    [Theory]
    [InlineData(120, false)]
    [InlineData(-120, false)]
    [InlineData(120, true)]
    [InlineData(-120, true)]
    public Task BoundaryWheelMovesOuterViewport(int delta, bool fits) => OnStaAsync(() =>
    {
        var (outer, inner) = CreateViewports(fits);
        ScrollBoundaryBehavior.SetTransferWheelAtBoundary(inner, true);
        inner.ScrollToVerticalOffset(delta > 0 ? 0 : inner.ScrollableHeight);
        outer.UpdateLayout();
        var before = outer.VerticalOffset;
        var input = Wheel(inner, delta);
        outer.UpdateLayout();
        Assert.True(input.Handled);
        Assert.True(delta > 0 ? outer.VerticalOffset < before : outer.VerticalOffset > before);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task MiddleWheelAndDisabledBehaviorLeaveOuterViewportAlone(bool disabled) => OnStaAsync(() =>
    {
        var (outer, inner) = CreateViewports(false);
        ScrollBoundaryBehavior.SetTransferWheelAtBoundary(inner, true);
        if (disabled) ScrollBoundaryBehavior.SetTransferWheelAtBoundary(inner, false);
        inner.ScrollToVerticalOffset(disabled ? 0 : 100);
        outer.UpdateLayout();
        var before = outer.VerticalOffset;
        var input = Wheel(inner, 120);
        outer.UpdateLayout();
        Assert.False(input.Handled);
        Assert.Equal(before, outer.VerticalOffset);
    });

    private static (ScrollViewer Outer, ScrollViewer Inner) CreateViewports(bool fits)
    {
        var inner = new ScrollViewer { Height = 100, Content = new Border { Height = fits ? 20 : 500 }, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var content = new StackPanel();
        content.Children.Add(inner);
        content.Children.Add(new Border { Height = 1000 });
        var outer = new ScrollViewer { Width = 400, Height = 200, Content = content };
        outer.Measure(new Size(400, 200));
        outer.Arrange(new Rect(0, 0, 400, 200));
        outer.UpdateLayout();
        outer.ScrollToVerticalOffset(200);
        outer.UpdateLayout();
        Assert.True(outer.ScrollableHeight > 0);
        Assert.Equal(!fits, inner.ScrollableHeight > 0);
        return (outer, inner);
    }

    private static MouseWheelEventArgs Wheel(UIElement target, int delta)
    {
        var input = new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, delta) { RoutedEvent = Mouse.PreviewMouseWheelEvent, Source = target };
        target.RaiseEvent(input);
        return input;
    }

    private static Task OnStaAsync(Action action)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { action(); completion.TrySetResult(); }
            catch (Exception error) { completion.TrySetException(error); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }
}
