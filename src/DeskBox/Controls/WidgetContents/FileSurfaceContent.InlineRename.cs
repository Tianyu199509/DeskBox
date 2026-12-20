using DeskBox.Models;
using DeskBox.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace DeskBox.Controls.WidgetContents;

public sealed partial class FileSurfaceContent
{
    // Automatic stacks in popover mode never put members in RenderedItems.
    // Reveal the owning tile and edit inside its actual ItemsControl instead.
    private async Task<bool> TryRenamePopoverMemberAsync(WidgetItem item)
    {
        if (!ViewModel.FileStacksEnabled || !ViewModel.UsesStackPopover) return false;
        var stack = ViewModel.VisibleItems.OfType<WidgetStackItem>()
            .FirstOrDefault(candidate => RenameTargetPolicy.ResolveCurrent(candidate.Members, item.Path) is not null);
        if (stack is null) return false;

        string key = stack.StackKey;
        if (_stackPopoverPopupOpen && string.Equals(_stackPopoverKey, key, StringComparison.Ordinal))
            ReconcileStackPopover();
        else
        {
            await FindOrRealizeStackRenameTargetAsync(key);
            if (_isDisposed || ViewModel.FindStackByKey(key) is not { } current ||
                RenameTargetPolicy.ResolveCurrent(current.Members, item.Path) is null)
                return false;
            if (_stackPopoverPopupOpen || _stackPopoverPopupClosing)
            {
                CloseStackPopover();
                QueueStackPopoverShow(key);
            }
            else ShowStackPopover(current);
        }

        for (int pass = 0; pass < 24 && !_isDisposed; pass++)
        {
            if (_stackPopoverPopupOpen && string.Equals(_stackPopoverKey, key, StringComparison.Ordinal) &&
                FindDisplayedItem(item) is { } member && IsItemInStackPopover(member))
            {
                await StartStackPopoverItemRenameAsync(member);
                return true;
            }
            await Task.Delay(16);
        }
        return false;
    }

    // Both hosts use the same TextBox style. Measure before hiding the source
    // label, using the final editor width rather than the label's MaxWidth.
    private static void PositionRenameEditor(TextBox editor, FrameworkElement target,
        FrameworkElement host, bool listMode)
    {
        Point point = target.TransformToVisual(host).TransformPoint(default);
        Thickness inset = host is Grid grid ? grid.Padding : default;
        double hostWidth = Math.Max(1, host.ActualWidth - inset.Left - inset.Right);
        double hostHeight = Math.Max(1, host.ActualHeight - inset.Top - inset.Bottom);
        double left = point.X - inset.Left;
        double top = point.Y - inset.Top;
        var label = new TextBlock { Text = editor.Text, FontSize = editor.FontSize, FontFamily = editor.FontFamily };
        label.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double chrome = editor.Padding.Left + editor.Padding.Right +
            editor.BorderThickness.Left + editor.BorderThickness.Right + 6; // caret and rounding
        var layout = RenameEditorLayout.Place(hostWidth, left, target.ActualWidth,
            label.DesiredSize.Width, chrome, editor.MaxWidth, listMode);
        editor.TextWrapping = listMode ? TextWrapping.NoWrap : TextWrapping.Wrap;
        editor.VerticalContentAlignment = listMode ? VerticalAlignment.Center : VerticalAlignment.Top;
        if (!listMode)
        {
            label.TextWrapping = TextWrapping.Wrap;
            label.Measure(new Size(Math.Max(1, layout.Width - chrome), double.PositiveInfinity));
        }
        double height = Math.Min(hostHeight, Math.Max(24, Math.Ceiling(label.DesiredSize.Height) + 6));
        editor.Width = layout.Width;
        editor.Height = height;
        editor.Margin = new Thickness(layout.Left, Math.Clamp(top - 1, 0, hostHeight - height), 0, 0);
    }
}

internal static class RenameTargetPolicy
{
    internal static WidgetItem? ResolveCurrent(IEnumerable<WidgetItem> items, string path) =>
        items.FirstOrDefault(candidate => candidate is not WidgetStackItem &&
            string.Equals(candidate.Path, path, StringComparison.OrdinalIgnoreCase));
}

internal readonly record struct RenameEditorLayout(double Left, double Width)
{
    internal static RenameEditorLayout Place(double hostWidth, double left, double labelWidth,
        double measuredWidth, double chrome, double maxWidth, bool listMode)
    {
        double widthLimit = Math.Max(1, Math.Min(hostWidth, maxWidth));
        double desired = listMode
            ? Math.Max(80, hostWidth - left + 3)
            : Math.Max(60, Math.Ceiling(Math.Max(measuredWidth, labelWidth) + chrome));
        double width = Math.Min(desired, widthLimit);
        double start = listMode ? left - 3 : left + (labelWidth - width) / 2;
        return new(Math.Clamp(start, 0, Math.Max(0, hostWidth - width)), width);
    }
}
