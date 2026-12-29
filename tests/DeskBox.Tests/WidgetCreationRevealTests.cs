using DeskBox.Models;
using DeskBox.Services;
using Windows.Graphics;

namespace DeskBox.Tests;

public sealed class WidgetCreationRevealTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "DeskBox.Tests", Guid.NewGuid().ToString("N"));
    private readonly AppSettings _settings;
    private readonly WidgetManager _manager;
    private static readonly WidgetScreenInfo Main = new(1, "primary-panel", "main",
        new(0, 0, 1920, 1080), new(0, 0, 1920, 1032), true, 1);
    private static readonly WidgetScreenInfo Left = new(2, "left-panel", "left",
        new(-1920, -200, 1920, 1080), new(-1920, -200, 1920, 1040), false, 1.5);
    private readonly WidgetScreenInfo[] _screens = [Main, Left];

    public WidgetCreationRevealTests()
    {
        var settings = new SettingsService(Path.Combine(_root, "settings"));
        var files = new FileService();
        var desktop = Directory.CreateDirectory(Path.Combine(_root, "desktop")).FullName;
        _manager = new WidgetManager(settings, files, TestOrganizerServices.Create(settings, files),
            new ThemeService(settings), new QuickCaptureService(new QuickCaptureStore(Path.Combine(_root, "quick"))),
            () => desktop, recycleManagedFolderDeletes: false);
        _settings = settings.Settings;
        _settings.WidgetShell.WidgetLayerMode = "Dynamic";
        _settings.WidgetShell.DynamicClickRaiseScope = "CurrentDisplay";
        _settings.WidgetShell.WidgetCollapseBehavior = "Expanded";
        _settings.WidgetShell.WidgetSnapSpacing = 5;
        _settings.WidgetLayout.WidgetNewPlacementTarget = SettingsService.WidgetNewPlacementSpecificDisplay;
        _settings.WidgetLayout.WidgetDefaultBoundScreenId = Left.StableId;
    }

    private WidgetConfig Add(string id, WidgetScreenInfo display, int x, int y)
    {
        var config = new WidgetConfig
        {
            Id = id, WidgetKind = WidgetKind.File, IsVisible = false,
            ScreenBindingMode = WidgetScreenBindingMode.Pinned, BoundScreenId = display.StableId,
            X = x, Y = y, Width = 280, Height = 400,
            BoundsCoordinateVersion = WidgetConfig.CurrentBoundsCoordinateVersion
        };
        _settings.WidgetLayout.Widgets.Add(config);
        return config;
    }

    [Theory]
    [InlineData("Dynamic", "CurrentDisplay", false, true)]
    [InlineData("Dynamic", "Single", false, false)]
    [InlineData("Dynamic", "AllDisplays", true, true)]
    [InlineData("QuickReveal", "Single", true, true)]
    [InlineData("DesktopPinned", "CurrentDisplay", true, true)]
    public void RevealScope_UsesLandingDisplayAndSeparatesForegroundFromVisibility(
        string layer, string scope, bool all, bool raisePeer)
    {
        _settings.WidgetShell.WidgetLayerMode = layer;
        _settings.WidgetShell.DynamicClickRaiseScope = scope;
        var target = Add("new", Left, -1000, 12);
        Add("peer", Left, -500, 0);
        Add("other", Main, 0, 0);
        Add("parked", Left, -1200, 0).IsDisabled = true;
        Add("deleted", Left, -600, 0);
        _settings.WidgetLayout.DeletedWidgetIds.Add("deleted");
        Add("unsupported", Left, -1300, 0).WidgetKind = WidgetKind.SystemMonitor;
        Add("disabled", Left, -1100, 0).WidgetKind = WidgetKind.Weather;
        FeatureWidgetSettings.SetEnabled(_settings, WidgetKind.Weather, false);
        Add("active", Main, 300, 300);
        Add("inactive", Left, -1500, 100);
        _settings.WidgetLayout.WidgetGroups.Add(new WidgetGroupConfig
        {
            MemberIds = ["active", "inactive"], ActiveMemberId = "active",
            X = -1800, Y = 0, Width = 250, Height = 200,
            ScreenBindingMode = WidgetScreenBindingMode.Pinned, BoundScreenId = Left.StableId
        });
        var plan = _manager.PlanCreationReveal([target], _screens);
        Assert.Equal(all, plan.CoversAllDisplays);
        Assert.True(plan.Participants.SetEquals(all ? ["new","active","peer","other"] : ["new","active","peer"]));
        Assert.True(plan.Raise("new"));
        Assert.Equal(raisePeer, plan.Raise("peer"));
    }

    [Fact]
    public void FilePrompt_OnlyTheRequestedCurrentHostCanFinishCreationAtRest()
    {
        using var dialog = _manager.SessionManager.BeginInteraction("export", WidgetInteractionKind.Shell, 10);
        var target = Add("new", Left, -1000, 12);
        var peer = Add("peer", Left, -500, 0);
        var plan = _manager.PlanCreationReveal([target], _screens);
        Assert.Contains(peer.Id, plan.Participants);
        bool Present(WidgetConfig config, TrayWindowState state = TrayWindowState.NeedsShow) =>
            _manager.CanPresentUnraisedCreation(plan, config, state, quickReveal: false, sessionActive: false);
        Assert.True(Present(target));
        Assert.False(Present(peer));
        Assert.False(Present(target, TrayWindowState.Unavailable));
        Assert.False(Present(target, TrayWindowState.Presented));
        Assert.False(_manager.CanPresentUnraisedCreation(plan, target, TrayWindowState.NeedsShow,
            quickReveal: true, sessionActive: false));
        Assert.True(_manager.CanPresentUnraisedCreation(plan, target, TrayWindowState.NeedsShow,
            quickReveal: true, sessionActive: true));
        target.IsDisabled = true;
        Assert.False(Present(target));
        target.IsDisabled = false;
        _settings.WidgetLayout.WidgetGroups.Add(new WidgetGroupConfig
        {
            MemberIds = [target.Id, peer.Id], ActiveMemberId = peer.Id
        });
        Assert.False(Present(target));
        _settings.WidgetLayout.WidgetGroups.Clear();
        _settings.WidgetLayout.Widgets.Remove(target);
        Add(target.Id, Left, -900, 10);
        Assert.False(Present(target));
        Assert.True(dialog.IsCurrent);
        Assert.False(_manager.WidgetsRaisedFromTray);
        Assert.False(_manager.HasDeferredLayerWork);
    }

    [Fact]
    public void ColdFrameInterruption_DoesNotFinishShowingUnrequestedPeersOrStartAQuickReveal()
    {
        var first = Add("first", Left, -1000, 12);
        var second = Add("second", Left, -1300, 12);
        var peer = Add("peer", Left, -500, 0);
        var plan = _manager.PlanCreationReveal([first, second], _screens);
        Assert.True(plan.Raise(peer.Id));
        Assert.True(plan.KeepAfterInterruption(first.Id, quickReveal: false, sessionActive: false));
        Assert.True(plan.KeepAfterInterruption(second.Id, quickReveal: true, sessionActive: true));
        Assert.False(plan.KeepAfterInterruption(first.Id, quickReveal: true, sessionActive: false));
        Assert.False(plan.KeepAfterInterruption(peer.Id, quickReveal: false, sessionActive: true));
        Assert.False(plan.KeepAfterInterruption(peer.Id, quickReveal: true, sessionActive: true));
    }

    [Fact]
    public void InterruptedCreation_SavesOnlyWhenTheRequestedHostChangedItsVisibilityIntent()
    {
        var target = Add("target", Left, -1000, 12);
        var prior = _manager.CaptureCreationVisibility(target);
        Assert.False(prior.Changed);
        target.IsVisible = true;
        Assert.True(prior.Changed);

        // An already enabled host may have been hidden only for startup.
        var prepared = _manager.CaptureCreationVisibility(target);
        target.IsVisible = true;
        Assert.False(prepared.Changed);
        Assert.True(prepared.IsVisible);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void InterruptedCreation_GroupIntentSurvivesTemporaryShow(
        bool groupVisible, bool activeVisible)
    {
        var active = Add("active", Left, -1000, 12);
        var inactive = Add("other", Left, -500, 0);
        active.IsVisible = activeVisible;
        inactive.IsVisible = groupVisible;
        var group = new WidgetGroupConfig
        {
            MemberIds = [active.Id, inactive.Id], ActiveMemberId = active.Id, IsVisible = groupVisible
        };
        _settings.WidgetLayout.WidgetGroups.Add(group);
        var prior = _manager.CaptureCreationVisibility(active);
        Assert.False(prior.Changed);
        Assert.True(_manager.SetWidgetGroupVisibility(active, true, persist: false));
        bool needsSave = prior.Changed;
        Assert.True(_manager.SetWidgetGroupVisibility(active, prior.IsVisible, persist: false));
        Assert.Equal(groupVisible, group.IsVisible);
        Assert.Equal(groupVisible, active.IsVisible);
        Assert.Equal(groupVisible, inactive.IsVisible);
        Assert.Equal(!groupVisible, needsSave);
    }

    [Fact]
    public void NewWidget_ReservesHiddenPeersAndPendingHostsAtPhysicalScale()
    {
        Add("unavailable", Left, -456, -92).IsDisabled = true;
        Add("other", Main, 0, 0);
        var first = new WidgetConfig { Width = 280, Height = 400 };
        _manager.ApplyNewWidgetPlacementCore(first, _screens);
        Assert.Equal((-456d, -92d, 280d, 400d), (first.X, first.Y, first.Width, first.Height));
        first.IsVisible = false;
        _settings.WidgetLayout.Widgets.Add(first);
        var second = new WidgetConfig { Width = 280, Height = 400 };
        _manager.ApplyNewWidgetPlacementCore(second, _screens);
        Assert.Equal((-884d, -92d), (second.X, second.Y));
        Assert.Equal(Left.StableId, second.BoundScreenId);
        Assert.Equal((-456d,-92d), (first.X,first.Y));
        Assert.False(first.IsVisible);
    }

    [Fact]
    public void Reenable_PreservesOverlappingAndLockedPositionsWithoutStampingAnEdit()
    {
        var peer = Add("peer", Main, 100, 100);
        var free = Add("free", Main, 900, 200);
        var locked = Add("locked", Main, 100, 100);
        locked.IsPositionLocked = true;
        var target = Add("target", Main, 100, 100);
        Assert.Equal([target, free, locked], _manager.PrepareCreationParticipants([target, free, locked], true));
        Assert.Equal((100d, 100d), (target.X, target.Y));
        Assert.Equal((100d, 100d), (peer.X, peer.Y));
        Assert.Equal((100d, 100d), (locked.X, locked.Y));
        Assert.Equal((900d, 200d), (free.X, free.Y));
        Assert.Null(free.LastUserPlacementUtc);
        Assert.Null(target.LastUserPlacementUtc);
    }

    [Fact]
    public void IconCellsAreAdvisoryOnlyOnCreation()
    {
        _settings.WidgetLayout.WidgetNewPlacementTarget = SettingsService.WidgetNewPlacementMainDisplay;
        var widget = new WidgetConfig { Width = 280, Height = 400 };
        var icon = new RectInt32(1616,72,76,100);
        _manager.ApplyNewWidgetPlacementCore(widget, _screens, new() { IconCells = [icon] });
        Assert.False(DeskBox.Services.Display.WorkspaceLayout.Intersects(icon,
            new RectInt32((int)widget.X, (int)widget.Y, 280, 400)));
        Assert.Equal((280d,400d), (widget.Width,widget.Height));
        _manager.ApplyNewWidgetPlacementCore(widget, _screens, new() { IconCells = [Main.WorkArea] });
        Assert.Equal((280d,400d), (widget.Width,widget.Height));
        var columns = DesktopIconPositionInterop.MergeIconColumns(
            [new(-200,100,76,100),new(-200,0,76,100),new(-200,300,76,100)]);
        Assert.Equal(new RectInt32(-200,0,76,200), columns[0]);
        Assert.Equal(2,columns.Length);
    }

    [Fact]
    public void IconLabelAndSpacingAreClippedBeforeDesktopDpiConversion()
    {
        Assert.Equal(new RectInt32(0,2,90,100),
            DesktopIconPositionInterop.IconCell(new(14,2), new(76,100), 1920,1080));
        Assert.Equal(new RectInt32(1855,1002,65,78),
            DesktopIconPositionInterop.IconCell(new(1880,1002), new(76,100), 1920,1080));
    }

    [Fact]
    public void UngroupedUnboundAndHiddenWidgetsStillReserveSpace()
    {
        _settings.WidgetLayout.WidgetNewPlacementTarget = SettingsService.WidgetNewPlacementMainDisplay;
        var peer = Add("peer", Main, 1616, 72);
        peer.ScreenBindingMode = WidgetScreenBindingMode.Unbound;
        peer.BoundScreenId = null;
        var next = new WidgetConfig { Width = 280, Height = 400 };
        _manager.ApplyNewWidgetPlacementCore(next, _screens);
        Assert.Equal((1616d,477d), (next.X,next.Y));
        Assert.False(peer.IsVisible);
        Assert.Null(peer.LastUserPlacementUtc);
    }

    [Fact]
    public void OfflineTargetUsesFallbackDisplayAndUnknownTopologyDoesNotRevealUnrelatedScreens()
    {
        var target = Add("new", Left, -1000, 0);
        Add("peer", Main, 100, 100);
        Assert.True(_manager.PlanCreationReveal([target], [Main]).Participants.SetEquals(["new", "peer"]));
        Assert.True(_manager.PlanCreationReveal([target], []).Participants.SetEquals(["new"]));
        target.IsDisabled = true;
        Assert.Empty(_manager.PlanCreationReveal([target], _screens).Participants);
    }

    [Fact]
    public void HiddenGroup_UsesOneHostAndProtectsBothCapsuleAndExpandedArea()
    {
        Add("a", Left, -800, 100);
        Add("b", Left, -300, 100);
        _settings.WidgetLayout.WidgetGroups.Add(new WidgetGroupConfig
        {
            MemberIds = ["a","b"], ActiveMemberId = "a", IsVisible = false,
            X = 1349, Y = 25, Width = 557, Height = 690,
            BoundsCoordinateVersion = WidgetConfig.CurrentBoundsCoordinateVersion,
            ScreenBindingMode = WidgetScreenBindingMode.Pinned, BoundScreenId = Main.StableId,
            CollapseBehavior = "Smart"
        });
        var obstacles = _manager.CollectPlacementObstacles(_screens, useSavedPositions: true);
        var compact = Assert.Single(obstacles, o => !o.ExpandedPreview);
        var expanded = Assert.Single(obstacles, o => o.ExpandedPreview);
        Assert.Equal(new RectInt32(1349,25,557,690), expanded.Bounds);
        Assert.Equal(1349, compact.Bounds.X);
        Assert.True(compact.Bounds.Height < expanded.Bounds.Height);
        Assert.All(_settings.WidgetLayout.Widgets, w => Assert.Null(w.CompactPlacement));
    }

    [Fact]
    public void Reenable_CompactCollisionPreservesBothPlacements()
    {
        var peer = Add("peer", Main, 100, 100);
        var returning = Add("back", Main, 1200, 100);
        WidgetCollapseBehaviorNames.SetOverride(returning, WidgetCollapseBehavior.Smart);
        WidgetCompactBoundsCalculator.CapturePlacementCore(returning, new(100,100,280,52), Main.WorkArea, Main);
        Assert.Single(_manager.PrepareCreationParticipants([returning], true));
        Assert.Equal((1200d,100d), (returning.X, returning.Y));
        Assert.Equal((100d,100d), (peer.X, peer.Y));
        var capsule = Assert.IsType<WidgetCompactPlacement>(returning.CompactPlacement);
        Assert.Equal((100d,100d), (capsule.X,capsule.Y));
        Assert.Null(peer.CompactPlacement);
    }

    [Fact]
    public void ExplicitOrganizationBoundsWin_AndSourceOverridesConfiguredDisplay()
    {
        var source = Add("source", Main, 1616, 72);
        var next = new WidgetConfig { Width = 280, Height = 400 };
        _manager.ApplyNewWidgetPlacementCore(next, _screens, new(SourceSurfaceId: source.Id));
        Assert.Equal((1616d,477d), (next.X,next.Y));
        Assert.Equal(Main.StableId, next.BoundScreenId);
        var planned = new WidgetConfig();
        _manager.ApplyNewWidgetPlacementCore(planned, _screens, new(new RectInt32(-1650, 32, 480, 390), source.Id));
        Assert.Equal((-1650d,32d,320d,260d), (planned.X,planned.Y,planned.Width,planned.Height));
        Assert.Equal(Left.StableId, planned.BoundScreenId);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
