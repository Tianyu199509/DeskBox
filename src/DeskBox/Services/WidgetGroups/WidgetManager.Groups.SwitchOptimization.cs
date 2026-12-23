using DeskBox.Contracts;
using DeskBox.Controls;
using DeskBox.Controls.WidgetContents;
using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Platform;
using DeskBox.Views;

namespace DeskBox.Services;

public sealed partial class WidgetManager
{
    internal static bool IsCachedGroupMemberViewMaterialized(IWidgetContent? cachedContent) =>
        cachedContent is not null &&
        (cachedContent is not WidgetContentAdapterBase adapter || adapter.HasMaterializedView);

    internal int ResolveGroupSwitchFirstFrameCount(
        WidgetGroupConfig group,
        bool hadMaterializedView,
        WidgetGroupSwitchRequest request)
    {
        if (!hadMaterializedView)
        {
            return 2;
        }

        if (request.Origin == WidgetGroupSwitchOrigin.Programmatic ||
            request.CancellationToken.IsCancellationRequested)
        {
            return 1;
        }

        bool animationsEnabled = WindowsCompatibilityService.ShouldAnimate;
        WidgetGroupSwitchAnimationEffect effect =
            WidgetGroupSwitchAnimationPolicy.ResolveEffect(
                _settingsService.Settings.WidgetLayout.WidgetGroupSwitchAnimationStyle,
                WidgetGroupNavigationStyles.Resolve(group.NavigationStyle,
                    _settingsService.Settings.WidgetLayout.WidgetGroupDefaultNavigationStyle));
        WidgetContentTransitionProfile profile =
            WidgetContentTransitionProfile.Create(
                animationsEnabled,
                directional: true,
                effect);
        return profile.DurationMilliseconds > 0 ? 0 : 1;
    }

    internal void TryRequestWidgetCompactStateForPgo(string widgetId, bool collapsed)
    {
        foreach (IDesktopWidgetWindow window in GetLoadedDesktopWindows())
        {
            if (string.Equals(window.Identity.WidgetId, widgetId, StringComparison.Ordinal))
            {
                window.RequestCompactState(collapsed, animate: true);
                return;
            }
        }
    }
}
