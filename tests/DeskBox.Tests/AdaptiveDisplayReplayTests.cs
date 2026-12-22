using System.Runtime.InteropServices;
using DeskBox.Models;
using DeskBox.Platform;
using DeskBox.Services;
using DeskBox.Services.Display;
using Windows.Graphics;
using Xunit.Abstractions;

namespace DeskBox.Tests;

public sealed class AdaptiveDisplayReplayTests(ITestOutputHelper output)
{
    // Frozen input geometry from the independent 432-case prototype.
    private static IEnumerable<(int L, int T, int R, int B, int Kind)[]> Scenes(int g)
    {
        yield return [(g, g, 430, 520, 0),
            (g, 520 + g, 430, 1032 - g, 0),
            (430 + g, g, 1400, 1032 - g, 0),
            (1400 + g, g, 1920 - g, 380, 2),
            (1400 + g, 380 + g, 1920 - g, 1032 - g, 0)];
        yield return [(g, g, 611, 398, 0),
            (611 + g, g, 1260, 398, 0),
            (1260 + g, g, 1920 - g, 398, 2),
            (g, 398 + g, 962, 1032 - g, 0),
            (994, 398 + g, 1920 - g, 1032 - g, 0)];
        yield return [(g, g, 335 + g, 260 + g, 1),
            (335 + 2 * g, g, 1330, 540, 0),
            (1330 + g, g, 1920 - g, 540, 0),
            (g, 260 + 2 * g, 335 + g, 1032 - g, 0),
            (335 + 2 * g, 540 + g, 1330, 1032 - g, 0),
            (1330 + g, 540 + g, 1920 - g, 1032 - g, 0)];
        yield return [(24, 28, 420, 510, 0),
            (24, 510 + g, 420, 1004, 0),
            (1504, 28, 1896, 350, 2),
            (1504, 350 + g, 1896, 1004, 0)];
        yield return [(g, g, 740, 400, 0),
            (740 + g, g, 1320, 680, 0),
            (1339, g, 1920 - g, 301, 0),
            (1339, 301 + g, 1920 - g, 680, 0),
            (g, 400 + g, 740, 1032 - g, 0),
            (740 + g, 680 + g, 1920 - g, 1032 - g, 0)];
        yield return [(g, g, 480, 344, 0),
            (g, 344 + g, 480, 688, 0),
            (g, 688 + g, 480, 1032 - g, 0),
            (480 + g, g, 960, 344, 0),
            (480 + g, 344 + g, 960, 688, 0),
            (480 + g, 688 + g, 960, 1032 - g, 0),
            (960 + g, g, 1440, 344, 0),
            (960 + g, 344 + g, 1440, 688, 0),
            (960 + g, 688 + g, 1440, 1032 - g, 0),
            (1440 + g, g, 1920 - g, 344, 0),
            (1440 + g, 344 + g, 1920 - g, 688, 0),
            (1440 + g, 688 + g, 1920 - g, 1032 - g, 0)];
        yield return [(60, 32, 510, 260, 2),
            (60, 260 + g, 510, 901, 0),
            (650, 150, 1160, 800, 0),
            (1160 + g, 150, 1490, 800, 0),
            (1490 + g, 32, 1896, 500, 0),
            (1490 + g, 500 + g, 1896, 1008, 0)];
        yield return [(g, g, 390, 630, 0),
            (390 + g, g, 950, 630, 0),
            (g, 648, 950, 1032 - g, 0),
            (950 + g, g, 1920 - g, 360, 0),
            (950 + g, 360 + g, 1420, 1032 - g, 0),
            (1420 + g, 360 + g, 1920 - g, 1032 - g, 0)];
        yield return [(g, g, 392 + g, 290 + g, 1),
            (392 + 2 * g, g, 1460, 690, 0),
            (1460 + g, g, 1920 - g, 690, 0),
            (g, 290 + 2 * g, 392 + g, 1032 - g, 0),
            (392 + 2 * g, 690 + g, 1920 - g, 1032 - g, 0)];
    }

    private static readonly (int Width, int Height, double Scale)[] Modes =
    [
        (1920,1080,1), (1366,768,1), (1280,720,1), (1024,768,1), (1600,900,1.25),
        (1920,1080,1.25), (2560,1440,1.25), (3440,1440,1), (3840,2160,1.5),
        (1080,1920,1), (900,1600,1.25), (3840,2160,2)
    ];

    private static WidgetDisplayTopologySnapshot Screen(int w, int h, double s) =>
        WidgetTopologyLayoutService.CreateSnapshotForTest(new WidgetTopologyMonitorProfile
        {
            MonitorWidth = w,
            MonitorHeight = h,
            WorkAreaWidth = w,
            WorkAreaHeight = h - (int)Math.Round(48 * s),
            DpiScale = s,
            StableId = "fixed-panel",
            DeviceName = "test",
            IsPrimary = true
        });

    [Theory]
    [InlineData("FixedSize")]
    [InlineData("ElasticScale")]
    public void ReplayThroughRealActivation(string mode)
    {
        int count = 0, exact = 0;
        foreach (var (initial, current) in new[] { (5, 5), (12, 12), (5, 16), (16, 0) })
            foreach (var rows in Scenes(initial))
            {
                var settings = new AppSettings { AdaptiveDisplayLayout = true, WidgetDisplayScalingMode = mode, WidgetSnapSpacing = initial };
                foreach (var (l, t, r, b, kind) in rows)
                {
                    settings.Widgets.Add(new WidgetConfig
                    {
                        Id = "widget-" + settings.Widgets.Count,
                        WidgetKind = kind == 2 ? WidgetKind.Weather : WidgetKind.File,
                        PositionAnchor = WidgetPositionAnchors.LeftTop,
                        IsSizeLocked = kind == 1,
                        PositionMarginX = l,
                        PositionMarginY = t,
                        Width = r - l,
                        Height = b - t,
                        X = l,
                        Y = t,
                        PositionMonitorStableId = "fixed-panel",
                        PositionMonitorDeviceName = "test",
                        BoundsCoordinateVersion = WidgetConfig.CurrentBoundsCoordinateVersion
                    });
                }
                var home = Screen(1920, 1080, 1);
                var service = new WidgetTopologyLayoutService();
                service.Activate(settings, home);
                foreach (var entry in settings.WidgetTopologyLayouts[home.Key].Surfaces.Values)
                    entry.Reference!.SnappedEdges = 15;
                settings.WidgetSnapSpacing = current;
                foreach (var (width, height, dpi) in Modes)
                {
                    int h = height - (int)Math.Round(48 * dpi);
                    var target = Screen(width, height, dpi);
                    service.Activate(settings, target);
                    service.Recalibrate(settings, target);
                    var placed = new List<RectInt32>();
                    bool ok = true;
                    bool RightGap(int physical, int gap) => Math.Abs(physical - Math.Round((gap == initial ? current : gap) * dpi)) <= 1;
                    foreach (var w in settings.Widgets)
                    {
                        var rect = WidgetPositioningService.ResolveOnWorkArea(w, new RectInt32(0, 0, width, h), dpi, out _);
                        Assert.InRange(rect.X, 0, width - rect.Width);
                        Assert.InRange(rect.Y, 0, h - rect.Height);
                        var box = rows[placed.Count];
                        if (w.IsSizeLocked)
                        {
                            Assert.Equal((int)Math.Round((box.R - box.L) * dpi, MidpointRounding.AwayFromZero), rect.Width);
                            Assert.Equal((int)Math.Round((box.B - box.T) * dpi, MidpointRounding.AwayFromZero), rect.Height);
                            Assert.Equal(box.R - box.L, w.Width, 6);
                            Assert.Equal(box.B - box.T, w.Height, 6);
                        }
                        for (int i = 0; i < placed.Count; i++)
                        {
                            var a = placed[i]; var prev = rows[i];
                            Assert.False(AdaptiveDisplayPlan.Intersects(a, rect),
                                $"mode={mode} target={width}x{height}/{dpi} gap={initial}->{current} boxes {i},{placed.Count}");
                            if (Math.Min(prev.B, box.B) > Math.Max(prev.T, box.T) && box.L - prev.R is >= 0 and <= 64)
                                ok &= RightGap(rect.X - a.X - a.Width, box.L - prev.R);
                            if (Math.Min(prev.R, box.R) > Math.Max(prev.L, box.L) && box.T - prev.B is >= 0 and <= 64)
                                ok &= RightGap(rect.Y - a.Y - a.Height, box.T - prev.B);
                        }
                        placed.Add(rect);
                    }
                    if (ok) exact++;
                    count++;
                }
                settings.WidgetSnapSpacing = initial;
                service.Activate(settings, home);
                service.Recalibrate(settings, home);
                for (int i = 0; i < rows.Length; i++)
                {
                    var w = settings.Widgets[i];
                    Assert.Equal(rows[i].L, w.X, 5); Assert.Equal(rows[i].T, w.Y, 5);
                    Assert.Equal(rows[i].R - rows[i].L, w.Width, 5);
                    Assert.Equal(rows[i].B - rows[i].T, w.Height, 5);
                }
            }
        Assert.Equal(432, count);
        output.WriteLine($"{mode}: {count} safe, {exact} preserved measured adjacent gaps.");
        Assert.True(exact >= 400, $"{exact}/{count} preserve gaps");
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowExW(int exStyle, string className, string title, int style,
        int x, int y, int width, int height, nint parent, nint menu, nint instance, nint param);

    [Fact]
    public void HiddenWindows_RespectPlannedPhysicalEdges()
    {
        if (!OperatingSystem.IsWindows()) return;
        var handles = new List<nint>();
        try
        {
            for (int i = 0; i < 3; i++)
            {
                nint hwnd = CreateWindowExW(0x08000080, "STATIC", "DeskBox layout test", unchecked((int)0x80000000),
                    0, 0, 20, 20, 0, 0, 0, 0);
                Assert.NotEqual(0, hwnd);
                handles.Add(hwnd);
            }
            foreach (var (width, height, scale) in Modes)
            {
                int locked = (int)Math.Round(335 * scale);
                var inputs = Enumerable.Range(0, 3).Select(i => new AdaptiveItem(i.ToString(),
                    new ElasticRect(5 + i * 340, 5, 340 + i * 340, 265), 1920, 1032,
                    new RectInt32(5 + i * width / 4, 5, i == 0 ? locked : width / 4, 260), i == 0, false, false, false, 5, 15, 140, 96)).ToArray();
                AdaptiveDisplayPlan.Compute(inputs, width, height, scale, 5, true, out var boxes);
                for (int i = 0; i < boxes.Length; i++)
                {
                    RectInt32 b = boxes[i];
                    Assert.True(Win32Helper.SetWindowPos(handles[i], 0, b.X, b.Y, b.Width, b.Height,
                        Win32Helper.SWP_NOACTIVATE | Win32Helper.SWP_NOZORDER));
                    Assert.True(Win32Helper.GetWindowRect(handles[i], out var actual));
                    Assert.Equal((b.X, b.Y, b.Width, b.Height),
                        (actual.Left, actual.Top, actual.Right - actual.Left, actual.Bottom - actual.Top));
                }
            }
        }
        finally { foreach (nint hwnd in handles) Win32Helper.DestroyWindow(hwnd); }
    }
}
