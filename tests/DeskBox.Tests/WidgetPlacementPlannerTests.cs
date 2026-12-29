using DeskBox.Services;
using DeskBox.Services.Display;
using Windows.Graphics;
using Obstacle = DeskBox.Services.WidgetPlacementPlanner.Obstacle;

namespace DeskBox.Tests;

public sealed class WidgetPlacementPlannerTests
{
    [Fact]
    public void RightSideOccupied_AlignsNewColumnThenFillsDownWithoutMovingPeers()
    {
        var area = new RectInt32(0, 0, 1920, 1032);
        var preferred = new RectInt32(1616, 72, 280, 400);
        List<Obstacle> occupied =
        [
            new(new(1349, 25, 557, 52)), new(new(1349, 82, 315, 322)),
            new(new(1669, 82, 237, 322)), new(new(1349, 409, 314, 308)),
            new(new(1668, 409, 238, 196)), new(new(1669, 610, 237, 413)),
            new(new(1349, 722, 315, 301)), new(new(1348, 23, 557, 690), true)
        ];
        foreach (var (x, y) in new[] { (1064, 25), (1064, 430), (779, 25) })
        {
            var placed = WidgetPlacementPlanner.Place(area, preferred, occupied, 5, 32);
            Assert.Equal(new RectInt32(x, y, 280, 400), placed);
            occupied.Add(new(placed));
        }
    }

    [Fact]
    public void ExactHole_RelaxesSpacingBeforeOverlapping()
    {
        var area = new RectInt32(-900, -20, 900, 600);
        Obstacle[] obstacles =
        [
            new(new(-900,-20,337,600)), new(new(-283,-20,283,600)),
            new(new(-563,-20,280,119)), new(new(-563,499,280,81))
        ];
        var result = WidgetPlacementPlanner.Place(area, new(-304,52,280,400), obstacles, 12, 32);
        Assert.Equal(new RectInt32(-563,99,280,400), result);
    }

    [Fact]
    public void FullScreen_MinimizesOverlapAndKeepsTitleExposed()
    {
        var area = new RectInt32(0, 0, 300, 500);
        var result = WidgetPlacementPlanner.Place(area, new(0, 72, 300, 200),
            [new(new(0, 100, 300, 300))], 5, 32);
        Assert.Equal(new RectInt32(0, 0, 300, 200), result);
        Assert.Equal(area, WidgetPlacementPlanner.Place(area, new(-600, -500, 900, 1000), [], 5, 32));
    }

    [Fact]
    public void CapsuleBodyIsReserved_ExpansionOnlyWhenSpaceAllows()
    {
        var area = new RectInt32(0,0,500,300);
        var preferred = new RectInt32(280, 0, 220, 220);
        Obstacle[] obstacles = [new(new(280,0,220,50)), new(new(280,0,220,300), true)];
        Assert.Equal(55, WidgetPlacementPlanner.Place(area, preferred, obstacles, 5, 32).X);
        var tight = WidgetPlacementPlanner.Place(new(250,0,250,300), preferred, obstacles, 5, 32);
        Assert.Equal(55, tight.Y);
    }

    [Fact]
    public void IrregularLayouts_FindEveryAvailableFitComparedWithPixelSearch()
    {
        var random = new Random(301);
        for (int trial = 0; trial < 180; trial++)
        {
            var area = new RectInt32(-28, 7, 28, 21);
            int gap = random.Next(4);
            var obstacles = Enumerable.Range(0, random.Next(1, 12))
                .Select(_ => new Obstacle(new(random.Next(-28,0), random.Next(7,28),
                    random.Next(2,14), random.Next(2,14)))).ToArray();
            int w = random.Next(3, 15), h = random.Next(2, 12);
            var result = WidgetPlacementPlanner.Place(area, new(-w-2, 10, w, h), obstacles, gap, 4);
            bool Fits(int x, int y, int g) => obstacles.All(o =>
                x + w + g <= o.Bounds.X || o.Bounds.X + o.Bounds.Width + g <= x ||
                y + h + g <= o.Bounds.Y || o.Bounds.Y + o.Bounds.Height + g <= y);
            Assert.InRange(result.X, -28, -w);
            Assert.InRange(result.Y, 7, 28-h);
            foreach (int g in new[] { gap, 0 })
                if (!Fits(result.X, result.Y, g))
                    Assert.DoesNotContain(Enumerable.Range(-28, 29-w), x =>
                        Enumerable.Range(7, 22-h).Any(y => Fits(x, y, g)));

            // A derived bar has a smaller, offset feasible area. Peers can
            // extend outside either side of this rectangle. The adaptive
            // solver may relax gutters, but must always find a real vacancy.
            bool found = AdaptiveDisplayPlan.TrySlot(new(-w - 2, 10, w, h),
                obstacles.Select(o => o.Bounds).ToList(), area, gap, out var bar);
            Assert.InRange(bar.X, -28, -w);
            Assert.InRange(bar.Y, 7, 28-h);
            Assert.Equal(found, Fits(bar.X, bar.Y, 0));
            if (!found)
                Assert.DoesNotContain(Enumerable.Range(-28, 29-w), x =>
                    Enumerable.Range(7, 22-h).Any(y => Fits(x, y, 0)));
        }
    }
}
