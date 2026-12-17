using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Windows.UI;

namespace DeskBox.Controls.WidgetContents;

public sealed partial class CustomWidgetNativeRenderer
{
    private FrameworkElement BuildStandaloneIcon(CustomWidgetNodeSpec spec, CustomWidgetEvaluationContext context)
    {
        var host = new Border();
        (string Icon, string Color, string TextColor, string Title, double Size, bool Dark)? previous = null;
        void Draw(CustomWidgetEvaluationContext current)
        {
            string glyph = ResolveNormalizedIcon(spec.Icon ?? spec.Text ?? spec.Value, current) ?? "";
            string ink = CustomWidgetExpressionEvaluator.Interpolate(spec.Color, current);
            double size = TryResolveExplicitFontSize(spec, current, out var requested)
                ? requested : Design.IconSize(18);
            string title = CustomWidgetExpressionEvaluator.Interpolate(spec.Title ?? spec.Icon ?? glyph, current);
            var signature = (glyph, ink, CustomWidgetExpressionEvaluator.Interpolate(spec.TextColor, current), title, size, IsDark);
            if (previous == signature) return;
            previous = signature;
            var foreground = !WindowsCompatibilityService.IsHighContrast &&
                TryResolveExplicitTextBrush(spec, current, out var explicitBrush) && explicitBrush is not null
                    ? explicitBrush : ResolveForegroundBrush(ink);
            host.Child = glyph.Length == 0 ? null : CreateInlineIconElement(glyph, size, foreground);
            AutomationProperties.SetName(host, title);
        }
        Draw(context);
        RegisterRetainedPatcher(Draw);
        return host;
    }

    private FrameworkElement BuildCaption(CustomWidgetNodeSpec spec, CustomWidgetEvaluationContext context)
    {
        // A legible, local surface is necessary when the layer underneath supplies its own
        // pixels. Keep the foreground in the same theme as the surface, including live updates.
        FrameworkElement content = spec.Children.Count == 0
            ? BuildText(spec, context)
            : BuildStack(spec with { Type = "Stack", Padding = "none", Background = null }, context, false);
        var surface = new Border
        {
            Child = content,
            Padding = string.IsNullOrWhiteSpace(spec.Padding) ? new Thickness(10, 7, 10, 7) : ParseThickness(spec.Padding),
            CornerRadius = CornerMedium,
            VerticalAlignment = VerticalAlignment.Bottom,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        void Refresh()
        {
            surface.Background = WindowsCompatibilityService.IsHighContrast
                ? GetBrush("SystemColorWindowColorBrush", IsDark ? Microsoft.UI.Colors.Black : Microsoft.UI.Colors.White)
                : GetOrCreateSolidBrush(IsDark ? Color.FromArgb(235, 23, 25, 29) : Color.FromArgb(240, 250, 251, 253));
        }
        Refresh();
        RegisterRetainedPatcher(_ => Refresh());
        return surface;
    }

    private FrameworkElement BuildItemsWrap(CustomWidgetNodeSpec spec, CustomWidgetEvaluationContext context)
    {
        var flow = new CustomWidgetWrapPanel
        {
            HorizontalSpacing = Math.Max(0, ResolveEffectiveSpacing(spec, true)),
            VerticalSpacing = Math.Max(0, ResolveEffectiveSpacing(spec, false)),
            ChildrenTransitions = CreateRepositionTransitions()
        };
        if (string.IsNullOrWhiteSpace(spec.Items) && string.IsNullOrWhiteSpace(spec.Collection))
            return BuildWrap(spec, context);
        return BuildRetainedCollectionView(spec, context, flow,
            wrapInScrollViewer: spec.Height.HasValue || spec.MaxHeight.HasValue,
            defaultEmptySpec: new CustomWidgetEmptyStateSpec("\uF0E2",
                Tr("CustomWidget.Renderer.EmptyList", context.CultureName), string.Empty),
            itemBuilder: (item, name) => spec.ItemTemplate is not null
                ? BuildNode(spec.ItemTemplate, item) : BuildListItemCard(spec, item, name));
    }
}
