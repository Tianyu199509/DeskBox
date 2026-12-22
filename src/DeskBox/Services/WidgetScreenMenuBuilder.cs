using DeskBox.Models;
using DeskBox.Platform;
using Microsoft.UI.Xaml.Controls;

namespace DeskBox.Services;

/// <summary>
/// Shared display picker. Selection describes the saved destination, even when offline.
/// </summary>
internal static class WidgetScreenMenuBuilder
{
    public static MenuFlyoutSubItem? TryCreate(
        LocalizationService localizationService,
        WidgetConfig config,
        Action<WidgetScreenBindingMode, string?> applyBinding, Action<bool, string?>? setOnly = null)
    {
        IReadOnlyList<WidgetScreenInfo> screens = WidgetScreenCatalog.Capture();
        if (screens.Count <= 1 && !config.OnlyOnBoundScreen &&
            (config.ScreenBindingMode != WidgetScreenBindingMode.Pinned ||
             WidgetScreenCatalog.TryFindScreen(screens, config.BoundScreenId) is not null))
        {
            return null;
        }

        var menu = new MenuFlyoutSubItem
        {
            Text = localizationService.T("Widget.ScreenBinding.Title"),
            Icon = new FontIcon { Glyph = "\uE7F4" }
        };

        Populate(menu.Items, localizationService, config, screens, applyBinding, setOnly);
        return menu;
    }

    internal static void Populate(IList<MenuFlyoutItemBase> entries, LocalizationService localizationService,
        WidgetConfig config, IReadOnlyList<WidgetScreenInfo> screens,
        Action<WidgetScreenBindingMode, string?> applyBinding, Action<bool, string?>? setOnly)
    {
        WidgetScreenInfo? home = config.ScreenBindingMode == WidgetScreenBindingMode.Pinned
            ? WidgetScreenCatalog.TryFindScreen(screens, config.BoundScreenId)
            : null;

        // Idempotence guard (menu side): re-clicking the entry that mirrors
        // the persisted state must not re-run the binding pipeline. The
        // manager guards again; this keeps the menu itself from even asking.
        void ApplyIfChanged(WidgetScreenBindingMode mode, string? boundId)
        {
            if (config.ScreenBindingMode == mode &&
                string.Equals(
                    config.BoundScreenId?.Trim(),
                    boundId?.Trim(),
                    StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            applyBinding(mode, boundId);
        }

        string groupName = "widget-screen-home-" + config.Id;
        entries.Add(CreateRadioItem(groupName, localizationService.T("Widget.ScreenBinding.FollowPrimary"),
            config.ScreenBindingMode == WidgetScreenBindingMode.FollowPrimary,
            () => ApplyIfChanged(WidgetScreenBindingMode.FollowPrimary, null)));
        foreach (WidgetScreenInfo screen in screens)
        {
            bool isActual = ReferenceEquals(screen, home);
            string text = localizationService.Format(
                "Widget.ScreenBinding.MonitorFormat",
                screen.Number,
                screen.DisplayName);
            if (screen.IsPrimary)
            {
                text += localizationService.T("Widget.ScreenBinding.PrimarySuffix");
            }

            string stableId = screen.StableId;
            var option = CreateRadioItem(
                groupName, text,
                isActual,
                () => ApplyIfChanged(WidgetScreenBindingMode.Pinned, stableId));
            option.IsEnabled = WidgetScreenCatalog.TryFindScreen(screens, stableId) is not null;
            entries.Add(option);
        }

        // Fallback placement: name the disconnected home display compactly
        // ("DELL U2720Q（未连接）") — menu rows must stay short; the full
        // "returns when reconnected" sentence lives in the settings page row
        // description, not here.
        if (config.ScreenBindingMode == WidgetScreenBindingMode.Pinned && home is null)
        {
            string labelText = string.IsNullOrWhiteSpace(config.BoundScreenLabel)
                ? localizationService.T("Widget.ScreenBinding.HomeOfflineFallbackName")
                : config.BoundScreenLabel!;
            var offline = new MenuFlyoutItem
            {
                Text = localizationService.Format(
                    "Widget.ScreenBinding.HomeOfflineCompact",
                    labelText),
                IsEnabled = false
            };
            entries.Add(offline);
        }

        if (setOnly is not null && (config.OnlyOnBoundScreen ||
            config.ScreenBindingMode == WidgetScreenBindingMode.Pinned && home is not null &&
            Win32Helper.GetSystemMetrics(Win32Helper.SM_REMOTESESSION) == 0))
        {
            entries.Add(new MenuFlyoutSeparator());
            var expected = config.BoundScreenId;
            var item = new ToggleMenuFlyoutItem
            {
                Text = localizationService.T(config.OnlyOnBoundScreen && home is null
                    ? "DisplayScope.LimitOffline" : "DisplayScope.Only"),
                IsChecked = config.OnlyOnBoundScreen
            };
            ToolTipService.SetToolTip(item,localizationService.T("DisplayScope.Explain"));
            item.Click += (_, _) => setOnly(item.IsChecked,expected);
            entries.Add(item);
        }
    }

    internal static WidgetScreenInfo? ResolveActualDisplay(
        WidgetConfig config,
        IReadOnlyList<WidgetScreenInfo> screens)
    {
        if (screens.Count == 0)
        {
            return null;
        }

        int x = (int)Math.Round(double.IsFinite(config.X) ? config.X : 0);
        int y = (int)Math.Round(double.IsFinite(config.Y) ? config.Y : 0);
        int width = Math.Max(1, (int)Math.Round(double.IsFinite(config.Width) ? config.Width : 1));
        int height = Math.Max(1, (int)Math.Round(double.IsFinite(config.Height) ? config.Height : 1));
        return WidgetManager.FindDisplayByMaxIntersection(
            screens,
            new Windows.Graphics.RectInt32(x, y, width, height));
    }

    private static RadioMenuFlyoutItem CreateRadioItem(
        string groupName, string text,
        bool isChecked,
        Action apply)
    {
        var item = new RadioMenuFlyoutItem
        {
            Text = text,
            GroupName = groupName,
            IsChecked = isChecked
        };
        item.Click += (_, _) => apply();
        return item;
    }
}
