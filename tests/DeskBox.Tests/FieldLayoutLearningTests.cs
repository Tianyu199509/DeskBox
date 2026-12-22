using DeskBox.Models;
using DeskBox.Services;
using DeskBox.Services.Display;
using Windows.Graphics;
using Xunit.Abstractions;

namespace DeskBox.Tests;

public sealed class FieldLayoutLearningTests(ITestOutputHelper output)
{
    private const string Panel = "test-panel";
    private static WidgetDisplayTopologySnapshot Frame(int w, int h, double scale = 1) =>
        WidgetTopologyLayoutService.CreateSnapshotForTest(new WidgetTopologyMonitorProfile
        {
            StableId = Panel,
            DeviceName = "test",
            IsPrimary = true,
            MonitorWidth = w,
            MonitorHeight = h + 40,
            WorkAreaWidth = w,
            WorkAreaHeight = h,
            DpiScale = scale
        });

    private static WidgetConfig Box(string id, WidgetKind kind, int right, int margin, int height,
        bool bottom = false, int width = 280) => new()
        {
            Id = id,
            WidgetKind = kind,
            Width = width,
            Height = height,
            PositionAnchor = bottom ? WidgetPositionAnchors.RightBottom : WidgetPositionAnchors.RightTop,
            BoundsCoordinateVersion = WidgetConfig.CurrentBoundsCoordinateVersion,
            PositionMarginX = right,
            PositionMarginY = margin,
            X = 1440 - right - width,
            Y = bottom ? 860 - margin - height : margin,
            PositionMonitorStableId = Panel,
            PositionMonitorDeviceName = "test"
        };

    private static List<WidgetSurfacePreviewItem> Preview(AppSettings s, int width, int height)
    {
        var r = new RectInt32(0, 0, width, height);
        return WidgetPlacementPreviewResolver.ResolveSurfaces(s,
            [new WidgetScreenInfo(1, Panel, "test", r, r, true, 1)], n => n.ToString(), x => x);
    }

    private static WidgetSurfaceLayoutProfile Entry(AppSettings s, string id) =>
        s.WidgetTopologyLayouts[s.ActiveWidgetTopologyKey!].Surfaces[id];

    [Theory]
    [InlineData(WidgetKind.Weather)]
    [InlineData(WidgetKind.Custom)]
    [InlineData(WidgetKind.Clipboard)]
    [InlineData(WidgetKind.Search)]
    [InlineData(WidgetKind.Music)]
    [InlineData(WidgetKind.Glance)]
    [InlineData(WidgetKind.Todo)]
    [InlineData(WidgetKind.QuickCapture)]
    public void ClosingFeatureReleasesSpaceButKeepsConfigAndReference(WidgetKind kind)
    {
        var w = Box("off", kind, 309, 20, 200);
        var f = Box("file", WidgetKind.File, 24, 20, 450);
        var s = new AppSettings { Widgets = [w, f], AdaptiveDisplayLayout = true };
        var service = new WidgetTopologyLayoutService();
        FeatureWidgetSettings.SetEnabled(s, kind, true);
        service.Activate(s, Frame(1440, 860));
        Assert.Equal(2, Preview(s, 1440, 860).Count);
        w.IsVisible = false;
        Assert.True(LayoutParticipation.Occupies(s, w)); // temporary tray hide
        w.IsDisabled = false;
        FeatureWidgetSettings.SetEnabled(s, kind, false);
        Assert.False(LayoutParticipation.Occupies(s, w));
        var old = Entry(s, "off").Reference!.Clone();
        service.Activate(s, Frame(1054, 850));
        Assert.Single(Preview(s, 1054, 850));
        Assert.Equal(200, w.Height);
        Assert.Equal(old.PositionMarginX, Entry(s, "off").Reference!.PositionMarginX);
        Assert.Contains(w, s.Widgets);
        FeatureWidgetSettings.SetEnabled(s, kind, true);
        service.Recalibrate(s, Frame(1054, 850));
        Assert.Equal(2, Preview(s, 1054, 850).Count);
        Assert.True(LayoutParticipation.Occupies(s, w));
    }

    [Fact]
    public void AiCustomWidget_MasterInstanceParkingAndGroupAreIndependent()
    {
        var a = Box("a", WidgetKind.Custom, 24, 20, 180);
        var b = Box("b", WidgetKind.Custom, 320, 20, 180);
        var s = new AppSettings { Widgets = [a, b], AdaptiveDisplayLayout = true };
        FeatureWidgetSettings.SetEnabled(s, WidgetKind.Custom, true);
        a.Metadata["custom.parkedByUser"] = "true";
        a.Metadata["custom.templateId"] = "custom.ai-test";
        Assert.Equal("b", Assert.Single(Preview(s, 1440, 860)).ApplyWidgetId);
        FeatureWidgetSettings.SetEnabled(s, WidgetKind.Custom, false);
        Assert.Empty(Preview(s, 1440, 860));
        FeatureWidgetSettings.SetEnabled(s, WidgetKind.Custom, true);
        Assert.Equal("b", Assert.Single(Preview(s, 1440, 860)).ApplyWidgetId);
        var group = new WidgetGroupConfig { Id = "group", SurfaceId = "host", MemberIds = ["a", "b"], ActiveMemberId = "a" };
        s.WidgetGroups.Add(group);
        Assert.Same(b, LayoutParticipation.Member(s, group));
        Assert.Single(Preview(s, 1440, 860));
        b.IsDisabled = true;
        Assert.Empty(Preview(s, 1440, 860));
        Assert.Null(LayoutParticipation.Member(s, group));
        b.IsDisabled = false;
        LayoutParticipation.Closing(b, true);
        Assert.Empty(Preview(s, 1440, 860));
        LayoutParticipation.Closing(b, false);
        LayoutParticipation.CreationFailed(b);
        Assert.Empty(Preview(s, 1440, 860));
        LayoutParticipation.Retry(b);
        Assert.Single(Preview(s, 1440, 860));
        s.DeletedWidgetIds.Add(b.Id);
        Assert.Empty(Preview(s, 1440, 860));
        Assert.Equal("custom.ai-test", a.Metadata["custom.templateId"]);
        Assert.Equal("true", a.Metadata["custom.parkedByUser"]);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void ReplaysThirteenObservedModeChangesWithClosedWeatherAndRealGroups(bool grow, bool learn)
    {
        var note = Box("note", WidgetKind.QuickCapture, 309, 20, 400);
        var file = Box("files", WidgetKind.File, 24, 14, 476, true);
        var time = Box("time", WidgetKind.Glance, 309, 77, 190);
        var clip = Box("clip", WidgetKind.Clipboard, 309, 14, 574, true);
        var music = Box("music", WidgetKind.Music, 24, 175, 190);
        var top = Box("top", WidgetKind.File, 24, 20, 150);
        var weather = Box("weather", WidgetKind.Weather, 309, 20, 200, false, 200);
        WidgetGroupConfig Group(WidgetConfig w, string id) => new()
        {
            Id = id,
            SurfaceId = id,
            ActiveMemberId = w.Id,
            MemberIds = [w.Id, id + "-inactive"],
            PositionAnchor = w.PositionAnchor,
            PositionMarginX = w.PositionMarginX,
            PositionMarginY = w.PositionMarginY,
            Width = w.Width,
            Height = w.Height,
            X = w.X,
            Y = w.Y,
            PositionMonitorStableId = Panel,
            PositionMonitorDeviceName = "test",
            BoundsCoordinateVersion = WidgetConfig.CurrentBoundsCoordinateVersion,
            IsVisible = true
        };
        var g = Group(note, "notes");
        g.CollapseBehavior = WidgetCollapseBehaviorNames.Smart;
        g.CompactWidth = 280;
        g.CompactPlacement = new WidgetCompactPlacement
        {
            PositionAnchor = WidgetPositionAnchors.RightTop,
            PositionMarginX = 309,
            PositionMarginY = 20,
            PositionMonitorStableId = Panel,
            BoundsCoordinateVersion = WidgetConfig.CurrentBoundsCoordinateVersion
        };
        var files = Group(file, "file-group");
        var s = new AppSettings
        {
            AdaptiveDisplayLayout = true,
            LayoutLearningEnabled = learn,
            WidgetDisplayScalingMode = grow ? "ElasticScale" : "FixedSize",
            Widgets = [top,note,file,time,clip,music,weather,Box("notes-inactive",WidgetKind.Todo,0,0,300),
                Box("file-group-inactive",WidgetKind.File,0,0,300)],
            WidgetGroups = [g, files]
        };
        s.WidgetShell.WidgetCompactHeight = 52;
        s.WidgetShell.WidgetCompactHeightIsCustom = true;
        foreach (var widget in s.Widgets) FeatureWidgetSettings.SetEnabled(s, widget.WidgetKind, true);
        var svc = new WidgetTopologyLayoutService();
        svc.Activate(s, Frame(1440, 860));
        FeatureWidgetSettings.SetEnabled(s, WidgetKind.Weather, false);
        weather.IsVisible = false;
        var full = Frame(1920, 1040);
        svc.Activate(s, full);
        // Use the five recorded 1920x1040 tunings, including the manually
        // aligned top/width, rather than treating the previous auto output as edits.
        foreach (var (id, anchor, x, y, height, edges) in new[]{
            ("clip",WidgetPositionAnchors.RightBottom,309,5,763,8),
            ("file-group",WidgetPositionAnchors.RightBottom,24,5,665,8),
            ("top",WidgetPositionAnchors.RightTop,24,20,150,9),
            ("music",WidgetPositionAnchors.RightTop,24,175,190,5),
            ("time",WidgetPositionAnchors.RightTop,309,77,190,10)})
        {
            Entry(s, id).FrameReferences = new()
            {
                [WidgetTopologyLayoutService.AdaptiveMode(full.Monitors[0])] = new WidgetSurfaceLayoutReference
                {
                    FrameWidth = 1920,
                    FrameHeight = 1040,
                    Width = 280,
                    Height = height,
                    PositionAnchor = anchor,
                    PositionMarginX = x,
                    PositionMarginY = y,
                    InitialSnapSpacing = 5,
                    SnappedEdges = edges
                }
            };
        }
        svc.Recalibrate(s, full);
        int n = 0;
        foreach (var (width, height) in new[]{(1054,850),(808,759),(1236,759),(1094,469),(928,797),
            (1112,882),(1920,1040),(1112,882),(1416,882),(1634,882),(840,769),(1578,507),(1570,799)})
        {
            var f = Frame(width, height);
            svc.Activate(s, f);
            var preview = Preview(s, width, height);
            Assert.Equal(6, preview.Count);
            var capsule = preview.Single(r => r.ApplyWidgetId == "note").PreviewBounds!.Value;
            var glance = preview.Single(r => r.ApplyWidgetId == "time").PreviewBounds!.Value;
            output.WriteLine($"{width}x{height}: x={capsule.X} time={glance.X} gap={glance.Y - capsule.Y - capsule.Height}");
            Assert.True(capsule.X > 0);
            Assert.Equal(52, capsule.Height);
            Assert.InRange(Math.Abs(glance.X - capsule.X), 0, 1);
            Assert.InRange(glance.Y - capsule.Y - capsule.Height, 4, 6);
            foreach (var a in preview)
            {
                var rect = a.PreviewBounds!.Value;
                Assert.InRange(rect.X, 0, width - rect.Width);
                Assert.InRange(rect.Y, 0, height - rect.Height);
                foreach (var b in preview.Where(v => v.ApplyWidgetId != a.ApplyWidgetId))
                    Assert.False(AdaptiveDisplayPlan.Intersects(rect, b.PreviewBounds!.Value), a.ApplyWidgetId + " overlaps " + b.ApplyWidgetId);
            }
            if (n++ == 0)
            {
                g.CompactPlacement!.PositionMarginY = 19;
                svc.CaptureSurface(s, note, f);
                var entry = Entry(s, "notes");
                Assert.Equal(20, entry.Reference!.CompactPositionMarginY);
                Assert.Equal(19, entry.FrameReferences![WidgetTopologyLayoutService.AdaptiveMode(f.Monitors[0])].CompactPositionMarginY);
            }
        }
        Assert.Equal(13, n);
        Assert.Equal(400, Entry(s, "notes").Reference!.Height);
        Assert.Equal(20, Entry(s, "notes").Reference!.CompactPositionMarginY);
        Assert.Equal(0, svc.Learning.Count);
    }

    [Fact]
    public void OnePixelOverlapChoosesNearestLegalSameColumnBeforeScreenEdge()
    {
        var preferred = new RectInt32(613, 20, 280, 52);
        Assert.True(AdaptiveDisplayPlan.TrySlot(preferred, [new RectInt32(613, 71, 280, 175)], 1202, 775, 5, out var slot));
        Assert.Equal(613, slot.X);
        Assert.Equal(14, slot.Y);
    }

    [Fact]
    public void OnlyExplicitEditsLearnAndPromptOncePerDisplay()
    {
        var items = Enumerable.Range(0, 4).Select(i => Box($"file-{i}", WidgetKind.File, 20 + i * 300, 20, 270)).ToList();
        var s = new AppSettings { Widgets = items, AdaptiveDisplayLayout = true };
        var service = new WidgetTopologyLayoutService();
        service.Activate(s, Frame(1440, 860));
        var frame = Frame(1600, 900);
        service.Activate(s, frame);
        var area = new RectInt32(0, 0, 1600, 900);
        var screen = new WidgetScreenInfo(1, Panel, "test", new RectInt32(0, 0, 1600, 940), area, true, 1);
        var mode = WidgetTopologyLayoutService.AdaptiveMode(screen);
        LayoutEditIntent Edit(int index, long t)
        {
            var w = items[index];
            w.PositionMarginX += 5;
            service.CaptureSurface(s, w, frame, 0);
            return service.RecordEdit(s, w, null, screen, new RectInt32(30 + index * 300, 60, 280, 270), false, t);
        }
        Assert.Equal(LayoutEditIntent.Ignore, Edit(0, 0));
        s.LayoutReferenceSuggestions = true;
        Assert.Equal(LayoutEditIntent.Local, Edit(1, 100));
        Assert.Equal(LayoutEditIntent.Local, Edit(1, 200));
        Assert.Equal(LayoutEditIntent.Local, Edit(2, 300));
        Assert.Equal(LayoutEditIntent.SuggestReference, Edit(3, 400));
        Assert.True(service.AcceptPromptWindow(Panel, mode));
        Assert.Equal(LayoutEditIntent.Local, Edit(3, 500));
        Assert.Equal(0, service.Learning.Count);
        s.LayoutLearningEnabled = true;
        s.LayoutReferenceSuggestions = false;
        Assert.Equal(LayoutEditIntent.Local, Edit(0, 600));
        Assert.Equal(1, service.Learning.Count);
        Assert.True(service.ChangeLayout(s, "remember", Panel, mode, 24, frame));
        Assert.Equal(4, service.Learning.Count);
        Assert.True(service.ChangeLayout(s, "undo", Panel, mode, 25, frame));
        Assert.Equal(1, service.Learning.Count);
        service.ClearLearning();
        Assert.Equal(0, service.Learning.Count);
        Assert.Equal(1440, Entry(s, items[0].Id).Reference!.FrameWidth);
        Assert.NotEmpty(Entry(s, items[0].Id).FrameReferences!);
    }

    [Fact]
    public void LearnedRankingChangesAnUnseenScreenWithoutTouchingReferenceOrManualMode()
    {
        var file = Box("file", WidgetKind.File, 140, 160, 200);
        var s = new AppSettings { AdaptiveDisplayLayout = true, Widgets = [file], LayoutLearningEnabled = true };
        var svc = new WidgetTopologyLayoutService();
        var initial = Frame(1440, 860);
        var manual = Frame(1920, 1040);
        svc.Activate(s, initial);
        svc.Activate(s, manual);
        file.PositionAnchor = WidgetPositionAnchors.LeftTop;
        file.PositionMarginX = 210;
        file.PositionMarginY = 120;
        svc.CaptureSurface(s, file, manual, 0);
        Assert.True(svc.ChangeLayout(s, "remember", Panel, WidgetTopologyLayoutService.AdaptiveMode(manual.Monitors[0]), 4, manual));
        var next = Frame(1830, 980);
        svc.Activate(s, next);
        Assert.InRange(file.X, 170, 230);
        Assert.Equal(140, Entry(s, file.Id).Reference!.PositionMarginX);
        Assert.True(svc.ChangeLayout(s, "basic", Panel, WidgetTopologyLayoutService.AdaptiveMode(next.Monitors[0]), 5, next));
        Assert.True(file.X > 1000);
        Assert.True(svc.ChangeLayout(s, "undo", Panel, WidgetTopologyLayoutService.AdaptiveMode(next.Monitors[0]), 6, next));
        Assert.InRange(file.X, 170, 230);
        s.LayoutLearningEnabled = false;
        svc.Recalibrate(s, next);
        Assert.True(file.X > 1000);
        svc.Activate(s, manual);
        Assert.Equal(210, file.X);
        svc.Activate(s, initial);
        Assert.Equal(1020, file.X);
    }

    [Fact]
    public async Task Learning_IsLocalBoundedRecoverableAndRejectsUnsafeCandidates()
    {
        var dir = Path.Combine(Path.GetTempPath(), "deskbox-layout-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var learning = new LayoutLearning(dir);
            var example = LayoutLearning.Sample("private-display", "private-id", false, new RectInt32(650, 120, 180, 160), 1000, 700);
            var item = new AdaptiveItem("private-id", new ElasticRect(130, 110, 310, 270), 1100, 800,
                new RectInt32(130, 110, 180, 160), false, false, false, false, null, 0, 140, 96);
            RectInt32[] Plan() => [item.Preferred];
            var rects = Plan();
            Assert.False(learning.Rank("private-display", "m", [item], 1000, 700, 1, 5, false, ref rects));
            learning.Observe(example, "old", item.Preferred);
            Assert.False(learning.Rank("private-display", "m", [item], 1000, 700, 1, 5, false, ref rects));
            learning.Observe(example, "old", item.Preferred);
            Assert.True(learning.Rank("private-display", "m", [item], 1000, 700, 1, 5, false, ref rects));
            Assert.Equal(650, rects[0].X);
            await learning.FlushAsync();
            string path = Path.Combine(dir, "local-cache", "layout-learning-v1.json");
            Assert.DoesNotContain("private-", File.ReadAllText(path));
            var next = new LayoutLearning(dir);
            Assert.Equal(2, next.Count);
            rects = Plan();
            Assert.False(next.Rank("private-display", "m", [item with { Tuned = true }], 1000, 700, 1, 5, false, ref rects));
            Assert.False(next.Rank("private-display", "m", [item with { Pinned = true }], 1000, 700, 1, 5, false, ref rects));
            Assert.False(next.Rank("other", "m", [item], 1000, 700, 1, 5, false, ref rects));
            next.Checkpoint();
            next.Reject("private-display", "m");
            Assert.False(next.Rank("private-display", "m", [item], 1000, 700, 1, 5, false, ref rects));
            next.Undo();
            Assert.True(next.Rank("private-display", "m", [item], 1000, 700, 1, 5, false, ref rects));
            await next.FlushAsync();
            File.WriteAllText(path, "{corrupt");
            Assert.Equal(0, new LayoutLearning(dir).Count);
            next.Clear();
            await next.FlushAsync();
            Assert.False(File.Exists(path));
            Assert.Equal(0, next.Count);
            var bounded = new LayoutLearning();
            for (int i = 0; i < 300; i++) bounded.Observe(example, "m", item.Preferred);
            Assert.Equal(256, bounded.Count);
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }
}
