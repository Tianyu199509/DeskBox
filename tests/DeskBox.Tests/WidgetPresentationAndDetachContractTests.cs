using DeskBox.Services;

namespace DeskBox.Tests;

public sealed class WidgetPresentationAndDetachContractTests
{
    [Fact]
    public void NewContentWindow_UsesOneMutuallyExclusiveFirstPresentationPath()
    {
        string source = Read("src/DeskBox/Services/WidgetManager.cs");
        string creation = ExtractSection(
            source,
            "private async Task<ContentWidgetWindow> CreateContentWidgetFromConfigAsync(",
            "private void RegisterStandaloneUnifiedFileSessionIfNeeded(");

        int raisedBranch = creation.IndexOf(
            "if (revealAfterCreate)",
            StringComparison.Ordinal);
        int raisedShow = creation.IndexOf(
            "window.ShowPreparedRaisedFromTray(deferRevealUntilAnimationReady: true);",
            StringComparison.Ordinal);
        int desktopBranch = creation.IndexOf(
            "else if (!keepPreparedForAnimation)",
            StringComparison.Ordinal);
        int desktopShow = creation.IndexOf(
            "window.ShowPreparedAtDesktopLayer();",
            StringComparison.Ordinal);

        Assert.True(
            raisedBranch >= 0 &&
            raisedBranch < raisedShow &&
            raisedShow < desktopBranch &&
            desktopBranch < desktopShow);
        Assert.Equal(
            1,
            CountOccurrences(creation, "window.ShowPreparedRaisedFromTray("));
        Assert.Equal(
            1,
            CountOccurrences(creation, "window.ShowPreparedAtDesktopLayer();"));
    }

    [Theory]
    [InlineData(
        "src/DeskBox/Views/ContentWidgetWindow.xaml.cs",
        "public void ShowPreparedAtDesktopLayer(",
        "public void ShowPreparedRaisedFromTray(",
        "PushToBottom(showWindow: false);",
        "TrayAnimation.RevealWindowForTrayShow();")]
    [InlineData(
        "src/DeskBox/Views/ContentWidgetWindow.xaml.cs",
        "public void ShowPreparedRaisedFromTray(",
        "public void PlayTrayShowAnimation()",
        "HoldTemporaryTopMost(showWindow: false);",
        "TrayAnimation.RevealWindowForTrayShow();")]
    public void PreparedPresentation_SettlesLayerBeforeRemovingDwmCloak(
        string relativePath,
        string startMarker,
        string endMarker,
        string layerCall,
        string revealCall)
    {
        string section = ExtractSection(
            Read(relativePath),
            startMarker,
            endMarker);

        int layerIndex = section.IndexOf(layerCall, StringComparison.Ordinal);
        int deferGuardIndex = section.IndexOf(
            "WidgetTrayAnimationPreparation.ShouldDeferWindowReveal(",
            StringComparison.Ordinal);
        int revealIndex = section.IndexOf(revealCall, StringComparison.Ordinal);

        Assert.True(
            layerIndex >= 0 &&
            layerIndex < deferGuardIndex &&
            deferGuardIndex < revealIndex);
    }

    [Fact]
    public void BatchTrayShow_CommitsHiddenVisualBeforeUncloakingActivatingAndStartingAnimations()
    {
        string trayAnimation = Read("src/DeskBox/Services/WidgetManager.TrayAnimation.cs");
        string raiseCore = ExtractSection(
            trayAnimation,
            "private async Task<bool?> RaiseWidgetsFromTrayCoreAsync(",
            "private async Task<IDesktopWidgetWindow?> PrepareWidgetForBatchShowAsync(");

        string showBatch = ExtractSection(trayAnimation,
            "private List<IDesktopWidgetWindow> ShowPreparedBatch(", "private TrayWindowState ObserveTrayWindow(");
        Assert.Contains("PrepareTrayShowAnimations(pending)", showBatch);
        Assert.Contains("ShowPreparedAtDesktopLayer(persistVisibility: false, deferRevealUntilAnimationReady: true)", showBatch);
        Assert.Contains("ShowPreparedRaisedFromTray(persistVisibility: false, deferRevealUntilAnimationReady: true)", showBatch);
        Assert.Contains("CompleteInterruptedTrayShow(window)", showBatch);
        int deferShowRaise = raiseCore.IndexOf(
            "ShowPreparedBatch(windowsToRaise, windowsToAnimate, raise: true",
            StringComparison.Ordinal);
        int commitAndRevealRaise = raiseCore.IndexOf(
            "await CommitAndRevealPreparedTrayShowWindowsAsync(shownWindows);",
            StringComparison.Ordinal);
        int activateRaise = raiseCore.IndexOf(
            "ActivateIdleHighestWindow(shownWindows);",
            StringComparison.Ordinal);
        int confirmZOrderRaise = raiseCore.IndexOf(
            "QueueTrayRaiseTopMostConfirmation(shownWindows);",
            StringComparison.Ordinal);
        int playRaise = raiseCore.IndexOf(
            "PlayPreparedTrayShowAnimations(windowsToAnimate);",
            StringComparison.Ordinal);

        Assert.True(
            deferShowRaise >= 0 &&
            deferShowRaise < commitAndRevealRaise &&
            commitAndRevealRaise < activateRaise &&
            activateRaise < confirmZOrderRaise &&
            confirmZOrderRaise < playRaise);

        string managerSource = Read("src/DeskBox/Services/WidgetManager.cs");
        string setAllVisible = ExtractSection(
            managerSource,
            "private async Task SetAllWidgetsVisibleCoreAsync(bool visible)",
            "InteractionBreadcrumbRecorder.Record(\"tray-hide-start\");");

        int deferShowDesktop = setAllVisible.IndexOf(
            "ShowPreparedBatch(windowsToShow, windowsToAnimate, raise: false",
            StringComparison.Ordinal);
        int commitAndRevealDesktop = setAllVisible.IndexOf(
            "await CommitAndRevealPreparedTrayShowWindowsAsync(shownWindows);",
            StringComparison.Ordinal);
        int playDesktop = setAllVisible.IndexOf(
            "PlayPreparedTrayShowAnimations(windowsToAnimate);",
            StringComparison.Ordinal);

        Assert.True(
            deferShowDesktop >= 0 &&
            deferShowDesktop < commitAndRevealDesktop &&
            commitAndRevealDesktop < playDesktop);

        string commitHelper = ExtractSection(
            trayAnimation,
            "private async Task CommitAndRevealPreparedTrayShowWindowsAsync(",
            "private void PrepareTrayShowAnimations(");
        int waitCommit = commitHelper.IndexOf(
            "WaitForPreparedTrayShowCommitAsync(",
            StringComparison.Ordinal);
        int finallyReveal = commitHelper.IndexOf(
            "RevealPreparedTrayShowWindows(shownWindows);",
            StringComparison.Ordinal);

        Assert.True(waitCommit >= 0 && waitCommit < finallyReveal);
    }

    [Fact]
    public void DetachPreview_ReusesOneWindowAndAvoidsSteadyStateZOrderChurn()
    {
        string grouping = Read(
            "src/DeskBox/Views/WidgetWindowBase.Grouping.cs");
        string start = ExtractSection(
            grouping,
            "private void StartGroupDetachPlacementPreview(",
            "private void StopGroupDetachPreviewPolling()");
        Assert.Contains(
            ".AcquireWidgetDetachPlacementPreview(",
            start,
            StringComparison.Ordinal);
        Assert.DoesNotContain(
            "new WidgetDetachPlacementPreviewWindow(",
            start,
            StringComparison.Ordinal);
        Assert.Contains("Task.Delay(16, token)", start, StringComparison.Ordinal);

        string preview = Read(
            "src/DeskBox/Views/WidgetDetachPlacementPreviewWindow.cs");
        string move = ExtractSection(
            preview,
            "private void MoveAndShowNoLock(RectInt32 bounds)",
            "private void HideNoLock()");
        string steadyMove = ExtractSection(
            move,
            "if (!boundsChanged)",
            "private void HideNoLock()",
            allowEndAtSourceEnd: true);

        Assert.Contains("Win32Helper.HWND_TOPMOST", move, StringComparison.Ordinal);
        Assert.Contains("Win32Helper.SWP_SHOWWINDOW", move, StringComparison.Ordinal);
        Assert.Contains("IntPtr.Zero", steadyMove, StringComparison.Ordinal);
        Assert.Contains("Win32Helper.SWP_NOZORDER", steadyMove, StringComparison.Ordinal);
        Assert.DoesNotContain("Win32Helper.HWND_TOPMOST", steadyMove, StringComparison.Ordinal);
        Assert.DoesNotContain("Win32Helper.SWP_SHOWWINDOW", steadyMove, StringComparison.Ordinal);
    }

    [Fact]
    public void DragDetach_ReassignsActiveHostAndPresentsReplacementBeforeMovingIt()
    {
        string source = Read("src/DeskBox/Services/WidgetManager.Groups.cs");
        string remove = ExtractSection(
            source,
            "public async Task<bool> RemoveWidgetFromGroupAsync(",
            "public async Task<bool> DissolveWidgetGroupContainingAsync(");
        int reuseBranch = remove.IndexOf(
            "if (!reusedSurface)",
            StringComparison.Ordinal);
        int retire = remove.IndexOf(
            "RetireLoadedWindowForGroup(",
            StringComparison.Ordinal);
        Assert.True(reuseBranch >= 0 && reuseBranch < retire);

        string reuse = ExtractSection(
            source,
            "TryCompleteDetachedActiveSurfaceReuseAsync(",
            "private async Task<IDesktopWidgetWindow?> ShowGroupActiveWindowAsync(");
        int removeGroupSurface = reuse.IndexOf(
            "_widgetSurfaces.RemoveSurface(originalGroup.SurfaceId);",
            StringComparison.Ordinal);
        int registerDetached = reuse.IndexOf(
            "CreateSurfaceDefinition(removedConfig)",
            StringComparison.Ordinal);
        int replacementShown = reuse.IndexOf(
            "replacementHost = await ShowGroupActiveWindowAsync(",
            StringComparison.Ordinal);
        int retargetDetached = reuse.IndexOf(
            "detachedHost.PrepareTrayShowAnimationForCurrentTopology()",
            StringComparison.Ordinal);
        int showDetached = reuse.IndexOf(
            "detachedHost.ShowPreparedRaisedFromTray(",
            StringComparison.Ordinal);

        Assert.True(
            removeGroupSurface >= 0 &&
            removeGroupSurface < registerDetached &&
            registerDetached < replacementShown &&
            replacementShown < retargetDetached &&
            retargetDetached < showDetached);

        int releaseInactiveClaim = remove.IndexOf(
            "TransitionKeptActiveHostBeforeDetach(",
            StringComparison.Ordinal);
        int showInactiveStandalone = remove.IndexOf(
            "await ShowStandaloneWindowAsync(",
            releaseInactiveClaim >= 0 ? releaseInactiveClaim : 0,
            StringComparison.Ordinal);
        int settleKeptHostBounds = remove.IndexOf(
            "survivingHost.RestoreBoundsForCurrentTopology();",
            showInactiveStandalone >= 0 ? showInactiveStandalone : 0,
            StringComparison.Ordinal);
        Assert.True(
            releaseInactiveClaim >= 0 &&
            releaseInactiveClaim < showInactiveStandalone &&
            showInactiveStandalone < settleKeptHostBounds);

        string interaction = Read("src/DeskBox/Views/ContentWidgetWindow.WindowInteraction.cs");
        string showWithoutActivation = ExtractSection(
            interaction,
            "private void ShowWithoutActivation(",
            "private void UpdatePersistedVisibility(");
        int detach = showWithoutActivation.IndexOf("DetachFromDesktopIconLayerIfNeeded(HWnd)", StringComparison.Ordinal);
        int show = showWithoutActivation.IndexOf("AppWindow.Show(false);", StringComparison.Ordinal);
        Assert.True(detach >= 0 && detach < show);
        Assert.Contains("ShowNativeWindowWithoutActivation();", showWithoutActivation, StringComparison.Ordinal);
        Assert.Contains("ShowNativeWindowWithoutActivation();",
            Read("src/DeskBox/Views/ContentWidgetWindow.xaml.cs"), StringComparison.Ordinal);
    }

    [Fact]
    public void NonReuseTopologyChanges_CompensateFailedReplacementFrames()
    {
        string source = Read("src/DeskBox/Services/WidgetManager.Groups.cs");
        string detach = ExtractSection(
            source,
            "public async Task<bool> RemoveWidgetFromGroupAsync(",
            "public async Task<bool> DissolveWidgetGroupContainingAsync(");
        string dissolve = ExtractSection(
            source,
            "public async Task<bool> DissolveWidgetGroupContainingAsync(",
            "public async Task<bool> ReorderWidgetGroupMemberAsync(");

        foreach (string operation in new[] { detach, dissolve })
        {
            Assert.Contains(
                "await WaitForGroupReplacementFirstFrameAsync(replacement);",
                operation,
                StringComparison.Ordinal);
            Assert.Contains(
                "await RecoverFailedGroupReplacementAsync(",
                operation,
                StringComparison.Ordinal);
        }
    }

    [Fact]
    public void ReusedDetach_DoesNotReassignOldGroupBeforeDurableRollback()
    {
        string source = Read("src/DeskBox/Services/WidgetManager.Groups.cs");
        string reuse = ExtractSection(
            source,
            "private async Task<WidgetGroupDetachSurfaceReuseResult>",
            "private async Task ReconcileCommittedDetachedSurfaceAsync(");

        int persist = reuse.IndexOf(".TryRestorePreviousAsync(", StringComparison.Ordinal);
        int failedWrite = reuse.IndexOf("if (!rollbackSaved)", StringComparison.Ordinal);
        int keepSavedSplit = reuse.IndexOf(
            "await ReconcileCommittedDetachedSurfaceAsync(",
            StringComparison.Ordinal);
        int restoreOldClaim = reuse.IndexOf(
            "CommitSurfaceHost(originalGroup, detachedHost);",
            StringComparison.Ordinal);

        Assert.True(
            persist >= 0 &&
            persist < failedWrite &&
            failedWrite < keepSavedSplit &&
            keepSavedSplit < restoreOldClaim);
    }

    [Fact]
    public void Merge_DoubleFailureRecoversCommittedTopologyBeforeNotifyingGroups()
    {
        string source = Read("src/DeskBox/Services/WidgetManager.Groups.cs");
        string merge = ExtractSection(
            source,
            "public async Task<bool> MergeWidgetsAsync(",
            "private async Task<bool> TryRecoverCommittedMergeAfterRollbackFailureAsync(");

        int saved = merge.IndexOf("topologyPersisted = true;", StringComparison.Ordinal);
        int failAfterSave = merge.IndexOf("merge-post-save-commit", StringComparison.Ordinal);
        int rollback = merge.IndexOf("merge-rollback-save", StringComparison.Ordinal);
        int recovery = merge.IndexOf(
            "await TryRecoverCommittedMergeAfterRollbackFailureAsync(",
            StringComparison.Ordinal);
        int notify = merge.LastIndexOf("RaiseWidgetGroupsChanged();", StringComparison.Ordinal);

        Assert.True(saved >= 0 && saved < failAfterSave &&
            failAfterSave < rollback && rollback < recovery && recovery < notify);
        Assert.Contains("ReconcileCommittedMergeClaims(", source, StringComparison.Ordinal);
        Assert.Contains("QuarantineCommittedMergeAsync(", source, StringComparison.Ordinal);
    }

    [Fact]
    public void ReusedSurface_RetargetsWhileCloakedBeforePreparingAnimationOffset()
    {
        string source = Read(
            "src/DeskBox/Views/ContentWidgetWindow.xaml.cs");
        string preparation = ExtractSection(
            source,
            "private bool PrepareTrayShowAnimationCore(bool restoreBoundsForCurrentTopology)",
            "public void ShowPreparedAtDesktopLayer(");

        int cloak = preparation.IndexOf(
            "TrayAnimation.CloakWindowForTrayShow();",
            StringComparison.Ordinal);
        int retarget = preparation.IndexOf(
            "TryRestoreBoundsForCurrentTopology(allowHidden: true)",
            StringComparison.Ordinal);
        int prepareOffset = preparation.IndexOf(
            "TrayAnimation.PrepareVisualState(",
            StringComparison.Ordinal);

        Assert.True(
            cloak >= 0 &&
            cloak < retarget &&
            retarget < prepareOffset);
    }

    [Fact]
    public void SurfaceRegistry_SplitCanKeepTheOldHostForDetachedActiveMember()
    {
        var registry = new WidgetSurfaceRegistry<object>();
        var detachedHost = new object();
        var remainingHost = new object();
        registry.RegisterActive(
            new WidgetSurfaceDefinition(
                "group-surface",
                "group",
                ["a", "b"],
                "a"),
            detachedHost);

        Assert.True(registry.RemoveSurface("group-surface"));
        WidgetSurfaceSession<object> detached = registry.RegisterActive(
            new WidgetSurfaceDefinition("a", null, ["a"], "a"),
            detachedHost);
        WidgetSurfaceSession<object> remaining = registry.RegisterActive(
            new WidgetSurfaceDefinition("b", null, ["b"], "b"),
            remainingHost);

        Assert.False(registry.TryGet("group-surface", out _));
        Assert.True(registry.TryGetByMember("a", out var fromDetachedAlias));
        Assert.True(registry.TryGetByMember("b", out var fromRemainingAlias));
        Assert.Same(detached, fromDetachedAlias);
        Assert.Same(remaining, fromRemainingAlias);
        Assert.Same(detachedHost, fromDetachedAlias!.Host);
        Assert.Same(remainingHost, fromRemainingAlias!.Host);
    }

    [Fact]
    public void GroupGestureOverlays_UseNativeFluentFlyoutChipAndOuterSurfaceCornerRadius()
    {
        string shell = Read("src/DeskBox/Controls/WidgetShell.xaml.cs");
        string setDropPreview = ExtractSection(
            shell,
            "public void SetGroupDropPreview(WidgetGroupDropPreviewState state)",
            "public FrameworkElement GroupMergeSurfaceElement");
        Assert.Contains("ShellOutlineBorder.CornerRadius", setDropPreview, StringComparison.Ordinal);
        Assert.DoesNotContain("ShellRoot.CornerRadius", setDropPreview, StringComparison.Ordinal);

        string overlayXaml = Read("src/DeskBox/Controls/WidgetGroupDropOverlay.xaml");
        Assert.Contains("CornerRadius=\"8\"", overlayXaml, StringComparison.Ordinal);
        Assert.Contains("SystemControlAcrylicElementBrush", overlayXaml, StringComparison.Ordinal);
        Assert.Contains("CardStrokeColorDefaultBrush", overlayXaml, StringComparison.Ordinal);
        Assert.Contains("FontWeight=\"Normal\"", overlayXaml, StringComparison.Ordinal);
        Assert.Contains("helpers:WidgetTextShadow.Cast=\"False\"", overlayXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("CornerRadius=\"20\"", overlayXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("TitleHighlight", overlayXaml, StringComparison.Ordinal);

        string overlayCode = Read("src/DeskBox/Controls/WidgetGroupDropOverlay.xaml.cs");
        Assert.Contains("ActualThemeChanged +=", overlayCode, StringComparison.Ordinal);
        string updateRing = ExtractSection(
            overlayCode,
            "private void UpdateRingAndIcon(",
            "private bool EnsureRing()");
        Assert.Contains("if (state.Blocked || state.Ready || state.Dwell <= TimeSpan.Zero)", updateRing, StringComparison.Ordinal);
        Assert.Contains("_ringVisual.IsVisible = false;", updateRing, StringComparison.Ordinal);

        string detachPreview = Read("src/DeskBox/Views/WidgetDetachPlacementPreviewWindow.cs");
        Assert.Contains("CornerRadius = new CornerRadius(8)", detachPreview, StringComparison.Ordinal);
        Assert.Contains("Microsoft.UI.Text.FontWeights.Normal", detachPreview, StringComparison.Ordinal);
        Assert.Contains("WidgetTextShadow.SetCast(_captionTextBlock, false);", detachPreview, StringComparison.Ordinal);
        Assert.DoesNotContain("CornerRadius = new CornerRadius(20)", detachPreview, StringComparison.Ordinal);
    }

    private static string Read(string relativePath) =>
        File.ReadAllText(TestPaths.FromRepository(relativePath));

    private static string ExtractSection(
        string source,
        string startMarker,
        string endMarker,
        bool allowEndAtSourceEnd = false)
    {
        int start = source.IndexOf(startMarker, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Missing start marker: {startMarker}");
        int end = source.IndexOf(endMarker, start + startMarker.Length, StringComparison.Ordinal);
        if (allowEndAtSourceEnd && end < 0)
        {
            end = source.Length;
        }

        Assert.True(end > start, $"Missing end marker: {endMarker}");
        return source[start..end];
    }

    private static int CountOccurrences(string source, string value)
    {
        int count = 0;
        int offset = 0;
        while ((offset = source.IndexOf(value, offset, StringComparison.Ordinal)) >= 0)
        {
            count++;
            offset += value.Length;
        }

        return count;
    }

    [Fact]
    public void StackModeLongPressDetach_SupportsTouchAndPenPointersWithActivePointerTracking()
    {
        string interaction = Read("src/DeskBox/Controls/WidgetGroupTitleSwitcher.Interaction.cs");
        string codeBehind = Read("src/DeskBox/Controls/WidgetGroupTitleSwitcher.xaml.cs");

        Assert.Contains("IsPrimaryPointerPressed(e.GetCurrentPoint(SelectorButton))", interaction, StringComparison.Ordinal);
        Assert.Contains("_detachLongPressPointerId", codeBehind, StringComparison.Ordinal);
        Assert.Contains("IsPrimaryPointerPressed(point)", codeBehind, StringComparison.Ordinal);
        Assert.DoesNotContain("if (!point.Properties.IsLeftButtonPressed)", codeBehind, StringComparison.Ordinal);
    }

    [Fact]
    public void TabsDetachMorphAndMaxGroupCaution_KeepContractInvariants()
    {
        string detachPreview = Read("src/DeskBox/Views/WidgetDetachPlacementPreviewWindow.cs");
        Assert.Contains("public void UpdateMorph(", detachPreview, StringComparison.Ordinal);
        Assert.Contains("appearance.IsDark ? (byte)0xC8 : (byte)0xD4", detachPreview, StringComparison.Ordinal);

        string overlayCode = Read("src/DeskBox/Controls/WidgetGroupDropOverlay.xaml.cs");
        Assert.Contains("SystemFillColorCautionBrush", overlayCode, StringComparison.Ordinal);
        Assert.Contains("SystemFillColorCautionBackgroundBrush", overlayCode, StringComparison.Ordinal);

        string groups = Read("src/DeskBox/Services/WidgetManager.Groups.cs");
        Assert.Contains("\"Widget.Group.MaxMembersReached\"", groups, StringComparison.Ordinal);
    }
}
