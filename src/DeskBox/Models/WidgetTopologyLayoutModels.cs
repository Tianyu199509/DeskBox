using System.Text.Json.Serialization;

namespace DeskBox.Models;

/// <summary>
/// A bounded, per-display-topology snapshot of every independent widget surface.
/// The active <see cref="WidgetConfig"/> remains the runtime source of truth; these
/// profiles let that source switch atomically when monitors are connected or removed.
/// </summary>
public sealed class WidgetTopologyLayoutProfile
{
    public const int CurrentVersion = 2;

    public int Version { get; set; } = CurrentVersion;

    public DateTimeOffset LastUsedAtUtc { get; set; } = DateTimeOffset.UtcNow;

    public List<WidgetTopologyMonitorProfile> Monitors { get; set; } = [];

    public Dictionary<string, WidgetSurfaceLayoutProfile> Surfaces { get; set; } = [];

    // Additive v2 data. Legacy per-surface references remain readable by previous builds.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<DisplayArrangement>? Arrangements { get; set; }

    // Relative heights are shared across modes on one display. Positions and
    // gaps continue to belong to their existing mode-specific records.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<ColumnHeightReference>? ColumnHeights { get; set; }
}

public sealed record ColumnHeightReference(string Screen, ColumnHeightMember[] Members);
public sealed record ColumnHeightMember(string Id, double Height, bool Capsule);

/// <summary>A single authored frame. Coordinates are local work-area DIPs.</summary>
public sealed record DisplayArrangement(string Screen, string Mode, double Width, double Height,
    double Spacing, Dictionary<string, ArrangedSurface> Members);

public sealed record ArrangedSurface(double X, double Y, double Width, double Height,
    bool Capsule, int SnapEdges);

/// <summary>Monitor geometry and scale captured with a topology profile.</summary>
public sealed class WidgetTopologyMonitorProfile
{
    /// <summary>
    /// Best-effort PnP/display-interface identity. DeviceName is retained as a
    /// fallback because virtual and remote displays may not expose a PnP id.
    /// </summary>
    public string StableId { get; set; } = string.Empty;

    /// <summary>Hash of EDID model and serial, when available, for re-enumerated displays.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? HardwareId { get; set; }

    public string DeviceName { get; set; } = string.Empty;

    public bool IsPrimary { get; set; }

    public int MonitorX { get; set; }

    public int MonitorY { get; set; }

    public int MonitorWidth { get; set; }

    public int MonitorHeight { get; set; }

    public int WorkAreaX { get; set; }

    public int WorkAreaY { get; set; }

    public int WorkAreaWidth { get; set; }

    public int WorkAreaHeight { get; set; }

    public double DpiScale { get; set; } = 1;
}

/// <summary>
/// Geometry for one independent desktop surface. Group members share the group
/// surface id so switching the active tab cannot create competing layouts.
/// </summary>
public sealed class WidgetSurfaceLayoutProfile
{
    public string? PositionMonitorStableId { get; set; }

    /// <summary>
    /// Monitor binding intent carried through profiles unchanged. Binding is
    /// topology-independent user intent, so profile switches reposition but
    /// never rebind the surface.
    /// </summary>
    [JsonConverter(typeof(WidgetScreenBindingModeJsonConverter))]
    public WidgetScreenBindingMode ScreenBindingMode { get; set; } = WidgetScreenBindingMode.Unbound;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BoundScreenId { get; set; }

    /// <summary>
    /// True when this entry records a placement the user made by hand (or the
    /// initial layout captured on first run). Seeded/projected entries stay
    /// false; captures never promote, they only preserve an existing flag.
    /// Seeding prefers the newest authoritative entry for a surface.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? IsAuthoritative { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? AuthoredAtUtc { get; set; }

    public double X { get; set; }

    public double Y { get; set; }

    public string? PositionAnchor { get; set; }

    public double PositionMarginX { get; set; }

    public double PositionMarginY { get; set; }

    public string? PositionMonitorKey { get; set; }

    public string? PositionMonitorDeviceName { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? PositionMonitorWasPrimary { get; set; }

    public int BoundsCoordinateVersion { get; set; } = WidgetConfig.CurrentBoundsCoordinateVersion;

    public double Width { get; set; } = 300;

    public double Height { get; set; } = 400;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WidgetCompactPlacement? CompactPlacement { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? CompactWidth { get; set; }

    /// <summary>
    /// Authored placement (spec D11). The fields above are its projection onto
    /// the display's current geometry through the elastic plan.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WidgetSurfaceLayoutReference? Reference { get; set; }

    /// <summary>
    /// Per-resolution hand-tuned placements, keyed by the effective work-area
    /// frame they were authored on (<c>"{W}x{H}"</c> in DIP). A user edit made
    /// while the display runs at a different resolution than
    /// <see cref="Reference"/> is recorded here instead of being inverted back
    /// into the authored reference, so tuning a widget for a temporary
    /// resolution never disturbs the layout of the original one; returning to
    /// a tuned resolution recalls that tuning exactly.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, WidgetSurfaceLayoutReference>? FrameReferences { get; set; }

    // Per surface, per topology. Null allows recovery from earlier versions.
    // Zero means the gesture was tracked but no vertical resize has been made.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? ManualHeightDips { get; set; }
}

/// <summary>Placement in DIP against the effective work area (frame) it was authored on.</summary>
public sealed class WidgetSurfaceLayoutReference
{
    public double FrameWidth { get; set; }

    public double FrameHeight { get; set; }

    public string? PositionAnchor { get; set; }

    public double PositionMarginX { get; set; }

    public double PositionMarginY { get; set; }

    public double Width { get; set; }

    public double Height { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CompactPositionAnchor { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? CompactPositionMarginX { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? CompactPositionMarginY { get; set; }

    /// <summary>When a per-resolution entry was last tuned (retention order).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? AuthoredAtUtc { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool CompactOnly { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? CompactWidthDips { get; set; }

    // Optional v1 metadata. The topology and the original frame format remain
    // readable by previous releases. No monitor serials in the mode signature.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DisplayMode { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? InitialSnapSpacing { get; set; }

    // Left/right/top/bottom are bits 0..3. Null means provenance unknown.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? SnappedEdges { get; set; }

    // Resetting one exact display mode must not delete a legacy DIP tuning
    // shared with another resolution. This list is bounded like FrameReferences.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? AutomaticModes { get; set; }

    internal WidgetSurfaceLayoutReference Clone()
    {
        var copy = (WidgetSurfaceLayoutReference)MemberwiseClone();
        if (AutomaticModes is not null) copy.AutomaticModes = [.. AutomaticModes];
        return copy;
    }
}
