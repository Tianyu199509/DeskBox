using System.Globalization;
using DeskBox.Models;
using DeskBox.Platform;
using Windows.Graphics;

namespace DeskBox.Services;

// QA trace for resolution transitions. Only structured geometry and known enums
// go to the bounded rolling application log. Never write a title, content, path,
// monitor identity, HWND, persisted key or raw widget id.
internal static class DisplayLayoutTrace
{
    internal const string Tag = "[LayoutTrace]";
    internal const int WindowLimit = 64;
    private static readonly string Session = Guid.NewGuid().ToString("N")[..8];
    private static int _batch;
    private static int _rows;

    internal static string Id(string? value) => string.IsNullOrEmpty(value)
        ? "-" : value.GetHashCode(StringComparison.Ordinal).ToString("X8", CultureInfo.InvariantCulture);

    internal static string Rect(RectInt32 r) => FormattableString.Invariant($"{r.X},{r.Y},{r.Width},{r.Height}");
    private static string Anchor(string? value) => value switch
    {
        WidgetPositionAnchors.LeftTop => "LT", WidgetPositionAnchors.RightTop => "RT",
        WidgetPositionAnchors.LeftBottom => "LB", WidgetPositionAnchors.RightBottom => "RB", _ => "-"
    };

    internal static void Write(FormattableString row)
    {
        int n = Interlocked.Increment(ref _rows);
        if (n > 512) return;
        try
        {
            string payload = n == 512 ? "stage=truncated" : row.ToString(CultureInfo.InvariantCulture);
            App.Log($"{Tag} v=1 session={Session} batch={Volatile.Read(ref _batch)} {payload}");
        }
        catch (Exception) { /* Diagnostic failures must not prevent restoration. */ }
    }

    internal static void Begin(string operation, AppSettings settings, long generation = 0)
    {
        Interlocked.Increment(ref _batch);
        Interlocked.Exchange(ref _rows, 0);
        var options = settings.WidgetLayout;
        var shell = settings.WidgetShell;
        bool elastic = options.WidgetDisplayScalingMode == SettingsService.WidgetDisplayScalingElasticScale;
        bool bar = shell.WidgetCapsuleArrangementMode == SettingsService.WidgetCapsuleArrangementBar;
        Write($"stage={operation} gen={generation} adaptive={options.AdaptiveDisplayLayout} elastic={elastic} snap={shell.ResizeSnapEnabled} spacing={shell.WidgetSnapSpacing} bar={bar} previousTopology={Id(options.ActiveWidgetTopologyKey)}");
    }

    internal static void Monitors(WidgetDisplayTopologySnapshot snapshot)
    {
        foreach (var m in snapshot.Monitors.Take(16))
            Write($"stage=screen topology={Id(snapshot.Key)} stable={snapshot.CanPersist} screen={Id(m.StableId)} primary={m.IsPrimary} dpiScale={m.DpiScale:0.####} monitor={m.MonitorX},{m.MonitorY},{m.MonitorWidth},{m.MonitorHeight} work={m.WorkAreaX},{m.WorkAreaY},{m.WorkAreaWidth},{m.WorkAreaHeight}");
    }

    private static string Reference(WidgetSurfaceLayoutReference? r) => r is null ? "-" :
        FormattableString.Invariant($"{r.FrameWidth:0.##}x{r.FrameHeight:0.##}:{Anchor(r.PositionAnchor)},{r.PositionMarginX:0.##},{r.PositionMarginY:0.##},{r.Width:0.##},{r.Height:0.##}:compact={Anchor(r.CompactPositionAnchor)},{r.CompactPositionMarginX:0.##},{r.CompactPositionMarginY:0.##}:gap={r.InitialSnapSpacing:0.##}:edges={r.SnappedEdges}");

    internal static string Describe(string stage, string id, WidgetConfig config, WidgetGroupConfig? group,
        WidgetSurfaceLayoutProfile entry, WidgetSurfaceLayoutReference? tuning, string source, bool borrowed)
    {
        var c = entry.CompactPlacement;
        return FormattableString.Invariant($"stage={stage} unit={Id(id)} widget={Id(config.Id)} kind={config.WidgetKind} group={group is not null} disabled={config.IsDisabled} collapsed={group?.IsCollapsed ?? config.IsCollapsed} lockSize={group?.IsSizeLocked ?? config.IsSizeLocked} lockPosition={group?.IsPositionLocked ?? config.IsPositionLocked} screen={Id(entry.PositionMonitorStableId)} binding={group?.ScreenBindingMode ?? config.ScreenBindingMode} borrowed={borrowed} authored={entry.IsAuthoritative} source={source} records={entry.FrameReferences?.Count ?? 0} refDip={Reference(entry.Reference)} tuneDip={Reference(tuning)} originPx={entry.X:0.##},{entry.Y:0.##} sizeDip={entry.Width:0.##},{entry.Height:0.##} marginsDip={Anchor(entry.PositionAnchor)},{entry.PositionMarginX:0.##},{entry.PositionMarginY:0.##} compactDip={Anchor(c?.PositionAnchor)},{c?.PositionMarginX:0.##},{c?.PositionMarginY:0.##},{entry.CompactWidth:0.##}");
    }

    internal static void Windows(string phase, IReadOnlyList<IDesktopWidgetWindow> windows, long generation)
    {
        try
        {
            var placed = new List<(string Unit, RectInt32 Bounds)>();
            foreach (var window in windows.Take(WindowLimit))
            {
                var identity = window.Identity;
                string unit = Id(identity.SurfaceId);
                if (!Win32Helper.GetWindowRect(window.WindowHandle, out var native))
                {
                    Write($"stage={phase} gen={generation} unit={unit} unreadable=true");
                    continue;
                }
                var r = new RectInt32(native.Left, native.Top, native.Right - native.Left, native.Bottom - native.Top);
                var resting = window.RestingAnimationBounds;
                Write($"stage={phase} gen={generation} unit={unit} widget={Id(identity.WidgetId)} kind={identity.WidgetKind} group={identity.IsGroupSurface} visible={window.Visible} compact={window.IsCompactArrangementActive} busy={window.IsBoundsTransitionActive} hwndPx={Rect(r)} restPx={resting.X:0.##},{resting.Y:0.##},{resting.Width:0.##},{resting.Height:0.##}");
                if (!window.Visible) continue;
                foreach (var other in placed)
                {
                    if (Overlap(r, other.Bounds) is { } intersection)
                        Write($"stage=intersection phase={phase} unit={unit} other={other.Unit} hwndOverlapPx={Rect(intersection)}");
                }
                placed.Add((unit, r));
            }
            if (windows.Count > WindowLimit) Write($"stage=windowLimit total={windows.Count}");
        }
        catch (Exception) { Write($"stage=readbackFailed phase={phase}"); }
    }

    internal static RectInt32? Overlap(RectInt32 a, RectInt32 b)
    {
        int x = Math.Max(a.X, b.X), y = Math.Max(a.Y, b.Y);
        int w = Math.Min(a.X + a.Width, b.X + b.Width) - x;
        int h = Math.Min(a.Y + a.Height, b.Y + b.Height) - y;
        return w > 0 && h > 0 ? new RectInt32(x, y, w, h) : null;
    }
}

internal sealed partial class WidgetTopologyLayoutService
{
    private static void TraceEntry(string stage, string id, WidgetConfig config, WidgetGroupConfig? group,
        WidgetSurfaceLayoutProfile entry, IReadOnlyList<WidgetTopologyMonitorProfile> monitors, bool borrowed)
    {
        try
        {
            var monitor = ResolveRealizationMonitor(entry, monitors);
            var tuned = monitor is null ? null : FrameTuningFor(entry, monitor);
            string source = "reference";
            if (monitor is null) source = "unresolved";
            else if (tuned is not null && entry.FrameReferences is { } map)
            {
                var (w, h) = EffectiveWorkArea(monitor);
                source = ReferenceEquals(map.GetValueOrDefault(AdaptiveMode(monitor)), tuned) ? "exact" :
                    ReferenceEquals(map.GetValueOrDefault(Display.WidgetFrameReferences.FrameKey(w, h)), tuned)
                        ? "legacy" : "same-mode";
            }
            else if (entry.Reference is null) source = "derived";
            string row = DisplayLayoutTrace.Describe(stage, id, config, group, entry, tuned, source, borrowed);
            DisplayLayoutTrace.Write($"{row}");
        }
        catch (Exception) { DisplayLayoutTrace.Write($"stage=entryUnavailable unit={DisplayLayoutTrace.Id(id)}"); }
    }
}
