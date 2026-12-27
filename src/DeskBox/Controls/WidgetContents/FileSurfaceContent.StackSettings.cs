using DeskBox.Services;
using Microsoft.UI.Xaml.Controls;

namespace DeskBox.Controls.WidgetContents;

public sealed partial class FileSurfaceContent
{
    internal Flyout CreateStackSettingsPanel()
    {
        var vm = ViewModel;
        var directory = vm.CurrentFolderPath;
        bool Current() => !_isDisposed && IsLoaded && vm.IsAtMappedRoot && ReferenceEquals(vm, ViewModel) &&
            (directory == vm.CurrentFolderPath || FolderNavigationPathPolicy.ArePathsEqual(directory, vm.CurrentFolderPath));
        var panel = new WidgetQuickSettings(T("Widget.Stack.Menu"), T("Widget.FolderNavigation.Up"), Current);
        string follow = T("Widget.ChromeMode.System");
        bool Enabled() => vm.FileStacksEnabled;
        Task Apply(Action action)
        {
            ApplyStackProjectionChange(action);
            return Task.CompletedTask;
        }

        panel.AddSwitch(T("Settings.FileStacks.Title"), Enabled,
            enabled => ApplyStackProjectionChange(() => vm.SetFileStacksEnabledOverride(enabled)));
        panel.AddSwitch(T("Widget.Stack.Menu"), () => Enabled() && vm.AutoStacking,
            enabled => ApplyStackProjectionChange(() => vm.SetAutoStacking(enabled)));
        panel.AddSeparator();

        panel.AddChoice<string?>(T("Settings.FileStacks.OpenMode.Title"),
        [
            (null, follow),
            (SettingsService.FileStackOpenModeInline, T("Settings.FileStacks.OpenMode.Inline")),
            (SettingsService.FileStackOpenModePopover, T("Settings.FileStacks.OpenMode.Popover"))
        ], () => vm.FileStackOpenModeFollowsGlobal ? null : vm.FileStackOpenMode, mode =>
        {
            vm.SetFileStackOpenModeOverride(mode);
            return Task.CompletedTask;
        });

        panel.AddChoice<string?>(T("Settings.FileStacks.GroupBy.Title"),
        [
            (null, follow),
            (SettingsService.FileStackGroupByKind, T("Settings.FileStacks.GroupBy.Kind")),
            (SettingsService.FileStackGroupByDateModified, T("Settings.FileStacks.GroupBy.DateModified")),
            (SettingsService.FileStackGroupByCustom, T("Settings.FileStacks.GroupBy.Custom"))
        ], () => vm.FileStackGroupByFollowsGlobal ? null : vm.FileStackGroupBy,
            mode => Apply(() => vm.SetFileStackGroupByOverride(mode)));

        string Threshold(int value) => _localizationService.Format("Settings.FileStacks.Threshold.Option", value);
        panel.AddChoice<int?>(T("Settings.FileStacks.Threshold.Title"),
            [(null, follow), (2, Threshold(2)), (3, Threshold(3)), (5, Threshold(5))],
            () => vm.FileStackThresholdFollowsGlobal ? null : vm.FileStackThreshold,
            value => Apply(() => vm.SetFileStackThresholdOverride(value)), Enabled);

        panel.AddChoice<string?>(T("Settings.FileStacks.OrderBy.Title"),
        [
            (null, follow),
            (SettingsService.FileStackOrderByWidget, T("Settings.FileStacks.OrderBy.Widget")),
            (SettingsService.FileStackOrderByName, T("Settings.FileStacks.OrderBy.Name")),
            (SettingsService.FileStackOrderByDateAdded, T("Settings.FileStacks.OrderBy.DateAdded")),
            (SettingsService.FileStackOrderByDateModified, T("Settings.FileStacks.OrderBy.DateModified"))
        ], () => vm.FileStackOrderByFollowsGlobal ? null : vm.FileStackOrderBy,
            order => Apply(() => vm.SetFileStackOrderByOverride(order)), Enabled);

        panel.AddSeparator();
        panel.AddPage(T("Widget.Stack.RestoreGroups"), "\uE8EE", () =>
        {
            var list = new StackPanel { Width = 312, Spacing = 6 };
            var names = WidgetFileStackSettings.GetStackNameOverrides(vm.Config);
            foreach (string key in WidgetFileStackSettings.GetDisabledStacks(vm.Config))
            {
                var item = new Button
                {
                    Content = GetDisabledStackDisplayName(key, names),
                    HorizontalAlignment = Microsoft.UI.Xaml.HorizontalAlignment.Stretch
                };
                item.Click += (_, _) =>
                {
                    if (!panel.IsActive || !item.IsLoaded) return;
                    ApplyStackProjectionChange(() => vm.SetStackDisabled(key, false));
                    panel.GoBack();
                };
                list.Children.Add(item);
            }
            return list;
        }, () => vm.HasDisabledStacks);
        panel.AddLink(T("Settings.FileStacks.Custom.Rules.Title") + "…", "\uE713", () =>
        {
            panel.Flyout.Hide();
            OpenStackRules();
        }, drillIn: false);
        panel.AddLink(T("Widget.Stack.FollowDefaults"), "\uE72C", () =>
        {
            ApplyStackProjectionChange(() =>
            {
                vm.ClearFileStackOverrides();
                vm.SetAutoStacking(null);
            });
            panel.Refresh();
        }, drillIn: false, visible: () => !vm.FileStacksFollowGlobalDefaults ||
            vm.Config.Metadata.ContainsKey("ExplorerAutoStack"));
        return panel.Flyout;
    }
}
