using DeskBox.Models;
using DeskBox.Services;
using Windows.Graphics;

namespace DeskBox.Tests;

public sealed class FixedPlacementRecoveryTests
{
    private const int Current = WidgetConfig.CurrentBoundsCoordinateVersion;

    private static WidgetTopologyMonitorProfile Monitor(string id, int left, int height = 1080) => new()
    {
        StableId = id, DeviceName = id, IsPrimary = left == 0,
        WorkAreaX = left, MonitorX = left, MonitorWidth = 1920, WorkAreaWidth = 1860,
        WorkAreaHeight = height, MonitorHeight = height, DpiScale = 1.25
    };

    private static AppSettings Settings(params WidgetConfig[] widgets)
    {
        var s = new AppSettings
        {
            Widgets = [.. widgets], AdaptiveDisplayLayout = false,
            WidgetDisplayScalingMode = SettingsService.WidgetDisplayScalingFixedSize
        };
        s.WidgetShell.WidgetCollapseBehavior = WidgetCollapseBehaviorNames.Click;
        s.WidgetShell.WidgetCompactWidthMode = SettingsService.WidgetCompactWidthModeAligned;
        s.WidgetShell.WidgetCapsuleArrangementMode = SettingsService.WidgetCapsuleArrangementFree;
        s.WidgetShell.WidgetCompactHeight = 52;
        s.WidgetShell.WidgetCompactHeightIsCustom = true;
        foreach (var w in widgets) FeatureWidgetSettings.SetEnabled(s, w.WidgetKind, true);
        return s;
    }

    private static WidgetConfig Widget(string id, string screen, double x, double y,
        double width, double height) => new()
    {
        Id = id, WidgetKind = WidgetKind.File, Name = id, Width = width, Height = height,
        PositionMonitorStableId = screen, PositionMonitorDeviceName = screen,
        ScreenBindingMode = WidgetScreenBindingMode.Pinned, BoundScreenId = screen,
        PositionAnchor = WidgetPositionAnchors.RightTop, PositionMarginX = x, PositionMarginY = y,
        X = 1860 - Math.Round(x * 1.25) - Math.Round(width * 1.25), Y = Math.Round(y * 1.25),
        BoundsCoordinateVersion = Current
    };

    private static WidgetSurfaceLayoutProfile Entry(WidgetConfig w, double frameWidth, double frameHeight) => new()
    {
        PositionMonitorStableId = w.PositionMonitorStableId, PositionAnchor = w.PositionAnchor,
        PositionMarginX = w.PositionMarginX, PositionMarginY = w.PositionMarginY, X = w.X, Y = w.Y,
        Width = w.Width, Height = w.Height, CompactPlacement = w.CompactPlacement, CompactWidth = w.CompactWidth,
        IsAuthoritative = true, BoundsCoordinateVersion = Current,
        Reference = new WidgetSurfaceLayoutReference
        {
            FrameWidth = frameWidth, FrameHeight = frameHeight, Width = w.Width, Height = w.Height,
            PositionAnchor = w.PositionAnchor, PositionMarginX = w.PositionMarginX, PositionMarginY = w.PositionMarginY
        }
    };

    // Feedback 2095, 08:53. A follow-primary group had a 1536 x 912
    // reference while both local panels occupied the current 1488 x 960 frame.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MixedReferenceFrames_RepairOnlyAProjectedCollision(bool intentional)
    {
        var files = Widget("files", "home", 0, 195.2, 426.4, 235.2);
        var music = Widget("music", "home", 4.8, 217.6, 368.8, 186.4);
        var clock = Widget("clock", "home", 4.8, 4.8, 368.8, 207.2);
        var s = Settings(files, music, clock);
        var group = new WidgetGroupConfig { SurfaceId = "group", MemberIds = [files.Id],
            ActiveMemberId = files.Id, IsSizeLocked = true, IsPositionLocked = true };
        var layout = Entry(files, intentional ? 1488 : 1536, intentional ? 960 : 912);
        var anchor = Entry(music, 1488, 960);
        WidgetTopologyLayoutService.CoordinateFixedLayouts(s,
            [("group",files,group,layout,false), ("music",music,null,anchor,false),
             ("clock",clock,null,Entry(clock,1488,960),false)], [Monitor("home", 0, 1200)]);
        Assert.Equal(1393, anchor.X);
        Assert.Equal(272, anchor.Y);
        Assert.Equal(426.4, layout.Width);
        Assert.Equal(235.2, layout.Height);
        Assert.Equal(0, layout.Reference!.PositionMarginX);
        Assert.Equal(195.2, layout.Reference.PositionMarginY);
        Assert.True(layout.IsAuthoritative);
        if (intentional)
        {
            Assert.Equal(1327, layout.X);
            Assert.Equal(244, layout.Y);
        }
        else Assert.True(layout.X + 533 <= anchor.X || layout.Y >= anchor.Y + 233);
    }

    // Second unplug, 09:02. The expanded panel and its capsule have different
    // independent anchors. Only the capsule participates in resting geometry.
    [Theory]
    [InlineData(0, false)]
    [InlineData(-1920, false)]
    [InlineData(0, true)]
    public void BorrowedClipboard_UsesActualCompactRectAndRespectsCapsuleBar(int origin, bool bar)
    {
        var group = Widget("group", "home", 0, 205.33, 426.4, 247.71);
        var music = Widget("music", "home", 0, 0, 426, 200);
        var clip = Widget("clipboard", "home", 4.8, 76.52, 368.8, 456.8);
        clip.WidgetKind = WidgetKind.Clipboard;
        clip.PositionAnchor = WidgetPositionAnchors.RightBottom;
        clip.IsCollapsed = true;
        clip.CompactPlacement = new WidgetCompactPlacement { PositionAnchor = WidgetPositionAnchors.RightTop,
            BoundsCoordinateVersion = Current, PositionMarginX = 4.8, PositionMarginY = 330.68,
            X = origin + 1393, Y = 413, PositionMonitorStableId = "home" };
        var s = Settings(group, music, clip);
        if (bar) s.WidgetShell.WidgetCapsuleArrangementMode = SettingsService.WidgetCapsuleArrangementBar;
        var layout = Entry(clip, 1488, 960);
        layout.IsAuthoritative = false;
        WidgetTopologyLayoutService.CoordinateFixedLayouts(s,
            [("group",group,null,Entry(group,1872,1080),false), ("music",music,null,Entry(music,1872,1080),false),
             ("clipboard",clip,null,layout,true)], [Monitor("home", origin)]);
        var c = layout.CompactPlacement!;
        Assert.Equal(4.8, layout.PositionMarginX);
        Assert.Equal(76.52, layout.PositionMarginY);
        Assert.Equal(456.8, layout.Height);
        Assert.False(layout.IsAuthoritative);
        if (bar) { Assert.Equal(413, c.Y); return; }
        Assert.True(c.X + 461 <= origin + 1327 || c.Y >= 567);
        Assert.Equal(c.X, origin + 1860 - 461 - Math.Round(c.PositionMarginX * 1.25));
        Assert.Equal(c.Y, Math.Round(c.PositionMarginY * 1.25));
    }

    [Fact]
    public void UnplugReplug_IndependentCapsuleDoesNotOverwriteHomeOrBorrowExpandedBounds()
    {
        var resident = Widget("files", "home", 0, 205.6, 426.4, 248);
        var visitor = Widget("visitor", "external", 40, 620, 368.8, 175);
        visitor.IsCollapsed = true;
        visitor.X -= 1920;
        visitor.CompactPlacement = new WidgetCompactPlacement
        {
            BoundsCoordinateVersion = Current, PositionAnchor = WidgetPositionAnchors.RightTop,
            PositionMarginX = 4.8, PositionMarginY = 330.4, X = -527, Y = 413,
            PositionMonitorStableId = "external", PositionMonitorDeviceName = "external"
        };
        var s = Settings(resident, visitor);
        var service = new WidgetTopologyLayoutService();
        var duo = WidgetTopologyLayoutService.CreateSnapshotForTest(Monitor("home", 0), Monitor("external", -1920));
        var one = WidgetTopologyLayoutService.CreateSnapshotForTest(Monitor("home", 0));
        service.Activate(s, duo);
        var area = new RectInt32(0, 0, 1860, 1080);
        for (int i = 0; i < 3; i++)
        {
            service.Activate(s, one);
            var preview = WidgetPlacementPreviewResolver.ResolveSurfaces(s,
                [new WidgetScreenInfo(1, "home", "home", area, area, true, 1.25)], n => n.ToString(), x => x);
            var capsule = Assert.Single(preview, x => x.ApplyWidgetId == visitor.Id);
            Assert.True(capsule.IsCompact);
            var bounds = capsule.PreviewBounds!.Value;
            Assert.True(bounds.X + bounds.Width <= 1327 || bounds.Y >= 567 || bounds.Y + bounds.Height <= 257);
            Assert.Equal(1327, resident.X);
            Assert.Equal("external", visitor.BoundScreenId);
            service.Activate(s, duo);
            Assert.Equal(4.8, visitor.CompactPlacement!.PositionMarginX, 5);
            Assert.Equal(330.4, visitor.CompactPlacement.PositionMarginY, 5);
            Assert.Equal(40, visitor.PositionMarginX, 5);
            Assert.Equal(620, visitor.PositionMarginY, 5);
        }
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public void DerivedCapsule_ReverseDirectionAvoidsUnreachableSlot(bool adaptive, bool up)
    {
        // Only the gap below (Up) / above (Down) the resident is reachable.
        // The nearer gap would push the visitor's expanded panel off screen.
        var resident = Widget("files", "home", 0, up ? 160 : 424, 1000, 280);
        resident.IsPositionLocked = resident.IsSizeLocked = true;
        var visitor = Widget("visitor", "external", 0, 0, 800, 240);
        visitor.PositionAnchor = up ? WidgetPositionAnchors.RightTop : WidgetPositionAnchors.RightBottom;
        visitor.IsCollapsed = true;
        visitor.X -= 1920;
        visitor.Y = up ? 0 : 780;
        WidgetCompactExpansionDirectionPolicy.SetOverride(visitor, up
            ? SettingsService.WidgetCompactExpansionDirectionUp : SettingsService.WidgetCompactExpansionDirectionDown);
        var s = Settings(resident, visitor);
        s.AdaptiveDisplayLayout = adaptive;
        s.WidgetShell.WidgetCompactExpansionDirection = up
            ? SettingsService.WidgetCompactExpansionDirectionDown : SettingsService.WidgetCompactExpansionDirectionUp;
        var service = new WidgetTopologyLayoutService();
        var duo = WidgetTopologyLayoutService.CreateSnapshotForTest(Monitor("home", 0), Monitor("external", -1920));
        var one = WidgetTopologyLayoutService.CreateSnapshotForTest(Monitor("home", 0));
        service.Activate(s, duo);
        service.Activate(s, one);
        var area = new RectInt32(0, 0, 1860, 1080);
        var preview = WidgetPlacementPreviewResolver.ResolveSurfaces(s,
            [new WidgetScreenInfo(1, "home", "home", area, area, true, 1.25)], n => n.ToString(), x => x);
        var capsule = Assert.Single(preview, x => x.ApplyWidgetId == visitor.Id);
        Assert.True(capsule.IsCompact);
        var bounds = capsule.PreviewBounds!.Value;
        Assert.True(up ? bounds.Y >= 550 : bounds.Y + bounds.Height <= 530, $"Unexpected capsule y={bounds.Y}");
        Assert.InRange(visitor.Y, 0, 780);
        Assert.Equal(visitor.Y + (up ? 300 - bounds.Height : 0), bounds.Y);
        Assert.Equal(240, visitor.Height);
        Assert.Null(visitor.CompactPlacement);
        service.Activate(s, duo);
        Assert.Equal(0, visitor.PositionMarginY);
        Assert.Null(visitor.CompactPlacement);
    }

    [Fact]
    public void DerivedGroupCapsule_UsesGroupDirectionAndIndependentWidthAtNegativeOrigin()
    {
        var resident = Widget("local", "home", 0, 160, 1440, 280);
        var member = Widget("member", "home", 0, 0, 800, 240);
        member.CompactWidth = 172;
        var group = new WidgetGroupConfig { SurfaceId = "group", MemberIds = [member.Id], IsCollapsed = true,
            ActiveMemberId = member.Id, CompactExpansionDirection = SettingsService.WidgetCompactExpansionDirectionUp };
        var layout = Entry(member, 1488, 864);
        var s = Settings(member, resident);
        s.WidgetShell.WidgetCompactWidthMode = SettingsService.WidgetCompactWidthModeIndependent;
        s.WidgetShell.WidgetCompactExpansionDirection = SettingsService.WidgetCompactExpansionDirectionDown;
        WidgetTopologyLayoutService.CoordinateFixedLayouts(s,
            [("group", member, group, layout, true), ("local", resident, null, Entry(resident, 1488, 864), false)],
            [Monitor("home", -1920)]);
        Assert.Null(layout.CompactPlacement);
        Assert.InRange(layout.Y + 300 - 65, 550, 1015);
        Assert.Equal(-1060, layout.X);
        Assert.Equal(0, layout.PositionMarginX);
        Assert.Equal(0, layout.Reference!.PositionMarginY);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ColdStartWithSavedOverlap_RespectsManualPlacementAndDoesNotReplayLocalProfile(bool manual)
    {
        var local = Widget("local", "home", 5, 160, 400, 280);
        var visitor = Widget("visitor", "external", 45, 470, 380, 210);
        visitor.X -= 1920;
        visitor.IsCollapsed = true;
        visitor.CompactPlacement = new WidgetCompactPlacement
        {
            BoundsCoordinateVersion = Current, PositionAnchor = WidgetPositionAnchors.RightTop,
            PositionMarginX = 5, PositionMarginY = 220, X = -541, Y = 275,
            PositionMonitorStableId = "external", PositionMonitorDeviceName = "external"
        };
        var s = Settings(local, visitor);
        var first = new WidgetTopologyLayoutService();
        var duo = WidgetTopologyLayoutService.CreateSnapshotForTest(Monitor("home", 0), Monitor("external", -1920));
        var one = WidgetTopologyLayoutService.CreateSnapshotForTest(Monitor("home", 0));
        first.Activate(s, duo);
        first.Activate(s, one);
        // Reproduce a pre-fix, already-persisted capsule underneath a local panel.
        var profile = s.WidgetTopologyLayouts[one.Key];
        var saved = profile.Surfaces[visitor.Id];
        saved.IsAuthoritative = manual;
        saved.CompactPlacement!.PositionMarginX = visitor.CompactPlacement!.PositionMarginX = 5;
        saved.CompactPlacement.PositionMarginY = visitor.CompactPlacement.PositionMarginY = 220;
        saved.CompactPlacement.X = visitor.CompactPlacement.X = 1379;
        saved.CompactPlacement.Y = visitor.CompactPlacement.Y = 275;
        var restored = new WidgetTopologyLayoutService();
        restored.Activate(s, one);
        var c = visitor.CompactPlacement!;
        Assert.Equal(manual, c.X == 1379 && c.Y == 275);
        if (!manual) Assert.True(c.X + 475 <= 1354 || c.Y >= 550 || c.Y + 65 <= 200);
        Assert.Equal(160, local.PositionMarginY);
        Assert.Equal(45, visitor.PositionMarginX);
        Assert.Equal(470, visitor.PositionMarginY);
        Assert.Equal("external", visitor.BoundScreenId);
        var original = s.WidgetTopologyLayouts[duo.Key].Surfaces[visitor.Id];
        Assert.Equal(220, original.CompactPlacement!.PositionMarginY);
        Assert.True(original.IsAuthoritative);
        Assert.False(restored.Activate(s, one));
        Assert.Equal(c.X, visitor.CompactPlacement.X);
        Assert.Equal(c.Y, visitor.CompactPlacement.Y);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public void DisconnectCollapse_PredictsWiderRestingBarBeforeWindowChangesState(bool adaptive, bool independent)
    {
        var local = Widget("local", "home", 220, 80, 200, 210);
        local.IsPositionLocked = local.IsSizeLocked = true;
        var visitor = Widget("visitor", "external", 0, 80, 200, 210);
        visitor.IsVisible = true;
        visitor.X -= 1920;
        visitor.CompactWidth = 480;
        if (independent)
            visitor.CompactPlacement = new WidgetCompactPlacement
            {
                BoundsCoordinateVersion = Current, PositionAnchor = WidgetPositionAnchors.RightTop,
                PositionMarginX = 0, PositionMarginY = 80, X = -660, Y = 100,
                PositionMonitorStableId = "external", PositionMonitorDeviceName = "external"
            };
        var s = Settings(local, visitor);
        s.AdaptiveDisplayLayout = adaptive;
        s.WidgetLayout.WidgetDisplayDisconnectBehavior = SettingsService.WidgetDisplayDisconnectCollapseToCapsule;
        s.WidgetShell.WidgetCompactWidthMode = SettingsService.WidgetCompactWidthModeIndependent;
        var service = new WidgetTopologyLayoutService();
        var duo = WidgetTopologyLayoutService.CreateSnapshotForTest(Monitor("home", 0), Monitor("external", -1920));
        var one = WidgetTopologyLayoutService.CreateSnapshotForTest(Monitor("home", 0));
        service.Activate(s, duo);
        service.Activate(s, one);
        Assert.False(visitor.IsCollapsed);
        Assert.True(LayoutParticipation.CompactAfterActivation(s, visitor, null, one.Monitors));
        var change = LayoutParticipation.DisconnectChange(s, visitor, null, ["home"])!.Value;
        visitor.IsCollapsed = change.Collapsed;
        visitor.DisconnectCollapsedForScreenId = change.Marker;
        var area = new RectInt32(0, 0, 1860, 1080);
        var preview = WidgetPlacementPreviewResolver.ResolveSurfaces(s,
            [new WidgetScreenInfo(1, "home", "home", area, area, true, 1.25)], n => n.ToString(), x => x);
        var bar = Assert.Single(preview, x => x.ApplyWidgetId == visitor.Id).PreviewBounds!.Value;
        var panel = Assert.Single(preview, x => x.ApplyWidgetId == local.Id).PreviewBounds!.Value;
        Assert.Equal(600, bar.Width);
        Assert.False(DeskBox.Services.Display.WorkspaceLayout.Intersects(panel, bar));
        Assert.Equal(independent, visitor.CompactPlacement is not null);
        Assert.False(LayoutParticipation.CompactAfterActivation(s, visitor, null, duo.Monitors));
        service.Activate(s, duo);
        Assert.Equal(80, visitor.PositionMarginY);
        Assert.Equal(0, visitor.PositionMarginX);
        Assert.Equal(200, visitor.Width);
        var expand = LayoutParticipation.DisconnectChange(s, visitor, null, ["external", "home"])!.Value;
        Assert.False(expand.Collapsed);
        Assert.Null(expand.Marker);
        visitor.DisconnectCollapsedForScreenId = null; // the user chose to stay collapsed
        Assert.True(LayoutParticipation.CompactAfterActivation(s, visitor, null, duo.Monitors));
    }
}
