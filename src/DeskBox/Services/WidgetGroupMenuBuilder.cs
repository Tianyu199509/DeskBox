using DeskBox.Controls;
using DeskBox.Models;
using Microsoft.UI.Xaml.Controls;

namespace DeskBox.Services;

internal static class WidgetGroupMenuBuilder
{
    public static void Append(
        MenuFlyout flyout,
        WidgetConfig config,
        WidgetManager? widgetManager,
        LocalizationService localizationService,
        Action<Microsoft.UI.Xaml.Controls.Primitives.FlyoutBase> openNext)
    {
        if (widgetManager is null)
        {
            return;
        }

        WidgetGroupPresentation? group =
            widgetManager.GetWidgetGroupPresentation(config.Id);
        IReadOnlyList<WidgetGroupJoinTarget> targets =
            widgetManager.GetWidgetGroupJoinTargets(config.Id);

        var joinItem = new MenuFlyout { ShouldConstrainToRootBounds = false };
        foreach (WidgetGroupJoinTarget target in targets)
        {
            string targetText = target.MemberCount > 1
                ? localizationService.Format(
                    "Widget.Group.TargetWithCount",
                    target.DisplayName,
                    target.MemberCount)
                : target.DisplayName;
            var targetItem = new MenuFlyoutItem
            {
                Text = targetText,
                IsEnabled = target.CanJoin
            };
            if (!target.CanJoin && !string.IsNullOrWhiteSpace(target.RejectionReasonKey))
                ToolTipService.SetToolTip(targetItem, localizationService.T(target.RejectionReasonKey));
            targetItem.Click += async (_, _) => await TryExecuteAsync(
                () => widgetManager.MergeWidgetsAsync(
                    config.Id,
                    target.TargetWidgetId),
                $"merge source={config.Id} target={target.TargetWidgetId}");
            joinItem.Items.Add(targetItem);
        }
        var join = WidgetMenuPanels.Link(localizationService.T("Widget.Group.Join"), "\uE8A1",
            () => openNext(joinItem));
        join.IsEnabled = targets.Any(t => t.CanJoin);
        if (group is null)
        {
            if (targets.Count > 0) flyout.Items.Add(join);
            return;
        }

        var groupControlMenu = new MenuFlyoutSubItem
        {
            Text = localizationService.T("ExplorerMenu.Group"),
            Icon = new FontIcon { Glyph = "\uE713" }
        };
        if (targets.Count > 0) groupControlMenu.Items.Add(join);
        groupControlMenu.Items.Add(WidgetMenuPanels.Link(localizationService.T("Widget.Group.Control"),
            "\uE713", () => openNext(CreateSettings(config.Id, group.GroupId, widgetManager, localizationService))));

        var dissolveItem = new MenuFlyoutItem
        {
            Text = localizationService.T("Widget.Group.Dissolve"),
            Icon = new FontIcon { Glyph = "\uE711" }
        };
        dissolveItem.Click += async (_, _) => await TryExecuteAsync(
            () => widgetManager.DissolveWidgetGroupContainingAsync(config.Id),
            $"dissolve member={config.Id}");
        groupControlMenu.Items.Add(new MenuFlyoutSeparator());

        var removeItem = new MenuFlyoutItem
        {
            Text = localizationService.T("Widget.Group.RemoveCurrent"),
            Icon = new FontIcon { Glyph = "\uE8D9" }
        };
        removeItem.Click += async (_, _) => await TryExecuteAsync(
            () => widgetManager.RemoveWidgetFromGroupAsync(
                config.Id,
                revealStandalone: true),
            $"remove member={config.Id}");
        groupControlMenu.Items.Add(removeItem);
        groupControlMenu.Items.Add(dissolveItem);
        flyout.Items.Add(groupControlMenu);
    }

    internal static Flyout CreateSettings(string id, string groupId, WidgetManager manager, LocalizationService localizationService)
    {
        string T(string key) => localizationService.T(key);
        var panel = new WidgetQuickSettings(T("Widget.Group.Control"), T("Widget.FolderNavigation.Up"));

        Task Change(Func<Task<bool>> apply, string setting)
        {
            if (manager.GetWidgetGroupPresentation(id)?.GroupId == groupId)
                return TryExecuteAsync(apply, $"{setting} member={id}");

            panel.Flyout.Hide();
            return Task.CompletedTask;
        }

        panel.AddChoice<string>(T("Widget.Group.NavigationStyle"),
        [
            (WidgetGroupNavigationStyles.FollowDefault, FormatFollowDefault(GetNavigationName(manager.GetWidgetGroupDefaultNavigationStyle()))),
            (WidgetGroupNavigationStyles.Tabs, GetNavigationName(WidgetGroupNavigationStyles.Tabs)),
            (WidgetGroupNavigationStyles.EqualTabs, GetNavigationName(WidgetGroupNavigationStyles.EqualTabs)),
            (WidgetGroupNavigationStyles.Stack, GetNavigationName(WidgetGroupNavigationStyles.Stack)),
            (WidgetGroupNavigationStyles.DotStack, GetNavigationName(WidgetGroupNavigationStyles.DotStack))
        ], () => WidgetGroupNavigationStyles.Normalize(manager.GetWidgetGroupNavigationStyle(id), allowFollowDefault: true),
            value => Change(() => manager.SetWidgetGroupNavigationStyleAsync(id, value), "navigation-style"));

        string Layout() => WidgetGroupNavigationStyles.Resolve(
            manager.GetWidgetGroupNavigationStyle(id), manager.GetWidgetGroupDefaultNavigationStyle());
        bool IsStack() => Layout() == WidgetGroupNavigationStyles.DotStack;
        WidgetStackOptions Options() => manager.GetStackOptions(id);
        WidgetStackOptions defaults = manager.DefaultStackOptions;
        panel.AddChoice<bool?>(T("Settings.WidgetGroupStack.Outside.Title"), SwitchOptions(defaults.Outside == true),
            () => Options().Outside,
            value => Change(() => manager.SetStackOptionsAsync(id, Options() with { Outside = value }), "outside"),
            visible: IsStack);
        string SideName(bool? left) => T(left == true
            ? "Settings.WidgetGroupStack.Side.Left"
            : "Settings.WidgetGroupStack.Side.Right");
        panel.AddChoice<bool?>(T("Settings.WidgetGroupStack.Side.Title"),
        [
            (null, FormatFollowDefault(SideName(defaults.Left))),
            (false, SideName(false)),
            (true, SideName(true))
        ], () => Options().Left,
            value => Change(() => manager.SetStackOptionsAsync(id, Options() with { Left = value }), "stack-side"),
            visible: IsStack);
        panel.AddChoice<bool?>(T("Settings.WidgetGroupStack.AutoHide.Title"), SwitchOptions(defaults.AutoHide == true),
            () => Options().AutoHide,
            value => Change(() => manager.SetStackOptionsAsync(id, Options() with { AutoHide = value }), "auto-hide"),
            visible: IsStack);
        panel.AddChoice<bool?>(T("Settings.WidgetGroupStack.SmartWheel.Title"), SwitchOptions(defaults.SmartWheel == true),
            () => Options().SmartWheel,
            value => Change(() => manager.SetStackOptionsAsync(id, Options() with { SmartWheel = value }), "smart-wheel"),
            visible: IsStack);

        panel.AddChoice<string>(T("Widget.Group.TitleDisplayMode"),
        [
            (WidgetGroupTitleDisplayModes.FollowDefault, FormatFollowDefault(GetTitleName(manager.GetWidgetGroupDefaultTitleDisplayMode()))),
            (WidgetGroupTitleDisplayModes.IconAndText, GetTitleName(WidgetGroupTitleDisplayModes.IconAndText)),
            (WidgetGroupTitleDisplayModes.IconOnly, GetTitleName(WidgetGroupTitleDisplayModes.IconOnly)),
            (WidgetGroupTitleDisplayModes.TextOnly, GetTitleName(WidgetGroupTitleDisplayModes.TextOnly))
        ], () => WidgetGroupTitleDisplayModes.Normalize(manager.GetWidgetGroupTitleDisplayMode(id), allowFollowDefault: true),
            value => Change(() => manager.SetWidgetGroupTitleDisplayModeAsync(id, value), "title-style"), visible: () => !IsStack());

        panel.AddSeparator();
        panel.AddChoice<bool?>(T("Widget.Group.WheelSwitch"), SwitchOptions(manager.GetWidgetGroupDefaultWheelSwitchEnabled()),
            () => manager.GetWidgetGroupWheelSwitchEnabled(id),
            value => Change(() => manager.SetWidgetGroupWheelSwitchEnabledAsync(id, value), "wheel-switch"));
        panel.AddChoice<bool?>(T("Widget.Group.HoverSwitch"), SwitchOptions(manager.GetWidgetGroupDefaultHoverSwitchEnabled()),
            () => manager.GetWidgetGroupHoverSwitchEnabled(id),
            value => Change(() => manager.SetWidgetGroupHoverSwitchEnabledAsync(id, value), "hover-switch"), visible: () => WidgetGroupNavigationStyles.UsesTabStrip(Layout()));
        return panel.Flyout;

        (bool?, string)[] SwitchOptions(bool fallback) =>
        [
            (null, FormatFollowDefault(GetBooleanName(fallback))),
            (true, GetBooleanName(true)),
            (false, GetBooleanName(false))
        ];

        string FormatFollowDefault(string value) =>
            localizationService.Format(
                "QuickSettings.DefaultValue",
                value);

        string GetBooleanName(bool value) =>
            localizationService.T(value ? "QuickSettings.On" : "QuickSettings.Off");

        string GetNavigationName(string style) =>
            WidgetGroupNavigationStyles.Normalize(
                style,
                allowFollowDefault: false) switch
            {
                WidgetGroupNavigationStyles.Tabs =>
                    localizationService.T("Widget.Group.Navigation.Tabs"),
                WidgetGroupNavigationStyles.EqualTabs =>
                    localizationService.T("Widget.Group.Navigation.EqualTabs"),
                WidgetGroupNavigationStyles.DotStack => T("Settings.WidgetGroupNavigation.DotStack"),
                WidgetGroupNavigationStyles.Stack =>
                    localizationService.T("Widget.Group.Navigation.Stack"),
                _ => localizationService.T("Widget.Group.Navigation.Stack")
            };

        string GetTitleName(string style) =>
            WidgetGroupTitleDisplayModes.Normalize(
                style,
                allowFollowDefault: false) switch
            {
                WidgetGroupTitleDisplayModes.IconOnly =>
                    localizationService.T("Widget.Group.TitleDisplay.IconOnly"),
                WidgetGroupTitleDisplayModes.TextOnly =>
                    localizationService.T("Widget.Group.TitleDisplay.TextOnly"),
                _ => localizationService.T(
                    "Widget.Group.TitleDisplay.IconAndText")
            };
    }

    private static async Task TryExecuteAsync(
        Func<Task<bool>> operation,
        string description)
    {
        try
        {
            await operation();
        }
        catch (Exception ex)
        {
            App.Log($"[WidgetGroup] Menu operation failed {description}: {ex}");
        }
    }
}
