using DeskBox.Controls;
using DeskBox.Controls.WidgetContents;
using DeskBox.Services;
using DeskBox.Models;
using Microsoft.UI.Xaml.Controls;

namespace DeskBox.Views;

public sealed partial class ContentWidgetWindow
{
    private Flyout BuildAppearancePanel(LocalizationService menuLocalization, WidgetManager? manager)
    {
        var panel = new StackPanel { Width = 254, Spacing = 6 };
        var flyout = WidgetMenuPanels.Host(panel);
        IDisposable? lease = null;
        Action? pending = null;
        void Transfer(Action show)
        {
            pending = show;
            lease ??= AcquireCloseWidgetFlyoutHandoff();
            flyout.Hide();
        }
        flyout.Closed += (_, _) =>
        {
            if (pending is null)
            {
                lease?.Dispose();
                return;
            }
            QueueInteractionGuardedFlyout(lease, () => { pending(); return Task.CompletedTask; });
        };

        WidgetMenuPanels.AddChoice(panel, WidgetChromeMenuBuilder.Create(
            _config, _descriptor, menuLocalization, manager, SetChromeModeOverride));
        WidgetMenuPanels.AddButton(panel, menuLocalization.T("Widget.CustomIcon.MenuLabel")).Click +=
            (_, _) => Transfer(ShowTitleIconCustomizer);
        WidgetMenuPanels.AddButton(panel, menuLocalization.T("Settings.Caption.Title") + "…").Click +=
            (_, _) => Transfer(() => ShowFlyoutWithInteraction(BuildTitleStyleFlyout(menuLocalization), ContentWidgetShell));
        WidgetMenuPanels.AddButton(panel, menuLocalization.T("Widget.CustomBackground.MenuLabel")).Click +=
            (_, _) => Transfer(ShowWidgetBackgroundCustomizer);
        WidgetMenuPanels.AddChoice(panel, WidgetBorderMenuBuilder.Create(
            menuLocalization, _config, SetWidgetBorderModeOverride));

        string? foregroundOverrideNotice = null;
        string? resetForegroundOverrideText = null;
        Action? resetForegroundOverrideAction = null;
        if (_config.WidgetKind == WidgetKind.Glance &&
            CurrentContent is GlanceWidgetContentAdapter glanceAdapter)
        {
            bool glanceOverridesWidgetForeground =
                (glanceAdapter.ViewModel.TextColorMode == GlanceTextColorMode.Adaptive &&
                 !glanceAdapter.ViewModel.HasExplicitWidgetForeground &&
                 glanceAdapter.ViewModel.HasVisibleCurrentImage &&
                 !WidgetBackgroundCustomization.HasCustomBackground(_config)) ||
                glanceAdapter.ViewModel.TextColorMode is GlanceTextColorMode.Light or GlanceTextColorMode.Dark;
            if (glanceOverridesWidgetForeground)
            {
                foregroundOverrideNotice = menuLocalization.T("Widget.Foreground.GlanceAdaptiveActive");
                resetForegroundOverrideText = menuLocalization.T("Widget.Foreground.SwitchGlanceToFollowWidget");
                resetForegroundOverrideAction = () =>
                    _ = glanceAdapter.ViewModel.SetTextColorModeAsync(GlanceTextColorMode.FollowWidget);
            }
        }

        WidgetMenuPanels.AddChoice(panel, WidgetForegroundMenuBuilder.Create(
            _config, menuLocalization, SetWidgetForegroundModeOverride,
            () => Transfer(() => ShowFlyoutWithInteraction(BuildWidgetForegroundColorPickerFlyout(), ContentWidgetShell)),
            foregroundOverrideNotice, resetForegroundOverrideText, resetForegroundOverrideAction));
        return flyout;
    }
}
