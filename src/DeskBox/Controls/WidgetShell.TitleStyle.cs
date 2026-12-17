using DeskBox.Contracts;
using DeskBox.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DeskBox.Controls;

public sealed partial class WidgetShell
{
    private TitleTextSettings _titleStyle = new(WidgetLayoutOptions.Left, 0, 1);
    private double _userCompactHeight;
    private double _outgoingCaptionFontSize = 12.5;
    private double _outgoingCaptionOpacity = 1;
    private TextAlignment _outgoingCaptionAlignment;
    private bool _hasCompactGlyph;
    internal bool UsesTabbedTitles => Models.WidgetGroupNavigationStyles.UsesTabStrip(_groupPresentation?.NavigationStyle);

    internal void SetTitleStyle(WidgetTitleStyle style, double height)
    {
        TitleIconMode = style.IconMode;
        _titleStyle = style.Text;
        _userCompactHeight = WidgetLayoutOptions.Height(height);
        TitleText.Opacity = CaptionOpacity;
        ArrangeTitleIdentity();
        NavigationSpaceChanged?.Invoke();
        ApplyOverlayTextStyle();
        if (CollapsedChromeLayer is null) return;
        ApplyCompactGlyphMode();
        ApplyCompactAdaptiveLayout();
    }

    private double CaptionOpacity => _groupTitleHighContrast ? 1 : _titleStyle.Opacity;

    internal void RefreshCompactTypography(double height)
    {
        _userCompactHeight = height;
        ApplyCompactAdaptiveLayout();
    }

    private void RefreshCaptionContrast()
    {
        TitleText.Opacity = CaptionOpacity;
        ApplyOverlayTextStyle();
        if (CollapsedChromeLayer is null) return;
        StyleCompactCaption(CompactTitleText);
        StyleCompactCaption(CompactTitleMarqueeClone);
        if (CompactOutgoingTitleText is not null)
            CompactOutgoingTitleText.Opacity = _groupTitleHighContrast ? 1 : _outgoingCaptionOpacity;
    }

    private void ApplyOverlayTextStyle()
    {
        if (OverlayTitleText is null) return;
        OverlayTitleText.FontSize = _titleStyle.FontSize > 0 ? _titleStyle.FontSize : 12;
        OverlayTitleText.Opacity = CaptionOpacity;
    }

    // The right column stays measured while its actions fade. Reserve the same
    // space opposite the buttons when possible, centering the text itself.
    private void ArrangeTitleIdentity()
    {
        if (TitleIdentityHost is null || TitleText is null || TitleIcon is null) return;
        // Navigation owns the title slot while inside a folder. Its icon stays at
        // the leading edge independently of the user's ordinary caption style.
        bool editing = TitleEditorContent is not null || TitleNavigationHost.Children.Count != 0;
        var alignment = editing ? HorizontalAlignment.Stretch : _titleStyle.Alignment switch
        {
            WidgetLayoutOptions.Center => HorizontalAlignment.Center,
            WidgetLayoutOptions.Right => HorizontalAlignment.Right,
            _ => HorizontalAlignment.Stretch
        };
        double actions = RightActionButtonsHost.ActualWidth;
        double icon = TitleIcon.Visibility == Visibility.Visible ? TitleIcon.ActualWidth + TitleIdentityHost.Spacing : 0;
        double available = Math.Max(0, DefaultTitleBarContentHost.ActualWidth - actions);
        double offset = alignment == HorizontalAlignment.Center
            ? Math.Clamp(actions - icon + TitleBarGrid.Padding.Right - TitleBarGrid.Padding.Left,
                -Math.Max(0, available - icon - 48), Math.Max(0, available - icon - 48))
            : 0;
        TitleIdentityHost.HorizontalAlignment = alignment;
        TitleIdentityHost.Margin = new Thickness(Math.Max(0, offset), 0, Math.Max(0, -offset), 0);
        TitleText.MaxWidth = available > 0 ? Math.Max(0, available - Math.Abs(offset) - icon) : double.PositiveInfinity;
    }

    private void ApplyCompactGlyphMode()
    {
        bool visible = _hasCompactGlyph && TitleIconMode != WidgetTitleIconModeNames.Hidden;
        CompactTitleIcon.Mode = visible ? TitleIconMode : WidgetTitleIconModeNames.Hidden;
        CompactTitleIcon.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
    }

    private void StyleCompactCaption(TextBlock? text)
    {
        if (text is null) return;
        text.FontSize = _titleStyle.FontSize > 0 ? _titleStyle.FontSize : WidgetLayoutOptions.MinimumFontSize;
        text.TextAlignment = _titleStyle.Alignment switch
        {
            WidgetLayoutOptions.Center => TextAlignment.Center,
            WidgetLayoutOptions.Right => TextAlignment.Right,
            _ => TextAlignment.Left
        };
        text.Opacity = _groupPresentation is not null && TitleIconMode == WidgetTitleIconModeNames.Hidden
            ? 1 : CaptionOpacity;
    }
}
