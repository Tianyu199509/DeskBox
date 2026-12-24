using System.Collections.Specialized;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.ViewModels;

namespace DeskBox.Tests;

public sealed partial class ExplorerMenuTests
{
    [Theory]
    [InlineData("Kind")]
    [InlineData("DateModified")]
    [InlineData("DateAdded")]
    [InlineData("Custom")]
    public void RealDirectoriesAlwaysRemainLooseInAutomaticRules(string rule)
    {
        var folders = Enumerable.Range(1, 6).Select(i => new WidgetItem
            { IsFolder = true, Path = $"folder-{i}.pdf", ShellKind = "document" }).ToArray();
        var file = new WidgetItem { Path = "file.pdf" };
        var groups = WidgetStackGroupingService.Group([.. folders, file], rule,
            customRules: [new FileStackCustomRule { Id = "docs", Name = "Docs", Extensions = [".pdf"] }],
            unmatchedBehavior: SettingsService.FileStackUnmatchedOther);
        Assert.Equal(folders, groups.Where(g => !g.CanStack).SelectMany(g => g.Items));
        Assert.Same(file, Assert.Single(groups.Where(g => g.CanStack).SelectMany(g => g.Items)));
        Assert.Equal(folders.Length + 1, groups.Sum(g => g.Items.Count));
    }

    [Theory]
    [InlineData("Kind", true)]
    [InlineData("DateModified", true)]
    [InlineData("Custom", true)]
    [InlineData("Kind", false)]
    public async Task OnlyRootCanApplyAutomaticRules_ChildNavigationDoesNotEditPreference(
        string rule, bool global)
    {
        string dir = Path.Combine(_temp, "Work");
        foreach (var name in new[] { "child", "another", "docs.txt" })
        {
            string branch = Directory.CreateDirectory(Path.Combine(dir, name)).FullName;
            for (int i = 0; i < 4; i++)
                File.WriteAllText(Path.Combine(branch, $"child-{i}.txt"), "child");
            var nested = Directory.CreateDirectory(Path.Combine(branch, "nested")).FullName;
            for (int i = 0; i < 3; i++)
                File.WriteAllText(Path.Combine(nested, $"deep-{i}.txt"), "nested");
        }
        var settings = new SettingsService(Path.Combine(_temp, "settings"));
        using var vm = await CreateAsync(settings);
        settings.Settings.FileStackAutoStacking = global;
        settings.Settings.FileStackCustomRules = [new FileStackCustomRule
            { Id = "docs", Name = "Docs", Extensions = [".txt", ".csv"] }];
        vm.SetFileStackThresholdOverride(2);
        vm.SetFileStackGroupByOverride(rule);
        if (!global) vm.SetAutoStacking(true);
        Assert.True(vm.AutoStacking);
        Assert.Equal(3, vm.VisibleItems.Count(x => x.IsFolder));
        var parent = Assert.Single(vm.VisibleItems.OfType<WidgetStackItem>());
        Assert.Equal(2, parent.Members.Count);
        Assert.DoesNotContain(parent.Members, i => i.IsFolder);
        string? original = vm.Config.Metadata.GetValueOrDefault("ExplorerAutoStack");
        var events = new List<NotifyCollectionChangedAction>();
        vm.Items.CollectionChanged += (_, args) => events.Add(args.Action);
        Assert.True(await vm.NavigateIntoFolderAsync(vm.Items.Single(x => x.Name == "child")));
        Assert.Equal([NotifyCollectionChangedAction.Reset], events);
        Assert.False(vm.AutoStacking);
        Assert.Same(vm.Items, vm.VisibleItems);
        Assert.Equal(5, vm.VisibleItems.Count());
        Assert.Null(vm.FindStackByKey(parent.StackKey));
        Assert.All(vm.Items, item => Assert.False(item.IsShellKindLoaded));
        vm.SetGrouping(FileGrouping.Type);
        vm.SetAutoStacking(true);
        vm.SetAutoStacking(false);
        vm.SetAutoStacking(null);
        Assert.Equal(original, vm.Config.Metadata.GetValueOrDefault("ExplorerAutoStack"));
        Assert.Equal(FileGrouping.Type, vm.GroupBy);
        Assert.NotEmpty(vm.Sections);
        Assert.True(await vm.NavigateIntoFolderAsync(vm.Items.Single(i => i.IsFolder)));
        Assert.False(vm.AutoStacking);
        Assert.Equal(3, vm.VisibleItems.Count());
        Assert.True(await vm.NavigateUpAsync());
        Assert.Equal(FileGrouping.Type, vm.GroupBy);
        Assert.True(await vm.NavigateUpAsync());
        Assert.True(vm.AutoStacking);
        Assert.Equal(parent.StackKey, Assert.Single(vm.VisibleItems.OfType<WidgetStackItem>()).StackKey);
    }

    [Fact]
    public async Task ManualFolderMembershipAndOrdinaryGroupingSurviveRestartAndLegacyOrder()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_temp, "Work", "child")).FullName;
        var paths = new[] { "first.txt", "second.txt", "third.txt" }
            .Select(name => Path.Combine(folder, name)).ToArray();
        foreach (var path in paths) File.WriteAllText(path, "");
        Directory.CreateDirectory(Path.Combine(folder, "Nested"));
        string storage = Path.Combine(_temp, "settings");
        var settings = new SettingsService(storage);
        string key;
        using (var vm = await CreateAsync(settings))
        {
            vm.SetAutoStacking(true);
            vm.SetFileStackThresholdOverride(2);
            var savedOrder = new Dictionary<string, List<string>> { [folder] = ["Documents", "Folders"] };
            WidgetFileStackSettings.SetSubfolderDisplayOrders(vm.Config, savedOrder);
            await settings.SaveAsync();
        }
        using (var vm = await Reopen())
        {
            Assert.True(await vm.NavigateIntoFolderAsync(vm.Items.Single(i => i.IsFolder)));
            Assert.False(vm.AutoStacking);
            Assert.Equal(4, vm.VisibleItems.Count());
            Assert.Empty(vm.VisibleItems.OfType<WidgetStackItem>());
            Assert.True(vm.CreateManualStack([vm.Items.Single(i => i.IsFolder),
                vm.Items.Single(i => i.Path == paths[0])]));
            var manual = Assert.Single(vm.VisibleItems.OfType<WidgetStackItem>());
            Assert.True(manual.IsManual);
            key = manual.StackKey;
            vm.SetGrouping(FileGrouping.Type);
            Assert.True(await vm.NavigateUpAsync());
            Assert.True(vm.AutoStacking);
            Assert.Single(vm.VisibleItems.OfType<WidgetStackItem>());
            await settings.SaveAsync();
        }
        using (var vm = await Reopen())
        {
            Assert.True(await vm.NavigateIntoFolderAsync(vm.Items.Single(i => i.IsFolder)));
            Assert.Equal(FileGrouping.Type, vm.GroupBy);
            Assert.False(vm.AutoStacking);
            var manual = Assert.Single(vm.VisibleItems.OfType<WidgetStackItem>());
            Assert.Equal(key, manual.StackKey);
            Assert.Contains(manual.Members, item => item.IsFolder);
            vm.SelectFilter(vm.Sections.Single(g => g.Members.All(x => x.IsFolder)).Key);
            Assert.True(Assert.Single(vm.DisplayedItems).IsFolder);
            vm.SelectFilter(null);
            Assert.True(await vm.NavigateUpAsync());
            Assert.True(vm.AutoStacking);
        }

        async Task<WidgetViewModel> Reopen()
        {
            settings = new SettingsService(storage);
            await settings.LoadAsync();
            var files = new FileService();
            var vm = new WidgetViewModel(Assert.Single(settings.Settings.Widgets), files,
                TestOrganizerServices.Create(settings, files), settings, null);
            await vm.InitializeAsync();
            return vm;
        }
    }

    [Fact]
    public async Task InlineRootRestoresExpansionWithoutLeakingItsMembersIntoChild()
    {
        using var vm = await CreateAsync();
        vm.SetAutoStacking(true);
        vm.SetFileStackThresholdOverride(2);
        vm.SetFileStackOpenModeOverride(SettingsService.FileStackOpenModeInline);
        var parent = Assert.Single(vm.VisibleItems.OfType<WidgetStackItem>());
        vm.SetStackExpanded(parent, true);
        Assert.True(parent.IsExpanded);
        Assert.Equal(4, vm.RenderedItems.Count);
        Assert.True(await vm.NavigateIntoFolderAsync(vm.Items.Single(x => x.IsFolder)));
        Assert.Empty(vm.VisibleItems);
        Assert.Empty(vm.RenderedItems);
        Assert.Null(vm.GetExpandedStack());
        Assert.True(await vm.NavigateUpAsync());
        var restored = Assert.Single(vm.VisibleItems.OfType<WidgetStackItem>());
        Assert.NotSame(parent, restored);
        Assert.Equal(parent.StackKey, restored.StackKey);
        Assert.True(restored.IsExpanded);
        Assert.Equal(4, vm.RenderedItems.Count);
        vm.SetStackExpanded(restored, false);
        Assert.Equal(2, vm.RenderedItems.Count);
        Assert.DoesNotContain(vm.Items, item => item.IsStackChild);
    }

    [Fact]
    public async Task DisabledAutoPreferenceAndManualFolderMembersRemainIndependent()
    {
        string home = Directory.CreateDirectory(Path.Combine(_temp, "Work")).FullName;
        Directory.CreateDirectory(Path.Combine(home, "second"));
        var settings = new SettingsService(Path.Combine(_temp, "settings"));
        using var vm = await CreateAsync(settings);
        settings.Settings.FileStackAutoStacking = true;
        vm.SetFileStackThresholdOverride(2);
        vm.SetAutoStacking(false);
        Assert.Same(vm.Items, vm.VisibleItems);
        Assert.True(vm.CreateManualStack(vm.Items.Where(x => x.IsFolder).ToList()));
        var key = Assert.Single(vm.VisibleItems.OfType<WidgetStackItem>()).StackKey;
        Assert.StartsWith("Manual:", key);
        vm.SetAutoStacking(true);
        Assert.Equal(2, vm.VisibleItems.OfType<WidgetStackItem>().Count());
        Assert.All(vm.FindStackByKey(key)!.Members, item => Assert.True(item.IsFolder));
        vm.SetAutoStacking(false);
        Assert.Equal(key, Assert.Single(vm.VisibleItems.OfType<WidgetStackItem>()).StackKey);
        vm.SetFileStacksEnabledOverride(false);
        Assert.Empty(vm.VisibleItems.OfType<WidgetStackItem>());
        vm.SetFileStacksEnabledOverride(true);
        Assert.Equal(key, Assert.Single(vm.VisibleItems.OfType<WidgetStackItem>()).StackKey);
    }

    [Fact]
    public async Task ManualOnlyLargeChildUsesBoundedRenderWindowAndNoSecondSource()
    {
        string child = Directory.CreateDirectory(Path.Combine(_temp, "Work", "child")).FullName;
        for (int i = 0; i < 340; ++i) File.WriteAllText(Path.Combine(child, $"item-{i:D4}.txt"), "");
        using var vm = await CreateAsync();
        vm.SetAutoStacking(true);
        vm.SetFileStackThresholdOverride(2);
        Assert.True(await vm.NavigateIntoFolderAsync(vm.Items.Single(x => x.IsFolder)));
        Assert.Equal(340, vm.Items.Count);
        Assert.Same(vm.Items, vm.VisibleItems);
        Assert.InRange(vm.RenderedItems.Count, 1, 100);
        Assert.True(vm.CreateManualStack([vm.Items[1], vm.Items[2]]));
        Assert.Equal(339, vm.VisibleItems.Count());
        Assert.True(Assert.Single(vm.VisibleItems.OfType<WidgetStackItem>()).IsManual);
        Assert.True(await vm.NavigateUpAsync());
        Assert.Equal(2, vm.VisibleItems.Count());
        Assert.Equal(2, vm.RenderedItems.Count);
    }
}
