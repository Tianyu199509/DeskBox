using DeskBox.Controls.WidgetContents;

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
        Assert.DoesNotContain("TryGetLastInputTickCount", source);
        Assert.Contains("bool Current() => !interrupted", source);
        Assert.Contains("SameProjection() && StillInView();", source);
        Assert.Contains("StillOwnsFocus();", source);
        Assert.Contains("viewer.ViewChanging += OnNewScroll;", source);
        Assert.Contains("viewer.ViewChanging -= OnNewScroll;", source);
        Assert.Contains("viewer.ViewChanged += OnScrollCommitted;", source);
        Assert.Contains("viewer.ViewChanged -= OnScrollCommitted;", source);
        Assert.Contains("!args.IsInertial", source);
        foreach (string input in new[] { "PointerPressedEvent", "PointerWheelChangedEvent", "PreviewKeyDownEvent" })
        {
            Assert.Contains($"host.AddHandler(UIElement.{input},", source);
            Assert.Contains($"host.RemoveHandler(UIElement.{input},", source);
        }
        Assert.Contains("Win32Helper.GetForegroundWindow() != foreground", source);
        Assert.Contains("FocusManager.GetFocusedElement(currentRoot), displacedFocus", source);
        Assert.Contains("row.Content is { } content && !ReferenceEquals(content, focusedItem)", source);
        Assert.Contains("ReferenceEquals(rows[index], focusedItem)", source);
        Assert.Contains("ReferenceEquals(view.ItemFromContainer(row), focusedItem)", source);
        Assert.Contains("!ReferenceEquals(row.Content, focusedItem) || !IsFocusOwner(row)", source);
        Assert.Contains("if (restored is not null) return OwnsFocus(restored);", source);
        Assert.Contains("args.IsIntermediate || !Current() || !OwnsFocus(restored)", source);
        Assert.Contains("Math.Abs(y - top + moved)", source);
        Assert.Contains("y < 0 || y + restored.ActualHeight > viewer.ViewportHeight", source);
        Assert.Contains("top = y;", source);
        Assert.Contains("view.ReadLocalValue(property) != DependencyProperty.UnsetValue", source);
        Assert.Contains("if (view.ReadLocalValue(property) is false) view.ClearValue(property);", source);
        Assert.Contains("view.GettingFocus -= GettingFocus;", source);
        Assert.Contains("_endProjectionFocusScroll?.Invoke();", source);
        Assert.Contains("_endProjectionFocusScroll = null;", source);
        Assert.Contains("if (!ReferenceEquals(args.NewFocusedElement, row)) Resume();", source);
        Assert.Contains("finally { Resume(); }", source);
        Assert.Contains("finally { if (!pending) Resume(); }", source);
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
        Assert.Contains("double moved = viewer.VerticalOffset - expectedOffset", deferred);
        Assert.Contains("ProjectionScrollPolicy.IsScroll(delta, moved, viewer.ViewportHeight)", deferred);
        Assert.Contains("queued = DispatcherQueue.TryEnqueue(", deferred);
        Assert.Contains("if (!active || corrections == before) break;", deferred);
        Assert.Contains("if (++corrections >= 3) active = false;", deferred);
        Assert.Contains("!IsFocusOwner(target)", deferred);
        Assert.Contains("!ReferenceEquals(row.Content, focusedItem)", deferred);
        Assert.Contains("!ReferenceEquals(args.TargetElement, row)", source);
        Assert.Contains("point.Y + row.ActualHeight <= viewer.ViewportHeight", source);
        Assert.Contains("point.X + row.ActualWidth <= viewer.ViewportWidth", source);
        Assert.Contains("row.BringIntoViewRequested += KeepVisibleRowInPlace;", source);
        Assert.Contains("keyboardRow.BringIntoViewRequested -= KeepVisibleRowInPlace;", deferred);
        Assert.Contains("target.EffectiveViewportChanged += PositionChanged;", deferred);
        Assert.Contains("target.EffectiveViewportChanged -= PositionChanged;", deferred);
    }

    [Fact]
    public void VirtualizedReorder_ConsecutiveChangesKeepOnlyTheStillOwnedAnchor()
    {
        string source = File.ReadAllText(TestPaths.FromRepository(
            "src/DeskBox/Controls/WidgetContents/FileSurfaceContent.Projection.cs"));

        // Two projections can arrive before the first container is bound.
        // Only the latest request owns the temporary focus and viewport.
        int carry = source.IndexOf("pending.IsCurrent()", StringComparison.Ordinal);
        int replace = source.IndexOf("var edit = new ProjectionEdit", StringComparison.Ordinal);
        Assert.True(carry >= 0 && carry < replace);
        Assert.Contains("selection.Contains(pending.Item)", source);
        Assert.Contains("ReferenceEquals(focusedItem, pending.Item)", source);
        Assert.Contains("ReferenceEquals(owner, displacedFocus)", source);
        Assert.Contains("ReferenceEquals(_pendingProjectionFocus, request)", source);
        Assert.Contains("new PendingProjectionFocus(focusedItem, top, focusState, Current)", source);
        Assert.DoesNotContain("ShowsScrollingPlaceholders =", source);
    }

    [Theory]
    [InlineData(null, 4300, 300, false)]
    [InlineData(4300d, 0, 300, true)]
    [InlineData(0d, 4300, 300, true)]
    [InlineData(4300d, 4000, 300, true)]
    [InlineData(4300d, 4000.25, 300, false)]
    [InlineData(4300d, 4252, 300, false)]
    [InlineData(4300d, 0, 0, false)]
    public void Reorder_RecognizesNonOverlappingScrollDestinations(
        double? previous, double next, double height, bool stop)
    {
        Assert.Equal(stop, ProjectionScrollPolicy.LeftViewport(previous, next, height));
    }

    [Theory]
    [InlineData(48, 0, false)]
    [InlineData(-48, 15, false)]
    [InlineData(48, -48, true)]
    [InlineData(-48, 48.25, true)]
    [InlineData(4100, -4080, true)]
    public void Reorder_DistinguishesContentRemeasurementFromARealScroll(
        double rowDelta, double offsetDelta, bool stop)
    {
        Assert.Equal(stop, ProjectionScrollPolicy.IsScroll(rowDelta, offsetDelta, 300));
    }

    [Fact]
    public void Reorder_OnlyFinishesAnUncommittedPageJumpOnce()
    {
        var pending = new ProjectionScrollHandoff();
        pending.Request(3952, 0);
        pending.Observe(3987, 300);
        Assert.True(pending.TryComplete(3987, 300, 6200, out double goal));
        Assert.Equal(0d, goal);
        Assert.False(pending.TryComplete(3987, 300, 6200, out _));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(0.25)]
    [InlineData(2900)]
    public void Reorder_LeavingOldPageAlwaysRetiresRequest(double reached)
    {
        var pending = new ProjectionScrollHandoff();
        pending.Request(4000, 0);
        pending.Observe(reached, 300);
        Assert.False(pending.TryComplete(4000, 300, 6200, out _));
    }

    [Fact]
    public void Reorder_NewInputOrChangedBoundsTakePrecedence()
    {
        var pending = new ProjectionScrollHandoff();
        pending.Request(4000, 0);
        pending.Cancel();
        Assert.False(pending.TryComplete(4000, 300, 6200, out _));
        pending.Request(0, 4000);
        Assert.False(pending.TryComplete(0, 300, 3200, out _));
        pending.Request(0, 225);
        Assert.False(pending.TryComplete(0, 300, 6200, out _));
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
