namespace DeskBox.Services;

// WinUI may deliver a focus or DPI notification for a link it has
// disconnected while connecting the replacement on the same dispatcher.
internal static class BackdropCallback
{
    // Some Win10 targets expose only the setter. On readable targets a
    // successful past assignment alone is not evidence of a live connection.
    internal static bool HasBrush(Microsoft.UI.Composition.ICompositionSupportsSystemBackdrop target,
        Windows.UI.Composition.CompositionBrush expected)
    {
        try { return ReferenceEquals(target.SystemBackdrop, expected); }
        catch (NotImplementedException) { return true; }
        catch (Exception) { return false; }
    }

    internal static bool IsCurrent(bool disposed, object? connected, object? target,
        object? currentRoot, object? root) =>
        !disposed && connected is not null && ReferenceEquals(connected, target) &&
        ReferenceEquals(currentRoot, root);

    internal static bool IsDisconnected(Exception error)
    {
        if (error.HResult is not (unchecked((int)0x80000013) or unchecked((int)0x80010108)) &&
            error is not ArgumentException { ParamName: "target" }) return false;
        App.Log($"[Backdrop] Ignoring disconnected configuration target HR=0x{error.HResult:X8}");
        return true;
    }
}
