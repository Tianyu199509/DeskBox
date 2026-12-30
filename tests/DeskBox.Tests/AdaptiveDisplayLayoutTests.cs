using System.Text.Json;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.Services.Display;
using Windows.Graphics;
using Xunit.Abstractions;

namespace DeskBox.Tests;

public sealed class AdaptiveDisplayLayoutTests(ITestOutputHelper output)
{
    private static WidgetTopologyMonitorProfile Screen(int width, int height, double scale = 1,
        string id = "panel", int x = 0, int y = 0) => new()
        {
            StableId = id,
            DeviceName = id == "panel" ? @"\\.\DISPLAY1" : @"\\.\DISPLAY2",
            MonitorWidth = width,
            MonitorHeight = height + (int)Math.Round(40 * scale),
            WorkAreaWidth = width,
            WorkAreaHeight = height,
            MonitorX = x,
            MonitorY = y,
            WorkAreaX = x,
            WorkAreaY = y,
            DpiScale = scale,
            IsPrimary = id == "panel"
        };

    private static WidgetConfig Box(string id, int x, int y, int w, int h, string monitor = "panel") => new()
    {
        Id = id,
        Width = w,
        Height = h,
        X = x,
        Y = y,
        PositionAnchor = WidgetPositionAnchors.LeftTop,
        PositionMarginX = x,
        PositionMarginY = y,
        PositionMonitorStableId = monitor,
        PositionMonitorDeviceName = monitor == "panel" ? @"\\.\DISPLAY1" : @"\\.\DISPLAY2",
        BoundsCoordinateVersion = WidgetConfig.CurrentBoundsCoordinateVersion
    };
    private static WidgetDisplayTopologySnapshot Frame(params WidgetTopologyMonitorProfile[] screens) =>
        WidgetTopologyLayoutService.CreateSnapshotForTest(screens);
    private static AppSettings Setup(params WidgetConfig[] widgets) =>
        new() { AdaptiveDisplayLayout = true, Widgets = [.. widgets] };

    private static WidgetSurfaceLayoutProfile Entry(AppSettings settings, string id) =>
        settings.WidgetTopologyLayouts[settings.ActiveWidgetTopologyKey!].Surfaces[id];

    private static AppSettings Restart(AppSettings settings, WidgetDisplayTopologySnapshot display)
    {
        var json = SettingsJsonContext.Default.AppSettings;
        var restored = JsonSerializer.Deserialize(JsonSerializer.Serialize(settings,json),json)!;
        new WidgetTopologyLayoutService().Activate(restored, display);
        return restored;
    }

    [Theory]
    [InlineData(1500, 1040, 1)]
    [InlineData(1920, 1040, 1.25)]
    [InlineData(1600, 900, 1.5)]
    public void ManualStackDoesNotDisableSeparationBetweenUnrelatedWindows(int width, int height, double scale)
    {
        var original = Frame(Screen(1920,1040));
        var service = new WidgetTopologyLayoutService();
        var s = Setup(Box("a",100,50,280,200), Box("b",180,90,280,200),
            Box("c",600,500,300,200), Box("d",1020,500,300,200));
        s.WidgetDisplayScalingMode = "FixedSize";
        s.WidgetShell.WidgetCollapseBehavior = "Expanded";
        service.Activate(s,original);
        service.CaptureSurface(s,s.Widgets[1],original);
        service.Activate(s,Frame(Screen(width,height,scale)));
        var actual = s.Widgets.Select(w => new RectInt32((int)w.X,(int)w.Y,
            (int)Math.Round(w.Width*scale),(int)Math.Round(w.Height*scale))).ToArray();
        Assert.True(WorkspaceLayout.InBounds(actual,width,height));
        for (int i=0; i<actual.Length; i++)
        for (int j=0; j<i; j++)
            Assert.Equal(i == 1 && j == 0, WorkspaceLayout.Intersects(actual[i],actual[j]));
        service.Activate(s,original);
        Assert.Equal(new double[] {100,180,600,1020},s.Widgets.Select(w=>w.X));
    }

    [Theory]
    [InlineData(WidgetKind.Weather)]
    [InlineData(WidgetKind.Todo)]
    [InlineData(WidgetKind.Search)]
    [InlineData(WidgetKind.QuickCapture)]
    public void SwitchingOffAFeatureThenEditingAPeerRetainsItsPosition(WidgetKind kind)
    {
        var screen = Frame(Screen(1920,1040));
        var service = new WidgetTopologyLayoutService();
        var other = Box("b",200,80,280,200);
        other.WidgetKind = kind;
        var s = Setup(Box("a",100,50,280,200), other);
        s.WidgetShell.WidgetCollapseBehavior = "Expanded";
        FeatureWidgetSettings.SetEnabled(s,kind,true);
        service.Activate(s,screen);
        service.CaptureSurface(s,other,screen);
        FeatureWidgetSettings.SetEnabled(s,kind,false);
        other.IsVisible=false;
        Assert.False(other.IsDisabled);
        s.Widgets[0].X = s.Widgets[0].PositionMarginX = 130;
        service.CaptureSurface(s,s.Widgets[0],screen);
        FeatureWidgetSettings.SetEnabled(s,kind,true);
        other.IsVisible=true;
        var restored = Restart(s,screen);
        Assert.Equal((200d,80d),(restored.Widgets[1].X,restored.Widgets[1].Y));
        Assert.Equal(130,restored.Widgets[0].X);
    }

    [Fact]
    public void UnpluggingAnotherMonitorPreservesTheLocalStackAndDoesNotPromoteVisitors()
    {
        var primary = Screen(1920,1040);
        var two = Frame(primary,Screen(1500,920,1,"left",-1500));
        var one = Frame(primary);
        var service = new WidgetTopologyLayoutService();
        var visitor = Box("c",120,80,280,200,"left");
        visitor.X = -1380;
        visitor.ScreenBindingMode = WidgetScreenBindingMode.Pinned;
        visitor.BoundScreenId = "left";
        var s=Setup(Box("a",50,50,280,200), Box("b",110,100,280,200),visitor);
        s.WidgetShell.WidgetCollapseBehavior="Expanded";
        service.Activate(s,two);
        service.CaptureSurface(s,s.Widgets[1],two);
        var source = Assert.Single(s.WidgetTopologyLayouts[s.ActiveWidgetTopologyKey!].Arrangements!);
        service.Activate(s,one);
        var local = Assert.Single(s.WidgetTopologyLayouts[s.ActiveWidgetTopologyKey!].Arrangements!);
        Assert.NotSame(source.Members,local.Members);
        Assert.DoesNotContain("c",local.Members.Keys);
        Assert.False(Entry(s,"c").IsAuthoritative);
        Assert.Equal((110d,100d,200d),(s.Widgets[1].X,s.Widgets[1].Y,s.Widgets[1].Height));
        service.Activate(s,two);
        Assert.Equal((110d,100d,200d),(s.Widgets[1].X,s.Widgets[1].Y,s.Widgets[1].Height));
        Assert.Equal(-1380,visitor.X);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CrowdedCreationSurvivesRestartWithoutResizingExistingWidgets(bool recorded)
    {
        var screen = Frame(Screen(1920,1040));
        var service = new WidgetTopologyLayoutService();
        var s = Setup(Box("a",0,0,1920,1040));
        s.WidgetShell.WidgetCollapseBehavior = "Expanded";
        service.Activate(s,screen);
        service.CaptureSurface(s,s.Widgets[0],screen);
        var created = Box("b",1616,72,280,400);
        created.LastUserPlacementUtc=DateTimeOffset.UtcNow;
        created.LastUserPlacementTopologyKey=s.ActiveWidgetTopologyKey;
        s.Widgets.Add(created);
        if (recorded) service.RecordCreatedSurfaces(s,[created],screen);
        var restored = Restart(s,screen);
        Assert.Equal((0d,1920d),(restored.Widgets[0].X,restored.Widgets[0].Width));
        Assert.Equal((1616d,280d),(restored.Widgets[1].X,restored.Widgets[1].Width));
        Assert.Equal(2,Assert.Single(restored.WidgetTopologyLayouts[restored.ActiveWidgetTopologyKey!].Arrangements!).Members.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EnablingAdaptiveUsesCurrentLegacyPositionsEvenWithAStaleCheckpoint(bool stale)
    {
        var display=Frame(Screen(1920,1040));
        var service=new WidgetTopologyLayoutService();
        var s=Setup(Box("a",100,50,280,200), Box("b",530,50,280,200));
        s.WidgetShell.WidgetCollapseBehavior="Expanded";
        s.AdaptiveDisplayLayout=stale;
        service.Activate(s,display);
        if (stale) service.CaptureSurface(s,s.Widgets[1],display);
        s.AdaptiveDisplayLayout=false;
        s.Widgets[1].PositionMarginX=s.Widgets[1].X=230;
        service.CaptureSurface(s,s.Widgets[1],display);
        service.SetAdaptiveLayout(s,true,display);
        service.Recalibrate(s,display);
        var restored=Restart(s,display);
        Assert.True(restored.AdaptiveDisplayLayout);
        Assert.Equal((230d,280d),(restored.Widgets[1].X,restored.Widgets[1].Width));
    }

    [Theory]
    [InlineData("FixedSize")]
    [InlineData("ElasticScale")]
    public void LockedPanelAndStaggeredRows_KeepLocalGapsAndReference(string mode)
    {
        var items = new[] { Box("locked", 5, 5, 335, 260), Box("b", 345, 5, 985, 535),
            Box("c", 1335, 5, 580, 535), Box("d", 5, 270, 335, 757),
            Box("e", 345, 545, 985, 482), Box("f", 1335, 545, 580, 482) };
        items[0].IsSizeLocked = true;
        var settings = Setup(items);
        settings.WidgetDisplayScalingMode = mode;
        var svc = new WidgetTopologyLayoutService();
        var initial = Frame(Screen(1920, 1032));
        svc.Activate(settings, initial);
        var small = Frame(Screen(1366, 720));
        svc.Activate(settings, small);
        Assert.Equal(335, items[0].Width, 6);
        Assert.Equal(260, items[0].Height, 6);
        Assert.Equal(345, items[1].X, 6);
        Assert.Equal(270, items[3].Y, 6);
        Assert.Equal(items[0].Width, items[3].Width, 6);
        Assert.Equal(5, items[4].Y - items[1].Y - items[1].Height, 6);
        svc.Activate(settings, initial);
        Assert.Equal(985, items[1].Width, 6);
        Assert.Equal(545, items[4].Y, 6);
        Assert.All(items, item => Assert.Null(Entry(settings, item.Id).FrameReferences));
    }

    [Theory]
    [InlineData(1.25)]
    [InlineData(1.5)]
    [InlineData(1.75)]
    [InlineData(2)]
    [InlineData(1.10416666667)]
    public void MixedDpi_NegativeCoordinates_RightDisplayUntouched(double scale)
    {
        var left = Box("left", 5, 5, 335, 260, "other");
        left.IsSizeLocked = left.IsPositionLocked = true;
        var b = Box("other", 345, 5, 960, 460, "other");
        var main = Box("main", 300, 160, 540, 358);
        var s = Setup(main, left, b);
        var svc = new WidgetTopologyLayoutService();
        var initial = Frame(Screen(1920, 1040), Screen(1920, 1032, 1, "other", -1920, -140));
        svc.Activate(s, initial);
        var target = Frame(Screen(1920, 1040), Screen(1500, 1000, scale, "other", -1500, -200));
        svc.Activate(s, target);
        Assert.Equal(300, main.X, 5);
        Assert.Equal(540, main.Width, 5);
        Assert.Equal(-1500 + Math.Round(5 * scale), left.X, 5);
        Assert.Equal(-200 + Math.Round(5 * scale), left.Y, 5);
        Assert.Equal(Math.Round(5 * scale), b.X - left.X - WidgetPositioningService.ToPhysicalPixels(335, scale), 5);
        Assert.True(b.X + Math.Round(b.Width * scale) <= 0);
        svc.Activate(s, initial);
        Assert.Equal(-1915, left.X, 5);
        Assert.Equal(335, left.Width, 5);
    }

    [Fact]
    public void MatchedAndManualSpacing_RetainDistinctProvenance()
    {
        var a = Box("a", 5, 5, 299, 400);
        var b = Box("b", 310, 5, 300, 400);
        var c = Box("c", 642, 5, 300, 400);
        var s = Setup(a, b, c);
        var svc = new WidgetTopologyLayoutService();
        var frame = Frame(Screen(1920, 1040));
        svc.Activate(s, frame);
        a.Width++;
        svc.CaptureSurface(s, a, frame, snapEdges: 2);
        s.WidgetSnapSpacing = 16;
        var smaller = Frame(Screen(1280, 720));
        svc.Activate(s, smaller);
        Assert.Equal(16, b.X - a.X - a.Width, 5);
        Assert.Equal(32, c.X - b.X - b.Width, 5);
        s.ResizeSnapEnabled = false;
        svc.Recalibrate(s, smaller);
        Assert.Equal(5, b.X - a.X - a.Width, 5);
        s.ResizeSnapEnabled = true;
        s.WidgetSnapSpacing = 0;
        svc.Recalibrate(s, smaller);
        Assert.Equal(0, b.X - a.X - a.Width, 5);
        Assert.Equal(32, c.X - b.X - b.Width, 5);
    }

    [Fact]
    public void EqualDipFrames_RemainIndependentAcrossRestartAndOneThousandFlips()
    {
        var s = Setup(Box("a", 24, 40, 600, 500));
        var svc = new WidgetTopologyLayoutService();
        var a = Frame(Screen(1920, 1040));
        var b = Frame(Screen(3840, 2080, 2));
        svc.Activate(s, a);
        svc.Activate(s, b);
        s.Widgets[0].Width = 432;
        s.Widgets[0].PositionMarginX = 81;
        svc.CaptureSurface(s, s.Widgets[0], b);
        var context = SettingsJsonContext.Default.AppSettings;
        s = JsonSerializer.Deserialize(JsonSerializer.Serialize(s, context), context)!;
        svc = new WidgetTopologyLayoutService();
        for (int step = 0; step < 1000; step++)
        {
            bool original = step % 2 == 0;
            svc.Activate(s, original ? a : b);
            Assert.Equal(original ? 600 : 432, s.Widgets[0].Width, 6);
            Assert.Equal(original ? 24 : 162, s.Widgets[0].X, 6);
            Assert.Equal(600, Entry(s, "a").Reference!.Width, 6);
            Assert.Single(Entry(s, "a").FrameReferences!);
        }
    }

    [Fact]
    public void ResetAndUndo_AreLimitedToSelectedScreenFrameAndGeneration()
    {
        var s = Setup(Box("a", 20, 20, 440, 300), Box("b", 50, 60, 610, 410, "other"));
        var svc = new WidgetTopologyLayoutService();
        var original = Frame(Screen(1920, 1040), Screen(1920, 1040, 1, "other", 1920));
        var small = Frame(Screen(1440, 860), Screen(1440, 860, 1, "other", 1440));
        svc.Activate(s, original); svc.Activate(s, small);
        foreach (var w in s.Widgets)
        {
            w.Width = 321;
            svc.CaptureSurface(s, w, small);
        }
        string key = WidgetTopologyLayoutService.AdaptiveMode(small.Monitors[0]);
        Assert.False(svc.ChangeLayout(s, "reset", "panel", "stale", 10, small));
        Assert.True(svc.ChangeLayout(s, "reset", "panel", key, 10, small));
        Assert.Equal(440, s.Widgets[0].Width, 6);
        Assert.Equal(321, s.Widgets[1].Width, 6);
        Assert.False(svc.ChangeLayout(s, "undo", "panel", key, 20, small));
        Assert.True(svc.ChangeLayout(s, "undo", "panel", key, 11, small));
        Assert.Equal(321, s.Widgets[0].Width, 6);
        Assert.False(svc.ChangeLayout(s, "undo", "panel", key, 11, small));
        Assert.True(svc.ChangeLayout(s, "reference", "panel", key, 12, small));
        Assert.Equal(1440, Entry(s, "a").Reference!.FrameWidth, 6);
        Assert.Equal(1920, Entry(s, "b").Reference!.FrameWidth, 6);
    }

    [Fact]
    public void OldSettingsAndProvisionalCapture_NeverDiscardUserEdits()
    {
        var s = Setup(Box("a", 12, 16, 600, 350)); s.AdaptiveDisplayLayout = false;
        var svc = new WidgetTopologyLayoutService();
        var full = Frame(Screen(1920, 1040)); var small = Frame(Screen(1440, 860));
        svc.Activate(s, full); svc.Activate(s, small);
        s.Widgets[0].Width = 411; svc.CaptureSurface(s, s.Widgets[0], small);
        Assert.Contains("1440x860", Entry(s, "a").FrameReferences!.Keys);
        s.AdaptiveDisplayLayout = true;
        svc.Activate(s, full); svc.Activate(s, small);
        Assert.Equal(411, s.Widgets[0].Width, 6);
        s.Widgets[0].Width = 410;
        svc.Activate(s, full); svc.Activate(s, small);
        Assert.Equal(411, s.Widgets[0].Width, 6);
        Assert.Equal(600, Entry(s, "a").Reference!.Width, 6);
    }

    [Fact]
    public void OversizedLockedPanel_IsTemporarilyLimitedAndRestored()
    {
        var w = Box("a", 10, 20, 1100, 500); w.IsSizeLocked = true;
        var s = Setup(w); var svc = new WidgetTopologyLayoutService();
        var large = Frame(Screen(1920, 1040));
        svc.Activate(s, large); svc.Activate(s, Frame(Screen(900, 1540, 1.25)));
        Assert.True(w.IsSizeLocked); Assert.True(w.Width <= 720);
        Assert.Equal("DisplayLayout.LockReduced",svc.LayoutNoticeKey);
        Assert.Equal(1100, Entry(s, "a").Reference!.Width, 5);
        svc.Activate(s, large);
        Assert.Null(svc.LayoutNoticeKey);
        Assert.Equal(1100, w.Width, 5);
    }

    [Fact]
    public void GroupOccupiesOneSlotAndInactiveMemberCannotUnlockHost()
    {
        var first = Box("first", 5, 5, 340, 330);
        var second = Box("second", 5, 5, 190, 125);
        var neighbour = Box("right", 350, 5, 1565, 330);
        var disabled = Box("disabled", 20, 5, 1800, 700);
        disabled.IsDisabled = true;
        var s = Setup(first, second, neighbour, disabled);
        var group = new WidgetGroupConfig
        {
            Id = "team", SurfaceId = "one-host", MemberIds = [first.Id, second.Id],
            ActiveMemberId = second.Id, IsSizeLocked = true, IsVisible = true,
            PositionMonitorStableId = "panel", PositionAnchor = WidgetPositionAnchors.LeftTop,
            PositionMarginX = 5, PositionMarginY = 5, Width = 340, Height = 330,
            BoundsCoordinateVersion = WidgetConfig.CurrentBoundsCoordinateVersion
        };
        s.WidgetGroups.Add(group);
        var service = new WidgetTopologyLayoutService();
        var initial = Frame(Screen(1920, 1040));
        var target = Frame(Screen(1366, 728));
        service.Activate(s, initial);
        service.Activate(s, target);
        Assert.True(group.IsSizeLocked);
        Assert.Equal(340, group.Width, 6);
        Assert.Equal(350, neighbour.X, 6);
        Assert.Equal(group.Width, first.Width);
        Assert.Equal(first.Width, second.Width);
        Assert.True(disabled.IsDisabled);
        Assert.DoesNotContain(first.Id, s.WidgetTopologyLayouts[target.Key].Surfaces.Keys);
        Assert.DoesNotContain(second.Id, s.WidgetTopologyLayouts[target.Key].Surfaces.Keys);
        Assert.Equal(340, Entry(s, "one-host").Reference!.Width);
        group.ActiveMemberId = first.Id;
        service.Activate(s, initial);
        Assert.Equal(first.X, second.X);
        Assert.Equal(340, first.Width, 6);
    }

    [Theory]
    [InlineData("Free")]
    [InlineData("Bar")]
    public void CompactAndExpandedPositions_RoundTripSeparately(string arrangement)
    {
        var a = Box("a", 20, 20, 430, 310);
        a.IsCollapsed = true;
        a.CompactPlacement = new WidgetCompactPlacement
        {
            PositionAnchor = WidgetPositionAnchors.LeftTop,
            PositionMarginX = 24, PositionMarginY = 700,
            PositionMonitorStableId = "panel", PositionMonitorWasPrimary = true,
            BoundsCoordinateVersion = WidgetConfig.CurrentBoundsCoordinateVersion
        };
        var b = Box("b", 455, 20, 600, 400);
        var s = Setup(a, b);
        s.WidgetShell.WidgetCapsuleArrangementMode = arrangement;
        var service = new WidgetTopologyLayoutService();
        var init = Frame(Screen(1920, 1040));
        service.Activate(s, init);
        service.Activate(s, Frame(Screen(1280, 720, 1.25)));
        Assert.True(a.IsCollapsed);
        Assert.NotNull(a.CompactPlacement);
        Assert.Equal(700, Entry(s, "a").Reference!.CompactPositionMarginY);
        Assert.Null(b.CompactPlacement);
        service.Activate(s, init);
        Assert.Equal(700, a.CompactPlacement!.PositionMarginY);
        Assert.Equal(20, a.PositionMarginY);
        Assert.Equal(430, a.Width);
        Assert.Null(Entry(s, "a").FrameReferences);
    }

    [Fact]
    public void Reset_LeavesLegacySharedDipTuningOnTheOtherPhysicalMode()
    {
        var a = Box("shared", 12, 20, 540, 310);
        var settings = Setup(a);
        var svc = new WidgetTopologyLayoutService();
        var original = Frame(Screen(2560, 1400));
        var small = Frame(Screen(1920, 1040));
        var high = Frame(Screen(3840, 2080, 2));
        svc.Activate(settings, original);
        Entry(settings, a.Id).FrameReferences = new()
        {
            ["1920x1040"] = new WidgetSurfaceLayoutReference
            {
                FrameWidth = 1920, FrameHeight = 1040, Width = 320, Height = 210,
                PositionAnchor = WidgetPositionAnchors.LeftTop, PositionMarginX = 33, PositionMarginY = 44
            }
        };
        svc.Activate(settings, small);
        Assert.Equal(320, a.Width);
        svc.Activate(settings, high);
        Assert.Equal(320, a.Width);
        string frame = WidgetTopologyLayoutService.AdaptiveMode(high.Monitors[0]);
        Assert.True(svc.ChangeLayout(settings, "reset", "panel", frame, 60, high));
        Assert.Equal(540, a.Width);
        Assert.Contains("1920x1040", Entry(settings, a.Id).FrameReferences!.Keys);
        var context = SettingsJsonContext.Default.AppSettings;
        settings = JsonSerializer.Deserialize(JsonSerializer.Serialize(settings, context), context)!;
        svc = new WidgetTopologyLayoutService();
        svc.Activate(settings, small);
        Assert.Equal(320, settings.Widgets[0].Width);
        svc.Activate(settings, high);
        Assert.Equal(540, settings.Widgets[0].Width);
    }

    [Fact]
    public void OnePixelEditAtTwoHundredPercent_PersistsOnlyForThisMode()
    {
        var a = Box("editable", 20, 20, 430, 310);
        var s = Setup(a);
        var svc = new WidgetTopologyLayoutService();
        var init = Frame(Screen(1920, 1040));
        var high = Frame(Screen(3840, 2080, 2));
        svc.Activate(s, init);
        svc.Activate(s, high);
        a.PositionMarginX = 20.5;
        svc.CaptureSurface(s, a, high, 0);
        svc.Activate(s, init);
        Assert.Equal(20, a.X);
        svc.Activate(s, high);
        Assert.Equal(41, a.X);
        Assert.Equal(20, Entry(s, "editable").Reference!.PositionMarginX);
    }

    [Fact]
    public void RepeatedEdits_RetainOnlySixMostRecentModeRecords()
    {
        var a = Box("a", 10, 20, 310, 260);
        var s = Setup(a);
        var svc = new WidgetTopologyLayoutService();
        var original = Frame(Screen(1920, 1040));
        svc.Activate(s, original);
        for (int i = 0; i < 10; i++)
        {
            var frame = Frame(Screen(1300 + i * 40, 760));
            svc.Activate(s, frame);
            a.Width = 407 + i;
            svc.CaptureSurface(s, a, frame);
        }
        Assert.Equal(6, Entry(s, "a").FrameReferences!.Count);
        svc.Activate(s, original);
        Assert.Equal(310, a.Width);
        svc.Activate(s, Frame(Screen(1660, 760)));
        Assert.Equal(416, a.Width);
    }

    [Fact]
    public void ThirtySurfaces_PlanIsDeterministicAndBounded()
    {
        var grid = Enumerable.Range(0, 30).Select(i =>
        {
            int x = i % 6 * 300, y = i / 6 * 180;
            return new AdaptiveItem(i.ToString(), new ElasticRect(x + 5, y + 5, x + 300, y + 180), 1800, 900,
                new RectInt32(x, y, 295, 175), i == 0, false, false, false, 5, 15, 140, 96);
        }).ToArray();
        var times = new List<double>();
        for (int i = 0; i < 120; i++)
        {
            int width = 1600 + i % 23;
            var start = System.Diagnostics.Stopwatch.GetTimestamp();
            var fit = AdaptiveDisplayPlan.Compute(grid, width, 860, 1.25, 6, true, out var result);
            times.Add(System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            Assert.NotEqual(AdaptiveFit.Conflict, fit);
            AdaptiveDisplayPlan.Compute(grid, width, 860, 1.25, 6, true, out var again);
            Assert.Equal(result, again);
        }
        times.Sort();
        output.WriteLine($"30 surfaces P50 {times[60]:F3} ms, P95 {times[114]:F3} ms");
    }

    [Fact]
    public void TaskbarChange_DoesNotEraseExactModeOrConsumeSlots()
    {
        var s = Setup(Box("a", 24, 40, 600, 500));
        var svc = new WidgetTopologyLayoutService();
        var initial = Frame(Screen(1920, 1040));
        var small = Frame(Screen(1440, 860));
        svc.Activate(s, initial);
        svc.Activate(s, small);
        s.Widgets[0].Width = 400;
        svc.CaptureSurface(s, s.Widgets[0], small);
        var taskbar = Screen(1440, 860);
        taskbar.WorkAreaHeight -= 50;
        svc.Activate(s, Frame(taskbar));
        Assert.Equal(400, s.Widgets[0].Width, 5);
        svc.Activate(s, small);
        Assert.Equal(400, s.Widgets[0].Width, 5);
        Assert.Single(Entry(s, "a").FrameReferences!);
        svc.Activate(s, initial);
        Assert.Equal(600, s.Widgets[0].Width, 5);
    }

    [Fact]
    public void MixedDpiDisconnect_DoesNotRebindBorrowedOrMoveNativePanel()
    {
        var local = Box("native", 20, 20, 480, 500);
        var external = Box("visitor", 20, 20, 480, 500, "other");
        external.ScreenBindingMode = WidgetScreenBindingMode.Pinned;
        external.BoundScreenId = "other";
        var settings = Setup(local, external);
        var service = new WidgetTopologyLayoutService();
        var dual = Frame(Screen(1920, 1040), Screen(2560, 1390, 1.5, "other", -2560));
        service.Activate(settings, dual);
        service.Activate(settings, Frame(Screen(1920, 1040)));
        Assert.Equal(20, local.X, 6);
        Assert.Equal(20, local.Y, 6);
        Assert.True(external.X >= 500 || external.Y >= 520);
        Assert.Equal("other", external.BoundScreenId);
        service.Activate(settings, dual);
        Assert.Equal(-2530, external.X, 6);
        Assert.Equal(30, external.Y, 6);
        Assert.Equal("other", external.BoundScreenId);
    }

    [Fact]
    public void RandomizedScreenSizes_StayInBoundsWithoutNewOverlaps()
    {
        Random rng = new(746);
        var timings = new List<double>();
        for (int trial = 0; trial < 240; trial++)
        {
            int cols = trial % 3 + 3, rows = trial % 2 + 2;
            var items = new List<AdaptiveItem>();
            double scale = new[] { 1.0, 1.25, 1.5, 1.75, 2.0 }[trial % 5];
            int width = rng.Next(1120, 3800), height = rng.Next(760, 1800);
            for (int x = 0; x < cols; x++)
                for (int y = 0; y < rows; y++)
                {
                    int l = x * 320 + 5, t = y * 240 + 5;
                    var src = new ElasticRect(l, t, l + 310, t + 230);
                    var preferred = new RectInt32(x * width / cols, y * height / rows, width / cols - 5, height / rows - 5);
                    if (x == 0 && y == 0) preferred = new(5, 5, (int)(310 * scale), (int)(230 * scale));
                    items.Add(new($"{x}-{y}", src, cols * 320, rows * 240, preferred, x == 0 && y == 0, false, false, false, 5, 15,
                        (int)(140 * scale), (int)(96 * scale)));
                }
            var now = System.Diagnostics.Stopwatch.GetTimestamp();
            var fit = AdaptiveDisplayPlan.Compute(items.ToArray(), width, height, scale, trial % 17, true, out var result);
            timings.Add(System.Diagnostics.Stopwatch.GetElapsedTime(now).TotalMilliseconds);
            Assert.NotEqual(AdaptiveFit.Conflict, fit);
            for (int i = 0; i < result.Length; i++)
            {
                var r = result[i];
                Assert.InRange(r.X, 0, width - r.Width);
                Assert.InRange(r.Y, 0, height - r.Height);
                for (int j = 0; j < i; j++) Assert.False(AdaptiveDisplayPlan.Intersects(r, result[j]));
            }
        }
        timings.Sort();
        output.WriteLine($"240 mixed DPI fixtures P95 {timings[228]:F3} ms");
    }

    [Theory]
    [InlineData(false, 1.0)]
    [InlineData(true, 1.25)]
    [InlineData(false, 1.5)]
    [InlineData(true, 2.0)]
    public void WorkAreaContactsSurviveAllFourSidesSpacingChangesAndNegativeOrigins(bool elastic, double scale)
    {
        var panel = Box("panel-wide", 5, 5, 990, 690);
        var s = Setup(panel);
        s.WidgetDisplayScalingMode = elastic ? "ElasticScale" : "FixedSize";
        var service = new WidgetTopologyLayoutService();
        var original = Frame(Screen(1000, 700));
        service.Activate(s, original);
        // Geometry alone should suffice even without an overlay event mask.
        service.CaptureSurface(s, panel, original, 0);
        var monitor = Screen(1850, 1320, scale, x: -1850, y: -80);
        monitor.WorkAreaY += 40;
        monitor.WorkAreaHeight -= 40;
        var target = Frame(monitor);
        foreach (int spacing in new[] { 5, 12, 0, 5 })
        {
            s.WidgetSnapSpacing = spacing;
            service.Recalibrate(s, target);
            var area = new RectInt32(monitor.WorkAreaX,monitor.WorkAreaY,monitor.WorkAreaWidth,monitor.WorkAreaHeight);
            var actual = WidgetPositioningService.ResolveOnWorkArea(panel, area, scale, out _);
            int gap = (int)Math.Round(spacing * scale);
            Assert.Equal(new RectInt32(area.X + gap, area.Y + gap, area.Width - 2 * gap, area.Height - 2 * gap), actual);
        }
        service.Activate(s, original);
        Assert.Equal(990, panel.Width, 5);
        Assert.Equal(690, panel.Height, 5);
    }

    [Fact]
    public void WorkAreaContactsRespectSizeLocksAndStopAfterDeliberateUnsnap()
    {
        var panel = Box("locked", 695, 280, 300, 415);
        panel.IsSizeLocked = true;
        var s = Setup(panel);
        var service = new WidgetTopologyLayoutService();
        var original = Frame(Screen(1000,700));
        var larger = Frame(Screen(1250,900));
        service.Activate(s, original);
        service.CaptureSurface(s, panel, original, 10);
        s.WidgetSnapSpacing = 12;
        service.Activate(s, larger);
        Assert.Equal(938, panel.X, 5);
        Assert.Equal(473, panel.Y, 5);
        Assert.Equal(300, panel.Width, 5);
        Assert.Equal(415, panel.Height, 5);
        s.ResizeSnapEnabled = false;
        service.Recalibrate(s, larger);
        Assert.Equal(945, panel.X, 5);
        Assert.Equal(480, panel.Y, 5);
        s.ResizeSnapEnabled = true;
        s.WidgetSnapSpacing = 5;
        service.Activate(s, original);
        panel.PositionMarginX = panel.X = 694;
        panel.PositionMarginY = panel.Y = 279;
        // A peer spacing event on the bottom edge must not reattach it to the screen.
        service.CaptureSurface(s, panel, original, 8);
        s.WidgetSnapSpacing = 12;
        service.Activate(s, larger);
        Assert.Equal(944, panel.X, 5);
        Assert.Equal(479, panel.Y, 5);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UserColumnSharesSurviveCompressionWidthOnlyChangesAndRestart(bool elastic)
    {
        var s = Setup(Box("above", 20,20,300,150), Box("middle",20,175,300,230),
            Box("below",20,410,300,385));
        s.WidgetDisplayScalingMode = elastic ? "ElasticScale" : "FixedSize";
        var service = new WidgetTopologyLayoutService();
        var home = Frame(Screen(1000,800));
        var tiny = Frame(Screen(920,400));
        service.Activate(s,home);
        service.CaptureSurface(s,s.Widgets[1],home,0,resizedHeight:true);
        Assert.Equal(230,Entry(s,"middle").ManualHeightDips);

        service.Activate(s,tiny);
        Assert.InRange(s.Widgets[1].Height,96,229);
        s.Widgets[1].Width = 270;
        service.CaptureSurface(s,s.Widgets[1],tiny,2,resizedHeight:false);
        var context = SettingsJsonContext.Default.AppSettings;
        s = JsonSerializer.Deserialize(JsonSerializer.Serialize(s,context),context)!;
        service = new WidgetTopologyLayoutService();
        Assert.Equal(230,Entry(s,"middle").ManualHeightDips);
        var tall = Frame(Screen(1050,900));
        service.Activate(s,tall);
        Assert.InRange(Math.Abs(s.Widgets[1].Height - 865 * 230d / 765), 0, 1);
        Assert.Equal(5, s.Widgets[2].Y-s.Widgets[1].Y-WidgetPositioningService.ToPhysicalPixels(s.Widgets[1].Height,1));

        // A deliberate vertical resize without a snap replaces the old target.
        double delta = WidgetPositioningService.ToPhysicalPixels(s.Widgets[1].Height,1) - 206;
        s.Widgets[1].Height = 206;
        s.Widgets[2].Y -= delta;
        s.Widgets[2].PositionMarginY -= delta;
        s.Widgets[2].Height += delta;
        service.CaptureSurface(s,s.Widgets[1],tall,0,resizedHeight:true);
        service.Activate(s,home);
        Assert.InRange(Math.Abs(s.Widgets[1].Height - 765 * 206d / 865), 0, 1);
        Assert.Equal(206,Entry(s,"middle").ManualHeightDips);
        Assert.Equal(5, s.Widgets[2].Y-s.Widgets[1].Y-WidgetPositioningService.ToPhysicalPixels(s.Widgets[1].Height,1));
        service.Activate(s,Frame(Screen(2400,2100,2)));
        var rect = WidgetPositioningService.ResolveOnWorkArea(s.Widgets[1],new(0,0,2400,2100),2,out _);
        Assert.InRange(Math.Abs(rect.Height - 2030 * 206d / 865), 0, 1);
        Assert.Equal(206,Entry(s,"middle").ManualHeightDips);
    }

    [Fact]
    public void ColumnSharesExcludeLockedAndUnrelatedPanels()
    {
        AdaptiveItem Item(string id, int x, int y, int h) => new(id,
            new(x,y,x+180,y+h),1000,800,new(x,y,180,h),false,false,false,false,5,0,140,96);
        AdaptiveItem[] column=[Item("top",10,20,150),Item("middle",10,175,170) with {Locked=true},
            Item("bottom",10,350,445) with { WorkAreaEdges=8 },Item("free",600,200,200)];
        AdaptiveDisplayPlan.Compute(column,1000,800,1,5,false,out var result);
        var weights = new ColumnHeightReference("panel",
            [new("top",250,false),new("middle",300,false),new("bottom",250,false)]);
        ColumnHeightPlanner.Apply([weights],column,result,1000,800,1);
        Assert.Equal(298,result[0].Height);
        Assert.Equal(170,result[1].Height);
        Assert.Equal(297,result[2].Height);
        Assert.Equal(795,result[2].Y+result[2].Height);
        Assert.Equal(column[3].Preferred,result[3]);
    }
}
