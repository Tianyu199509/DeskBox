using System.Text.Json;
using System.Text.Json.Serialization;

namespace DeskBox.Models;

/// <summary>
/// Represents the persisted configuration for a single desktop widget.
/// </summary>
public sealed class WidgetConfig
{
    public const int CurrentBoundsCoordinateVersion = 1;

    /// <summary>Unique identifier for this widget instance.</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString();

    /// <summary>User-facing display name.</summary>
    public string Name { get; set; } = "Deskbox";

    /// <summary>Whether the title is the default (not user-customized). Default titles follow language changes.</summary>
    public bool IsDefaultTitle { get; set; } = true;

    /// <summary>Last resolved screen X position in physical pixels.</summary>
    public double X { get; set; } = 100;

    /// <summary>Last resolved screen Y position in physical pixels.</summary>
    public double Y { get; set; } = 100;

    /// <summary>
    /// Set at creation when no usable display work area existed (broken or
    /// virtualized display topology, e.g. a cloud-gaming virtual adapter as
    /// the primary display). A single consumer re-places the widget through
    /// the initial-placement policy once a usable display appears, then
    /// clears this flag. Normal creations never set it.
    /// </summary>
    public bool NeedsInitialPlacement { get; set; }

    /// <summary>
    /// Corner used to keep this widget stable when display resolution or monitor topology changes.
    /// Values are "LeftTop", "RightTop", "LeftBottom", or "RightBottom".
    /// </summary>
    public string? PositionAnchor { get; set; }

    /// <summary>Horizontal distance from the selected anchor edge in logical pixels.</summary>
    public double PositionMarginX { get; set; }

    /// <summary>Vertical distance from the selected anchor edge in logical pixels.</summary>
    public double PositionMarginY { get; set; }

    /// <summary>
    /// When the user last deliberately placed this widget (drag commit,
    /// coordinated move). Topology-profile activation yields to the config
    /// when this is newer than a stored entry's authoritative timestamp on
    /// the same display — a stale snapshot must never overwrite the user's
    /// latest placement (the 2026-10-20 reveal-jump incident lineage).
    /// Null on legacy data: the profile entry then wins as before.
    /// </summary>
    public DateTimeOffset? LastUserPlacementUtc { get; set; }

    /// <summary>
    /// Active topology key when <see cref="LastUserPlacementUtc"/> was stamped.
    /// Prevents a temporary room-making adjustment on a subset/fallback topology
    /// from overwriting an already-authoritative placement in a fuller display set.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LastUserPlacementTopologyKey { get; set; }

    /// <summary>Work area signature of the monitor where the widget was last positioned.</summary>
    public string? PositionMonitorKey { get; set; }

    /// <summary>Win32 monitor device name where the widget was last positioned, used before the legacy work area signature.</summary>
    public string? PositionMonitorDeviceName { get; set; }

    /// <summary>
    /// Stable PnP/display-interface identity of the monitor where the widget was
    /// last positioned. Unlike <see cref="PositionMonitorDeviceName"/>, this id
    /// survives the <c>\\.\DISPLAYn</c> renumbering Windows performs when monitors
    /// are re-enumerated after lock, sleep, or mode switches.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PositionMonitorStableId { get; set; }

    /// <summary>Whether the monitor was primary when this widget position was captured. Primary widgets follow the current primary monitor.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? PositionMonitorWasPrimary { get; set; }

    /// <summary>
    /// How this widget selects its monitor. <see cref="WidgetScreenBindingMode.Unbound"/>
    /// keeps the legacy resolution chain; the other two modes are explicit user
    /// intent and win over every positional heuristic.
    /// </summary>
    [JsonConverter(typeof(WidgetScreenBindingModeJsonConverter))]
    public WidgetScreenBindingMode ScreenBindingMode { get; set; } = WidgetScreenBindingMode.Unbound;

    /// <summary>
    /// Stable monitor identity this widget is pinned to. Only meaningful while
    /// <see cref="ScreenBindingMode"/> is <see cref="WidgetScreenBindingMode.Pinned"/>.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BoundScreenId { get; set; }

    // A display preference. Disconnecting never disables the widget or
    // persists an override of the user's visible/collapsed state.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool OnlyOnBoundScreen { get; set; }

    /// <summary>Friendly name of the bound display captured at bind time; shown when the display is offline (the stable id itself is a machine path).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BoundScreenLabel { get; set; }

    /// <summary>
    /// Set while the surface is collapsed BY THE SYSTEM because its home
    /// display disconnected (spec D3/5.7): records the home id so the surface
    /// auto-expands when that display returns. A manual expand/collapse clears it.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DisconnectCollapsedForScreenId { get; set; }

    /// <summary>Bounds coordinate model version. Version 0 is legacy physical pixels; version 1 stores size and anchor margins in logical pixels.</summary>
    public int BoundsCoordinateVersion { get; set; }

    /// <summary>Widget width in logical pixels.</summary>
    public double Width { get; set; } = 300;

    /// <summary>Widget height in logical pixels.</summary>
    public double Height { get; set; } = 400;

    /// <summary>Widget content type.</summary>
    [JsonIgnore]
    public WidgetKind WidgetKind { get; set; } = WidgetKind.File;

    /// <summary>Preserves unrecognized future widgetKind strings verbatim across load/save without global state.</summary>
    [JsonIgnore]
    public string? UnknownWidgetKindRawValue { get; set; }

    /// <summary>True when loaded from a newer DeskBox version with an unrecognized widgetKind.</summary>
    [JsonIgnore]
    public bool IsUnknownFutureKind => WidgetKindJsonConverter.IsUnknownFutureKind(WidgetKind);

    [JsonPropertyName("widgetKind")]
    public PersistedWidgetKind SerializedWidgetKind
    {
        get => new(WidgetKind, UnknownWidgetKindRawValue);
        set
        {
            WidgetKind = value.Kind;
            UnknownWidgetKindRawValue = value.RawUnknown;
        }
    }

    /// <summary>Current view layout mode (Icon grid or List).</summary>
    public ViewMode ViewMode { get; set; } = ViewMode.Icon;

    /// <summary>
    /// Optional icon-size override for this file widget. A null value follows
    /// the global appearance setting.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? IconSizeOverride { get; set; }

    // Null inherits the global value. Explicit visibility keeps a custom icon intact.
    public bool? TitleIconVisibleOverride { get; set; }
    public string? TitleAlignmentOverride { get; set; }
    public double? TitleFontSizeOverride { get; set; }
    public double? TitleOpacityOverride { get; set; }

    /// <summary>Whether the widget window is currently shown.</summary>
    public bool IsVisible { get; set; } = true;

    /// <summary>Whether the widget is disabled from desktop restore and tray listing.</summary>
    public bool IsDisabled { get; set; }

    /// <summary>Whether moving this widget is locked.</summary>
    public bool IsPositionLocked { get; set; }

    /// <summary>Whether resizing this widget is locked.</summary>
    public bool IsSizeLocked { get; set; }

    /// <summary>Whether this widget was manually left in its compact state.</summary>
    public bool IsCollapsed { get; set; }

    /// <summary>Independent persisted placement for the compact capsule.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WidgetCompactPlacement? CompactPlacement { get; set; }

    /// <summary>Optional user-adjusted compact capsule width in logical pixels.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? CompactWidth { get; set; }

    /// <summary>
    /// Optional widget-specific payload for future widget kinds.
    /// Stored as simple string values so the config remains easy to serialize and migrate.
    /// </summary>
    public Dictionary<string, string> Metadata { get; set; } = [];

    /// <summary>
    /// Optional filesystem folder to mirror. When set, the widget auto-populates
    /// from folder contents. When <c>null</c>, items are managed manually.
    /// </summary>
    public string? MappedFolderPath { get; set; }

    /// <summary>
    /// Whether this widget follows the global default managed storage root path.
    /// </summary>
    public bool FollowsDefaultStoragePath { get; set; }

    /// <summary>Stable subfolder name used when the widget follows the default managed storage path.</summary>
    public string? ManagedFolderName { get; set; }

    /// <summary>How items are sorted in this widget.</summary>
    public WidgetSortMode SortMode { get; set; } = WidgetSortMode.Name;

    /// <summary>Whether the sort order is descending.</summary>
    public bool SortDescending { get; set; }

    /// <summary>Ordered list of items displayed in this widget.</summary>
    public List<WidgetItemConfig> Items { get; set; } = [];

    /// <summary>When each file was first added to or observed by this DeskBox widget.</summary>
    public Dictionary<string, DateTimeOffset> FileAddedAtByPath { get; set; } = [];

    /// <summary>Whether legacy file entries have been seeded into <see cref="FileAddedAtByPath"/>.</summary>
    public bool FileAddedAtTrackingInitialized { get; set; }
}

public sealed class WidgetCompactPlacement
{
    public double X { get; set; }

    public double Y { get; set; }

    public string? PositionAnchor { get; set; }

    public double PositionMarginX { get; set; }

    public double PositionMarginY { get; set; }

    public string? PositionMonitorKey { get; set; }

    public string? PositionMonitorDeviceName { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PositionMonitorStableId { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? PositionMonitorWasPrimary { get; set; }

    public int BoundsCoordinateVersion { get; set; } = WidgetConfig.CurrentBoundsCoordinateVersion;
}

/// <summary>
/// Persisted reference to a single item (file or shortcut) inside a widget.
/// </summary>
public sealed class WidgetItemConfig
{
    /// <summary>Absolute path to the file, folder, or shortcut.</summary>
    public string Path { get; set; } = string.Empty;

    /// <summary>Display order within the parent widget.</summary>
    public int SortOrder { get; set; }
}

/// <summary>
/// Determines how items are sorted inside a widget.
/// </summary>
public enum WidgetSortMode
{
    /// <summary>Sort by display name.</summary>
    Name,

    /// <summary>Sort by file size.</summary>
    Size,

    /// <summary>Sort by file type / extension.</summary>
    Type,

    /// <summary>Sort by last modification date.</summary>
    DateModified,

    /// <summary>Manual order: items stay where the user placed them via drag.</summary>
    Manual
}

/// <summary>
/// Determines how items are laid out inside a widget.
/// </summary>
public enum ViewMode
{
    /// <summary>Items displayed as an icon grid.</summary>
    Icon,

    /// <summary>Items displayed as a vertical list with details.</summary>
    List
}

/// <summary>
/// Defines the functional mode of a widget.
/// </summary>
[JsonConverter(typeof(WidgetKindJsonConverter))]
public enum WidgetKind
{
    /// <summary>File-oriented widget used for references or folder-backed storage.</summary>
    File,

    /// <summary>Built-in lightweight text/link capture widget.</summary>
    QuickCapture,

    /// <summary>Reserved for a future weather widget.</summary>
    Weather,

    /// <summary>Reserved for a future todo widget.</summary>
    Todo,

    /// <summary>Reserved for a future tag widget.</summary>
    Tags,

    /// <summary>Reserved for a future music control widget.</summary>
    Music,

    /// <summary>Reserved for a future system monitor widget.</summary>
    SystemMonitor,

    /// <summary>Global search desktop entry widget (independent of the SearchPopupWindow hotkey).</summary>
    Search,

    /// <summary>Legacy value kept only for migrating old settings files.</summary>
    Productivity,

    /// <summary>At-a-glance background, time and date widget.</summary>
    Glance,

    /// <summary>Declarative native WinUI 3 custom widget.</summary>
    Custom,

    /// <summary>First-party clipboard history and snippet shelf widget.</summary>
    Clipboard
}

/// <summary>
/// How a widget selects the monitor it belongs on.
/// </summary>
public enum WidgetScreenBindingMode
{
    /// <summary>
    /// Legacy behavior: resolve through the captured last-position identity
    /// chain (stable id, device name, work-area signature, geometry).
    /// </summary>
    Unbound,

    /// <summary>Always follow the current Windows primary monitor.</summary>
    FollowPrimary,

    /// <summary>Stay on the monitor named by <c>BoundScreenId</c>, identified by its stable id.</summary>
    Pinned
}

/// <summary>
/// Persists <see cref="WidgetScreenBindingMode"/> as a readable string and
/// downgrades unknown legacy values to <see cref="WidgetScreenBindingMode.Unbound"/>.
/// </summary>
public sealed class WidgetScreenBindingModeJsonConverter : JsonConverter<WidgetScreenBindingMode>
{
    public override WidgetScreenBindingMode Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
        {
            string? value = reader.GetString();
            return Enum.TryParse(value, ignoreCase: true, out WidgetScreenBindingMode parsed) &&
                   Enum.IsDefined(parsed)
                ? parsed
                : WidgetScreenBindingMode.Unbound;
        }

        if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int numericValue))
        {
            var parsed = (WidgetScreenBindingMode)numericValue;
            return Enum.IsDefined(parsed) ? parsed : WidgetScreenBindingMode.Unbound;
        }

        return WidgetScreenBindingMode.Unbound;
    }

    public override void Write(Utf8JsonWriter writer, WidgetScreenBindingMode value, JsonSerializerOptions options)
    {
        writer.WriteStringValue(
            Enum.IsDefined(value) ? value.ToString() : WidgetScreenBindingMode.Unbound.ToString());
    }
}

[JsonConverter(typeof(PersistedWidgetKindJsonConverter))]
public readonly record struct PersistedWidgetKind(WidgetKind Kind, string? RawUnknown);

public sealed class PersistedWidgetKindJsonConverter : JsonConverter<PersistedWidgetKind>
{
    public override PersistedWidgetKind Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
        {
            string? value = reader.GetString();
            if (string.IsNullOrWhiteSpace(value))
            {
                return new PersistedWidgetKind(WidgetKind.File, null);
            }

            return Enum.TryParse(value, ignoreCase: true, out WidgetKind parsed) && Enum.IsDefined(parsed)
                ? new PersistedWidgetKind(parsed, null)
                : new PersistedWidgetKind(WidgetKindJsonConverter.UnknownFutureKind, value.Trim());
        }

        if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int numericValue))
        {
            var parsed = (WidgetKind)numericValue;
            return Enum.IsDefined(parsed)
                ? new PersistedWidgetKind(parsed, null)
                : new PersistedWidgetKind(
                    WidgetKindJsonConverter.UnknownFutureKind,
                    numericValue.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        return new PersistedWidgetKind(WidgetKind.File, null);
    }

    public override void Write(Utf8JsonWriter writer, PersistedWidgetKind value, JsonSerializerOptions options)
    {
        if (Enum.IsDefined(value.Kind))
        {
            writer.WriteStringValue(value.Kind.ToString());
            return;
        }

        writer.WriteStringValue(!string.IsNullOrWhiteSpace(value.RawUnknown) ? value.RawUnknown : "Unknown");
    }
}

public sealed class WidgetKindJsonConverter : JsonConverter<WidgetKind>
{
    public const WidgetKind UnknownFutureKind = (WidgetKind)(-1);

    public static bool IsUnknownFutureKind(WidgetKind kind) => (int)kind < 0 || !Enum.IsDefined(kind);

    public override WidgetKind Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
        {
            string? value = reader.GetString();
            if (string.IsNullOrWhiteSpace(value))
            {
                return WidgetKind.File;
            }

            return Enum.TryParse(value, ignoreCase: true, out WidgetKind parsed) && Enum.IsDefined(parsed)
                ? parsed
                : UnknownFutureKind;
        }

        if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int numericValue))
        {
            var parsed = (WidgetKind)numericValue;
            return Enum.IsDefined(parsed) ? parsed : UnknownFutureKind;
        }

        return WidgetKind.File;
    }

    public override void Write(Utf8JsonWriter writer, WidgetKind value, JsonSerializerOptions options)
    {
        writer.WriteStringValue(Enum.IsDefined(value) ? value.ToString() : "Unknown");
    }
}
