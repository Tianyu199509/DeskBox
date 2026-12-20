using DeskBox.Models;
using DeskBox.Services;
using DeskBox.ViewModels;

namespace DeskBox.Tests;

public sealed class UpgradeFileVisibilityTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("DeskBox-UpgradeVisibility-");

    private static WidgetItem FileItem(string path) =>
        new() { Name = Path.GetFileNameWithoutExtension(path), Path = path };

    [Theory]
    [InlineData((int)FolderSnapshotStatus.Unavailable)]
    [InlineData((int)FolderSnapshotStatus.AccessDenied)]
    [InlineData((int)FolderSnapshotStatus.Partial)]
    public void OneDesktopUnavailableDoesNotHideOtherDesktop(int status)
    {
        var user = new FolderEnumerationResult(FolderSnapshotStatus.SuccessWithItems,
            [FileItem(@"C:\User\Report.pdf"), FileItem(@"C:\User\Report.xlsx")]);
        var unavailable = new FolderEnumerationResult((FolderSnapshotStatus)status, [FileItem(@"C:\Public\torn.lnk")]);
        var result = DesktopFolderSnapshot.Combine(@"C:\User", user, @"C:\Public", unavailable,
            [FileItem(@"C:\Public\Tools.lnk"), FileItem(@"C:\Elsewhere\Wrong.pdf")]);
        Assert.Equal([@"C:\User"], result.ConfirmedRoots);
        Assert.Equal(3, result.Items.Count);
        Assert.Contains(result.Items, item => item.Path == @"C:\Public\Tools.lnk");
        Assert.Equal(2, DesktopFolderSnapshot.Combine(@"C:\User", user, @"C:\Public", unavailable, []).Items.Count);
        Assert.Equal(2, DesktopFolderSnapshot.Combine(@"C:\Public", unavailable, @"C:\User", user, []).Items.Count);
    }

    [Fact]
    public void DesktopRecoveryRestoresPublicSlotAndKeepsReorderWhileOffline()
    {
        var a = FileItem(@"C:\User\A.txt");
        var b = FileItem(@"C:\User\B.txt");
        var shared = FileItem(@"C:\Public\P.txt");
        WidgetItemConfig[] saved = [new() { Path = shared.Path, SortOrder = 0 },
            new() { Path = a.Path, SortOrder = 1 }, new() { Path = b.Path, SortOrder = 2 }];
        var user = new FolderEnumerationResult(FolderSnapshotStatus.SuccessWithItems, [a, b]);
        var offline = new FolderEnumerationResult(FolderSnapshotStatus.Unavailable, []);
        var partial = DesktopFolderSnapshot.Combine(@"C:\User", user, @"C:\Public", offline, []);
        var full = DesktopFolderSnapshot.Combine(@"C:\User", user, @"C:\Public",
            new(FolderSnapshotStatus.SuccessWithItems, [shared]), partial.Items);
        var order = DesktopFolderSnapshot.RestoreMissingSlots(partial.Items.Reverse(), saved);
        Assert.Equal([shared, b, a], WidgetManualOrderPolicy.Reconcile(
            full.Items, order, saved, item => item.Path));
        var empty = DesktopFolderSnapshot.Combine(@"C:\User",
            new(FolderSnapshotStatus.SuccessEmpty, []), @"C:\Public", offline, partial.Items);
        Assert.Empty(empty.Items);
        Assert.Single(empty.ConfirmedRoots);
    }

    [Fact]
    public async Task AChangeDuringFirstEnumerationGetsOneStableRetry()
    {
        int count = 0;
        Task<FolderEnumerationResult> Read() => Task.FromResult(++count == 1
            ? new FolderEnumerationResult(FolderSnapshotStatus.Partial, [])
            : new FolderEnumerationResult(FolderSnapshotStatus.SuccessWithItems, [FileItem(@"C:\User\A.jpg")]));
        var result = await DesktopFolderSnapshot.ReadStableAsync(Read, default);
        Assert.Single(result.Items);
        Assert.Equal(2, count);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => DesktopFolderSnapshot.ReadStableAsync(Read, new CancellationToken(true)));
        Assert.Equal(2, count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DirectSchema19FolderRemainsBoundAcrossUnavailableVolumeAndRestart(bool managed)
    {
        var data = _root.CreateSubdirectory("data").FullName;
        var storage = _root.CreateSubdirectory("storage");
        string folder = storage.CreateSubdirectory("已有资料").FullName;
        string jsonRoot = System.Text.Json.JsonEncodedText.Encode(storage.FullName).ToString();
        string jsonPath = System.Text.Json.JsonEncodedText.Encode(folder).ToString();
        string payload = Path.Combine(folder, "报告.txt");
        File.WriteAllText(payload, "keep");
        File.WriteAllText(Path.Combine(data, "settings.json"), $$"""{"schemaVersion":19,"defaultManagedStorageRootPath":"{{jsonRoot}}"}""");
        File.WriteAllText(Path.Combine(data, "widget-layout.json"),
            $$"""{"schemaVersion":3,"layout":{"widgets":[{"id":"original","name":"资料","widgetKind":"File","mappedFolderPath":"{{jsonPath}}","followsDefaultStoragePath":{{(managed ? "true" : "false")}}}] } }""");
        Directory.Move(folder, folder + "-offline");
        var settings = new SettingsService(data);
        await settings.LoadAsync();
        var files = new FileService();
        var widget = Assert.Single(settings.Settings.Widgets, w => w.Id == "original");
        using var vm = new WidgetViewModel(widget, files, TestOrganizerServices.Create(settings, files), settings, dispatcherQueue: null);
        await vm.InitializeAsync();
        Assert.False(Directory.Exists(folder));
        Assert.Equal(folder, widget.MappedFolderPath);
        Directory.Move(folder + "-offline", folder);
        await vm.RefreshFolderContentsAsync();
        Assert.Equal(payload, Assert.Single(vm.Items).Path);
        await settings.SaveAsync();
        var next = new SettingsService(data);
        await next.LoadAsync();
        Assert.Equal(folder, Assert.Single(next.Settings.Widgets, w => w.Id == "original").MappedFolderPath);
        Assert.Equal("keep", File.ReadAllText(payload));
    }

    public void Dispose() => _root.Delete(true);
}
