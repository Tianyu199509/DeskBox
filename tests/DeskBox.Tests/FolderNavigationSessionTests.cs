using DeskBox.Models;
using DeskBox.Services;
using DeskBox.ViewModels;
using System.Collections.ObjectModel;

namespace DeskBox.Tests;

public sealed class FolderNavigationSessionTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "DeskBox.Tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task EachNavigationPublishesOneCompletePageAndSameFolderRefreshKeepsIdentity()
    {
        string root = Directory.CreateDirectory(Path.Combine(_temp, "root")).FullName;
        string child = Directory.CreateDirectory(Path.Combine(root, "child")).FullName;
        for (int i = 0; i < 420; i++) File.WriteAllText(Path.Combine(child, $"file{i}.txt"), "");
        using var vm = await CreateAsync(root);
        vm.SetViewportMinimum(45);
        var notifications = new List<int>();
        var oldPage = vm.RenderedItems;
        int mutations = 0;
        oldPage.CollectionChanged += (_, _) => mutations++;
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(WidgetViewModel.RenderedItems)) notifications.Add(vm.RenderedItems.Count);
        };

        Assert.True(await vm.NavigateIntoFolderAsync(vm.Items.Single()));
        Assert.Equal(45, Assert.Single(notifications));
        Assert.Equal(0, mutations);
        Assert.NotSame(oldPage, vm.RenderedItems);
        var childPage = Assert.IsType<ObservableCollection<WidgetItem>>(vm.RenderedItems);
        Assert.Equal(420, vm.Items.Count);
        Assert.Same(vm.Items[44], vm.RenderedItems[44]);
        var first = vm.Items[0];
        first.IsCut = first.IsSelected = true;
        notifications.Clear();
        await vm.RefreshFolderContentsAsync();
        Assert.Same(first, vm.RenderedItems[0]);
        Assert.True(first.IsCut && first.IsSelected);
        Assert.Empty(notifications);
        Assert.Same(childPage, vm.RenderedItems);

        vm.EnsureRenderWindowCoversViewport(420);
        vm.FolderSession.Save(child, new FolderViewport(first.Path, 0, 0, 0, 450, false));
        notifications.Clear();
        Assert.True(await vm.NavigateUpAsync());
        Assert.Equal(1, Assert.Single(notifications));
        Assert.IsType<ObservableCollection<WidgetItem>>(vm.RenderedItems);
        Assert.Equal(child, vm.RenderedItems.Single().Path);
        Assert.True(vm.Config.FileAddedAtByPath.ContainsKey(first.Path));
        notifications.Clear();
        Assert.True(await vm.NavigateIntoFolderAsync(vm.Items.Single()));
        Assert.Equal(45, Assert.Single(notifications));
        Assert.Equal(first.AddedAt, vm.Items[0].AddedAt);
    }

    [Fact]
    public async Task EmptyAndUnavailableDirectoriesHaveDistinctCommitSemantics()
    {
        string root = Directory.CreateDirectory(Path.Combine(_temp, "root")).FullName;
        string child = Directory.CreateDirectory(Path.Combine(root, "empty")).FullName;
        using var vm = await CreateAsync(root);
        var folder = vm.Items.Single();
        var changes = new List<int>();
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(WidgetViewModel.RenderedItems)) changes.Add(vm.RenderedItems.Count);
        };
        Directory.Move(child, Path.Combine(_temp, "away"));
        Assert.False(await vm.NavigateIntoFolderAsync(folder));
        Assert.Empty(changes);
        Assert.Same(folder, vm.RenderedItems.Single());
        Directory.Move(Path.Combine(_temp, "away"), child);
        Assert.True(await vm.NavigateIntoFolderAsync(folder));
        Assert.Equal(0, Assert.Single(changes));
        Assert.True(await vm.NavigateUpAsync());
        Assert.Equal(child, vm.RenderedItems.Single().Path);
    }

    [Fact]
    public void BottomAnchorOnlyFollowsTheEndOfACompleteUnchangedTail()
    {
        Assert.False(FolderViewport.IsAtEnd(0, 0, false));
        Assert.False(FolderViewport.IsAtEnd(499, 500, true));
        Assert.False(FolderViewport.IsAtEnd(401, 500, false));
        Assert.True(FolderViewport.IsAtEnd(499.8, 500, false));
        var bottom = new FolderViewport("tail", 419, 300, 14000, 475, true, AtEnd: true);
        Assert.True(bottom.RestoreEnd(419, 420));
        Assert.False(bottom.RestoreEnd(419, 421));
        Assert.False((bottom with { AtEnd = false }).RestoreEnd(419, 420));
        WidgetItem[] rows = [new() { Path = "first" }, new() { Path = "tail", IsFolder = true }];
        var focusShift = new FolderViewport("first", 0, 0, 1, 475, true);
        var restored = FolderViewport.ResolveReturn(focusShift, rows, "TAIL");
        Assert.NotNull(restored);
        Assert.Same(rows[1], restored.Locate(rows).Item);
        Assert.True(restored.RestoreEnd(1, rows.Length));
        Assert.Same(focusShift, FolderViewport.ResolveReturn(focusShift, rows, "first"));
        Assert.Same(focusShift, FolderViewport.ResolveReturn(focusShift, rows, null));
    }

    [Fact]
    public void ViewportTracksMovedAnchorsWithoutRetainingTheWholeScrollRange()
    {
        var items = Enumerable.Range(0, 10000).Select(i => new WidgetItem { Path = $"file{i}" }).ToArray();
        var saved = new FolderViewport("FILE9000", 9000, -6, 15000, 400, false);
        Assert.Equal(9042, saved.RequiredPrefix(items, 42));
        (items[9000], items[17]) = (items[17], items[9000]);
        Assert.Same(items[17], saved.Locate(items).Item);
        Assert.Equal(59, saved.RequiredPrefix(items, 42));
        Assert.Equal((null, 2), saved.Locate(items[..3]));
        Assert.Equal((null, 0), saved.Locate([]));
    }

    [Theory]
    [InlineData(@"C:\Work\file.pdf", true)]
    [InlineData(@"c:\work\Sub\file.pdf", false)]
    [InlineData(@"C:\Worker\file.pdf", false)]
    [InlineData(@"C:\Public\file.pdf", true)]
    [InlineData(@"C:/Work/file.pdf", true)]
    public void AddedTimesOnlyPruneDirectChildrenOfConfirmedDirectories(string path, bool expected)
    {
        Assert.Equal(expected, WidgetViewModel.IsInAddedAtScope(path, [@"C:\Work", @"C:\Public"]));
    }

    [Fact]
    public void Layout_UsesMeasuredTitleSpaceAndReservesTheLeafBeforeAncestors()
    {
        var first = FolderPathLayout.Calculate([38, 82], 152, 14, 220);
        Assert.True(first.Inline);
        Assert.Equal(82, first.LeafWidth);
        var largeText = FolderPathLayout.Calculate([48, 114], 152, 14, 220);
        Assert.False(largeText.Inline);
        Assert.Equal(114, largeText.LeafWidth);
        var deep = FolderPathLayout.Calculate([38, 86, 30], 153, 14, 220);
        Assert.Equal(FolderPathForm.Trail, deep.Form);
        Assert.Equal(32, deep.LeafWidth);
        Assert.True(FolderPathLayout.Calculate([38, 86, 30], 310, 14, 300).Inline);
        var hidden = FolderPathLayout.Calculate([38, 86, 30], 0, 14, 220);
        Assert.False(hidden.Inline);
        Assert.Equal(FolderPathForm.Trail, hidden.Form);
        var narrow = FolderPathLayout.Calculate([30, 330, 222, 150], 0, 16, 160);
        Assert.False(narrow.Inline);
        Assert.Equal(FolderPathForm.Short, narrow.Form);
        Assert.True(narrow.ShowMenu);
        Assert.Equal(96, narrow.LeafWidth);
    }

    [Theory]
    [InlineData(102)]
    [InlineData(118)]
    [InlineData(120)]
    [InlineData(136)]
    public void NarrowRow_PreservesCurrentFolderAndReachableAncestors(double available)
    {
        var picture = FolderPathLayout.Calculate([39, 86, 31], 50, 16, available);
        Assert.Equal(FolderPathForm.Short, picture.Form);
        Assert.True(picture.ShowMenu);
        Assert.True(picture.LeafWidth >= 32);
        var longName = FolderPathLayout.Calculate([39, 86, 31, 155], 50, 16, available);
        Assert.True(longName.LeafWidth >= 56);
        Assert.True(longName.ShowMenu);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EveryRowWidth_PreservesHitSizeAndStaysWithinBudget(bool touch)
    {
        double action = touch ? 40 : 32;
        for (int width = 20; width <= 520; width++)
        {
            foreach (var trail in new double[][] { [40, 24], [40, 87, 24], [40, 150, 70, 190] })
            {
                var layout = FolderPathLayout.Calculate(trail, 0, 16, width, touch);
                Assert.Equal(action, layout.ActionWidth);
                Assert.True(layout.LeafWidth >= Math.Min(width, action));
                double used = layout.LeafWidth + (layout.Form switch
                {
                    FolderPathForm.Combined => 0,
                    FolderPathForm.Short => action * (layout.ShowMenu ? 2 : 1),
                    FolderPathForm.Trail => action + (trail.Length - 1) * FolderPathLayout.Chevron +
                        trail[1..^1].Sum(w => Math.Max(action, w)),
                    _ => throw new InvalidOperationException()
                });
                Assert.InRange(used, 1, width);
            }
        }
        Assert.False(FolderPathLayout.Calculate([40, 24], 320, 16, 240, touch, retry: true).Inline);
    }

    [Fact]
    public void Drop_RetainsExplicitTargetAndRejectsMissingOrReboundFolders()
    {
        var root = Directory.CreateDirectory(Path.Combine(_temp, "Work")).FullName;
        var parent = Directory.CreateDirectory(Path.Combine(root, "Assets")).FullName;
        var child = Directory.CreateDirectory(Path.Combine(parent, "Images")).FullName;
        var drop = new FolderNavigationDrop(new FolderLocation(parent, "Assets"), root);
        Assert.True(FolderNavigationDrop.IsStationary(101, 105, 100, 100));
        Assert.False(FolderNavigationDrop.IsStationary(106, 103, 100, 100));
        Assert.Equal(parent, drop.Path);
        Assert.True(drop.IsAvailable(root));
        Assert.False(drop.IsAvailable(child));
        Assert.False(new FolderNavigationDrop(new FolderLocation(_temp, "outside"), root).IsAvailable(root));
        Directory.Move(parent, Path.Combine(_temp, "Moved"));
        Assert.False(drop.IsAvailable(root));
    }

    [Fact]
    public async Task SwitchToExplorer_OfflineRootPreservesNavigationAndHistoryUntilRetryCommits()
    {
        string root = Directory.CreateDirectory(Path.Combine(_temp, "Work")).FullName;
        string child = Directory.CreateDirectory(Path.Combine(root, "Assets")).FullName;
        Directory.CreateDirectory(Path.Combine(child, "Images"));
        using var vm = await CreateAsync(root);
        Assert.True(await vm.NavigateIntoFolderAsync(vm.Items.Single()));
        string offline = Path.Combine(_temp, "offline");
        Directory.Move(root, offline);
        FileWidgetFolderOpenBehaviorNames.SetOverride(vm.Config, FileWidgetFolderOpenBehaviorNames.Explorer);
        Assert.False(await vm.RefreshFolderOpenBehaviorAsync());
        Assert.True(vm.IsFolderReturnPending);
        Assert.True(vm.CanNavigateUp);
        Assert.Equal(child, vm.CurrentFolderPath);
        Assert.Equal(root, vm.FolderSession.Peek(false));
        Assert.Equal(2, vm.FolderTrail.Count);
        Assert.Equal("Images", vm.Items.Single().Name);
        Assert.False(await vm.NavigateIntoFolderAsync(vm.Items.Single()));
        Directory.Move(offline, root);
        var first = vm.RefreshFolderOpenBehaviorAsync();
        var second = vm.RefreshFolderOpenBehaviorAsync();
        Assert.True(await first);
        Assert.True(await second);
        Assert.False(vm.IsFolderReturnPending);
        Assert.True(vm.IsAtMappedRoot);
        Assert.False(vm.CanNavigateUp);
        Assert.Null(vm.FolderSession.Peek(false));
        Assert.Equal("Assets", vm.Items.Single().Name);
    }

    [Fact]
    public void Trail_UsesWidgetAliasAndRejectsSiblingAndTraversalPaths()
    {
        var trail = FolderNavigationSession.Trail(@"C:\Original", "Work", @"C:\Original\海外人物素材\图片");
        Assert.Equal(["Work", "海外人物素材", "图片"], trail.Select(t => t.Name));
        Assert.Equal(@"C:\Original\海外人物素材", trail[1].Path);
        Assert.Empty(FolderNavigationSession.Trail(@"C:\Original", "Work", @"C:\Original-2\图片"));
        Assert.Empty(FolderNavigationSession.Trail(@"C:\Original", "Work", @"C:\Original\..\Other"));
    }

    [Fact]
    public void Positions_AreBoundedScopedAndIndependent()
    {
        var session = new FolderNavigationSession();
        session.Bind(_temp);
        var position = new FolderViewport("photo", 451, -5, 4200, 200, false);
        for (int i = 0; i <= FolderNavigationSession.Capacity; i++)
        {
            session.Save(i.ToString(), position);
        }
        Assert.Null(session.Position("0"));
        Assert.Equal(position, session.Position("1"));
        session.Bind(_temp.ToUpperInvariant());
        Assert.Equal(position, session.Position("1"));
        session.Bind(_temp + "-new");
        Assert.Null(session.Position("1"));
    }

    [Fact]
    public async Task History_TracksJumpsInsteadOfParents_AndDiscardsForwardBranch()
    {
        string root = Directory.CreateDirectory(Path.Combine(_temp, "root")).FullName;
        string source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
        string parent = Directory.CreateDirectory(Path.Combine(root, "assets")).FullName;
        string photos = Directory.CreateDirectory(Path.Combine(parent, "photos")).FullName;
        using var vm = await CreateAsync(root);
        Assert.True(await vm.NavigateIntoFolderAsync(vm.Items.Single(i => i.Path == source)));
        Assert.True(await vm.NavigateIntoFolderAsync(new WidgetItem { Path = photos, Name = "photos", IsFolder = true }));
        Assert.False(await vm.NavigateToAncestorAsync(source, () => { }));
        Assert.True(await vm.NavigateHistoryAsync(false, () => { }));
        Assert.Equal(source, vm.CurrentFolderPath);
        Assert.True(await vm.NavigateHistoryAsync(true, () => { }));
        Assert.Equal(photos, vm.CurrentFolderPath);
        Assert.True(await vm.NavigateUpAsync());
        Assert.Equal(parent, vm.CurrentFolderPath);
        Assert.True(await vm.NavigateHistoryAsync(false, () => { }));
        Assert.True(await vm.NavigateToAncestorAsync(root, () => { }));
        Assert.Null(vm.FolderSession.Peek(true));
        Assert.Equal(root, vm.CurrentFolderPath);
        Assert.True(await vm.NavigateHistoryAsync(false, () => { }));
        Assert.Equal(photos, vm.CurrentFolderPath);

        FileWidgetFolderOpenBehaviorNames.SetOverride(vm.Config, FileWidgetFolderOpenBehaviorNames.Explorer);
        await vm.RefreshFolderOpenBehaviorAsync();
        Assert.True(vm.IsAtMappedRoot);
        Assert.Null(vm.FolderSession.Peek(false));
        Assert.Null(vm.FolderSession.Peek(true));
    }

    [Fact]
    public async Task DeletedHistoryEntry_IsSkipped_AndFailedNavigationDoesNotAdvanceHistory()
    {
        string root = Directory.CreateDirectory(Path.Combine(_temp, "root")).FullName;
        string parent = Directory.CreateDirectory(Path.Combine(root, "parent")).FullName;
        string deleted = Directory.CreateDirectory(Path.Combine(parent, "deleted")).FullName;
        using var vm = await CreateAsync(root);
        Assert.True(await vm.NavigateIntoFolderAsync(vm.Items.Single()));
        Assert.True(await vm.NavigateIntoFolderAsync(vm.Items.Single()));
        Assert.True(await vm.NavigateToAncestorAsync(root, () => { }));
        Directory.Delete(deleted);
        Assert.False(await vm.NavigateIntoFolderAsync(new WidgetItem { IsFolder = true, Path = deleted }));
        Assert.Equal(deleted, vm.FolderSession.Peek(false));
        Assert.True(await vm.NavigateHistoryAsync(false, () => { }));
        Assert.Equal(parent, vm.CurrentFolderPath);
        Assert.Equal(root, vm.MappedFolderPath);
        Assert.True(await vm.NavigateHistoryAsync(true, () => { }));
        Assert.Equal(root, vm.CurrentFolderPath);
    }

    [Fact]
    public async Task Refresh_MissingBranch_RecoversNearestExistingAncestorWithoutChangingTheMapping()
    {
        string root = Directory.CreateDirectory(Path.Combine(_temp, "root")).FullName;
        string parent = Path.Combine(root, "assets");
        string removed = Path.Combine(parent, "branch");
        Directory.CreateDirectory(Path.Combine(removed, "leaf"));
        using var vm = await CreateAsync(root);
        for (int i = 0; i < 3; i++)
        {
            Assert.True(await vm.NavigateIntoFolderAsync(vm.Items.Single()));
        }
        Directory.Move(removed, Path.Combine(_temp, "outside"));
        await vm.RefreshFolderContentsAsync();
        Assert.Equal(parent, vm.CurrentFolderPath);
        Assert.Equal(root, vm.MappedFolderPath);
        Assert.Equal(["Work", "assets"], vm.FolderTrail.Select(x => x.Name));
        Assert.Empty(vm.Items);
        Assert.True(await vm.NavigateHistoryAsync(false, () => { }));
        Assert.True(vm.IsAtMappedRoot);
    }

    private async Task<WidgetViewModel> CreateAsync(string root)
    {
        var settings = new SettingsService(Path.Combine(_temp, "settings"));
        await settings.LoadAsync();
        var files = new FileService();
        var config = new WidgetConfig { Name = "Work", MappedFolderPath = root, FollowsDefaultStoragePath = false };
        FileWidgetFolderOpenBehaviorNames.SetOverride(config, FileWidgetFolderOpenBehaviorNames.Embedded);
        settings.Settings.Widgets.Add(config);
        var vm = new WidgetViewModel(config, files, TestOrganizerServices.Create(settings, files), settings, dispatcherQueue: null);
        await vm.InitializeAsync();
        return vm;
    }

    public void Dispose()
    {
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }
}
