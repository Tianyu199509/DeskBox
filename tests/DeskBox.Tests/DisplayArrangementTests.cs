using System.Text.Json;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.Services.Display;
using Windows.Graphics;
using Xunit.Abstractions;

namespace DeskBox.Tests;

public sealed class DisplayArrangementTests(ITestOutputHelper output)
{
    private const string Monitor = "actual-panel";
    private const string Files = "056", Capsule = "2FE", Note = "775";
    private static readonly string[] GroupIds = [Files, "242", Note];

    private static WidgetDisplayTopologySnapshot Frame(int width, int height) =>
        WidgetTopologyLayoutService.CreateSnapshotForTest(new WidgetTopologyMonitorProfile
        {
            StableId = Monitor, DeviceName = "test", IsPrimary = true,
            MonitorWidth = width, MonitorHeight = height + 40,
            WorkAreaWidth = width, WorkAreaHeight = height, DpiScale = 1
        });

    private static IEnumerable<(bool Edit, int W, int H, Dictionary<string, RectInt32> Rects)> Sequence(string fixture = "sequence-1813.txt")
    {
        foreach (string row in File.ReadLines(TestPaths.FromRepository(
            "tests/DeskBox.Tests/Fixtures/WorkspaceLayout/" + fixture)))
        {
            var cols = row.Split(' ');
            var rects = new Dictionary<string, RectInt32>();
            foreach (string box in cols.Skip(3))
            {
                var pair = box.Split(':');
                var a = pair[1].Split(',').Select(int.Parse).ToArray();
                rects[pair[0]] = new(a[0], a[1], a[2], a[3]);
            }
            yield return (cols[0] == "edit", int.Parse(cols[1]), int.Parse(cols[2]), rects);
        }
    }

    private static AppSettings Desktop(bool elastic)
    {
        var s = new AppSettings { AdaptiveDisplayLayout = true, WidgetSnapSpacing = 5,
            WidgetDisplayScalingMode = elastic ? "ElasticScale" : "FixedSize" };
        s.WidgetShell.WidgetCompactHeightIsCustom = true;
        s.WidgetShell.WidgetCompactHeight = 52;
        foreach (string id in Sequence().First().Rects.Keys)
        {
            var kind = id switch { Note => WidgetKind.QuickCapture, "7D1" => WidgetKind.Music,
                "1A7" => WidgetKind.Glance, "80F" => WidgetKind.Clipboard, _ => WidgetKind.File };
            var widget = new WidgetConfig { Id = id, WidgetKind = kind, IsVisible = true,
                PositionAnchor = WidgetPositionAnchors.LeftTop, PositionMonitorStableId = Monitor,
                PositionMonitorDeviceName = "test", BoundsCoordinateVersion = WidgetConfig.CurrentBoundsCoordinateVersion };
            s.Widgets.Add(widget);
            FeatureWidgetSettings.SetEnabled(s, kind, true);
            if (id == Capsule) WidgetCollapseBehaviorNames.SetOverride(widget, WidgetCollapseBehavior.Smart);
            if (!GroupIds.Contains(id)) continue;
            s.Widgets.Add(new WidgetConfig { Id = id + "-tab", WidgetKind = WidgetKind.File });
            s.WidgetGroups.Add(new WidgetGroupConfig { Id = id + "-group", SurfaceId = "group-" + id,
                MemberIds = [id, id + "-tab"], ActiveMemberId = id, PositionAnchor = WidgetPositionAnchors.LeftTop,
                PositionMonitorStableId = Monitor, PositionMonitorDeviceName = "test", IsVisible = true,
                CollapseBehavior = id == Note ? WidgetCollapseBehaviorNames.Smart : WidgetCollapseBehaviorNames.Click });
        }
        return s;
    }

    private static void Arrange(AppSettings s, Dictionary<string, RectInt32> boxes)
    {
        foreach (var (id, r) in boxes)
        {
            var w = s.Widgets.Single(w => w.Id == id);
            w.PositionAnchor = WidgetPositionAnchors.LeftTop;
            w.X = w.PositionMarginX = r.X;
            w.Y = w.PositionMarginY = r.Y;
            w.Width = r.Width;
            w.Height = id is Capsule or Note ? 400 : r.Height;
            if (id is Capsule or Note)
            {
                w.CompactWidth = r.Width;
                w.CompactPlacement = new WidgetCompactPlacement { PositionAnchor = WidgetPositionAnchors.LeftTop,
                    PositionMarginX = r.X, PositionMarginY = r.Y, PositionMonitorStableId = Monitor,
                    PositionMonitorDeviceName = "test", X = r.X, Y = r.Y };
            }
            if (WidgetGroupSettings.FindByMember(s, id) is not { } g) continue;
            g.PositionAnchor = w.PositionAnchor;
            g.X = g.PositionMarginX = r.X;
            g.Y = g.PositionMarginY = r.Y;
            g.Width = w.Width; g.Height = w.Height;
            g.CompactPlacement = w.CompactPlacement;
            g.CompactWidth = w.CompactWidth;
        }
    }

    private static Dictionary<string, RectInt32> Windows(AppSettings s, int width, int height)
    {
        var area = new RectInt32(0, 0, width, height);
        return WidgetPlacementPreviewResolver.ResolveSurfaces(s,
            [new WidgetScreenInfo(1, Monitor, "test", area, area, true, 1)], n => n.ToString(), x => x)
            .ToDictionary(w => w.ApplyWidgetId, w => w.PreviewBounds!.Value);
    }

    private static bool Linked(RectInt32 panel, RectInt32 capsule) =>
        panel.X == capsule.X && capsule.Y - panel.Y - panel.Height == 5;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LastFieldSessionRetainsColumnsAfterRestartAndSequentialSwitches(bool elastic)
    {
        var s = Desktop(elastic);
        var service = new WidgetTopologyLayoutService();
        int total = 0, old = 0, retained = 0;
        var context = SettingsJsonContext.Default.AppSettings;
        foreach (var (edit, width, height, boxes) in Sequence())
        {
            var screen = Frame(width, height);
            if (edit)
            {
                // Four actual checkpoints just before switching. Do not use any
                // post-switch coordinates as input or mark passive peers edited.
                Arrange(s, boxes);
                if (s.ActiveWidgetTopologyKey is null) service.Activate(s, screen);
                Assert.True(service.CaptureSurface(s, s.Widgets.Single(w => w.Id == Files), screen, 2));
                Assert.True(service.CaptureSurface(s, s.Widgets.Single(w => w.Id == Capsule), screen));
                s = JsonSerializer.Deserialize(JsonSerializer.Serialize(s, context), context)!;
                service = new WidgetTopologyLayoutService();
                continue;
            }
            service.Activate(s, screen);
            var live = Windows(s, width, height);
            total++;
            if (Linked(boxes[Files], boxes[Capsule])) old++;
            if (Linked(live[Files], live[Capsule])) retained++;
            output.WriteLine($"{total} {width}x{height} " + string.Join(" ",live.Select(t =>
                $"{t.Key}:{t.Value.X},{t.Value.Y},{t.Value.Width},{t.Value.Height}")));
            Assert.Equal(8, live.Count);
            Assert.True(WorkspaceLayout.Valid(live.Values.ToArray(), width, height));
            foreach (var chain in new[] { new[] { Note, "1A7", "80F" }, new[] { "A77","7D1","242" } })
                for (int j = 1; j < chain.Length; j++)
                {
                    var above = live[chain[j-1]];
                    var below = live[chain[j]];
                    Assert.InRange(Math.Abs(above.X - below.X), 0, 1);
                    Assert.InRange(below.Y - above.Y - above.Height, 4, 6);
                }
            Assert.InRange(Math.Abs(live[Files].Y - live["A77"].Y), 0, 1);
            Assert.InRange(Math.Abs(live[Note].Y - live["A77"].Y), 0, 1);
            Assert.InRange(live["A77"].X - live[Note].X - live[Note].Width, 4, 6);
            if (total <= 10) Assert.InRange(live[Note].X - live[Files].X - live[Files].Width, 4, 6);
            if (total == 10 || total == 11)
                Assert.Equal(width == 1920 ? 1062 : 14, live[Files].X);
            if (!elastic) Assert.True(live[Files].Height >= 344, $"collapsed at {width}");
        }
        output.WriteLine($"logged={old}/{total} retained={retained}/{total}");
        Assert.Equal(13, total);
        Assert.Equal(3, old);
        Assert.Equal(total, retained);
    }

    [Fact]
    public void UpgradeRestoresAColumnFromTheLastSharedLegacyFrameAndPreservesAllOldEdits()
    {
        var s = Desktop(false);
        var ending = Sequence().Last();
        Arrange(s, ending.Rects);
        var initial = Frame(ending.W, ending.H);
        new WidgetTopologyLayoutService().Activate(s, initial);
        var profile = s.WidgetTopologyLayouts[s.ActiveWidgetTopologyKey!];
        var top = profile.Surfaces["group-" + Files];
        var bottom = profile.Surfaces[Capsule];
        string small = WidgetTopologyLayoutService.AdaptiveMode(Frame(1512, 787).Monitors[0]);
        string large = WidgetTopologyLayoutService.AdaptiveMode(Frame(1920, 1040).Monitors[0]);
        WidgetSurfaceLayoutReference Entry(int w, int h, string anchor, int x) => new()
        {
            FrameWidth = w, FrameHeight = h, Width = 280, Height = 400, PositionAnchor = anchor,
            PositionMarginX = x, PositionMarginY = 16, InitialSnapSpacing = 5, SnappedEdges = 2
        };
        top.FrameReferences = new()
        {
            [small] = Entry(1512, 787, WidgetPositionAnchors.LeftTop, 14),
            [large] = Entry(1920, 1040, WidgetPositionAnchors.RightTop, 578)
        };
        var old = Entry(1512, 787, WidgetPositionAnchors.LeftTop, 125);
        old.CompactOnly = true;
        old.CompactPositionAnchor = WidgetPositionAnchors.LeftBottom;
        old.CompactPositionMarginX = 14;
        old.CompactPositionMarginY = 314;
        bottom.FrameReferences = new() { [small] = old };
        bottom.Reference!.CompactPositionAnchor = null;
        bottom.Reference.CompactPositionMarginX = bottom.Reference.CompactPositionMarginY = null;
        var svc = new WidgetTopologyLayoutService();
        foreach (var (w,h,x) in new[]{(1578,682,14),(1920,1040,1062),(1512,787,14),(1920,1040,1062)})
        {
            svc.Activate(s, Frame(w,h));
            var restored = Windows(s,w,h);
            Assert.Equal(x,restored[Files].X);
            Assert.True(Linked(restored[Files],restored[Capsule]));
            Assert.True(WorkspaceLayout.Valid(restored.Values.ToArray(),w,h));
        }
        Assert.Null(profile.Arrangements);
        Assert.Equal(2,profile.Surfaces["group-" + Files].FrameReferences!.Count);
        Assert.Equal(314,profile.Surfaces[Capsule].FrameReferences![small].CompactPositionMarginY);
    }

    [Fact]
    public void AuthoredOverlapRoundTripsAcrossRestartResolutionAndDisable()
    {
        var settings = Desktop(false);
        var service = new WidgetTopologyLayoutService();
        var source = Sequence().First();
        var screen = Frame(source.W,source.H);
        Arrange(settings, source.Rects);
        service.Activate(settings, screen);
        var first = source.Rects[Files];
        var front = source.Rects.Keys.First(k => !GroupIds.Contains(k) && k != Capsule);
        var second = new RectInt32(first.X - 60, first.Y + 30, 240, 160);
        Arrange(settings, new() { [front] = second });
        var target = settings.Widgets.Single(w => w.Id == front);
        Assert.True(service.CaptureSurface(settings, target, screen));
        var profile = settings.WidgetTopologyLayouts[settings.ActiveWidgetTopologyKey!];
        Assert.True(ArrangementPlanner.HasOverlap(Assert.Single(profile.Arrangements!).Members.Values));
        var context = SettingsJsonContext.Default.AppSettings;
        settings = JsonSerializer.Deserialize(JsonSerializer.Serialize(settings, context), context)!;
        service = new WidgetTopologyLayoutService();
        service.Activate(settings, screen);
        service.Recalibrate(settings, screen);
        var live = Windows(settings, source.W, source.H);
        Assert.Equal(second, live[front]);
        Assert.Equal(first, live[Files]);
        target = settings.Widgets.Single(w => w.Id == front);
        target.IsDisabled = true;
        service.CaptureSurface(settings, settings.Widgets.Single(w => w.Id == Files), screen);
        target.IsDisabled = false;
        service.Recalibrate(settings, screen);
        Assert.Equal(second, Windows(settings, source.W, source.H)[front]);
        var smaller = Frame(source.W - 160, source.H - 80);
        service.Activate(settings, smaller);
        var reduced = Windows(settings, source.W - 160, source.H - 80);
        Assert.True(WorkspaceLayout.Intersects(reduced[front], reduced[Files]));
        Assert.True(WorkspaceLayout.InBounds(reduced.Values.ToArray(),source.W - 160, source.H - 80));
        service.Activate(settings, screen);
        live = Windows(settings, source.W, source.H);
        Assert.Equal(first,live[Files]);
        Assert.Equal(second,live[front]);
    }

    [Fact]
    public void NewAndDisabledSurfacesDoNotChangeRememberedCoordinates()
    {
        var s = Desktop(false);
        var svc = new WidgetTopologyLayoutService();
        var source = Sequence().First();
        var screen = Frame(source.W,source.H);
        Arrange(s,source.Rects);
        svc.Activate(s,screen);
        svc.CaptureSurface(s,s.Widgets.Single(w => w.Id==Capsule),screen);
        var profile=s.WidgetTopologyLayouts[s.ActiveWidgetTopologyKey!];
        var original=Assert.Single(profile.Arrangements!);
        s.Widgets.Add(new WidgetConfig{Id="extra",WidgetKind=WidgetKind.File,IsVisible=true,
            PositionAnchor=WidgetPositionAnchors.LeftTop, PositionMarginX=1062, PositionMarginY=16, Width=280, Height=400,
            PositionMonitorStableId=Monitor, PositionMonitorDeviceName="test",
            BoundsCoordinateVersion=WidgetConfig.CurrentBoundsCoordinateVersion});
        svc.Recalibrate(s,screen);
        var live=Windows(s,source.W,source.H);
        Assert.Equal(9,live.Count);
        Assert.True(WorkspaceLayout.Valid(live.Values.ToArray(),source.W,source.H));
        foreach(var (id,box) in source.Rects) Assert.Equal(box,live[id]);
        s.Widgets[^1].IsDisabled=true;
        svc.Recalibrate(s,screen);
        Assert.Equal(8,Windows(s,source.W,source.H).Count);
        Assert.Same(original,Assert.Single(profile.Arrangements!));
    }

    [Fact]
    public void OneHundredTripsKeepAllEightOriginalRectanglesAndOnlyOneManualFrame()
    {
        var s = Desktop(false);
        var service = new WidgetTopologyLayoutService();
        var home = Sequence().First();
        var screen = Frame(home.W, home.H);
        Arrange(s, home.Rects);
        service.Activate(s, screen);
        Assert.True(service.CaptureSurface(s, s.Widgets.Single(w => w.Id == Files), screen, 2));
        var saved = Assert.Single(s.WidgetTopologyLayouts[s.ActiveWidgetTopologyKey!].Arrangements!);
        var switches = Sequence().Where(f => !f.Edit && f.W != home.W).ToArray();
        for (int i = 0; i < 100; i++)
        {
            var target = switches[i % switches.Length];
            service.Activate(s, Frame(target.W, target.H));
            var compact = Windows(s, target.W, target.H);
            Assert.True(WorkspaceLayout.Valid(compact.Values.ToArray(), target.W, target.H));
            Assert.True(Linked(compact[Files], compact[Capsule]));
            service.Activate(s, screen);
            var current = Windows(s, home.W, home.H);
            foreach (var (id, r) in home.Rects) Assert.Equal(r, current[id]);
        }
        Assert.Same(saved, Assert.Single(s.WidgetTopologyLayouts[s.ActiveWidgetTopologyKey!].Arrangements!));
    }

    private static void SeedLegacyDesktop(WidgetTopologyLayoutProfile profile, WidgetDisplayTopologySnapshot normal)
    {
        // Old installation. Six original surfaces on the big monitor,
        // one separate group edit there, no explicit big-screen capsule position.
        var group = profile.Surfaces["group-" + Files];
        var key = WidgetTopologyLayoutService.AdaptiveMode(normal.Monitors[0]);
        group.FrameReferences = new() { [key] = group.Reference!.Clone() };
        group.Reference = new WidgetSurfaceLayoutReference { FrameWidth=1378,FrameHeight=826,
            PositionAnchor=WidgetPositionAnchors.LeftTop, PositionMarginX=526,PositionMarginY=16,
            Width=280,Height=400 };
        profile.Surfaces[Capsule].Reference = new WidgetSurfaceLayoutReference { FrameWidth=1260,FrameHeight=796,
            PositionAnchor=WidgetPositionAnchors.LeftTop, PositionMarginX=125,PositionMarginY=15,
            Width=280,Height=400 };
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RestoringWidthAfterTwoShortWindowsUsesTheOriginalHeightBudget(bool wholeDesktopSaved)
    {
        var data = Sequence("sequence-1902.txt").ToList();
        var home = data[1];
        var edit = data[0];
        var s = Desktop(false);
        var service = new WidgetTopologyLayoutService();
        var normal = Frame(home.W,home.H);
        var smaller = Frame(edit.W, edit.H);
        Arrange(s,home.Rects);
        service.Activate(s,normal);
        var profile = s.WidgetTopologyLayouts[s.ActiveWidgetTopologyKey!];
        if (wholeDesktopSaved)
        {
            service.CaptureSurface(s,s.Widgets.Single(w=>w.Id==Files),normal,10);
        }
        else
        {
            SeedLegacyDesktop(profile,normal);
        }
        service.Activate(s,smaller);
        Arrange(s,edit.Rects);
        service.CaptureSurface(s,s.Widgets.Single(w=>w.Id==Files),smaller,10);
        service.CaptureSurface(s,s.Widgets.Single(w=>w.Id==Capsule),smaller);
        var context = SettingsJsonContext.Default.AppSettings;
        int notices=0, originalRestores=0;
        foreach (var (isEdit,w,h,old) in data.Skip(1).Append(home))
        {
            if (w == 1920 && h == 891)
            {
                s=JsonSerializer.Deserialize(JsonSerializer.Serialize(s,context),context)!;
                service=new WidgetTopologyLayoutService();
            }
            service.Activate(s,Frame(w,h));
            var live=Windows(s,w,h);
            Assert.Equal(8,live.Count);
            Assert.True(WorkspaceLayout.Valid(live.Values.ToArray(),w,h));
            if (service.HasLimitedSurfaces) notices++;
            var clip=live["80F"];
            int space=h-clip.Y-clip.Height;
            output.WriteLine($"mode={w}x{h} bottom={space} warning={service.HasLimitedSurfaces} "+string.Join(" ",live.Select(t=>
                $"{t.Key}:{t.Value.X},{t.Value.Y},{t.Value.Width},{t.Value.Height}")));
            Assert.True(Linked(live[Files],live[Capsule]));
            if (w == 1920 && h == 1040)
            {
                originalRestores++;
                foreach(var (id,box) in home.Rects) Assert.Equal(box,live[id]);
            }
            if (w == 1578)
                foreach(var (id,box) in edit.Rects) Assert.Equal(box,live[id]);
            if (w == 1920 && h == 891)
            {
                Assert.Equal(218,h-old["80F"].Y-old["80F"].Height);
                Assert.Equal(9,space);
                Assert.Equal(9,h-live["242"].Y-live["242"].Height);
                Assert.Equal(280,clip.Width);
            }
        }
        Assert.Equal(3,originalRestores);
        Assert.Equal(0,notices);
        Assert.Equal(wholeDesktopSaved ? 2 : 1,s.WidgetTopologyLayouts[s.ActiveWidgetTopologyKey!].Arrangements!.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BothBottomEdgesStaySnappedThroughTwentyThreeRecordedSwitches(bool elastic)
    {
        var s = Desktop(elastic);
        var service = new WidgetTopologyLayoutService();
        var home = Sequence().First();
        Arrange(s, home.Rects);
        service.Activate(s, Frame(home.W, home.H));
        SeedLegacyDesktop(s.WidgetTopologyLayouts[s.ActiveWidgetTopologyKey!],Frame(home.W, home.H));
        // The previous session left a whole-screen memory at 1578x682,
        // with a manual 9px bottom margin, before the two new edits.
        var prior = Sequence("sequence-1902.txt").First();
        var earlier = Frame(prior.W, prior.H);
        service.Activate(s, earlier);
        Arrange(s, prior.Rects);
        service.CaptureSurface(s, s.Widgets.Single(w => w.Id == Files), earlier, 10);
        service.CaptureSurface(s, s.Widgets.Single(w => w.Id == Capsule), earlier);
        int total = 0, old = 0, both = 0;
        var context = SettingsJsonContext.Default.AppSettings;
        foreach (var (edit, width, height, boxes) in Sequence("sequence-1925.txt"))
        {
            var screen = Frame(width, height);
            var file = s.Widgets.Single(w => w.Id == Capsule);
            WidgetCollapseBehaviorNames.SetOverride(file, boxes[Capsule].Height == 52
                ? WidgetCollapseBehavior.Smart : WidgetCollapseBehavior.Click);
            file.IsCollapsed = false;
            service.Activate(s, screen);
            if (edit)
            {
                Arrange(s, boxes);
                foreach (string id in new[] { "242", "80F" })
                {
                    var member = s.Widgets.Single(w => w.Id == id);
                    Assert.True(service.CaptureSurface(s, member, screen));
                    Assert.True(service.CaptureSurface(s, member, screen, 8));
                }
                s = JsonSerializer.Deserialize(JsonSerializer.Serialize(s, context), context)!;
                service = new WidgetTopologyLayoutService();
                continue;
            }

            var live = Windows(s, width, height);
            int Bottom(RectInt32 r) => height - r.Y - r.Height;
            if (Bottom(boxes["242"]) == 5 && Bottom(boxes["80F"]) == 5) old++;
            if (Bottom(live["242"]) == 5 && Bottom(live["80F"]) == 5) both++;
            output.WriteLine($"edge {++total} {width}x{height} old={Bottom(boxes["80F"])} actual={Bottom(live["80F"])},{Bottom(live["242"])} " +
                string.Join(" ",live.Select(t=>$"{t.Key}:{t.Value.X},{t.Value.Y},{t.Value.Width},{t.Value.Height}")));
            Assert.Equal(8, live.Count);
            Assert.True(WorkspaceLayout.Valid(live.Values.ToArray(), width, height));
            if (width == home.W)
            {
                Assert.Equal(home.Rects[Files],live[Files]);
                Assert.Equal(home.Rects[Capsule],live[Capsule]);
            }
            // A 626px workspace cannot accommodate the 280px capsule,
            // two column minima (176,160), both 5px gaps AND the extra 8px.
            if (width > 626) Assert.Equal(8, width - live["242"].X - live["242"].Width);
            Assert.Equal(5, live["80F"].Y - live["1A7"].Y - live["1A7"].Height);
            Assert.Equal(5, live["242"].Y - live["7D1"].Y - live["7D1"].Height);
        }
        output.WriteLine($"edge summary logged={old}/{total} aligned={both}/{total}");
        Assert.Equal(23,total);
        Assert.Equal(9,old);
        Assert.Equal(total,both);
    }

    private static (AppSettings Settings, WidgetTopologyLayoutService Service) PriorEdgeEdits(bool elastic)
    {
        var s = Desktop(elastic);
        var service = new WidgetTopologyLayoutService();
        var home = Sequence().First();
        Arrange(s, home.Rects);
        var screen = Frame(home.W, home.H);
        service.Activate(s, screen);
        SeedLegacyDesktop(s.WidgetTopologyLayouts[s.ActiveWidgetTopologyKey!],screen);
        foreach (var checkpoint in Sequence("sequence-1902.txt").Take(1)
                     .Concat(Sequence("sequence-1925.txt").Where(c => c.Edit)))
        {
            var target = Frame(checkpoint.W, checkpoint.H);
            service.Activate(s, target);
            Arrange(s, checkpoint.Rects);
            string[] edits = checkpoint.W == 1578 ? [Files, Capsule] : ["242","80F"];
            foreach (var id in edits)
                service.CaptureSurface(s,s.Widgets.Single(w=>w.Id == id),target, id == Capsule ? null : id == Files ? 10 : 8);
        }
        return (s,service);
    }

    [Fact]
    public void MiddleResizeEstablishesSharesAcrossRecordedSessionAndBothScreenshots()
    {
        var (s, service) = PriorEdgeEdits(false);
        var context = SettingsJsonContext.Default.AppSettings;
        // 96 / 256 / 499. The upper file grid is already at its minimum.
        static int MusicHeight(int h) => (int)Math.Round(Math.Min((h-31)*256d/851, (h-31-96)*256d/755));
        int before = 0, count = 0, stable = 0, previouslyStable = 0;
        bool edited = false;
        foreach (var (edit,w,h,boxes) in Sequence("sequence-1952.txt"))
        {
            var screen = Frame(w,h);
            if (edit)
            {
                // Actual order at 19:52:15–20. The bottom group moved its
                // top edge first. The middle panel was resized twice.
                var bottom = s.Widgets.Single(v => v.Id == "242");
                var music = s.Widgets.Single(v => v.Id == "7D1");
                Arrange(s, new() { ["242"] = boxes["242"] });
                service.CaptureSurface(s,bottom,screen,0);
                var interim = boxes["7D1"]; interim.Height = 129;
                Arrange(s, new() { ["7D1"] = interim });
                service.CaptureSurface(s,music,screen,0);
                Arrange(s, new() { ["7D1"] = boxes["7D1"] });
                service.CaptureSurface(s,music,screen,8);
                s = JsonSerializer.Deserialize(JsonSerializer.Serialize(s,context),context)!;
                service = new WidgetTopologyLayoutService();
                edited = true;
                continue;
            }
            service.Activate(s,screen);
            if (!edited) { before++; continue; }
            var actual = Windows(s,w,h);
            var mid = actual["7D1"];
            var top = actual["A77"];
            var low = actual["242"];
            count++;
            if (boxes["7D1"].Height == 256) previouslyStable++;
            if (Math.Abs(mid.Height - MusicHeight(h)) <= 1) stable++;
            output.WriteLine($"middle {count} {w}x{h} old={boxes["7D1"].Height} actual={mid.Height} " +
                string.Join(" ",actual.Select(t=>$"{t.Key}:{t.Value.X},{t.Value.Y},{t.Value.Width},{t.Value.Height}")));
            Assert.True(WorkspaceLayout.Valid(actual.Values.ToArray(),w,h));
            Assert.Equal(5, mid.Y - top.Y - top.Height);
            Assert.Equal(5, low.Y - mid.Y - mid.Height);
            Assert.Equal(5, h - low.Y - low.Height);
            Assert.Equal(5, h - actual["80F"].Y - actual["80F"].Height);
            Assert.Equal(boxes["A77"].Y,top.Y);
            Assert.InRange(top.Height,96,h);
            foreach (string id in new[] { Note, "1A7", "80F" }) Assert.Equal(boxes[id],actual[id]);
        }
        Assert.Equal(7,before);
        Assert.Equal(8,count);
        Assert.Equal(4,previouslyStable);
        Assert.Equal(count,stable);
        // 1128x922 comes from the screenshot taken after export.
        foreach (int w in new[] {1128,1338,1596,1128})
        {
            int h = w == 1338 ? 780 : 882;
            service.Activate(s, Frame(w,h));
            var positions = Windows(s,w,h);
            output.WriteLine($"screenshot {w}x{h} " + string.Join(" ", positions.Select(t =>
                $"{t.Key}:{t.Value.X},{t.Value.Y},{t.Value.Width},{t.Value.Height}")));
            Assert.Equal(MusicHeight(h), positions["7D1"].Height);
            Assert.Equal(positions["7D1"].Y + positions["7D1"].Height + 5, positions["242"].Y);
            Assert.True(WorkspaceLayout.Valid(positions.Values.ToArray(),w,h));
        }
    }

    [Fact]
    public void ColumnRatiosFromTheTwoManualEditsSurviveTheEntireRecordedSequence()
    {
        var (s,service) = PriorEdgeEdits(false);
        var prior = Sequence("sequence-1952.txt").Single(c => c.Edit);
        var origin = Frame(prior.W,prior.H);
        service.Activate(s,origin);
        Arrange(s, prior.Rects);
        service.CaptureSurface(s,s.Widgets.Single(w=>w.Id=="242"),origin,0,resizedHeight:true);
        service.CaptureSurface(s,s.Widgets.Single(w=>w.Id=="7D1"),origin,8,resizedHeight:true);

        var data = Sequence("sequence-2229.txt").ToList();
        int count = 0, good = 0;
        string[] ids = ["A77", "7D1", "242"];
        int[] weights = [96,256,499];
        var context = SettingsJsonContext.Default.AppSettings;
        foreach (var (edit,w,h,boxes) in data)
        {
            var target = Frame(w,h);
            if (edit)
            {
                weights = ids.Select(id=>boxes[id].Height).ToArray();
                // The last two gestures resize a shared seam. Recreate the
                // complete hand-edited state, never the subsequent output.
                Arrange(s,boxes);
                foreach (string id in w == 1920 ? new[]{"242","A77","7D1"} : new[]{"7D1","A77"})
                    service.CaptureSurface(s,s.Widgets.Single(a=>a.Id==id),target,
                        id=="7D1"?4:id=="A77"?8:0,resizedHeight:true);
                if (w == 1920)
                    s.WidgetTopologyLayouts[s.ActiveWidgetTopologyKey!].ColumnHeights = null; // upgrade from 439c1b57
                s=JsonSerializer.Deserialize(JsonSerializer.Serialize(s,context),context)!;
                service=new WidgetTopologyLayoutService();
                continue;
            }
            service.Activate(s,target);
            var actual=Windows(s,w,h);
            var a=actual["A77"]; var b=actual["7D1"]; var c=actual["242"];
            Assert.True(WorkspaceLayout.Valid(actual.Values.ToArray(),w,h));
            Assert.Equal(5,b.Y-a.Y-a.Height);
            Assert.Equal(5,c.Y-b.Y-b.Height);
            Assert.Equal(5,h-c.Y-c.Height);
            int available=h-a.Y-15;
            double factor=available/(double)weights.Sum();
            // The earlier hand-edited frame used the minimum height for
            // the top file grid. Once it hits 96, split the remainder.
            double expectedTop=Math.Max(96,weights[0]*factor);
            double expectedMiddle=(available-expectedTop)*weights[1]/(weights[1]+weights[2]);
            double[] expected=[expectedTop,expectedMiddle,available-expectedTop-expectedMiddle];
            bool matched=ids.Select((id,i)=>Math.Abs(actual[id].Height-expected[i])<=1).All(x=>x);
            if (matched)good++;
            Assert.True(matched, $"Incorrect distribution at {w} x {h}");
            foreach (var (id, box) in boxes)
                if (!ids.Contains(id)) Assert.Equal(box, actual[id]);
            Assert.Equal(boxes["A77"].Y,a.Y);
            Assert.Equal(boxes["242"].X,c.X);
            Assert.Equal(boxes["7D1"].Width,b.Width);
            count++;
            output.WriteLine($"ratio {count} {w}x{h} match={matched} "+string.Join(" ",actual.Select(t=>
                $"{t.Key}:{t.Value.X},{t.Value.Y},{t.Value.Width},{t.Value.Height}")));
        }
        Assert.Equal(18,count);
        output.WriteLine($"complete column replay within one pixel {good}/{count}");
        foreach (var (w,h) in new[]{(1366,860),(1328,766),(1920,1040),(1366,860)})
        {
            service.Activate(s,Frame(w,h));
            var result=Windows(s,w,h);
            output.WriteLine($"photo {w}x{h} "+string.Join(" ",result.Select(t=>
                $"{t.Key}:{t.Value.X},{t.Value.Y},{t.Value.Width},{t.Value.Height}")));
            Assert.True(WorkspaceLayout.Valid(result.Values.ToArray(),w,h));
            Assert.Equal(16,result["A77"].Y);
            int available=h-31;
            for (int i=0;i<3;i++)
                Assert.InRange(Math.Abs(available*weights[i]/(double)weights.Sum()-result[ids[i]].Height),0,1);
        }
    }
}
