namespace DeskBox.Models;

/// <summary>
/// Desktop organization rules, auto-organization baseline, and the recent-organization history (local-domain data, still stored in settings.json).
/// </summary>
public sealed class DesktopOrganizationSettingsSlice
{
    /// <summary>
    /// Recent organization history used for undo and quick review.
    /// </summary>
    public List<OrganizationHistoryEntry> RecentOrganizationHistory { get; set; } = [];

    /// <summary>
    /// Stable per-widget routing rules used by desktop one-click and automatic
    /// organization. Rules target widget IDs and therefore survive renames and
    /// group membership changes.
    /// </summary>
    public List<DesktopOrganizationRule> DesktopOrganizationRules { get; set; } = [];

    // The master is independent of the legacy personal-only flag. Deserialize
    // old and new documents in either property order without widening consent.
    private bool? _masterEnabled;
    public bool DesktopAutoOrganizationEnabled
    {
        get => _masterEnabled ?? false;
        set => _masterEnabled = value;
    }

    internal void ReadLegacyPersonalSwitch(bool enabled) => _masterEnabled ??= enabled;

    public bool DesktopAutoOrganizePersonal { get; set; } = true;

    // Separate consent and activation time. The shortcut updater may already
    // be watching Public Desktop when this option is first enabled.
    public bool DesktopAutoOrganizePublicShortcuts { get; set; }

    public DateTimeOffset? DesktopPublicShortcutsBaselineUtc { get; set; }

    /// <summary>
    /// How long a newly observed desktop file waits before automatic
    /// organization processes it; always one of the preset values in
    /// <see cref="Services.DesktopAutoOrganizationPolicy.SupportedDelaySeconds"/>.
    /// The default is the realtime preset (10 seconds).
    /// </summary>
    public int DesktopAutoOrganizationDelaySeconds { get; set; } = 10;

    /// <summary>
    /// Baseline created when automatic organization is enabled. Existing
    /// desktop content is never processed merely by enabling the feature.
    /// </summary>
    public DateTimeOffset? DesktopAutoOrganizationBaselineUtc { get; set; }

    /// <summary>
    /// Whether newly created or updated shortcuts on the personal or public
    /// desktop automatically replace matching shortcuts already stored in
    /// DeskBox file widgets. Enabled by default and independent of general
    /// desktop auto-organization.
    /// </summary>
    public bool DesktopShortcutAutoUpdateEnabled { get; set; } = true;

    /// <summary>
    /// Baseline created when automatic shortcut replacement first activates so
    /// pre-existing desktop shortcuts are left untouched until an app updates
    /// or creates a new shortcut.
    /// </summary>
    public DateTimeOffset? DesktopShortcutAutoUpdateBaselineUtc { get; set; }
}
