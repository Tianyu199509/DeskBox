using System.Globalization;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.Services.Display;
using Windows.Graphics;
using Xunit.Abstractions;
using Obstacle = DeskBox.Services.WidgetPlacementPlanner.Obstacle;

namespace DeskBox.Tests;

public sealed class WorkspaceLayoutTests(ITestOutputHelper output)
{
    // Anonymous geometry only. Each header is batch, work width, work height and count.
    // Items are id, authored xywh+frame, projected xywh, flags, minima, compact and
    // actual old HWND xywh. Direct restorations replay their recorded rectangles.
    private static IEnumerable<(int Batch, int W, int H, AdaptiveItem[] Items, RectInt32[] Old)> Frames()
    {
        using var reader = File.OpenText(TestPaths.FromRepository(
            "tests/DeskBox.Tests/Fixtures/WorkspaceLayout/restore-1712.txt"));
        while (reader.ReadLine() is { } header)
        {
            var parts = header.Split(' ').Select(int.Parse).ToArray();
            var items = new AdaptiveItem[parts[3]];
            var old = new RectInt32[items.Length];
            for (int i = 0; i < items.Length; i++)
            {
                var a = reader.ReadLine()!.Split(' ');
                double D(int k) => double.Parse(a[k], CultureInfo.InvariantCulture);
                int I(int k) => int.Parse(a[k], CultureInfo.InvariantCulture);
                RectInt32 R(int k) => new(I(k), I(k + 1), I(k + 2), I(k + 3));
                items[i] = new(a[0], new ElasticRect(D(1), D(2), D(1) + D(3), D(2) + D(4)), D(5), D(6),
                    R(7), I(11) != 0, I(12) != 0, I(13) != 0, I(14) != 0, 5, I(15), I(16), I(17), I(18) != 0);
                old[i] = R(19);
            }
            yield return (parts[0], parts[1], parts[2], items, old);
        }
    }

    [Fact]
    public void RecoverFortyFieldFramesWithoutOverwritingAnyAuthoredGeometry()
    {
        int frames = 0, badOld = 0, rectangles = 0;
        foreach (var (batch, w, h, items, old) in Frames())
        {
            var source = items.ToArray();
            if (!WorkspaceLayout.Valid(old, w, h)) badOld++;
            var fit = AdaptiveDisplayPlan.Compute(items, w, h, 1, 5, false, out var plan);
            output.WriteLine($"batch {batch} {w}x{h} {fit} " + string.Join(" ", plan.Select((r, i) => $"{items[i].Id}:{r.X},{r.Y},{r.Width},{r.Height}")));
            Assert.True(fit != AdaptiveFit.Conflict && WorkspaceLayout.Valid(plan, w, h), $"batch {batch}: {fit}");
            Assert.Equal(source, items);
            if (batch is 49 or 53 or 90)
            {
                var q = plan[Array.FindIndex(items, i => i.Id == "note")];
                var t = plan[Array.FindIndex(items, i => i.Id == "time")];
                Assert.Equal(q.X, t.X);
                Assert.Equal(q.Width, t.Width);
                Assert.InRange(t.Y - q.Y - q.Height, 4, 6);
            }
            if (batch is 108 or 118 or 122)
            {
                Assert.NotEqual(AdaptiveFit.Exact, fit);
                var a = plan[Array.FindIndex(items, i => i.Id == "newA")];
                var b = plan[Array.FindIndex(items, i => i.Id == "newB")];
                var c = plan[Array.FindIndex(items, i => i.Id == "newC")];
                Assert.Equal(a.X, b.X);
                Assert.Equal(b.X, c.X);
                Assert.Equal(5, b.Y - a.Y - a.Height);
                Assert.Equal(5, c.Y - b.Y - b.Height);
            }
            frames++;
            rectangles += items.Length;
        }
        output.WriteLine($"old intersections in {badOld}/{frames}; new=0");
        Assert.Equal(22, badOld);
        Assert.Equal(40, frames);
        Assert.Equal(267, rectangles);
    }

    [Theory]
    [InlineData(1, 0)]
    [InlineData(1.25, -1575)]
    [InlineData(1.5, 1920)]
    [InlineData(2, -2520)]
    public void OrganizationBatchKeepsAllExistingWindowsAndAdaptsHeight(double scale, int left)
    {
        int P(int v) => (int)Math.Round(scale * v);
        RectInt32 Box(int x, int y, int w, int h) => new(left + P(x), P(y), P(w), P(h));
        var area = Box(0, 0, 1260, 796);
        List<Obstacle> obs = [new(Box(972,16,280,113)),new(Box(972,283,280,504)),
            new(Box(695,15,280,52)),new(Box(695,73,272,130)),new(Box(972,134,280,144)),new(Box(695,208,272,579)),
            new(Box(679,19,272,304),true)];
        var original = obs.ToArray();
        var plan = new DesktopOrganizationPlan
        {
            Targets = Enumerable.Range(0, 3).Select(i =>
            new DesktopOrganizationTargetPlan { CreatesWidget = true, TargetWidgetId = i.ToString() }).ToList()
        };
        Assert.True(DesktopOrganizationPlacementPlanner.TryAssignPhysicalBounds(plan, area, obs,
            280 * scale, 400 * scale, 16 * scale, 5 * scale, P(32)));
        Assert.Equal(original, obs);
        var placed = new List<RectInt32>();
        foreach (var target in plan.Targets)
        {
            Assert.NotNull(target.PlannedBounds);
            var a = target.PlannedBounds.Value;
            var rect = new RectInt32((int)a.X, (int)a.Y, (int)a.Width, (int)a.Height);
            Assert.True(rect.X >= left && rect.X + rect.Width <= left + area.Width && rect.Y >= 0 &&
                rect.Y + rect.Height <= area.Height);
            Assert.DoesNotContain(obs, o => !o.ExpandedPreview && WorkspaceLayout.Intersects(rect, o.Bounds));
            Assert.DoesNotContain(placed, r => WorkspaceLayout.Intersects(rect, r));
            placed.Add(rect);
        }
        Assert.Contains(placed, r => r.Height < P(400));
        if (scale == 1)
        {
            Assert.Equal(new RectInt32(125, 420, 280, 376), placed[2]);
        }
        output.WriteLine($"scale={scale} " + string.Join(" ", placed.Select(r => $"{r.X},{r.Y},{r.Width},{r.Height}")));
    }

    [Fact]
    public void OffscreenDragStoresWhatFitsAndRoundTripsThroughTheRealAnchorCodec()
    {
        var area = new RectInt32(0, 0, 1580, 811);
        var scene = new WorkspaceLayout(area, [new(new(726, 16, 280, 400)), new(new(726, 421, 280, 174))], 5, 32);
        Assert.True(scene.TryCommit(new(726, 600, 280, 400), false, 140, 96, out var actual));
        Assert.Equal(new RectInt32(726, 600, 280, 211), actual);
        var config = new WidgetConfig { BoundsCoordinateVersion = WidgetConfig.CurrentBoundsCoordinateVersion };
        WidgetPositioningService.CaptureOnDisplay(config, actual, new WidgetScreenInfo(1, "panel", "display", area, area, true, 1));
        Assert.Equal(actual, WidgetPositioningService.ResolveOnWorkArea(config, area, 1, out _));
        Assert.True(scene.TryCommit(new(726, 600, 280, 400), true, 140, 96, out var locked));
        Assert.Equal(400, locked.Height);
        Assert.NotEqual(726, locked.X);
    }

    [Fact]
    public void WholeMovePreservesOverlapsAndStopsOnlyAtScreenBoundary()
    {
        var area = new RectInt32(-1200, -90, 1200, 860);
        RectInt32[] original = [new(-1100, 0, 200, 100), new(-895, 0, 200, 100)];
        Assert.Equal(new PointInt32(315, 0), WorkspaceLayout.SettleFormation(area, original, new(315, 0)));
        Assert.Equal(new PointInt32(695, 0), WorkspaceLayout.SettleFormation(area, original, new(800, 0)));
        original[1] = new(-1040, 5, 200, 100);
        Assert.Equal(new PointInt32(50, 50), WorkspaceLayout.SettleFormation(area, original, new(50, 50)));
    }

    [Fact]
    public void GesturesAllowExactCoincidenceButCreationRequiresFreeSpace()
    {
        var area = new RectInt32(-1200, -90, 1200, 860);
        var position = new RectInt32(-1040, 5, 200, 100);
        Assert.True(WorkspaceLayout.TryPlaceGesture(area, position, false, 140, 96, out var actual));
        Assert.Equal(position, actual);
        var local = new RectInt32(160, 95, 200, 100);
        Assert.True(WorkspaceLayout.InBounds([local, local], 1200, 860));
        Assert.False(WorkspaceLayout.Valid([local, local], 1200, 860));
        Assert.True(new WorkspaceLayout(area, [new(position)], 5, 32).TryCreate(1, position, out var next));
        Assert.False(WorkspaceLayout.Intersects(position, next[0]));
        Assert.True(WorkspaceLayout.TryPlaceGesture(area, new(-500,600,300,300),false,140,96,out var clipped));
        Assert.Equal(new RectInt32(-500,600,300,170), clipped);
        Assert.False(WorkspaceLayout.TryPlaceGesture(default, position, false, 140, 96, out _));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(7)]
    public void FullDesktopRetainsUsableNewWindows(int count)
    {
        var area = new RectInt32(-900, -100, 900, 620);
        var scene = new WorkspaceLayout(area, [new(area)], 5, 32);
        Assert.True(scene.TryCreate(count, new(-316,-84,300,400), out var placed));
        Assert.Equal(count, placed.Distinct().Count());
        Assert.All(placed, r =>
        {
            Assert.True(r.Width >= 150 && r.Height >= 200);
            Assert.True(WorkspaceLayout.Inside(new(r.X + 900, r.Y + 100, r.Width, r.Height),900,620));
        });
    }

    [Fact]
    public void OverlapIsPreferredToAThinUnusableStrip()
    {
        var area = new RectInt32(0,0,1000,800);
        var scene = new WorkspaceLayout(area, [new(new(0,0,1000,690))], 5,32);
        Assert.True(scene.TryCreate(1, new(700,0,300,400), out var placed));
        Assert.Equal(400,placed[0].Height);
        Assert.Equal(300,placed[0].Width);
    }
}
