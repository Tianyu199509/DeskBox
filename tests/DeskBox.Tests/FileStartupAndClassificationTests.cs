using System.Collections.Specialized;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.ViewModels;

namespace DeskBox.Tests;

public sealed class FileStartupAndClassificationTests
{
    [Fact]
    public void KnownTypesDoNotOpenFilesAndProviderSpecificResultsStayPerItem()
    {
        var catalog = new FileKindCatalog(new(StringComparer.OrdinalIgnoreCase)
        {
            [".jpeg"] = "picture", [".mp4"] = "video", [".foo"] = "document"
        }, new(StringComparer.OrdinalIgnoreCase) { ".foo", ".mp4", ".custom" });
        Assert.Equal(new FileKindCatalog.Decision("picture", false), catalog.Resolve(@"D:\a.JPEG"));
        Assert.False(catalog.Resolve(@"D:\a.mp4").RequiresInstance);
        Assert.False(catalog.Resolve(@"D:\a.ini").RequiresInstance);
        Assert.True(catalog.Resolve(@"D:\a.custom").RequiresInstance);
        Assert.True(catalog.Resolve(@"D:\a.foo").RequiresInstance);
        Assert.True(catalog.Resolve(@"D:\a").RequiresInstance);
        var item = new WidgetItem { Path = @"D:\a.foo", ShellKind = "music" };
        Assert.Equal(WidgetStackCategory.Audio, WidgetStackGroupingService.ResolveCategory(item, "Kind"));
        Assert.Equal("document", catalog.Resolve(@"D:\b.foo").Kind);
    }

    [Fact]
    public async Task ClassificationHonorsCancellationBeforeOpeningThePropertyStore()
    {
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            FileService.ReadInstanceKindAsync(@"D:\sample.custom", false, "", cancelled.Token));
        Assert.Equal("document", await FileService.ReadInstanceKindAsync(@"\\offline\folder\a.custom",
            false, "document", default));
    }

    [Fact]
    public void BaselineDisplaySignalDoesNotTriggerRecoveryButRealTransitionsDo()
    {
        var display = new DisplayRecoveryState();
        Assert.False(display.RequiresRecovery("display-power-on"));
        Assert.False(display.RequiresRecovery("display-power-off"));
        Assert.True(display.RequiresRecovery("display-power-on"));
        Assert.True(display.RequiresRecovery("session-unlocked"));
        Assert.True(display.RequiresRecovery("resume"));
        Assert.True(display.RequiresRecovery("explorer-restart"));
        var unknown = new DisplayRecoveryState();
        unknown.FinishRegistration();
        Assert.True(unknown.RequiresRecovery("display-power-on"));
        var earlySleep = new DisplayRecoveryState();
        Assert.False(earlySleep.RequiresRecovery("display-power-off"));
        Assert.True(earlySleep.RequiresRecovery("display-power-on"));
    }

    [Fact]
    public async Task RecoveryCoalescesBeforeStartAndPreservesSignalsWhileBusy()
    {
        List<RecoveryScope> runs = [];
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var queue = new LifecycleRecovery(async scope =>
        {
            runs.Add(scope);
            started.TrySetResult();
            await resume.Task;
        }, TimeSpan.FromSeconds(30));
        var drain = queue.Request(RecoveryScope.Calendar);
        Assert.Same(drain, queue.Request(RecoveryScope.Files, immediate: true));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Same(drain, queue.Request(RecoveryScope.All));
        resume.SetResult();
        await drain.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(new[] { RecoveryScope.Calendar | RecoveryScope.Files, RecoveryScope.All }, runs);
    }

    [Fact]
    public void PopoverMarshalsOnlyTheStockCollectionAndReusesUnchangedSources()
    {
        var file = File.ReadAllText(TestPaths.FromRepository(
            "src/DeskBox/Controls/WidgetContents/FileSurfaceContent.StackPopover.cs"));
        Assert.Contains("new ObservableCollection<WidgetItem>(_stackPopoverMembers)", file);
        Assert.Contains("!ReferenceEquals(_boundPopoverMembers, _stackPopoverMembers)", file);
        Assert.DoesNotContain("FileItemCollection _stackPopoverItems", file);
        Assert.Contains("_stackPopoverItemsView.ItemsSource is null", file);
        Assert.Contains("switchingStacks || (changed && host.HasPresented)", file);
    }

    [Fact]
    public void ShortPopoverParkingChecksCloakAndForegroundAndCannotHideReopenedHost()
    {
        var file = File.ReadAllText(TestPaths.FromRepository(
            "src/DeskBox/Views/StackPopoverHostWindow.cs"));
        Assert.Contains("cloaked && _appWindow.IsVisible && Win32Helper.IsWindowCloaked(WindowHandle)", file);
        Assert.Contains("Win32Helper.GetForegroundWindow() != WindowHandle", file);
        Assert.Contains("!_closed && !_isPreparing && !_isShown && _appWindow.IsVisible", file);
        Assert.Contains("parking.Tick -= EndParking;", file);
        Assert.Contains("_parkTimer.IsRepeating = false;", file);
    }

    [Fact]
    public void FirstPopoverCellReceivesLayoutBeforeItsLoadedEvent()
    {
        var file = File.ReadAllText(TestPaths.FromRepository(
            "src/DeskBox/Controls/WidgetContents/FileSurfaceContent.Opening.cs"));
        var start = file.IndexOf("private void ItemSurface_DataContextChanged(", StringComparison.Ordinal);
        var end = file.IndexOf("ApplyOpeningStateToSurface(surface);", start, StringComparison.Ordinal);
        Assert.Contains("surface.LayoutContext ??= ViewModel;", file[start..end]);
    }
}
