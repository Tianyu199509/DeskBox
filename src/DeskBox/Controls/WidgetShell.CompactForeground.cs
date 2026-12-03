using DeskBox.Helpers;
using DeskBox.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;

namespace DeskBox.Controls;

public sealed partial class WidgetShell
{
    private SolidColorBrush? _compactExplicitPrimaryBrush;
    private SolidColorBrush? _compactExplicitSecondaryBrush;
    private SolidColorBrush? _compactExplicitTertiaryBrush;
    private bool _hasCompactExplicitForeground;

    /// <summary>
    /// Overrides compact capsule text, icon, grip and button brushes in place when
    /// a full-bleed presentation (such as Glance) specifies explicit light/dark
    /// foreground polarity, bypassing flattened host window TextFillColor* brushes.
    /// </summary>
    private void ApplyCompactExplicitForeground(bool? useLightForeground)
    {
        if (CollapsedChromeLayer is null)
        {
            return;
        }

        if (useLightForeground is not bool lightText)
        {
            if (!_hasCompactExplicitForeground)
            {
                return;
            }

            _hasCompactExplicitForeground = false;
            Brush? hostPrimary = NeutralInteractionBrush.ResolveThemedResource("TextFillColorPrimaryBrush", this);
            Brush? hostSecondary = NeutralInteractionBrush.ResolveThemedResource("TextFillColorSecondaryBrush", this);
            Brush? hostTertiary = NeutralInteractionBrush.ResolveThemedResource("TextFillColorTertiaryBrush", this);

            RestoreCompactPrimary(CompactTitleText, hostPrimary);
            RestoreCompactPrimary(CompactOutgoingTitleText, hostPrimary);
            RestoreCompactPrimary(CompactTitleMarqueeClone, hostPrimary);
            RestoreCompactBrush(CompactSummaryText, hostSecondary);
            RestoreCompactBrush(CompactOutgoingSummaryText, hostSecondary);
            RestoreCompactBrush(CompactSummaryMarqueeClone, hostSecondary);
            RestoreCompactBrush(CompactLeftLockCueIcon, hostSecondary);
            RestoreCompactBorderBrush(CompactTextSeparator, hostTertiary);
            RestoreCompactBorderBrush(CompactOutgoingTextSeparator, hostTertiary);
            RestoreCompactGridEllipseFill(CompactLeftDragGrip, hostPrimary);
            RestoreCompactGridEllipseFill(CompactReorderGlyph, hostSecondary);
            RestoreCompactControlForeground(CompactExpandButton, hostPrimary);
            RestoreCompactControlForeground(CompactPrimaryActionButton, hostPrimary);
            RestoreCompactControlForeground(CompactPreviousButton, hostPrimary);
            RestoreCompactControlForeground(CompactPlayPauseButton, hostPrimary);
            RestoreCompactControlForeground(CompactNextButton, hostPrimary);
            if (CompactExpandButton?.Content is FontIcon expandIconRestore)
            {
                RestoreCompactBrush(expandIconRestore, hostPrimary);
            }
            RestoreCompactBrush(CompactPrimaryActionIcon, hostPrimary);
            RestoreCompactPositionRail(NeutralInteractionBrush.Line(this));
            return;
        }

        Windows.UI.Color primary = lightText
            ? GlanceAdaptiveTextColorPolicy.LightPrimaryTextColor
            : GlanceAdaptiveTextColorPolicy.DarkPrimaryTextColor;
        Windows.UI.Color secondary = lightText
            ? GlanceAdaptiveTextColorPolicy.LightSecondaryTextColor
            : GlanceAdaptiveTextColorPolicy.DarkSecondaryTextColor;
        Windows.UI.Color tertiary = Windows.UI.Color.FromArgb(
            0xB3,
            secondary.R,
            secondary.G,
            secondary.B);

        _compactExplicitPrimaryBrush ??= new SolidColorBrush();
        _compactExplicitSecondaryBrush ??= new SolidColorBrush();
        _compactExplicitTertiaryBrush ??= new SolidColorBrush();

        _compactExplicitPrimaryBrush.Color = primary;
        _compactExplicitSecondaryBrush.Color = secondary;
        _compactExplicitTertiaryBrush.Color = tertiary;
        _hasCompactExplicitForeground = true;

        bool skipOutgoing = CompactOutgoingTextRow?.Visibility == Visibility.Visible;
        ApplyCompactTextBrush(CompactTitleText, _compactExplicitPrimaryBrush);
        if (!skipOutgoing)
        {
            ApplyCompactTextBrush(CompactOutgoingTitleText, _compactExplicitPrimaryBrush);
        }
        ApplyCompactTextBrush(CompactTitleMarqueeClone, _compactExplicitPrimaryBrush);
        ApplyCompactTextBrush(CompactSummaryText, _compactExplicitSecondaryBrush);
        if (!skipOutgoing)
        {
            ApplyCompactTextBrush(CompactOutgoingSummaryText, _compactExplicitSecondaryBrush);
        }
        ApplyCompactTextBrush(CompactSummaryMarqueeClone, _compactExplicitSecondaryBrush);
        ApplyCompactIconBrush(CompactLeftLockCueIcon, _compactExplicitSecondaryBrush);
        ApplyCompactBorderBrush(CompactTextSeparator, _compactExplicitTertiaryBrush);
        if (!skipOutgoing)
        {
            ApplyCompactBorderBrush(CompactOutgoingTextSeparator, _compactExplicitTertiaryBrush);
        }
        ApplyCompactGridEllipseFill(CompactLeftDragGrip, _compactExplicitPrimaryBrush);
        ApplyCompactGridEllipseFill(CompactReorderGlyph, _compactExplicitSecondaryBrush);
        ApplyCompactControlForeground(CompactExpandButton, _compactExplicitPrimaryBrush);
        ApplyCompactControlForeground(CompactPrimaryActionButton, _compactExplicitPrimaryBrush);
        ApplyCompactControlForeground(CompactPreviousButton, _compactExplicitPrimaryBrush);
        ApplyCompactControlForeground(CompactPlayPauseButton, _compactExplicitPrimaryBrush);
        ApplyCompactControlForeground(CompactNextButton, _compactExplicitPrimaryBrush);
        if (CompactExpandButton?.Content is FontIcon expandIcon)
        {
            ApplyCompactIconBrush(expandIcon, _compactExplicitPrimaryBrush);
        }
        ApplyCompactIconBrush(CompactPrimaryActionIcon, _compactExplicitPrimaryBrush);
        ApplyCompactPositionRail(SharedBrushCache.GetOrCreate(primary));
    }

    private void ApplyCompactForegroundTheme(WidgetCompactPresentation presentation)
    {
        if (CollapsedChromeLayer is null)
        {
            return;
        }

        CollapsedChromeLayer.RequestedTheme = presentation.UseLightForeground switch
        {
            true => ElementTheme.Dark,
            false => ElementTheme.Light,
            null => ElementTheme.Default
        };
        ApplyCompactExplicitForeground(presentation.UseLightForeground);
        ApplyFullBleedOverlayTheme();
    }

    private void ApplyCompactExplicitForegroundIfActive()
    {
        if (_hasCompactExplicitForeground)
        {
            ApplyCompactExplicitForeground(_compactPresentation?.UseLightForeground);
        }
    }

    private Brush? CreateImmutableCompactBrushSnapshot(Brush? source)
    {
        if (source is SolidColorBrush scb &&
            (ReferenceEquals(scb, _compactExplicitPrimaryBrush) ||
             ReferenceEquals(scb, _compactExplicitSecondaryBrush) ||
             ReferenceEquals(scb, _compactExplicitTertiaryBrush)))
        {
            return SharedBrushCache.GetOrCreate(scb.Color);
        }

        return source;
    }

    private static void ApplyCompactTextBrush(TextBlock? textBlock, Brush brush)
    {
        if (textBlock is not null && !ReferenceEquals(textBlock.Foreground, brush))
        {
            textBlock.Foreground = brush;
        }
    }

    private static void ApplyCompactIconBrush(FontIcon? icon, Brush brush)
    {
        if (icon is not null && !ReferenceEquals(icon.Foreground, brush))
        {
            icon.Foreground = brush;
        }
    }

    private static void ApplyCompactBorderBrush(Border? border, Brush brush)
    {
        if (border is not null && !ReferenceEquals(border.Background, brush))
        {
            border.Background = brush;
        }
    }

    private static void ApplyCompactControlForeground(Control? control, Brush brush)
    {
        if (control is not null && !ReferenceEquals(control.Foreground, brush))
        {
            control.Foreground = brush;
        }
    }

    private static void ApplyCompactGridEllipseFill(Grid? grid, Brush brush)
    {
        if (grid is null)
        {
            return;
        }

        foreach (UIElement child in grid.Children)
        {
            if (child is Ellipse ellipse && !ReferenceEquals(ellipse.Fill, brush))
            {
                ellipse.Fill = brush;
            }
        }
    }

    private void ApplyCompactPositionRail(Brush brush)
    {
        if (CompactGroupPositionRail is null)
        {
            return;
        }

        foreach (UIElement child in CompactGroupPositionRail.Children)
        {
            if (child is Border dot && !ReferenceEquals(dot.Background, brush))
            {
                dot.Background = brush;
            }
        }
    }

    private void RestoreCompactPositionRail(Windows.UI.Color lineColor)
    {
        if (CompactGroupPositionRail is null)
        {
            return;
        }

        Brush lineBrush = SharedBrushCache.GetOrCreate(lineColor);
        foreach (UIElement child in CompactGroupPositionRail.Children)
        {
            if (child is Border dot)
            {
                dot.Background = lineBrush;
            }
        }
    }

    private static void RestoreCompactPrimary(TextBlock? textBlock, Brush? hostPrimary)
    {
        if (textBlock is null)
        {
            return;
        }

        if (hostPrimary is not null)
        {
            textBlock.Foreground = hostPrimary;
        }
        else
        {
            textBlock.ClearValue(TextBlock.ForegroundProperty);
        }
    }

    private static void RestoreCompactBrush(TextBlock? textBlock, Brush? hostBrush)
    {
        if (textBlock is null)
        {
            return;
        }

        if (hostBrush is not null)
        {
            textBlock.Foreground = hostBrush;
        }
        else
        {
            textBlock.ClearValue(TextBlock.ForegroundProperty);
        }
    }

    private static void RestoreCompactBrush(FontIcon? icon, Brush? hostBrush)
    {
        if (icon is null)
        {
            return;
        }

        if (hostBrush is not null)
        {
            icon.Foreground = hostBrush;
        }
        else
        {
            icon.ClearValue(FontIcon.ForegroundProperty);
        }
    }

    private static void RestoreCompactBorderBrush(Border? border, Brush? hostBrush)
    {
        if (border is null)
        {
            return;
        }

        if (hostBrush is not null)
        {
            border.Background = hostBrush;
        }
        else
        {
            border.ClearValue(Border.BackgroundProperty);
        }
    }

    private static void RestoreCompactControlForeground(Control? control, Brush? hostBrush)
    {
        if (control is null)
        {
            return;
        }

        if (hostBrush is not null)
        {
            control.Foreground = hostBrush;
        }
        else
        {
            control.ClearValue(Control.ForegroundProperty);
        }
    }

    private static void RestoreCompactGridEllipseFill(Grid? grid, Brush? hostBrush)
    {
        if (grid is null)
        {
            return;
        }

        foreach (UIElement child in grid.Children)
        {
            if (child is Ellipse ellipse)
            {
                if (hostBrush is not null)
                {
                    ellipse.Fill = hostBrush;
                }
                else
                {
                    ellipse.ClearValue(Shape.FillProperty);
                }
            }
        }
    }
}
