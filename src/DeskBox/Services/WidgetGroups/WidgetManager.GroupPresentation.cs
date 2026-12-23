using DeskBox.Controls;
using DeskBox.Controls.WidgetContents;
using DeskBox.Contracts;
using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Views;

namespace DeskBox.Services;

public sealed partial class WidgetManager
{
    public WidgetGroupPresentation? GetWidgetGroupPresentation(string widgetId)
    {
        var settings = _settingsService.Settings;
        WidgetGroupConfig? group = WidgetGroupSettings.FindByMember(
            settings,
            widgetId);
        if (group is null)
        {
            return null;
        }

        var contentFactory = new WidgetContentFactory(_localizationService);
        var members = new List<WidgetGroupMemberPresentation>(group.MemberIds.Count);
        foreach (string memberId in group.MemberIds)
        {
            WidgetConfig? config = FindConfig(memberId);
            if (config is null)
            {
                continue;
            }

            string glyph;
            try
            {
                glyph = contentFactory.GetDescriptor(config.WidgetKind).DefaultGlyph;
            }
            catch
            {
                glyph = "\uE8A5";
            }

            string customEmoji =
                WidgetTitleIconCustomization.GetEmojiOverride(config) ??
                string.Empty;
            string? customImagePath = customEmoji.Length == 0
                ? WidgetTitleIconAssetStore.Current.ResolveImagePath(
                    config.Id,
                    WidgetTitleIconCustomization.GetImageFileNameOverride(config))
                : null;
            members.Add(new WidgetGroupMemberPresentation(
                config.Id,
                ResolveGroupMemberDisplayName(config),
                config.WidgetKind,
                glyph,
                WidgetTitleIconKindNames.FromWidgetConfig(config),
                string.Equals(group.ActiveMemberId, config.Id, StringComparison.Ordinal),
                customEmoji,
                customImagePath)
            {
                TitleStyle = WidgetTitleStyle.Resolve(settings.WidgetShell, config)
            });
        }

        return members.Count < 2
            ? null
            : new WidgetGroupPresentation(
                group.Id,
                group.SurfaceId,
                group.ActiveMemberId,
                WidgetGroupNavigationStyles.Resolve(
                    group.NavigationStyle,
                    settings.WidgetLayout.WidgetGroupDefaultNavigationStyle),
                WidgetGroupTitleDisplayModes.Resolve(
                    group.TitleDisplayMode,
                    settings.WidgetLayout.WidgetGroupDefaultTitleDisplayMode),
                group.WheelSwitchEnabled ??
                    settings.WidgetLayout.WidgetGroupWheelSwitchEnabled,
                group.HoverSwitchEnabled ??
                    settings.WidgetLayout.WidgetGroupHoverSwitchEnabled,
                members)
            {
                StackOptions = group.StackOptions.Resolve(settings.WidgetLayout.WidgetGroupStackOptions),
                NeedsScrollBarClearance = WidgetStackLayout.NeedsScrollBarClearance(
                    members.Select(static member => member.WidgetKind), settings.FileWidget.ShowFileWidgetScrollBar)
            };
    }
}
