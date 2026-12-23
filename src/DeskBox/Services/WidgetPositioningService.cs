using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Platform;
using Microsoft.UI.Windowing;
using Windows.Graphics;

namespace DeskBox.Services;

public static class WidgetPositionAnchors
{
    public const string LeftTop = "LeftTop";
    public const string RightTop = "RightTop";
    public const string LeftBottom = "LeftBottom";
    public const string RightBottom = "RightBottom";
}

public static class WidgetPositioningService
{
    private const int MinimumVisibleExtent = 48;
    private const int FallbackOffset = 32;

    internal readonly record struct AvailableMonitorWorkArea(
        RectInt32 WorkArea,
        string? DeviceName,
        string? StableId,
        bool IsPrimary,
        RectInt32 MonitorRect,
        double DpiScale);

    public static RectInt32 ResolveBounds(WidgetConfig config, RectInt32 workArea)
    {
        return ResolveBounds(config, workArea, []);
    }

    public static RectInt32 ResolveBounds(
        WidgetConfig config,
        RectInt32 fallbackWorkArea,
        IReadOnlyList<RectInt32> availableWorkAreas)
    {
        return ResolveBoundsCore(
            config,
            fallbackWorkArea,
            MapToAvailableMonitorWorkAreas(availableWorkAreas));
    }

    private static IReadOnlyList<AvailableMonitorWorkArea> MapToAvailableMonitorWorkAreas(
        IReadOnlyList<RectInt32> availableWorkAreas)
    {
        if (availableWorkAreas.Count == 0)
        {
            return [];
        }

        IReadOnlyList<AvailableMonitorWorkArea> liveAreas = GetAvailableMonitorWorkAreas();
        var mapped = new List<AvailableMonitorWorkArea>(availableWorkAreas.Count);
        foreach (RectInt32 workArea in availableWorkAreas)
        {
            mapped.Add(
                FindMonitorForWorkArea(workArea, liveAreas) ??
                new AvailableMonitorWorkArea(workArea, null, null, false, workArea, 1.0));
        }

        return mapped;
    }

    internal static RectInt32 ResolveBoundsForTest(
        WidgetConfig config,
        RectInt32 fallbackWorkArea,
        IReadOnlyList<(RectInt32 WorkArea, string? DeviceName)> availableWorkAreas,
        Func<RectInt32, double> dpiScaleProvider)
    {
        return ResolveBoundsCore(
            config,
            fallbackWorkArea,
            availableWorkAreas
                .Select(area => new AvailableMonitorWorkArea(area.WorkArea, area.DeviceName, null, false, area.WorkArea, 1.0))
                .ToList(),
            dpiScaleProvider);
    }

    internal static RectInt32 ResolveBoundsForTestWithPrimary(
        WidgetConfig config,
        RectInt32 fallbackWorkArea,
        IReadOnlyList<(RectInt32 WorkArea, string? DeviceName, bool IsPrimary)> availableWorkAreas,
        Func<RectInt32, double> dpiScaleProvider)
    {
        return ResolveBoundsCore(
            config,
            fallbackWorkArea,
            availableWorkAreas
                .Select(area => new AvailableMonitorWorkArea(area.WorkArea, area.DeviceName, null, area.IsPrimary, area.WorkArea, 1.0))
                .ToList(),
            dpiScaleProvider);
    }

    internal static RectInt32 ResolveBoundsForTestWithScreens(
        WidgetConfig config,
        RectInt32 fallbackWorkArea,
        IReadOnlyList<(RectInt32 WorkArea, string? DeviceName, string? StableId, bool IsPrimary)> availableWorkAreas,
        Func<RectInt32, double> dpiScaleProvider)
    {
        return ResolveBoundsCore(
            config,
            fallbackWorkArea,
            availableWorkAreas
                .Select(area => new AvailableMonitorWorkArea(area.WorkArea, area.DeviceName, area.StableId, area.IsPrimary, area.WorkArea, 1.0))
                .ToList(),
            dpiScaleProvider);
    }

    private static RectInt32 ResolveBoundsCore(
        WidgetConfig config,
        RectInt32 fallbackWorkArea,
        IReadOnlyList<AvailableMonitorWorkArea> availableWorkAreas,
        Func<RectInt32, double>? dpiScaleProvider = null)
        => ResolveBoundsCore(config, fallbackWorkArea, availableWorkAreas, out _, dpiScaleProvider);

    private static RectInt32 ResolveBoundsCore(
        WidgetConfig config,
        RectInt32 fallbackWorkArea,
        IReadOnlyList<AvailableMonitorWorkArea> availableWorkAreas,
        out bool fellBack,
        Func<RectInt32, double>? dpiScaleProvider = null)
    {
        var workArea = SelectWorkAreaCore(config, fallbackWorkArea, availableWorkAreas);
        double scale = GetDpiScale(workArea, dpiScaleProvider);
        return ResolveOnWorkArea(config, workArea, scale, out fellBack);
    }

    internal static RectInt32 ResolveOnWorkArea(
        WidgetConfig config, RectInt32 workArea, double scale, out bool fellBack)
    {
        int width = ResolvePhysicalWidth(config, scale);
        int height = ResolvePhysicalHeight(config, scale);
        int x = (int)Math.Round(config.X);
        int y = (int)Math.Round(config.Y);

        if (HasValidAnchor(config))
        {
            x = ResolveAnchoredX(config, workArea, width, scale);
            y = ResolveAnchoredY(config, workArea, height, scale);
        }

        return EnsureVisible(
            new RectInt32(x, y, width, height),
            workArea,
            out fellBack);
    }

    public static RectInt32 ResolveBoundsForCurrentTopology(WidgetConfig config) =>
        ResolveBoundsForCurrentTopology(config, out _);

    public static RectInt32 ResolveBoundsForCurrentTopology(
        WidgetConfig config,
        out bool fellBack)
    {
        int x = (int)Math.Round(double.IsFinite(config.X) ? config.X : 100);
        int y = (int)Math.Round(double.IsFinite(config.Y) ? config.Y : 100);
        int width = (int)Math.Round(double.IsFinite(config.Width) && config.Width > 0 ? config.Width : SettingsService.DefaultWidgetWidth);
        int height = (int)Math.Round(double.IsFinite(config.Height) && config.Height > 0 ? config.Height : SettingsService.DefaultWidgetHeight);
        var center = new PointInt32(
            x + Math.Max(1, width) / 2,
            y + Math.Max(1, height) / 2);
        IReadOnlyList<AvailableMonitorWorkArea> availableWorkAreas = GetAvailableMonitorWorkAreas();
        RectInt32? resolvedFallback = DisplayArea.GetFromPoint(
            center,
            DisplayAreaFallback.Nearest)?.WorkArea;
        if (resolvedFallback is null && availableWorkAreas.Count == 0)
        {
            fellBack = true;
            return new RectInt32(x, y, Math.Max(1, width), Math.Max(1, height));
        }

        var fallbackWorkArea = resolvedFallback ?? availableWorkAreas[0].WorkArea;
        return ResolveBoundsCore(
            config,
            fallbackWorkArea,
            availableWorkAreas,
            out fellBack);
    }

    // Creating an HWND restores existing intent. A projected left anchor
    // may now be closer to the right edge, or be temporarily sheltered on a
    // different display. Recapturing either as intent corrupts the outgoing
    // profile on the next topology activation.
    internal static bool InitializeWindowPlacement(
        WidgetConfig config,
        IReadOnlyList<AvailableMonitorWorkArea>? availableWorkAreas = null)
    {
        if (UsesLogicalBounds(config) && HasValidAnchor(config))
        {
            return false;
        }

        availableWorkAreas ??= GetAvailableMonitorWorkAreas();
        if (availableWorkAreas.Count == 0 ||
            availableWorkAreas.Any(area => MonitorHardwareIdentity.IsDisconnected(area.StableId)))
        {
            return false;
        }

        var workArea = SelectWorkAreaCore(config, availableWorkAreas[0].WorkArea, availableWorkAreas);
        double scale = FindMonitorForWorkArea(workArea, availableWorkAreas)?.DpiScale ?? 1;

        // Resolve both raw legacy pixels and unanchored logical bounds first.
        // A temporary offscreen fallback must never become the saved home.
        RectInt32 bounds = ResolveOnWorkArea(config, workArea, scale, out bool fellBack);
        if (fellBack)
        {
            return false;
        }

        if (UsesLogicalBounds(config))
        {
            config.X = bounds.X;
            config.Y = bounds.Y;
        }
        else
        {
            UpdateConfigFromPhysicalBoundsCore(config, bounds, workArea, _ => scale);
        }

        CaptureAnchorCore(config, bounds, workArea, _ => scale, availableWorkAreas);
        return true;
    }

    public static bool EnsureCurrentBoundsCoordinateVersionForCurrentTopology(
        WidgetConfig config,
        RectInt32 fallbackWorkArea)
    {
        return EnsureCurrentBoundsCoordinateVersionCore(
            config,
            fallbackWorkArea,
            GetAvailableMonitorWorkAreas());
    }

    internal static bool EnsureCurrentBoundsCoordinateVersionForTest(
        WidgetConfig config,
        RectInt32 fallbackWorkArea,
        IReadOnlyList<(RectInt32 WorkArea, string? DeviceName)> availableWorkAreas,
        Func<RectInt32, double> dpiScaleProvider)
    {
        return EnsureCurrentBoundsCoordinateVersionCore(
            config,
            fallbackWorkArea,
            availableWorkAreas
                .Select(area => new AvailableMonitorWorkArea(area.WorkArea, area.DeviceName, null, false, area.WorkArea, 1.0))
                .ToList(),
            dpiScaleProvider);
    }

    internal static bool EnsureCurrentBoundsCoordinateVersionForTestWithPrimary(
        WidgetConfig config,
        RectInt32 fallbackWorkArea,
        IReadOnlyList<(RectInt32 WorkArea, string? DeviceName, bool IsPrimary)> availableWorkAreas,
        Func<RectInt32, double> dpiScaleProvider)
    {
        return EnsureCurrentBoundsCoordinateVersionCore(
            config,
            fallbackWorkArea,
            availableWorkAreas
                .Select(area => new AvailableMonitorWorkArea(area.WorkArea, area.DeviceName, null, area.IsPrimary, area.WorkArea, 1.0))
                .ToList(),
            dpiScaleProvider);
    }

    private static bool EnsureCurrentBoundsCoordinateVersionCore(
        WidgetConfig config,
        RectInt32 fallbackWorkArea,
        IReadOnlyList<AvailableMonitorWorkArea> availableWorkAreas,
        Func<RectInt32, double>? dpiScaleProvider = null)
    {
        if (UsesLogicalBounds(config))
        {
            return false;
        }

        var workArea = SelectWorkAreaCore(
            config,
            fallbackWorkArea,
            availableWorkAreas);
        var legacyBounds = ResolveLegacyPhysicalBounds(config, workArea);
        double scale = GetDpiScale(workArea, dpiScaleProvider);

        config.BoundsCoordinateVersion = WidgetConfig.CurrentBoundsCoordinateVersion;
        config.X = legacyBounds.X;
        config.Y = legacyBounds.Y;
        config.Width = ToLogicalPixels(legacyBounds.Width, scale);
        config.Height = ToLogicalPixels(legacyBounds.Height, scale);
        CaptureAnchorCore(config, legacyBounds, workArea, dpiScaleProvider, availableWorkAreas);
        return true;
    }

    public static void CaptureAnchor(WidgetConfig config, RectInt32 bounds, RectInt32 workArea)
    {
        CaptureAnchorCore(config, bounds, workArea);
    }

    // Use one monitor/DPI snapshot for both projection and writeback. Looking
    // up the display again during a topology change can change the scale.
    internal static void CaptureOnDisplay(WidgetConfig config, RectInt32 bounds, WidgetScreenInfo screen)
    {
        double Scale(RectInt32 _) => screen.EffectiveDpiScale;
        UpdateConfigFromPhysicalBoundsCore(config, bounds, screen.WorkArea, Scale);
        CaptureAnchorCore(config, bounds, screen.WorkArea, Scale,
            [new AvailableMonitorWorkArea(screen.WorkArea, screen.DeviceName, screen.StableId,
                screen.IsPrimary, screen.Monitor, screen.EffectiveDpiScale)]);
    }

    public static void CaptureAnchorPreservingCurrentEdge(
        WidgetConfig config,
        RectInt32 bounds,
        RectInt32 workArea)
    {
        CaptureAnchorCore(config, bounds, workArea, preserveCurrentAnchor: true);
    }

    private static void CaptureAnchorCore(
        WidgetConfig config,
        RectInt32 bounds,
        RectInt32 workArea,
        Func<RectInt32, double>? dpiScaleProvider = null,
        IReadOnlyList<AvailableMonitorWorkArea>? availableWorkAreas = null,
        bool preserveCurrentAnchor = false)
    {
        double scale = UsesLogicalBounds(config) ? GetDpiScale(workArea, dpiScaleProvider) : 1.0;
        int leftMargin = bounds.X - workArea.X;
        int rightMargin = (workArea.X + workArea.Width) - (bounds.X + bounds.Width);
        int topMargin = bounds.Y - workArea.Y;
        int bottomMargin = (workArea.Y + workArea.Height) - (bounds.Y + bounds.Height);

        bool keepCurrentAnchor = preserveCurrentAnchor && HasValidAnchor(config);
        bool anchorRight = keepCurrentAnchor
            ? config.PositionAnchor is WidgetPositionAnchors.RightTop or WidgetPositionAnchors.RightBottom
            : rightMargin < leftMargin;
        bool anchorBottom = keepCurrentAnchor
            ? config.PositionAnchor is WidgetPositionAnchors.LeftBottom or WidgetPositionAnchors.RightBottom
            : bottomMargin < topMargin;

        config.PositionAnchor = (anchorRight, anchorBottom) switch
        {
            (true, true) => WidgetPositionAnchors.RightBottom,
            (true, false) => WidgetPositionAnchors.RightTop,
            (false, true) => WidgetPositionAnchors.LeftBottom,
            _ => WidgetPositionAnchors.LeftTop
        };
        config.PositionMarginX = ToLogicalPixels(Math.Max(0, anchorRight ? rightMargin : leftMargin), scale);
        config.PositionMarginY = ToLogicalPixels(Math.Max(0, anchorBottom ? bottomMargin : topMargin), scale);
        config.PositionMonitorKey = CreateMonitorKey(workArea);
        var monitor = FindMonitorForWorkArea(workArea, availableWorkAreas);
        config.PositionMonitorDeviceName = monitor?.DeviceName;
        config.PositionMonitorStableId = monitor?.StableId;
        config.PositionMonitorWasPrimary = monitor?.IsPrimary;
    }

    public static void UpdateConfigFromPhysicalBounds(WidgetConfig config, RectInt32 bounds, RectInt32 workArea)
    {
        UpdateConfigFromPhysicalBoundsCore(config, bounds, workArea);
    }

    internal static void UpdateConfigFromPhysicalBoundsForTest(
        WidgetConfig config,
        RectInt32 bounds,
        RectInt32 workArea,
        Func<RectInt32, double> dpiScaleProvider)
    {
        UpdateConfigFromPhysicalBoundsCore(config, bounds, workArea, dpiScaleProvider);
    }

    private static void UpdateConfigFromPhysicalBoundsCore(
        WidgetConfig config,
        RectInt32 bounds,
        RectInt32 workArea,
        Func<RectInt32, double>? dpiScaleProvider = null)
    {
        double scale = GetDpiScale(workArea, dpiScaleProvider);
        config.BoundsCoordinateVersion = WidgetConfig.CurrentBoundsCoordinateVersion;
        config.X = bounds.X;
        config.Y = bounds.Y;
        config.Width = ToLogicalPixels(bounds.Width, scale);
        config.Height = ToLogicalPixels(bounds.Height, scale);
    }

    public static RectInt32 EnsureVisible(RectInt32 bounds, RectInt32 workArea) =>
        EnsureVisible(bounds, workArea, out _);

    public static RectInt32 EnsureVisible(RectInt32 bounds, RectInt32 workArea, out bool fellBack)
    {
        // "Wildly offscreen" means the work-area overlap is a minority
        // sliver on an axis: less than MinimumVisibleExtent of the window is
        // visible, and that sliver is not the window's whole (legally
        // docked) body. The previous edge-coordinate form ("top edge inside
        // the last 48px band") misread any window shorter than 48px docked
        // to an edge as fully offscreen — a 41px-tall strip glued to the
        // bottom jumped to the fallback spot on every reveal's topology
        // re-resolve (2026-10-20). The intersection form keeps the original
        // intent: fully outside, or barely peeking in, still falls back; a
        // small window whose entire body legitimately sits inside the last
        // band does not.
        int overlapWidth =
            Math.Min(bounds.X + bounds.Width, workArea.X + workArea.Width) -
            Math.Max(bounds.X, workArea.X);
        int overlapHeight =
            Math.Min(bounds.Y + bounds.Height, workArea.Y + workArea.Height) -
            Math.Max(bounds.Y, workArea.Y);
        bool isWildlyOffscreen =
            overlapWidth < Math.Min(MinimumVisibleExtent, bounds.Width) ||
            overlapHeight < Math.Min(MinimumVisibleExtent, bounds.Height);

        if (isWildlyOffscreen)
        {
            fellBack = true;
            return new RectInt32(
                workArea.X + FallbackOffset,
                workArea.Y + FallbackOffset,
                bounds.Width,
                bounds.Height);
        }

        fellBack = false;
        int maxX = Math.Max(workArea.X, workArea.X + workArea.Width - bounds.Width);
        int maxY = Math.Max(workArea.Y, workArea.Y + workArea.Height - bounds.Height);
        return new RectInt32(
            Math.Clamp(bounds.X, workArea.X, maxX),
            Math.Clamp(bounds.Y, workArea.Y, maxY),
            bounds.Width,
            bounds.Height);
    }

    public static string CreateMonitorKey(RectInt32 workArea)
    {
        return FormattableString.Invariant($"{workArea.X}:{workArea.Y}:{workArea.Width}:{workArea.Height}");
    }

    public static IReadOnlyList<RectInt32> GetAvailableWorkAreas()
    {
        return GetAvailableMonitorWorkAreas()
            .Select(area => area.WorkArea)
            .ToList();
    }

    private static IReadOnlyList<AvailableMonitorWorkArea> GetAvailableMonitorWorkAreas()
    {
        return Win32Helper.GetMonitorWorkAreaInfos()
            .Select(area => new AvailableMonitorWorkArea(
                new RectInt32(
                    area.WorkArea.Left,
                    area.WorkArea.Top,
                    area.WorkArea.Right - area.WorkArea.Left,
                    area.WorkArea.Bottom - area.WorkArea.Top),
                string.IsNullOrWhiteSpace(area.DeviceName) ? null : area.DeviceName,
                string.IsNullOrWhiteSpace(area.StableId) ? null : area.StableId,
                area.IsPrimary,
                new RectInt32(
                    area.Monitor.Left,
                    area.Monitor.Top,
                    area.Monitor.Right - area.Monitor.Left,
                    area.Monitor.Bottom - area.Monitor.Top),
                double.IsFinite(area.DpiScale) && area.DpiScale > 0 ? area.DpiScale : 1.0))
            .ToList();
    }

    private static RectInt32 SelectWorkAreaCore(
        WidgetConfig config,
        RectInt32 fallbackWorkArea,
        IReadOnlyList<AvailableMonitorWorkArea> availableWorkAreas)
    {
        if (availableWorkAreas.Count == 0)
        {
            return fallbackWorkArea;
        }

        // Single resolution policy (spec 5.1): FollowPrimary → home display →
        // entry identity → heuristic → primary. The old runtime-only
        // "WasPrimary smart follow ranked above the stable id" layer is gone;
        // WasPrimary now only steers the heuristic when the entry's monitor
        // is offline.
        var screens = new List<WidgetScreenInfo>(availableWorkAreas.Count);
        for (int index = 0; index < availableWorkAreas.Count; index++)
        {
            AvailableMonitorWorkArea area = availableWorkAreas[index];
            screens.Add(new WidgetScreenInfo(
                index + 1,
                area.StableId ?? area.DeviceName ?? $"screen-{index + 1}",
                area.DeviceName ?? string.Empty,
                area.MonitorRect,
                area.WorkArea,
                area.IsPrimary,
                area.DpiScale));
        }

        ResolvedDisplayPlacement decision = DisplayPlacementResolver.Resolve(
            new DisplayPlacementIntent(config.ScreenBindingMode, config.BoundScreenId),
            new DisplayPlacementEntryReference(
                config.PositionMonitorStableId,
                config.PositionMonitorDeviceName,
                config.PositionMonitorKey,
                config.PositionMonitorWasPrimary),
            screens);
        return decision.Display.WorkArea;
    }

    /// <summary>
    /// Exposes the work-area key parser to <see cref="DisplayPlacementResolver"/>
    /// so the resolver stays free of key-format duplication.
    /// </summary>
    internal static bool TryParseMonitorKeyForResolver(string? key, out Windows.Graphics.RectInt32 area)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            area = default;
            return false;
        }

        return TryParseMonitorKey(key, out area);
    }

    private static AvailableMonitorWorkArea? FindMonitorForWorkArea(
        RectInt32 workArea,
        IReadOnlyList<AvailableMonitorWorkArea>? availableWorkAreas = null)
    {
        foreach (var area in availableWorkAreas ?? GetAvailableMonitorWorkAreas())
        {
            if (area.WorkArea.X == workArea.X &&
                area.WorkArea.Y == workArea.Y &&
                area.WorkArea.Width == workArea.Width &&
                area.WorkArea.Height == workArea.Height)
            {
                return area;
            }
        }

        return null;
    }

    private static bool HasValidAnchor(WidgetConfig config)
    {
        return config.PositionAnchor is
            WidgetPositionAnchors.LeftTop or
            WidgetPositionAnchors.RightTop or
            WidgetPositionAnchors.LeftBottom or
            WidgetPositionAnchors.RightBottom;
    }

    public static double GetDpiScale(RectInt32 workArea)
    {
        return GetDpiScale(workArea, null);
    }

    private static double GetDpiScale(RectInt32 workArea, Func<RectInt32, double>? dpiScaleProvider)
    {
        int x = workArea.X + Math.Max(0, workArea.Width / 2);
        int y = workArea.Y + Math.Max(0, workArea.Height / 2);
        double scale = dpiScaleProvider?.Invoke(workArea) ?? Win32Helper.GetDpiScaleForPoint(x, y);
        return double.IsFinite(scale) && scale > 0
            ? scale
            : 1.0;
    }

    public static SizeInt32 GetPhysicalMinimumSize(RectInt32 workArea)
    {
        double scale = GetDpiScale(workArea);
        return new SizeInt32(
            ToPhysicalPixels(SettingsService.MinWidgetWidth, scale),
            ToPhysicalPixels(SettingsService.MinWidgetHeight, scale));
    }

    public static SizeInt32 GetPhysicalMinimumSizeForBounds(RectInt32 bounds) =>
        GetPhysicalMinimumSizeForBounds(bounds, null, null);

    public static SizeInt32 GetPhysicalMinimumSize(
        RectInt32 workArea,
        double? minLogicalWidth,
        double? minLogicalHeight)
    {
        double scale = GetDpiScale(workArea);
        double effectiveMinW = minLogicalWidth is > 0 && double.IsFinite(minLogicalWidth.Value)
            ? Math.Max(SettingsService.MinWidgetWidth, minLogicalWidth.Value)
            : SettingsService.MinWidgetWidth;
        double effectiveMinH = minLogicalHeight is > 0 && double.IsFinite(minLogicalHeight.Value)
            ? Math.Max(SettingsService.MinWidgetHeight, minLogicalHeight.Value)
            : SettingsService.MinWidgetHeight;
        return new SizeInt32(
            ToPhysicalPixels(effectiveMinW, scale),
            ToPhysicalPixels(effectiveMinH, scale));
    }

    public static SizeInt32 GetPhysicalMinimumSizeForBounds(
        RectInt32 bounds,
        double? minLogicalWidth,
        double? minLogicalHeight)
    {
        var workArea = DisplayArea.GetFromRect(bounds, DisplayAreaFallback.Nearest).WorkArea;
        return GetPhysicalMinimumSize(workArea, minLogicalWidth, minLogicalHeight);
    }

    public static RectInt32 CalculateCrossDpiDragBounds(
        PointInt32 initialWindowPos,
        SizeInt32 initialWindowSize,
        PointInt32 initialPointerPt,
        double initialDpiScale,
        PointInt32 currentPointerPt,
        double targetDpiScale)
    {
        double srcScale = double.IsFinite(initialDpiScale) && initialDpiScale > 0 ? initialDpiScale : 1.0;
        double dstScale = double.IsFinite(targetDpiScale) && targetDpiScale > 0 ? targetDpiScale : srcScale;
        double scaleRatio = dstScale / srcScale;
        int initW = Math.Max(1, initialWindowSize.Width);
        int initH = Math.Max(1, initialWindowSize.Height);

        if (Math.Abs(scaleRatio - 1.0) < 0.001)
        {
            return new RectInt32(
                initialWindowPos.X + (currentPointerPt.X - initialPointerPt.X),
                initialWindowPos.Y + (currentPointerPt.Y - initialPointerPt.Y),
                initW,
                initH);
        }

        int scaledWidth = Math.Max(1, (int)Math.Round(initW * scaleRatio, MidpointRounding.AwayFromZero));
        int scaledHeight = Math.Max(1, (int)Math.Round(initH * scaleRatio, MidpointRounding.AwayFromZero));
        int grabOffsetX = initialPointerPt.X - initialWindowPos.X;
        int grabOffsetY = initialPointerPt.Y - initialWindowPos.Y;
        int scaledGrabX = (int)Math.Round(grabOffsetX * ((double)scaledWidth / initW), MidpointRounding.AwayFromZero);
        int scaledGrabY = (int)Math.Round(grabOffsetY * ((double)scaledHeight / initH), MidpointRounding.AwayFromZero);

        return new RectInt32(
            currentPointerPt.X - scaledGrabX,
            currentPointerPt.Y - scaledGrabY,
            scaledWidth,
            scaledHeight);
    }

    public static int ToPhysicalPixels(double logicalPixels, double scale)
    {
        double normalized = double.IsFinite(logicalPixels) ? logicalPixels : 0;
        double normalizedScale = double.IsFinite(scale) && scale > 0 ? scale : 1.0;
        return Math.Max(1, (int)Math.Round(normalized * normalizedScale, MidpointRounding.AwayFromZero));
    }

    public static double ToLogicalPixels(double physicalPixels, double scale)
    {
        double normalized = double.IsFinite(physicalPixels) ? physicalPixels : 0;
        double normalizedScale = double.IsFinite(scale) && scale > 0 ? scale : 1.0;
        return normalized / normalizedScale;
    }

    private static bool UsesLogicalBounds(WidgetConfig config)
    {
        return config.BoundsCoordinateVersion >= WidgetConfig.CurrentBoundsCoordinateVersion;
    }

    private static int ResolvePhysicalWidth(WidgetConfig config, double scale)
    {
        double width = double.IsFinite(config.Width)
            ? Math.Max(WidgetElasticLayout.AbsoluteMinWidgetSizeDips, config.Width)
            : SettingsService.DefaultWidgetWidth;
        return UsesLogicalBounds(config)
            ? ToPhysicalPixels(width, scale)
            : (int)Math.Round(width);
    }

    private static int ResolvePhysicalHeight(WidgetConfig config, double scale)
    {
        double height = double.IsFinite(config.Height)
            ? Math.Max(WidgetElasticLayout.AbsoluteMinWidgetSizeDips, config.Height)
            : SettingsService.DefaultWidgetHeight;
        return UsesLogicalBounds(config)
            ? ToPhysicalPixels(height, scale)
            : (int)Math.Round(height);
    }

    private static RectInt32 ResolveLegacyPhysicalBounds(WidgetConfig config, RectInt32 workArea)
    {
        int width = ResolvePhysicalWidth(config, 1.0);
        int height = ResolvePhysicalHeight(config, 1.0);
        int x = (int)Math.Round(config.X);
        int y = (int)Math.Round(config.Y);

        if (HasValidAnchor(config))
        {
            x = ResolveLegacyAnchoredX(config, workArea, width);
            y = ResolveLegacyAnchoredY(config, workArea, height);
        }

        return EnsureVisible(new RectInt32(x, y, width, height), workArea);
    }

    private static int ResolveAnchoredX(WidgetConfig config, RectInt32 workArea, int width, double scale)
    {
        int margin = UsesLogicalBounds(config)
            ? ToPhysicalMargin(config.PositionMarginX, scale)
            : NormalizeMargin(config.PositionMarginX);
        return config.PositionAnchor is WidgetPositionAnchors.RightTop or WidgetPositionAnchors.RightBottom
            ? workArea.X + workArea.Width - width - margin
            : workArea.X + margin;
    }

    private static int ResolveAnchoredY(WidgetConfig config, RectInt32 workArea, int height, double scale)
    {
        int margin = UsesLogicalBounds(config)
            ? ToPhysicalMargin(config.PositionMarginY, scale)
            : NormalizeMargin(config.PositionMarginY);
        return config.PositionAnchor is WidgetPositionAnchors.LeftBottom or WidgetPositionAnchors.RightBottom
            ? workArea.Y + workArea.Height - height - margin
            : workArea.Y + margin;
    }

    private static int ResolveLegacyAnchoredX(WidgetConfig config, RectInt32 workArea, int width)
    {
        int margin = NormalizeMargin(config.PositionMarginX);
        return config.PositionAnchor is WidgetPositionAnchors.RightTop or WidgetPositionAnchors.RightBottom
            ? workArea.X + workArea.Width - width - margin
            : workArea.X + margin;
    }

    private static int ResolveLegacyAnchoredY(WidgetConfig config, RectInt32 workArea, int height)
    {
        int margin = NormalizeMargin(config.PositionMarginY);
        return config.PositionAnchor is WidgetPositionAnchors.LeftBottom or WidgetPositionAnchors.RightBottom
            ? workArea.Y + workArea.Height - height - margin
            : workArea.Y + margin;
    }

    private static int NormalizeMargin(double value)
    {
        return double.IsFinite(value)
            ? (int)Math.Round(Math.Max(0, value))
            : 0;
    }

    internal static int ToPhysicalMargin(double logicalPixels, double scale)
    {
        double normalized = double.IsFinite(logicalPixels) ? Math.Max(0, logicalPixels) : 0;
        double normalizedScale = double.IsFinite(scale) && scale > 0 ? scale : 1.0;
        return Math.Max(0, (int)Math.Round(normalized * normalizedScale, MidpointRounding.AwayFromZero));
    }

    private static bool TryParseMonitorKey(string value, out RectInt32 workArea)
    {
        workArea = default;
        var parts = value.Split(':');
        if (parts.Length != 4 ||
            !TryParseMonitorCoordinate(parts[0], out int x) ||
            !TryParseMonitorCoordinate(parts[1], out int y) ||
            !TryParseMonitorCoordinate(parts[2], out int width) ||
            !TryParseMonitorCoordinate(parts[3], out int height))
        {
            return false;
        }

        workArea = new RectInt32(x, y, width, height);
        return width > 0 && height > 0;
    }

    private static bool TryParseMonitorCoordinate(string rawPart, out int value)
    {
        if (int.TryParse(
                rawPart,
                System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture,
                out value))
        {
            return true;
        }

        string cleaned = rawPart
            .Replace("\u061C", string.Empty, StringComparison.Ordinal)
            .Replace("\u200E", string.Empty, StringComparison.Ordinal)
            .Replace("\u200F", string.Empty, StringComparison.Ordinal)
            .Replace('\u2212', '-');
        return int.TryParse(
            cleaned,
            System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture,
            out value);
    }
}
