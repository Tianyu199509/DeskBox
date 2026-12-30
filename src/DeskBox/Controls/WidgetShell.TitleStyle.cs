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

    internal Button TitleOverflowButton => NarrowActionsButton;
    internal bool HasNarrowActions => NarrowActionsButton.Visibility == Visibility.Visible;
    internal FrameworkElement TitleActionAnchor(Button button) => HasNarrowActions ? NarrowActionsButton : button;

    private void NarrowActionsButton_Click(object sender, RoutedEventArgs e) =>
        MoreRequested?.Invoke(this, new WidgetMenuRequestedEventArgs(NarrowActionsButton, null));

    internal void CollapseFromNarrowMenu() => CollapseRequested?.Invoke(this, new RoutedEventArgs());

    // Compute from the configured buttons, not an ActualWidth which becomes
    // zero while the strip is collapsed and would cause a resize loop.
    private double ResolveTitleActionWidth(double width)
    {
        // Inline paths and tabs occupy the same leading column as a plain
        // caption. Overlay chrome instead sizes itself to its action strip.
        bool reservesTitle = ChromeMode is not (WidgetChromeMode.Overlay or WidgetChromeMode.Hidden);
        bool visible = RightActionButtonsHost.Visibility == Visibility.Visible;
        int count = HoverActionButtons.Visibility == Visibility.Visible
            ? HoverActionButtons.Children.OfType<Button>().Count(child => child.Visibility == Visibility.Visible) : 0;
        if (CollapseButton.Visibility == Visibility.Visible) count++;
        double size = double.IsFinite(MoreButton.Width) ? MoreButton.Width : 28;
        var margin = RightActionButtonsHost.Margin;
        bool overflow = reservesTitle && visible && TitleActionLayout.NeedsNarrowActions(
            width - margin.Left - margin.Right, count, size, TitleText.FontSize, _groupPresentation is not null);
        NarrowActionsButton.Visibility = overflow && TitleEditorContent is null ? Visibility.Visible : Visibility.Collapsed;
        RightActionButtons.Visibility = overflow ? Visibility.Collapsed : Visibility.Visible;
        if (!visible) return 0;
        if (!overflow) return RightActionButtonsHost.ActualWidth;
        return HasNarrowActions ? size : 0;
    }

    // The right column stays measured while its actions fade. Reserve the same
    // space opposite the buttons when possible, centering the text itself.
    private void ArrangeTitleIdentity()
    {
        if (TitleIdentityHost is null || TitleText is null || TitleIcon is null || NarrowActionsButton is null) return;
        // Navigation owns the title slot while inside a folder. Its icon stays at
        // the leading edge independently of the user's ordinary caption style.
        bool editing = TitleEditorContent is not null || TitleNavigationHost.Children.Count != 0;
        var alignment = editing ? HorizontalAlignment.Stretch : _titleStyle.Alignment switch
        {
            WidgetLayoutOptions.Center => HorizontalAlignment.Center,
            WidgetLayoutOptions.Right => HorizontalAlignment.Right,
            _ => HorizontalAlignment.Stretch
        };
        double width = DefaultTitleBarContentHost.ActualWidth;
        double actions = ResolveTitleActionWidth(width);
        double available = Math.Max(0, width - actions);
        bool omitIcon = width > 0 && available < 26 + 3 * TitleText.FontSize &&
            _groupPresentation is null && TitleNavigationHost.Children.Count == 0;
        TitleIcon.MaxWidth = omitIcon ? 0 : double.PositiveInfinity;
        TitleIdentityHost.Spacing = omitIcon ? 0 : 8;
        double icon = !omitIcon && TitleIcon.Visibility == Visibility.Visible
            ? TitleIcon.ActualWidth + TitleIdentityHost.Spacing : 0;
        double offset = alignment == HorizontalAlignment.Center
            ? Math.Clamp(actions - icon + TitleBarGrid.Padding.Right - TitleBarGrid.Padding.Left,
                -Math.Max(0, available - icon - 48), Math.Max(0, available - icon - 48))
            : 0;
        TitleIdentityHost.HorizontalAlignment = alignment;
        TitleIdentityHost.Margin = new Thickness(Math.Max(0, offset), 0, Math.Max(0, -offset), 0);
        double captionWidth = width > 0 ? Math.Max(0, available - Math.Abs(offset) - icon) : double.PositiveInfinity;
        TitleText.MaxWidth = captionWidth;
        TitleEditorPresenter.MaxWidth = captionWidth;
        if (TitleEditorContent is TextBox editor) editor.MaxWidth = Math.Min(220, captionWidth);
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

internal static class TitleActionLayout
{
    internal const double MinimumTabWidth = 56;

    internal static bool NeedsNarrowActions(double width, int count, double button, double font, bool grouped = false)
    {
        if (width <= 0 || count <= 1) return false;
        double strip = count * button + (count - 1) * 2;
        double caption = 3 * font + 26;
        // Two equal tabs, or one scrolling tab plus both 24-DIP arrows.
        double minimum = grouped ? Math.Max(caption, 2 * MinimumTabWidth) : caption;
        return width - strip < minimum;
    }
}
