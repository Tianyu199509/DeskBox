using Microsoft.UI.Xaml.Controls;

namespace DeskBox.Contracts;

public sealed class WidgetHostContextMenuOpeningEventArgs(
    MenuFlyout menu) : EventArgs
{
    public MenuFlyout Menu { get; } = menu;

    public Action? OpenFileOptions { get; set; }
    public Action<Microsoft.UI.Xaml.Controls.Primitives.FlyoutBase>? OpenStackOptions { get; set; }
    public Action? OpenFileSettings { get; set; }
    public Action? OpenWidgetActions { get; set; }
}

/// <summary>
/// Lets hosted content contribute its own background actions while the current
/// window appends the shared widget-level actions to the same menu.
/// </summary>
public interface IWidgetHostContextMenuSource
{
    event EventHandler<WidgetHostContextMenuOpeningEventArgs>?
        HostContextMenuOpening;
}
