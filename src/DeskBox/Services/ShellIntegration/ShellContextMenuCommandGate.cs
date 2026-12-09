namespace DeskBox.Services.ShellIntegration;

/// <summary>
/// Pure decision helper for the authoritative gate at the shared shell-command
/// handler entry. The named pipe and the cold-start queue both converge there,
/// so this is the one place that sees every command regardless of transport.
/// </summary>
internal static class ShellContextMenuCommandGate
{
    internal const string ReasonSettingDisabled = "setting-disabled";
    internal const string ReasonElevatedAboveShell = "elevated-above-shell";

    /// <summary>
    /// Actions that move, copy, or map user files on behalf of the sender. While
    /// DeskBox runs elevated above the desktop shell these are refused: the
    /// shell extension is hosted at explorer's integrity, so serving them would
    /// let a medium-integrity sender drive file operations inside an elevated
    /// process. UI-only actions (settings, toggling widgets, the organize
    /// window) stay available.
    /// </summary>
    internal static bool IsFileMutatingAction(string action) =>
        action is ShellContextMenuConstants.ActionSendToWidget
            or ShellContextMenuConstants.ActionMoreWidgets
            or ShellContextMenuConstants.ActionCreateWidgetAndImport
            or ShellContextMenuConstants.ActionMapFolders;

    internal static bool ShouldReject(
        string action,
        bool shellContextMenuEnabled,
        bool elevatedAboveShell,
        out string reason)
    {
        if (!shellContextMenuEnabled)
        {
            reason = ReasonSettingDisabled;
            return true;
        }

        if (elevatedAboveShell && IsFileMutatingAction(action))
        {
            reason = ReasonElevatedAboveShell;
            return true;
        }

        reason = string.Empty;
        return false;
    }

    /// <summary>
    /// State-file hint that lets the shell extension hide the file commands instead
    /// of showing entries the gate is going to refuse. The cold snapshot is written
    /// after the last instance exits, and the instance a menu click launches then
    /// inherits explorer's integrity, so it must not inherit the elevated
    /// instance's suppression.
    /// </summary>
    internal static bool ShouldSuppressFileOperations(
        bool useNeutralWhenExited,
        bool elevatedAboveShell) =>
        !useNeutralWhenExited && elevatedAboveShell;
}
