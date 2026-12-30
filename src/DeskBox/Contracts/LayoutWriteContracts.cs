namespace DeskBox.Contracts;

/// <summary>
/// The settings-UI-authored widget-layout writes (batch R2). The host is the
/// only editor of these fields, but the MAIN process owns the layout
/// domain — snapshots never carry it — so each edit rides its own command.
/// Payloads are per-target snapshots (idempotent re-apply): Unset/null
/// fields are left untouched, so a reset sends explicit values for all.
/// </summary>
public sealed record GroupPresentationChange(
    string GroupId,
    string? NavigationStyle = null,
    string? TitleDisplayMode = null,
    GroupPresentationTriState WheelSwitch = GroupPresentationTriState.Unset,
    GroupPresentationTriState HoverSwitch = GroupPresentationTriState.Unset,
    string? CollapseBehavior = null,
    string? ChromeMode = null,
    string? Name = null,
    Models.WidgetStackOptions? StackOptions = null);

/// <summary>
/// Tri-state for the nullable group presentation booleans: Unset leaves the
/// field alone; the other three assign that exact value (including null,
/// which is the "follow default" reset).
/// </summary>
public enum GroupPresentationTriState
{
    Unset = 0,
    False = 1,
    True = 2,
    Null = 3,
}

public sealed record GroupNavigationDefaultsChange(
    string? NavigationStyle = null,
    string? TitleDisplayMode = null,
    bool? WheelSwitchEnabled = null,
    bool? HoverSwitchEnabled = null,
    string? SwitchAnimationStyle = null,
    // The groups master switch also lives in the layout domain: only the
    // "restore defaults" flow sends it (normal edits go through the group
    // capsule in the MAIN process), so it rides this command instead of
    // a snapshot commit that would strip it (batch R9).
    bool? GroupsEnabled = null,
    Models.WidgetStackOptions? StackOptions = null);

public sealed record LayoutPreferencesChange(
    string? NewPlacementTarget = null,
    string? DefaultBoundScreenId = null,
    string? DisconnectBehavior = null,
    string? DisplayScalingMode = null,
    bool? AdaptiveDisplayLayout = null,
    string? DisplayLayoutAction = null,
    string? DisplayId = null,
    string? ExpectedFrame = null);

/// <summary>The capsule-override reset scopes the settings page offers.</summary>
public enum CapsuleOverrideResetScope
{
    BehaviorOnly,
    WidthsOnly,
    WidgetAndGroup,
    All,
}

public sealed record CapsuleOverrideReset(CapsuleOverrideResetScope Scope, string? WidgetId = null);

public enum DisplayRuleAction { Query, Restrict, Clear, ShowTemporarily, EndTemporary, Place, Undo, Locate }
public sealed record DisplayRuleChange(DisplayRuleAction Action, string? WidgetId = null, string? Home = null, string? Target = null);
public sealed record DisplayRuleState(string[] Temporary, string[] Hidden, string? Layout = null, long Undo = 0);
