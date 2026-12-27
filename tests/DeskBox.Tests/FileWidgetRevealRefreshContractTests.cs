namespace DeskBox.Tests;

public sealed class FileWidgetRevealRefreshContractTests
{
    [Fact]
    public void DiskReconciliation_PreservesHydratedIconsWhenSnapshotOmitsThem()
    {
        string hydration = File.ReadAllText(TestPaths.FromRepository(
            "src/DeskBox/ViewModels/WidgetViewModel.ItemHydration.cs"));
        string merge = File.ReadAllText(TestPaths.FromRepository(
            "src/DeskBox/ViewModels/WidgetViewModel.SortingAndWatchers.cs"));

        // Both manual and automatic order feed a single identity-preserving
        // merge now. Neither sort branch may install a fresh snapshot over
        // the live objects.
        int start = hydration.IndexOf("private void SyncFolderItems(", StringComparison.Ordinal);
        int end = hydration.IndexOf("internal int ComputeCurrentIconRequestSignature()", start, StringComparison.Ordinal);
        string sync = hydration[start..end];
        Assert.Contains("OrderFolderSnapshot(refreshedItems)", sync);
        Assert.Contains("existingByPath.Remove(refreshedItem.Path", sync);
        Assert.Contains("desired[index] = existingItem;", sync);
        Assert.Contains("FileItemReconciler.Apply(Items, desired);", sync);
        Assert.DoesNotContain("WidgetSortMode.Manual", sync);
        Assert.Equal(1, CountOccurrences(sync, "ApplyRuntimeItemData("));
        Assert.Equal(1, CountOccurrences(sync, "preserveExistingIconWhenMissing: true"));
        Assert.Contains(
            "if (!preserveExistingIconWhenMissing || source.Icon is not null)",
            merge,
            StringComparison.Ordinal);
        Assert.Contains("target.Icon = source.Icon;", merge, StringComparison.Ordinal);
    }

    [Fact]
    public void VirtualizedReorder_RestoresFocusOnlyToTheOriginalSelectedRowAfterLayout()
    {
        string source = File.ReadAllText(TestPaths.FromRepository(
            "src/DeskBox/Controls/WidgetContents/FileSurfaceContent.Projection.cs"));

        // A selector container may first become available several WinUI
        // frames after the new source is attached. Retrying cannot override a
        // gesture, another control's focus, or a recycled row's new identity.
        Assert.Contains("revision == _viewportRevision", source);
        Assert.Contains("now == input", source);
        Assert.Contains("Win32Helper.GetForegroundWindow() != foreground", source);
        Assert.Contains("FocusManager.GetFocusedElement(currentRoot), displacedFocus", source);
        Assert.Contains("row.Content is { } content && !ReferenceEquals(content, focusedItem)", source);
        Assert.Contains("ReferenceEquals(rows[index], focusedItem)", source);
        Assert.Contains("ReferenceEquals(view.ItemFromContainer(row), focusedItem)", source);
        Assert.Contains("!IsFocusOwner(row)", source);
        Assert.Contains("!ReferenceEquals(row.Content, focusedItem) || !IsFocusOwner(row)", source);
        Assert.Contains("IsSelected: true", source);
        Assert.Contains("center >= viewer.ViewportHeight", source);
        int nextFrame = source.IndexOf("await WidgetTrayAnimationPreparation.WaitForColdFrameAsync()", StringComparison.Ordinal);
        Assert.True(nextFrame >= 0);
        string deferred = source[nextFrame..];
        int check = deferred.IndexOf("if (!Current()) return;", StringComparison.Ordinal);
        int restore = deferred.IndexOf("RestoreRowFocus()", StringComparison.Ordinal);
        Assert.True(check >= 0 && restore > check);
        int restart = deferred.IndexOf("settled = 0;", restore, StringComparison.Ordinal);
        Assert.InRange(restart, restore + 1, deferred.IndexOf("settled >= 2", StringComparison.Ordinal));
        Assert.Contains("!_stackProjectionTransitionPending", source);
        Assert.Contains("Math.Abs(viewer.VerticalOffset - expectedOffset)", deferred);
        Assert.Contains("IsFocusOwner(target)", source);
        Assert.Contains("view.ReadLocalValue(property) != DependencyProperty.UnsetValue", source);
        Assert.Contains("if (view.ReadLocalValue(property) is false) view.ClearValue(property);", source);
        Assert.Contains("view.GettingFocus -= GettingFocus;", source);
        Assert.Contains("_endProjectionFocusScroll?.Invoke();", source);
        Assert.Contains("_endProjectionFocusScroll = null;", source);
        Assert.Contains("if (!ReferenceEquals(args.NewFocusedElement, row)) Resume();", source);
        Assert.Contains("finally { Resume(); }", source);
        Assert.Contains("finally { if (!pending) Resume(); }", source);
        int align = deferred.IndexOf("settled = Align()", StringComparison.Ordinal);
        Assert.InRange(deferred.IndexOf("if (positionReleased || (restored is not null && !OwnsFocus(restored))) return;", StringComparison.Ordinal),
            check + 1, align - 1);
        Assert.Contains("Math.Abs(y - top + scroll)", source);
        Assert.Contains("args.IsIntermediate || !Current() || !OwnsFocus(restored)", source);
        Assert.Contains("y < 0 || y + restored.ActualHeight > viewer.ViewportHeight", source);
        Assert.Contains("top = y;", source);
        Assert.Contains("viewer.ViewChanged += Scrolling;", source);
        Assert.Contains("viewer.ViewChanged -= Scrolling;", deferred);
        int watch = deferred.IndexOf("await WatchFocusedRowAsync(target);", StringComparison.Ordinal);
        int detach = deferred.IndexOf("viewer.ViewChanged -= Scrolling;", StringComparison.Ordinal);
        Assert.InRange(watch, align + 1, detach - 1);
        Assert.Contains("Task.WhenAny(deadline, changed.Task)", deferred);
        Assert.Contains("deadline.IsCompleted || positionReleased || !Current() || !OwnsFocus(target)", deferred);
        Assert.Contains("!OwnsFocus(target)", deferred);
        Assert.Contains("target.EffectiveViewportChanged += PositionChanged;", deferred);
        Assert.Contains("target.EffectiveViewportChanged -= PositionChanged;", deferred);
    }

    [Fact]
    public void VirtualizedReorder_ConsecutiveChangesKeepOnlyTheStillOwnedAnchor()
    {
        string source = File.ReadAllText(TestPaths.FromRepository(
            "src/DeskBox/Controls/WidgetContents/FileSurfaceContent.Projection.cs"));
        int carry = source.IndexOf("pending.IsCurrent()", StringComparison.Ordinal);
        int publish = source.IndexOf("var edit = new ProjectionEdit", StringComparison.Ordinal);
        Assert.True(carry >= 0 && carry < publish);
        Assert.Contains("selection.Contains(pending.Item)", source);
        Assert.Contains("ReferenceEquals(focusedItem, pending.Item)", source);
        Assert.Contains("ReferenceEquals(owner, displacedFocus)", source);
        Assert.Contains("ReferenceEquals(_pendingProjectionFocus, request)", source);
        Assert.Contains("new PendingProjectionFocus(focusedItem, top, focusState, CanCarryFocus)", source);
        Assert.Contains("positionReleased || !Current()", source);
        Assert.DoesNotContain("ShowsScrollingPlaceholders =", source);
    }

    private static int CountOccurrences(string source, string value)
    {
        int count = 0;
        int index = 0;
        while ((index = source.IndexOf(value, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += value.Length;
        }

        return count;
    }
}
