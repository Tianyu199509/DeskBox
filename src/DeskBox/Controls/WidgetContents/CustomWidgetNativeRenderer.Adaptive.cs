using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DeskBox.Controls.WidgetContents;

public sealed partial class CustomWidgetNativeRenderer
{
    // Preserve native controls, focus, bindings and star weights on either side of the breakpoint.
    private static FrameworkElement ResponsiveFlexStack(FrameworkElement content, Grid grid, double below, double spacing)
    {
        GridLength[] tracks = grid.ColumnDefinitions.Select(c => c.Width).ToArray();
        return new CustomWidgetBreakpointPanel(content, below, compact =>
        {
            grid.ColumnDefinitions.Clear();
            grid.RowDefinitions.Clear();
            grid.ColumnSpacing = compact ? 0 : spacing;
            grid.RowSpacing = compact ? spacing : 0;
            for (int i = 0; i < tracks.Length; i++)
            {
                if (compact) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                else grid.ColumnDefinitions.Add(new ColumnDefinition { Width = tracks[i] });
            }
            for (int i = 0; i < grid.Children.Count; i++)
            {
                if (grid.Children[i] is not FrameworkElement child) continue;
                Grid.SetRow(child, compact ? i : 0);
                Grid.SetColumn(child, compact ? 0 : i);
            }
        });
    }
}

/// <summary>
/// Use the parent's measure constraint. A horizontal child can already be wider than
/// its viewport, so its own ActualWidth/SizeChanged cannot identify the breakpoint.
/// </summary>
internal sealed partial class CustomWidgetBreakpointPanel : Panel
{
    private readonly double _threshold;
    private readonly Action<bool> _change;
    private bool _narrow;

    internal CustomWidgetBreakpointPanel(FrameworkElement child, double threshold, Action<bool> change)
    {
        _threshold = threshold;
        _change = change;
        Children.Add(child);
    }

    protected override Windows.Foundation.Size MeasureOverride(Windows.Foundation.Size availableSize)
    {
        if (Children.Count == 0) return default;
        bool narrow = availableSize.Width < _threshold;
        if (_narrow != narrow)
        {
            _narrow = narrow;
            _change(narrow);
        }
        Children[0].Measure(availableSize);
        return Children[0].DesiredSize;
    }

    protected override Windows.Foundation.Size ArrangeOverride(Windows.Foundation.Size finalSize)
    {
        if (Children.Count > 0) Children[0].Arrange(new Windows.Foundation.Rect(0, 0, finalSize.Width, finalSize.Height));
        return finalSize;
    }
}
