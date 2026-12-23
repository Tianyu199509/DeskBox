using DeskBox.Models;

namespace DeskBox.Controls;

public sealed record WidgetGroupMemberPresentation(
    string WidgetId,
    string Name,
    WidgetKind WidgetKind,
    string Glyph,
    string IconKind,
    bool IsActive,
    string CustomTitleIconEmoji = "",
    string? CustomTitleIconImagePath = null)
{
    internal Services.WidgetTitleStyle? TitleStyle { get; init; }
}

public sealed record WidgetGroupPresentation(
    string GroupId,
    string SurfaceId,
    string ActiveMemberId,
    string NavigationStyle,
    string TitleDisplayMode,
    bool WheelSwitchEnabled,
    bool HoverSwitchEnabled,
    IReadOnlyList<WidgetGroupMemberPresentation> Members)
{
    public WidgetStackOptions StackOptions { get; init; }
    // A group has one stable scroll-safe edge across all of its pages.
    internal bool NeedsScrollBarClearance { get; init; }
    public bool IsDotStack => NavigationStyle == WidgetGroupNavigationStyles.DotStack;
}

public enum WidgetGroupSwitchOrigin
{
    Programmatic,
    Picker,
    Wheel,
    Keyboard,
    DragHover
}

public sealed class WidgetGroupMemberEventArgs(
    string widgetId,
    WidgetGroupSwitchOrigin origin = WidgetGroupSwitchOrigin.Picker) : EventArgs
{
    public string WidgetId { get; } = widgetId;

    public WidgetGroupSwitchOrigin Origin { get; } = origin;

    public bool? PreferredForward { get; init; }

    public bool IsTabsLiveDrag { get; init; }

    internal long? TabSelectionRequestVersion { get; init; }

    private TaskCompletionSource<bool>? _completion;

    /// <summary>
    /// Completed by hosts that perform asynchronous work for the request (drag
    /// detach), so the tab strip can hold its visual state until the outcome
    /// is known instead of snapping back and forth.
    /// </summary>
    internal Task<bool> Completion => EnsureCompletion().Task;

    internal void Complete(bool succeeded) => EnsureCompletion().TrySetResult(succeeded);

    private TaskCompletionSource<bool> EnsureCompletion() =>
        _completion ??= new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
}

public sealed class WidgetGroupReorderEventArgs(
    string sourceWidgetId,
    string targetWidgetId,
    string? expectedGroupId = null,
    IReadOnlyList<string>? expectedMemberIds = null) : EventArgs
{
    private readonly TaskCompletionSource<bool> _completion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public string SourceWidgetId { get; } = sourceWidgetId;

    public string TargetWidgetId { get; } = targetWidgetId;

    public string? ExpectedGroupId { get; } = expectedGroupId;

    public IReadOnlyList<string>? ExpectedMemberIds { get; } = expectedMemberIds?.ToArray();

    public Task<bool> Completion => _completion.Task;

    public void Complete(bool succeeded) => _completion.TrySetResult(succeeded);
}

public sealed class WidgetGroupDetachPreviewEventArgs(
    string widgetId,
    Windows.Foundation.Rect capsuleRectInWindow,
    double capsuleCornerRadius,
    bool isOutsideWindow,
    Action? onCollapsedToCapsule = null) : EventArgs
{
    public string WidgetId { get; } = widgetId;

    public Windows.Foundation.Rect CapsuleRectInWindow { get; } = capsuleRectInWindow;

    public double CapsuleCornerRadius { get; } = capsuleCornerRadius;

    public bool IsOutsideWindow { get; } = isOutsideWindow;

    public Action? OnCollapsedToCapsule { get; } = onCollapsedToCapsule;
}
