namespace DeskBox.Services.ShellIntegration;

public static class ShellContextMenuConstants
{
    // Direct Sparse MSIX (`TianyuZhu.DeskBox.Shell`) CLSIDs
    public const string DirectItemMenuClsid = "8A7E4C10-5B92-4D3E-9A11-2F6C8B40E101";
    public const string DirectBackgroundMenuClsid = "8A7E4C11-5B92-4D3E-9A11-2F6C8B40E102";

    // Microsoft Store MSIX (`D1FC332A.DeskBoxWidgets`) CLSIDs
    public const string StoreItemMenuClsid = "8A7E4C20-5B92-4D3E-9A11-2F6C8B40E201";
    public const string StoreBackgroundMenuClsid = "8A7E4C21-5B92-4D3E-9A11-2F6C8B40E202";

    public const string DirectSparsePackageIdentityName = "TianyuZhu.DeskBox.Shell";
    public const string DirectSparsePackagePublisher = "CN=Tianyu Zhu, O=Tianyu Zhu, L=Wuhan, S=Hubei, C=CN";
    public const string DirectSparseMsixFileName = "DeskBox.Shell.msix";
    public const string ShellExtensionDllFileName = "deskbox_shell_ext.dll";

    public const string StateFileName = "shell-menu-state.json";
    public const string PendingImportsSubdirectoryName = "pending-shell-imports";
    public const string ShellQueueArgument = "--shell-queue";
    public const string ShellQueueProtocolUri = "deskbox://shell-queue";
    public const string UnregisterSparseMsixArgument = "--unregister-shell-sparse-msix";

    public const string ActionSendToWidget = "send_to_widget";
    public const string ActionMoreWidgets = "more_widgets";
    public const string ActionCreateWidgetAndImport = "create_widget_and_import";
    public const string ActionMapFolders = "map_folders";
    public const string ActionOrganizeDesktop = "organize_desktop";
    public const string ActionCreateManagedWidget = "create_managed_widget";
    public const string ActionToggleWidgets = "toggle_widgets";
    public const string ActionDisplayRecovery = "display_recovery";
    public const string ActionOpenSettings = "open_settings";
}
