using DeskBox.Models;
using DeskBox.Services;
using DeskBox.Views;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace DeskBox.Controls.WidgetContents;

internal static class WidgetPopoverLayout
{
    // v1 widths describe the content. Preserve the previous host allowance in the outside width.
    internal static (double Minimum, double Preferred) WidthRange(CustomWidgetNodeSpec spec)
    {
        double desired = spec.Width is > 0 ? spec.Width.Value + 28 : 332;
        double min = Math.Clamp(spec.MinWidth ?? Math.Min(desired, 240), 180, 560);
        double max = Math.Clamp(spec.MaxWidth ?? 640, min, 640);
        return (min, Math.Clamp(desired, min, max));
    }

    internal static double Snap(double input, double min, double max, double step, double previous) =>
        double.IsFinite(input)
            ? Math.Clamp(min + Math.Round((input - min) / step, MidpointRounding.AwayFromZero) * step, min, max)
            : previous;

    internal static bool PlainColumn(CustomWidgetNodeSpec root) =>
        root.Type.Equals("Stack", StringComparison.OrdinalIgnoreCase) &&
        root.Orientation.Equals("vertical", StringComparison.OrdinalIgnoreCase) &&
        root.Width is null && root.Height is null && root.MinHeight is null && root.MaxHeight is null &&
        root.MinWidth is null && root.MaxWidth is null &&
        string.IsNullOrWhiteSpace(root.When) && string.IsNullOrWhiteSpace(root.EnabledWhen) &&
        string.IsNullOrWhiteSpace(root.Background) && string.IsNullOrWhiteSpace(root.BorderWidth) &&
        string.IsNullOrWhiteSpace(root.BorderColor) && string.IsNullOrWhiteSpace(root.Margin) &&
        root.LinearGradient is null && root.RadialGradient is null && root.OnClick.Count == 0 &&
        string.IsNullOrWhiteSpace(root.Popover) && root.ContextMenu.Count == 0;

    internal static bool IsAction(CustomWidgetNodeSpec node) =>
        node.Type.Equals("Button", StringComparison.OrdinalIgnoreCase) &&
        string.IsNullOrEmpty(node.When) && node.OnClick.Count != 0 &&
        (CustomWidgetNodeSpec.ExpandActionList(node.OnClick).Any(action => action.Type.Equals("popover.close", StringComparison.OrdinalIgnoreCase)) ||
         node.Variant.Equals("accent", StringComparison.OrdinalIgnoreCase));

    internal static bool IsFooter(CustomWidgetNodeSpec last) =>
        IsAction(last) || (PlainButtonRow(last) && last.Children.Any(IsAction));

    private static bool PlainButtonRow(CustomWidgetNodeSpec node) =>
        node.Type.Equals("Stack", StringComparison.OrdinalIgnoreCase) &&
        node.Orientation is "horizontal" or "row" && string.IsNullOrEmpty(node.When) &&
        node.Children.Count is 1 or 2 && node.Children.All(item => item.Type.Equals("Button", StringComparison.OrdinalIgnoreCase));
}

public sealed partial class CustomWidgetNativeRenderer
{
    private int _popoverDepth;

    private FrameworkElement BuildPopoverSurface(CustomWidgetNodeSpec spec, CustomWidgetEvaluationContext ctx,
        DependencyObject? anchor, Action close)
    {
        _popoverDepth++;
        try
        {
            var single = spec.Children.Count == 1 ? spec.Children[0] : null;
            var column = single is not null && WidgetPopoverLayout.PlainColumn(single) ? single : null;
            bool compact = column is not null && column.Children.Count > 0 &&
                column.Children.All(child => child.Type is "Button" or "Divider");
            // Move the padding of a plain root to the frame, never edit the source manifest.
            var padding = spec.Padding ?? column?.Padding;
            var panel = new Grid
            {
                Padding = string.IsNullOrWhiteSpace(padding) ? new Thickness(compact ? 6 : 16) : ParseThickness(padding),
                MaxWidth = WidgetPopoverLayout.WidthRange(spec).Preferred,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Top,
                CornerRadius = new CornerRadius(Math.Clamp(spec.CornerRadius ?? 8, 0, 64)),
                TabFocusNavigation = KeyboardNavigationMode.Cycle
            };
            panel.PreviewKeyDown += (_, args) =>
            {
                if (args.Handled || args.Key != Windows.System.VirtualKey.Escape ||
                    DeskBox.Helpers.ImeCompositionGuard.IsImeCompositionKeyEvent(args) ||
                    panel.XamlRoot is not { } root ||
                    Microsoft.UI.Xaml.Media.VisualTreeHelper.GetOpenPopupsForXamlRoot(root).Count != 0) return;
                args.Handled = true;
                close();
            };
            if (spec.MaxHeight is > 0) panel.MaxHeight = spec.MaxHeight.Value;
            if (spec.MinHeight is > 0) panel.MinHeight = Math.Min(spec.MinHeight.Value, panel.MaxHeight);
            if (spec.Height is > 0) panel.Height = spec.Height.Value;
            double gap = spec.HasExplicitSpacing ? Math.Max(0, spec.Spacing) : 12;
            panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            panel.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            string title = CustomWidgetExpressionEvaluator.Interpolate(spec.Title, ctx).Trim();
            string subtitle = CustomWidgetExpressionEvaluator.Interpolate(spec.Subtitle, ctx).Trim();
            if (title.Length > 0 || subtitle.Length > 0 || ActivePopoverPreviewId is not null)
            {
                var header = new Grid { ColumnSpacing = 8, Margin = new Thickness(0, 0, 0, gap) };
                header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var labels = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
                var heading = new TextBlock
                {
                    Text = title, FontSize = 16, FontWeight = FontWeights.SemiBold,
                    TextWrapping = TextWrapping.Wrap, MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis
                };
                if (title.Length > 0)
                {
                    ToolTipService.SetToolTip(heading, title);
                    labels.Children.Add(heading);
                }
                var note = new TextBlock
                {
                    Text = subtitle, TextWrapping = TextWrapping.Wrap, MaxLines = 2,
                    TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 12,
                    Foreground = ResolveForegroundBrush("secondary")
                };
                if (subtitle.Length > 0) labels.Children.Add(note);
                if (ContainsDynamicToken(spec.Title) || ContainsDynamicToken(spec.Subtitle))
                    RegisterRetainedPatcher(live =>
                    {
                        heading.Text = CustomWidgetExpressionEvaluator.Interpolate(spec.Title, live);
                        ToolTipService.SetToolTip(heading, heading.Text);
                        note.Text = CustomWidgetExpressionEvaluator.Interpolate(spec.Subtitle, live);
                    });
                header.Children.Add(labels);
                var dismiss = WidgetEditorPopoverWindow.CreateHeaderCloseButton(Tr("Common.Close", ctx.CultureName), close, anchor);
                Grid.SetColumn(dismiss, 1);
                header.Children.Add(dismiss);
                panel.Children.Add(header);
            }

            var body = new StackPanel { Spacing = gap };
            if (column is not null)
            {
                var fields = column.Children;
                if (!compact && fields.Count > 1 && WidgetPopoverLayout.IsFooter(fields[^1]))
                {
                    var footer = fields[^1];
                    fields = fields.Take(fields.Count - 1).ToArray();
                    if (footer.Type == "Button" && !footer.HasExplicitVariant && footer.OnClick.Count > 1)
                        footer = footer with { Variant = "accent" };
                    var bar = new Grid { Margin = new Thickness(0, gap, 0, 0) };
                    bar.Children.Add(BuildNode(footer, ctx));
                    Grid.SetRow(bar, 2);
                    panel.Children.Add(bar);
                }
                body.Children.Add(BuildNode(column with
                {
                    Padding = null, Children = fields,
                    Spacing = column.HasExplicitSpacing ? column.Spacing : compact ? 4 : 12,
                    HasExplicitSpacing = true
                }, ctx));
            }
            else
            {
                foreach (var child in spec.Children) body.Children.Add(BuildNode(child, ctx));
            }
            var scroll = new ScrollViewer
            {
                HorizontalScrollMode = ScrollMode.Disabled,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Content = body
            };
            Grid.SetRow(scroll, 1);
            panel.Children.Add(scroll);
            return ApplyContainerVisualOverrides(panel, spec, ctx);
        }
        finally { _popoverDepth--; }
    }
}
