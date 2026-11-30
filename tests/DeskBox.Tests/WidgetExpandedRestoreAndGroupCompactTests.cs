using DeskBox.Models;
using DeskBox.Services;

namespace DeskBox.Tests;

public sealed class WidgetExpandedRestoreAndGroupCompactTests
{
    [Theory]
    [InlineData(false, WidgetCollapseBehavior.Expanded, SettingsService.WidgetCapsuleArrangementFree, false, true)]
    [InlineData(false, WidgetCollapseBehavior.Expanded, SettingsService.WidgetCapsuleArrangementBar, false, true)]
    [InlineData(false, WidgetCollapseBehavior.Click, SettingsService.WidgetCapsuleArrangementFree, false, true)]
    [InlineData(false, WidgetCollapseBehavior.Click, SettingsService.WidgetCapsuleArrangementBar, false, false)]
    [InlineData(false, WidgetCollapseBehavior.Click, SettingsService.WidgetCapsuleArrangementFree, true, false)]
    [InlineData(false, WidgetCollapseBehavior.Smart, SettingsService.WidgetCapsuleArrangementFree, false, false)]
    [InlineData(true, WidgetCollapseBehavior.Click, SettingsService.WidgetCapsuleArrangementFree, false, false)]
    [InlineData(true, WidgetCollapseBehavior.Smart, SettingsService.WidgetCapsuleArrangementFree, false, false)]
    public void ShouldUsePersistedExpandedBoundsOnRestore_PreservesAuthoritativeExpandedPanelsOnlyWhenAppropriate(
        bool isCompactBoundsStateActive,
        WidgetCollapseBehavior effectiveBehavior,
        string arrangementMode,
        bool hasArrangementSizeOverride,
        bool expected)
    {
        bool actual = WidgetCompactTransitionPolicy.ShouldUsePersistedExpandedBoundsOnRestore(
            isCompactBoundsStateActive,
            effectiveBehavior,
            arrangementMode,
            hasArrangementSizeOverride);

        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData(false, true, false, true, WidgetCollapseBehavior.Click, SettingsService.WidgetCapsuleArrangementFree, false, true)]
    [InlineData(false, true, false, false, WidgetCollapseBehavior.Click, SettingsService.WidgetCapsuleArrangementFree, false, false)]
    [InlineData(false, true, true, true, WidgetCollapseBehavior.Click, SettingsService.WidgetCapsuleArrangementFree, false, false)]
    [InlineData(false, false, false, true, WidgetCollapseBehavior.Smart, SettingsService.WidgetCapsuleArrangementFree, false, false)]
    [InlineData(false, true, false, true, WidgetCollapseBehavior.Click, SettingsService.WidgetCapsuleArrangementBar, false, false)]
    [InlineData(false, true, false, true, WidgetCollapseBehavior.Click, SettingsService.WidgetCapsuleArrangementFree, true, false)]
    [InlineData(true, true, false, true, WidgetCollapseBehavior.Click, SettingsService.WidgetCapsuleArrangementFree, false, false)]
    public void ShouldCommitExpandedPlacementOnManualExpand_CommitsOnlyForFreeManualClickExpandWithPersistedCapsule(
        bool collapsed,
        bool persistManualState,
        bool restoresPersistedExpandedPlacement,
        bool hasPersistedCompactPlacement,
        WidgetCollapseBehavior effectiveBehavior,
        string arrangementMode,
        bool hasArrangementSizeOverride,
        bool expected)
    {
        bool actual = WidgetCompactTransitionPolicy.ShouldCommitExpandedPlacementOnManualExpand(
            collapsed,
            persistManualState,
            restoresPersistedExpandedPlacement,
            hasPersistedCompactPlacement,
            effectiveBehavior,
            arrangementMode,
            hasArrangementSizeOverride);

        Assert.Equal(expected, actual);
    }

    [Fact]
    public void ShouldReanchorExpandedOnSettingsChange_SkipsUnrelatedSavesAndReactsToCompactOptionChanges()
    {
        // Unrelated settings save (e.g. post-resize save or search/file setting) must not yank expanded panels.
        Assert.False(WidgetCompactTransitionPolicy.ShouldReanchorExpandedOnSettingsChange(
            targetCollapsed: false,
            usesCompactExpansionGeometry: true,
            previousBehavior: WidgetCollapseBehavior.Click,
            currentBehavior: WidgetCollapseBehavior.Click,
            previousWidthMode: SettingsService.WidgetCompactWidthModeAligned,
            currentWidthMode: SettingsService.WidgetCompactWidthModeAligned,
            previousArrangementMode: SettingsService.WidgetCapsuleArrangementFree,
            currentArrangementMode: SettingsService.WidgetCapsuleArrangementFree));

        // Width mode switched via SettingsHost IPC (Independent -> Aligned) must re-anchor expanded panels.
        Assert.True(WidgetCompactTransitionPolicy.ShouldReanchorExpandedOnSettingsChange(
            targetCollapsed: false,
            usesCompactExpansionGeometry: true,
            previousBehavior: WidgetCollapseBehavior.Click,
            currentBehavior: WidgetCollapseBehavior.Click,
            previousWidthMode: SettingsService.WidgetCompactWidthModeIndependent,
            currentWidthMode: SettingsService.WidgetCompactWidthModeAligned,
            previousArrangementMode: SettingsService.WidgetCapsuleArrangementFree,
            currentArrangementMode: SettingsService.WidgetCapsuleArrangementFree));

        // Arrangement mode switched (Free -> Bar) must re-anchor expanded panels.
        Assert.True(WidgetCompactTransitionPolicy.ShouldReanchorExpandedOnSettingsChange(
            targetCollapsed: false,
            usesCompactExpansionGeometry: true,
            previousBehavior: WidgetCollapseBehavior.Click,
            currentBehavior: WidgetCollapseBehavior.Click,
            previousWidthMode: SettingsService.WidgetCompactWidthModeAligned,
            currentWidthMode: SettingsService.WidgetCompactWidthModeAligned,
            previousArrangementMode: SettingsService.WidgetCapsuleArrangementFree,
            currentArrangementMode: SettingsService.WidgetCapsuleArrangementBar));

        // Collapse behavior switched (Expanded -> Click) must re-anchor expanded panels.
        Assert.True(WidgetCompactTransitionPolicy.ShouldReanchorExpandedOnSettingsChange(
            targetCollapsed: false,
            usesCompactExpansionGeometry: true,
            previousBehavior: WidgetCollapseBehavior.Expanded,
            currentBehavior: WidgetCollapseBehavior.Click,
            previousWidthMode: SettingsService.WidgetCompactWidthModeAligned,
            currentWidthMode: SettingsService.WidgetCompactWidthModeAligned,
            previousArrangementMode: SettingsService.WidgetCapsuleArrangementFree,
            currentArrangementMode: SettingsService.WidgetCapsuleArrangementFree));

        // Collapsed capsules never enter expanded re-anchor.
        Assert.False(WidgetCompactTransitionPolicy.ShouldReanchorExpandedOnSettingsChange(
            targetCollapsed: true,
            usesCompactExpansionGeometry: true,
            previousBehavior: WidgetCollapseBehavior.Click,
            currentBehavior: WidgetCollapseBehavior.Click,
            previousWidthMode: SettingsService.WidgetCompactWidthModeIndependent,
            currentWidthMode: SettingsService.WidgetCompactWidthModeAligned,
            previousArrangementMode: SettingsService.WidgetCapsuleArrangementFree,
            currentArrangementMode: SettingsService.WidgetCapsuleArrangementBar));
    }

    [Theory]
    [InlineData(WidgetCollapseBehavior.System, WidgetCollapseBehaviorNames.System)]
    [InlineData(WidgetCollapseBehavior.Expanded, WidgetCollapseBehaviorNames.Expanded)]
    [InlineData(WidgetCollapseBehavior.Click, WidgetCollapseBehaviorNames.Click)]
    [InlineData(WidgetCollapseBehavior.Smart, WidgetCollapseBehaviorNames.Smart)]
    public void ResolveInitialGroupCollapseBehavior_PreservesExplicitTargetOverrideInsteadOfResettingToSystem(
        WidgetCollapseBehavior targetOverride,
        string expectedSettingValue)
    {
        var target = new WidgetConfig { Id = "target", Name = "Target" };
        WidgetCollapseBehaviorNames.SetOverride(target, targetOverride);

        string resolved = WidgetGroupCompactStatePolicy.ResolveInitialGroupCollapseBehavior(target);

        Assert.Equal(expectedSettingValue, resolved);
    }

    [Fact]
    public void ScrubCompactGeometryIfAlwaysExpanded_ClearsDormantCapsuleFieldsOnlyWhenEffectiveBehaviorIsExpanded()
    {
        var alwaysExpandedTarget = new WidgetConfig
        {
            Id = "target-expanded",
            CompactWidth = 272,
            CompactPlacement = new WidgetCompactPlacement { X = 2072, Y = 1080, PositionAnchor = WidgetPositionAnchors.RightBottom }
        };
        WidgetCollapseBehaviorNames.SetOverride(alwaysExpandedTarget, WidgetCollapseBehavior.Expanded);
        var expandedGroup = new WidgetGroupConfig
        {
            IsCollapsed = true,
            CompactWidth = 272,
            CompactPlacement = new WidgetCompactPlacement { X = 2072, Y = 1080, PositionAnchor = WidgetPositionAnchors.RightBottom }
        };

        WidgetGroupCompactStatePolicy.ScrubCompactGeometryIfAlwaysExpanded(
            expandedGroup,
            alwaysExpandedTarget,
            globalCollapseBehavior: WidgetCollapseBehaviorNames.Click);

        Assert.False(expandedGroup.IsCollapsed);
        Assert.Null(expandedGroup.CompactPlacement);
        Assert.Null(expandedGroup.CompactWidth);

        var clickTarget = new WidgetConfig
        {
            Id = "target-click",
            CompactWidth = 272,
            CompactPlacement = new WidgetCompactPlacement { X = 2072, Y = 760, PositionAnchor = WidgetPositionAnchors.RightTop }
        };
        WidgetCollapseBehaviorNames.SetOverride(clickTarget, WidgetCollapseBehavior.Click);
        var clickGroup = new WidgetGroupConfig
        {
            IsCollapsed = false,
            CompactWidth = 272,
            CompactPlacement = new WidgetCompactPlacement { X = 2072, Y = 760, PositionAnchor = WidgetPositionAnchors.RightTop }
        };

        WidgetGroupCompactStatePolicy.ScrubCompactGeometryIfAlwaysExpanded(
            clickGroup,
            clickTarget,
            globalCollapseBehavior: WidgetCollapseBehaviorNames.Expanded);

        Assert.NotNull(clickGroup.CompactPlacement);
        Assert.Equal(272, clickGroup.CompactWidth);
    }

    [Fact]
    public void ClearStaleCompactPlacementOnUngroup_ClearsNonCollapsedSurvivorsWhilePreservingCollapsedAndSmartCapsules()
    {
        var nonCollapsedGroup = new WidgetGroupConfig { IsCollapsed = false };
        var clickSurvivor = new WidgetConfig
        {
            Id = "survivor-click",
            CompactPlacement = new WidgetCompactPlacement { X = 2072, Y = 1080 }
        };

        WidgetGroupCompactStatePolicy.ClearStaleCompactPlacementOnUngroup(
            nonCollapsedGroup,
            clickSurvivor,
            globalCollapseBehavior: WidgetCollapseBehaviorNames.Click);
        Assert.Null(clickSurvivor.CompactPlacement);

        var smartSurvivor = new WidgetConfig
        {
            Id = "survivor-smart",
            CompactPlacement = new WidgetCompactPlacement { X = 2072, Y = 152 }
        };
        WidgetCollapseBehaviorNames.SetOverride(smartSurvivor, WidgetCollapseBehavior.Smart);
        WidgetGroupCompactStatePolicy.ClearStaleCompactPlacementOnUngroup(
            nonCollapsedGroup,
            smartSurvivor,
            globalCollapseBehavior: WidgetCollapseBehaviorNames.Expanded);
        Assert.NotNull(smartSurvivor.CompactPlacement);

        var collapsedGroup = new WidgetGroupConfig { IsCollapsed = true };
        var collapsedClickSurvivor = new WidgetConfig
        {
            Id = "survivor-collapsed-click",
            CompactPlacement = new WidgetCompactPlacement { X = 2072, Y = 238 }
        };
        WidgetGroupCompactStatePolicy.ClearStaleCompactPlacementOnUngroup(
            collapsedGroup,
            collapsedClickSurvivor,
            globalCollapseBehavior: WidgetCollapseBehaviorNames.Click);
        Assert.NotNull(collapsedClickSurvivor.CompactPlacement);
    }

    [Fact]
    public void ExpandedBoundsRestoreAndResizePersistence_WiringContractsHold()
    {
        string collapse = File.ReadAllText(TestPaths.FromRepository("src/DeskBox/Views/WidgetWindowBase.Collapse.cs"));
        string bounds = File.ReadAllText(TestPaths.FromRepository("src/DeskBox/Views/WidgetWindowBase.Bounds.cs"));
        string contentWindow = File.ReadAllText(TestPaths.FromRepository("src/DeskBox/Views/ContentWidgetWindow.xaml.cs"));
        string groups = File.ReadAllText(TestPaths.FromRepository("src/DeskBox/Services/WidgetManager.Groups.cs"));

        int resolveStart = collapse.IndexOf("protected RectInt32 ResolveWidgetBoundsForCurrentState(out bool placementFellBack)", StringComparison.Ordinal);
        int resolveEnd = collapse.IndexOf("private RectInt32 GetCompactBounds(", resolveStart, StringComparison.Ordinal);
        string resolveBody = collapse[resolveStart..resolveEnd];
        Assert.Contains("WidgetCompactTransitionPolicy.ShouldUsePersistedExpandedBoundsOnRestore(", resolveBody, StringComparison.Ordinal);
        Assert.Contains("return ExpandContentBoundsToHost(contentBounds);", resolveBody, StringComparison.Ordinal);

        Assert.Contains("TryCommitManualExpandPlacement(collapsed, persistManualState, restoresPersistedExpandedPlacement, to);", collapse, StringComparison.Ordinal);
        Assert.Contains("WidgetCompactTransitionPolicy.ShouldReanchorExpandedOnSettingsChange(", collapse, StringComparison.Ordinal);

        int applyStart = bounds.IndexOf("protected void ApplyWindowBounds(", StringComparison.Ordinal);
        int applyEnd = bounds.IndexOf("private void UpdateConfigPhysicalPositionOnly(", applyStart, StringComparison.Ordinal);
        string applyBody = bounds[applyStart..applyEnd];
        Assert.Contains("!IsCompactTransitionActive", applyBody, StringComparison.Ordinal);
        Assert.DoesNotContain("!UsesCompactExpansionGeometry()", applyBody, StringComparison.Ordinal);

        int updateStart = contentWindow.IndexOf("protected override void UpdateConfigBoundsFromPhysical(", StringComparison.Ordinal);
        int updateEnd = contentWindow.IndexOf("protected override Windows.UI.Color BuildNativeBackdropTintColor(", updateStart, StringComparison.Ordinal);
        string updateBody = contentWindow[updateStart..updateEnd];
        Assert.DoesNotContain("SettingsService.SaveDebounced();", updateBody, StringComparison.Ordinal);
        Assert.Contains("SettingsService.SaveDebounced(notifySubscribers: false);", updateBody, StringComparison.Ordinal);

        Assert.Contains("WidgetGroupCompactStatePolicy.ResolveInitialGroupCollapseBehavior(target)", groups, StringComparison.Ordinal);
        Assert.Contains("WidgetGroupCompactStatePolicy.ScrubCompactGeometryIfAlwaysExpanded(", groups, StringComparison.Ordinal);
        Assert.Contains("WidgetGroupCompactStatePolicy.ClearStaleCompactPlacementOnUngroup(", groups, StringComparison.Ordinal);
    }

    [Fact]
    public void ScrubCompactGeometryIfAlwaysExpanded_GroupOverload_AndGroupCompactWidthNormalization_Work()
    {
        var expandedGroup = new WidgetGroupConfig
        {
            CollapseBehavior = WidgetCollapseBehaviorNames.Expanded,
            IsCollapsed = true,
            CompactPlacement = new WidgetCompactPlacement { X = 100, Y = 200 },
            CompactWidth = 260
        };
        Assert.True(WidgetGroupCompactStatePolicy.ScrubCompactGeometryIfAlwaysExpanded(
            expandedGroup,
            globalCollapseBehavior: WidgetCollapseBehaviorNames.Click));
        Assert.False(expandedGroup.IsCollapsed);
        Assert.Null(expandedGroup.CompactPlacement);
        Assert.Null(expandedGroup.CompactWidth);

        var settings = new AppSettings();
        settings.Widgets.Add(new WidgetConfig { Id = "w1", Name = "One", WidgetKind = WidgetKind.File });
        settings.Widgets.Add(new WidgetConfig { Id = "w2", Name = "Two", WidgetKind = WidgetKind.File });
        settings.WidgetGroups.Add(new WidgetGroupConfig
        {
            Id = "g1",
            SurfaceId = "s1",
            MemberIds = ["w1", "w2"],
            ActiveMemberId = "w1",
            CompactWidth = 9999
        });
        Assert.True(WidgetGroupSettings.Normalize(settings));
        Assert.Equal(WidgetCompactBoundsCalculator.MaxWidth, settings.WidgetGroups[0].CompactWidth);
    }
}
