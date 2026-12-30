namespace DeskBox.Tests;

public sealed class StackPopoverFirstFrameContractTests
{
    [Fact]
    public void SwitchingStacks_DiscardsParkedFrameAndWaitsForNewPresentation()
    {
        string source = ReadRepositoryFile(
            "src/DeskBox/Controls/WidgetContents/FileSurfaceContent.StackPopover.cs");

        Assert.Contains(
            "bool switchingStacks =",
            source,
            StringComparison.Ordinal);
        Assert.Contains(
            "QueueStackPopoverRevealAfterContentCommit(",
            source,
            StringComparison.Ordinal);
        Assert.Contains(
            "CompositionTarget.Rendering += _stackPopoverRevealRenderingHandler",
            source,
            StringComparison.Ordinal);
        Assert.Contains(
            "if (++_stackPopoverRevealFrameCount < 3)",
            source,
            StringComparison.Ordinal);
        Assert.Contains(
            "CompleteStackPopoverReveal(host, generation, stackKey)",
            source,
            StringComparison.Ordinal);

        int discard = source.IndexOf("host.BeginSnapshotChange();", StringComparison.Ordinal);
        var host = ReadRepositoryFile("src/DeskBox/Views/StackPopoverHostWindow.cs");
        var invalidate = SliceBetween(host, "internal void BeginSnapshotChange()", "internal void PrepareForShow(");
        Assert.Contains("_parkTimer?.Stop();", invalidate);
        Assert.Contains("_appWindow.Hide();", invalidate);
        int replace = source.IndexOf("_stackPopoverItemsView.ItemsSource = _stackPopoverItems;", StringComparison.Ordinal);
        int prepare = source.IndexOf("host.PrepareForShow(_stackPopoverScreenBounds);", StringComparison.Ordinal);
        int fence = source.IndexOf("QueueStackPopoverRevealAfterContentCommit(", StringComparison.Ordinal);
        Assert.True(discard >= 0 && replace > discard && prepare > replace && fence > prepare);
        Assert.DoesNotContain("_stackPopoverSurface.UpdateLayout();", source);
    }

    [Fact]
    public void Host_SeparatesOffscreenPreparationFromPositionOnlyReveal()
    {
        string host = ReadRepositoryFile(
            "src/DeskBox/Views/StackPopoverHostWindow.cs");

        string prepare = SliceBetween(
            host,
            "internal void PrepareForShow(RectInt32 bounds)",
            "internal void RevealPrepared(RectInt32 bounds)");
        string reveal = SliceBetween(
            host,
            "internal void RevealPrepared(RectInt32 bounds)",
            "internal void UpdateBounds(RectInt32 bounds)");

        Assert.Contains("SetCloaked(true);", prepare, StringComparison.Ordinal);
        Assert.Contains("_content?.UpdateLayout();", prepare, StringComparison.Ordinal);
        Assert.DoesNotContain("-32000", prepare, StringComparison.Ordinal);
        Assert.DoesNotContain("ActivateInput(", prepare, StringComparison.Ordinal);

        Assert.Contains("_appWindow.MoveAndResize(bounds);", reveal, StringComparison.Ordinal);
        Assert.Contains("SetCloaked(false);", reveal, StringComparison.Ordinal);
        Assert.Contains("ActivateInput();", reveal, StringComparison.Ordinal);
        Assert.DoesNotContain("UpdateLayout", reveal, StringComparison.Ordinal);
    }

    [Fact]
    public void ClosingOrReplacingPendingReveal_UnsubscribesRenderingCallback()
    {
        string source = ReadRepositoryFile(
            "src/DeskBox/Controls/WidgetContents/FileSurfaceContent.StackPopover.cs");

        Assert.Contains(
            "CompositionTarget.Rendering -= _stackPopoverRevealRenderingHandler",
            source,
            StringComparison.Ordinal);
        Assert.Contains(
            "generation == _stackPopoverShowGeneration",
            source,
            StringComparison.Ordinal);
        Assert.Contains(
            "ReferenceEquals(_stackPopoverHostWindow, host)",
            source,
            StringComparison.Ordinal);
        Assert.Contains(
            "_stackPopoverShowGeneration++;\n        CancelStackPopoverReveal();",
            source.Replace("\r\n", "\n", StringComparison.Ordinal),
            StringComparison.Ordinal);
    }

    [Fact]
    public void StackSurfaceLookup_UsesItemsControlContainersAndRetiresDetachedHashSet()
    {
        string mainSource = ReadRepositoryFile(
            "src/DeskBox/Controls/WidgetContents/FileSurfaceContent.xaml.cs");
        string itemVisuals = ReadRepositoryFile(
            "src/DeskBox/Controls/WidgetContents/FileSurfaceContent.ItemVisuals.cs");
        string stackPreview = ReadRepositoryFile(
            "src/DeskBox/Controls/WidgetContents/FileSurfaceContent.StackPreview.cs");
        string popoverSource = ReadRepositoryFile(
            "src/DeskBox/Controls/WidgetContents/FileSurfaceContent.StackPopover.cs");
        string elevatedDragSource = ReadRepositoryFile(
            "src/DeskBox/Controls/WidgetContents/FileSurfaceContent.ElevatedPointerDrag.cs");

        Assert.DoesNotContain("_stackSurfaces", mainSource, StringComparison.Ordinal);
        Assert.DoesNotContain("_stackSurfaces", itemVisuals, StringComparison.Ordinal);
        Assert.DoesNotContain("_stackSurfaces", stackPreview, StringComparison.Ordinal);
        Assert.DoesNotContain("_stackSurfaces", popoverSource, StringComparison.Ordinal);
        Assert.DoesNotContain("_stackSurfaces", elevatedDragSource, StringComparison.Ordinal);

        Assert.Contains("_stackSurfaceDataContextSubscriptions", stackPreview, StringComparison.Ordinal);
        Assert.Contains("border.DataContextChanged += StackSurface_DataContextChanged;", stackPreview, StringComparison.Ordinal);
        Assert.Contains("border.DataContextChanged -= StackSurface_DataContextChanged;", stackPreview, StringComparison.Ordinal);
        Assert.Contains("subscription.Stack.PropertyChanged -= subscription.Handler;", stackPreview, StringComparison.Ordinal);

        string findMethod = SliceBetween(
            mainSource,
            "private Border? FindStackSurface(string stackKey)",
            "private FrameworkElement? FindStackNameElement");
        Assert.Contains("GetMainItemsView()", findMethod, StringComparison.Ordinal);
        Assert.Contains("ContainerFromItem(", findMethod, StringComparison.Ordinal);
        Assert.Contains("FindDescendantByTag(", findMethod, StringComparison.Ordinal);
        Assert.Contains("mainView.UpdateLayout();", findMethod, StringComparison.Ordinal);
    }

    [Fact]
    public void ShowStackPopover_ResetsHiddenSelectorWithoutRebuildingAndArmsRevealFallback()
    {
        string popoverSource = ReadRepositoryFile(
            "src/DeskBox/Controls/WidgetContents/FileSurfaceContent.StackPopover.cs");

        Assert.Contains(
            "FindStackSurface(currentStack.StackKey)",
            popoverSource,
            StringComparison.Ordinal);
        Assert.Contains(
            "ResolveStackPopoverAnchorHint(currentStack.StackKey)",
            popoverSource,
            StringComparison.Ordinal);
        Assert.DoesNotContain("RebuildStackPopoverContentForHost(", popoverSource);
        Assert.Contains("!ReferenceEquals(_boundPopoverMembers, _stackPopoverMembers)", popoverSource);
        Assert.Contains(
            "DetachStackPopoverContentTree();",
            popoverSource,
            StringComparison.Ordinal);
        Assert.Contains(
            "_stackPopoverSurface?.InvalidateArrange();",
            popoverSource,
            StringComparison.Ordinal);
        Assert.Contains(
            "ArmStackPopoverRevealFallbackTimer(host, generation, stackKey);",
            popoverSource,
            StringComparison.Ordinal);
        Assert.Contains(
            "Win32Helper.GetDoubleClickTime()",
            popoverSource,
            StringComparison.Ordinal);

        Assert.Contains("_boundPopoverMembers = null;", popoverSource);
        Assert.Contains("host.BeginSnapshotChange();", popoverSource);
        Assert.Contains("ChangeView(0, 0, null, true)", popoverSource);

        Assert.Contains(
            "selectorItem.DragStarting -= Items_DragStarting;",
            popoverSource,
            StringComparison.Ordinal);
        Assert.Contains(
            "selectorItem.DropCompleted -= Items_DropCompleted;",
            popoverSource,
            StringComparison.Ordinal);

        string renderWindowSource = ReadRepositoryFile(
            "src/DeskBox/Controls/WidgetContents/FileSurfaceContent.RenderWindow.cs");
        Assert.DoesNotContain(
            "GetActiveItemsView()",
            renderWindowSource,
            StringComparison.Ordinal);
    }

    private static string SliceBetween(string source, string start, string end)
    {
        int startIndex = source.IndexOf(start, StringComparison.Ordinal);
        Assert.True(startIndex >= 0, $"Missing start marker: {start}");
        int endIndex = source.IndexOf(end, startIndex, StringComparison.Ordinal);
        Assert.True(endIndex > startIndex, $"Missing end marker: {end}");
        return source[startIndex..endIndex];
    }

    private static string ReadRepositoryFile(string relativePath) =>
        File.ReadAllText(TestPaths.FromRepository(relativePath));
}
