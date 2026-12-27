using CommunityToolkit.WinUI.Controls;
using DeskBox.Contracts;
using DeskBox.Models;
using DeskBox.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using WidgetSurfaceRow = DeskBox.Services.WidgetSurfacePreviewItem;

namespace DeskBox.Views.SettingsSections;

public sealed partial class DisplaySettingsSection
{
    private WidgetConfig? Config(WidgetSurfaceRow row) =>
        DisplaySettings.WidgetLayout.Widgets.FirstOrDefault(w => w.Id == row.ApplyWidgetId);

    private bool Only(WidgetSurfaceRow row) => Config(row) is { } config &&
        ScreenPresence.RestrictedHome(DisplaySettings, config) is not null;

    private bool Offline(WidgetSurfaceRow row) => row.Mode == WidgetScreenBindingMode.Pinned &&
        WidgetScreenCatalog.TryFindScreen(_screens,row.BoundScreenId) is null || Only(row) &&
        !ScreenPresence.Reliable(row.BoundScreenId);

    private bool Blocked(WidgetSurfaceRow row) => Only(row) && Offline(row) && !_temporary.Contains(row.ApplyWidgetId);

    private async Task ReadPresenceAsync()
    {
        if (_displayBusy || !_widgetActions.IsHostAvailable) return;
        int version = ++_readVersion;
        try
        {
            var state = await _widgetActions.DisplayRuleAsync(new(DisplayRuleAction.Query));
            if (version != _readVersion || !IsLoaded) return;
            _temporary = state.Temporary.ToHashSet(StringComparer.Ordinal);
            ScheduleRefresh();
        }
        catch (Exception ex) { global::DeskBox.App.Log($"[Displays] Cannot refresh status: {ex.Message}"); }
    }

    private void RefreshWidgetCards(IReadOnlyList<WidgetSurfaceRow> surfaces)
    {
        var absent = surfaces.Where(Offline).OrderByDescending(Blocked).ToList();
        int hidden = absent.Count(row => Blocked(row) && Config(row) is { } widget &&
            ScreenPresence.ShouldReturn(DisplaySettings, widget));
        RecoveryPanel.Visibility = absent.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        RecoveryStatus.Title = hidden > 0 ? Format("DisplayScope.Hidden",hidden) : T("DisplayScope.Offline");
        RecoveryStatus.Message = T("DisplayScope.Return");
        RecoveryCards.Children.Clear();
        foreach (var row in absent) RecoveryCards.Children.Add(CreateWidgetRow(row,true));

        WidgetBindingCards.Children.Clear();
        if (_selectedScreen is not { } display) return;
        var here = surfaces.Where(r => !Offline(r) && OnScreen(r,display)).ToList();
        HereTitle.Text = Format("DisplayScope.Here",display.Number,here.Count);
        foreach (var row in here) WidgetBindingCards.Children.Add(CreateWidgetRow(row,false));
        if (here.Count == 0)
            WidgetBindingCards.Children.Add(new TextBlock { Text = T("Settings.Displays.Widgets.Empty"),
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(12) });
    }

    private FrameworkElement CreateWidgetRow(WidgetSurfaceRow row, bool offline)
    {
        var description = new List<string>();
        bool temporary = _temporary.Contains(row.ApplyWidgetId);
        if (offline)
        {
            description.Add(string.IsNullOrWhiteSpace(row.BoundScreenLabel)
                ? T("DisplayScope.Offline") : Format("Widget.ScreenBinding.HomeOfflineCompact",row.BoundScreenLabel));
            description.Add(Blocked(row) ? T("DisplayScope.HiddenLabel") : temporary ?
                T("DisplayScope.Temporary") : row.ActualScreen is { } actual
                ? Format("Settings.Displays.Widgets.BorrowedOnFormat",actual.Number) : T("Settings.Displays.Unbound"));
        }
        if (row.IsSizeLocked) description.Add(T("Settings.Displays.Widgets.SizeLockedSuffix"));
        if (!string.IsNullOrWhiteSpace(row.MembersText)) description.Add(row.MembersText);
        string text = offline ? T("DisplayScope.Change") : row.Mode switch
        {
            WidgetScreenBindingMode.FollowPrimary => T("Widget.ScreenBinding.FollowPrimary"),
            WidgetScreenBindingMode.Pinned => T(Only(row) ? "DisplayScope.Only" : "DisplayScope.Pinned"),
            _ => T("Settings.Displays.Unbound")
        };
        var host = new StackPanel { Orientation=Orientation.Horizontal,Spacing=6 };
        bool enabled = _widgetActions.IsHostAvailable && !_displayBusy;
        if (!Blocked(row))
        {
            var locate = new Button { IsEnabled = enabled, Content = new FontIcon { Glyph = "\uE81D", FontSize = 16 } };
            string label = T("DisplayScope.Locate");
            AutomationProperties.SetName(locate, row.DisplayName + " · " + label);
            ToolTipService.SetToolTip(locate, label);
            locate.Click += (_, _) => _ = ChangeDisplayAsync(new(DisplayRuleAction.Locate, row.ApplyWidgetId));
            host.Children.Add(locate);
        }
        if (offline && Only(row))
        {
            var toggle = new Button { IsEnabled=enabled, Content=T(temporary ? "DisplayScope.End" : "DisplayScope.Show") };
            AutomationProperties.SetName(toggle, row.DisplayName+" · "+toggle.Content);
            toggle.Click += (_,_) => _ = ChangeDisplayAsync(new(temporary ?
                DisplayRuleAction.EndTemporary : DisplayRuleAction.ShowTemporarily,row.ApplyWidgetId,row.BoundScreenId));
            host.Children.Add(toggle);
        }

        var menu = new MenuFlyout();
        var button = new DropDownButton { IsEnabled=enabled,Content=text, Flyout=menu, MinWidth=108 };
        AutomationProperties.SetName(button, row.DisplayName+" · "+text);
        if (Config(row) is { } config)
            WidgetScreenMenuBuilder.Populate(menu.Items,DisplayStrings,config,_screens,
                (mode,target) => _ = ChangeDisplayAsync(new(DisplayRuleAction.Place,row.ApplyWidgetId,row.BoundScreenId,target)),
                (only,home) => _ = ChangeDisplayAsync(new(only ? DisplayRuleAction.Restrict :
                    DisplayRuleAction.Clear,row.ApplyWidgetId,home)));
        if (offline || _screens.Count > 1 || NewWidgetsCard.Visibility == Visibility.Visible)
            host.Children.Add(button);
        return new SettingsCard
        {
            HeaderIcon = new FontIcon { Glyph = row.GroupMemberCount > 1 ? "\uF246" : "\uE8FD" },
            Header = row.GroupMemberCount > 1 ? row.ShortLabel : row.DisplayName,
            Description = description.Count == 0 ? null! : string.Join(" · ",description),
            HorizontalContentAlignment = HorizontalAlignment.Right,
            Content = host
        };
    }

    private async Task ChangeDisplayAsync(DisplayRuleChange request)
    {
        if (_displayBusy || !_widgetActions.IsHostAvailable) return;
        _displayBusy = true;
        _readVersion++;
        try
        {
            var result = await _widgetActions.DisplayRuleAsync(request);
            _temporary = result.Temporary.ToHashSet(StringComparer.Ordinal);
            if (request.Action == DisplayRuleAction.Locate) return;
            ShowStatus(InfoBarSeverity.Success, T(request.Action == DisplayRuleAction.Undo ?
                "Settings.Displays.MoveAll.Undone" : "DisplayScope.Updated"),string.Empty);
            if (result.Undo != 0)
            {
                var undo = new Button { Content=T("Settings.Displays.MoveAll.Undo") };
                undo.Click += (_,_) => _ = ChangeDisplayAsync(new(DisplayRuleAction.Undo,
                    Target:result.Undo.ToString(System.Globalization.CultureInfo.InvariantCulture)));
                DisplaysStatusInfo.ActionButton=undo;
            }
            DisplaysStatusInfo.StartBringIntoView();
        }
        catch (Exception)
        {
            ShowStatus(InfoBarSeverity.Warning, T(request.Action == DisplayRuleAction.Undo ?
                "Settings.Displays.MoveAll.Stale" : "DisplayScope.Failed"), string.Empty);
        }
        finally { _displayBusy = false; ScheduleRefresh(); }
    }

    private void EnableAdaptive_Click(object sender,RoutedEventArgs e) => _ = ChangeLegacyAsync(true, false);
    private void EnableAuto_Click(object sender,RoutedEventArgs e) => _ = ChangeLegacyAsync(false, false);

    private async Task ChangeLegacyAsync(bool layout, bool undo)
    {
        if (_displayBusy || !_widgetActions.IsHostAvailable) return;
        _displayBusy=true;
        try
        {
            await _widgetActions.ApplyLayoutPreferences(layout ?
                new LayoutPreferencesChange(AdaptiveDisplayLayout:!undo) :
                new LayoutPreferencesChange(DisconnectBehavior:undo ?
                    SettingsService.WidgetDisplayDisconnectCollapseToCapsule : SettingsService.WidgetDisplayDisconnectMoveToRemaining));
            await _widgetActions.RecalibrateDisplayLayoutAsync();
            ShowStatus(InfoBarSeverity.Success,T(undo ? "Settings.Displays.MoveAll.Undone" : "DisplayScope.Updated"),string.Empty);
            if (!undo)
            {
                var action = new Button { Content=T("Settings.Displays.MoveAll.Undo") };
                action.Click += (_,_) => _ = ChangeLegacyAsync(layout,true);
                DisplaysStatusInfo.ActionButton=action;
            }
        }
        catch (Exception) { ShowStatus(InfoBarSeverity.Error,T("DisplayScope.Failed"),string.Empty); }
        finally { _displayBusy=false; ScheduleRefresh(); }
    }
}
