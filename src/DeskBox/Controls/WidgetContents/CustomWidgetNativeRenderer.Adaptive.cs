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
    private readonly StackPanel? _naturalRow;
    private readonly double _horizontalSpacing;
    private bool _narrow;

    internal CustomWidgetBreakpointPanel(FrameworkElement child, double threshold, Action<bool> change, StackPanel? naturalRow = null)
    {
        _threshold = threshold;
        _naturalRow = naturalRow;
        _horizontalSpacing = naturalRow?.Spacing ?? 0;
        _change = change;
        Children.Add(child);
    }

    protected override Windows.Foundation.Size MeasureOverride(Windows.Foundation.Size availableSize)
    {
        if (Children.Count == 0) return default;
        bool narrow = availableSize.Width < _threshold;
        // Natural-width controls can outgrow a declared breakpoint when their labels
        // change or are translated. Measure the same instances without changing orientation.
        if (!narrow && _naturalRow is { } row && double.IsFinite(availableSize.Width))
        {
            double required = row.Padding.Left + row.Padding.Right;
            int count = 0;
            foreach (var control in row.Children)
            {
                if (control.Visibility == Visibility.Collapsed) continue;
                control.Measure(new Windows.Foundation.Size(double.PositiveInfinity, availableSize.Height));
                required += control.DesiredSize.Width + (count++ == 0 ? 0 : _horizontalSpacing);
                if (required > availableSize.Width + .5)
                {
                    narrow = true;
                    break;
                }
            }
        }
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
