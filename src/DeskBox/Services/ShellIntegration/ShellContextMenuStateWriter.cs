using System.Text.Json;
using DeskBox.Platform;

namespace DeskBox.Services.ShellIntegration;

/// <summary>
/// Atomically projects DeskBox's shell context-menu state (enable switch, active file widgets,
/// MRU target, localized menu labels, and active IPC endpoint) to <c>shell-menu-state.json</c>
/// so <c>deskbox_shell_ext.dll</c> hosted inside <c>dllhost.exe</c> can render cascading menus
/// in &lt; 0.5 ms without round-tripping to the main process during <c>GetState</c>.
/// </summary>
public sealed class ShellContextMenuStateWriter
{
    private readonly object _writeGate = new();
    private readonly Func<ShellMenuStateDocument> _snapshotBuilder;
    private readonly Func<IReadOnlyList<string>> _stateFilePathsProvider;
    private readonly Action<string>? _log;
    private byte[]? _lastWrittenUtf8;

    public ShellContextMenuStateWriter(
        Func<ShellMenuStateDocument> snapshotBuilder,
        Func<IReadOnlyList<string>> stateFilePathsProvider,
        Action<string>? log = null)
    {
        ArgumentNullException.ThrowIfNull(snapshotBuilder);
        ArgumentNullException.ThrowIfNull(stateFilePathsProvider);
        _snapshotBuilder = snapshotBuilder;
        _stateFilePathsProvider = stateFilePathsProvider;
        _log = log;
    }

    public static IReadOnlyList<string> ResolveDefaultStateFilePaths(
        DeskBoxDataPathService dataPaths,
        string? localAppDataOverride = null)
    {
        ArgumentNullException.ThrowIfNull(dataPaths);

        return ResolveDefaultStateFilePathsCore(
            dataPaths.RootPath,
            dataPaths.DefaultProductionRootPath,
            dataPaths.IsDevelopmentRoot,
            dataPaths.IsMicrosoftStoreRoot,
            localAppDataOverride);
    }

    internal static IReadOnlyList<string> ResolveDefaultStateFilePathsCore(
        string? rootPath,
        string? defaultProductionRootPath,
        bool isDevelopmentRoot,
        bool isMicrosoftStoreRoot,
        string? localAppDataOverride = null)
    {
        var paths = new List<string>(3);
        void AddUnique(string? candidateRoot)
        {
            if (string.IsNullOrWhiteSpace(candidateRoot))
            {
                return;
            }

            string statePath = Path.GetFullPath(
                Path.Combine(candidateRoot, ShellContextMenuConstants.StateFileName));
            if (!paths.Contains(statePath, StringComparer.OrdinalIgnoreCase))
            {
                paths.Add(statePath);
            }
        }

        if (isDevelopmentRoot)
        {
            AddUnique(rootPath);
            return paths;
        }

        AddUnique(rootPath);
        AddUnique(defaultProductionRootPath);

        if (!isMicrosoftStoreRoot)
        {
            string localAppData = !string.IsNullOrWhiteSpace(localAppDataOverride)
                ? localAppDataOverride
                : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrWhiteSpace(localAppData))
            {
                AddUnique(Path.Combine(localAppData, "DeskBox"));
            }
        }

        return paths;
    }

    public static ShellMenuStrings BuildLocalizedStrings(
        Func<string, string> localize,
        bool? widgetsCurrentlyVisible = null)
    {
        ArgumentNullException.ThrowIfNull(localize);
        string toggleLabel = widgetsCurrentlyVisible switch
        {
            true => localize("ShellMenu.Background.HideWidgets"),
            false => localize("ShellMenu.Background.ShowWidgets"),
            null => localize("ShellMenu.Background.ToggleAllWidgets")
        };
        return new ShellMenuStrings(
            RootSendToDeskBox: localize("ShellMenu.Root.SendToDeskBox"),
            RootBackground: localize("ShellMenu.Root.Background"),
            MoreWidgets: localize("ShellMenu.Item.MoreWidgets"),
            CreateWidgetAndImport: localize("ShellMenu.Item.CreateWidgetAndImport"),
            MapFolderAsWidget: localize("ShellMenu.Item.MapFolderAsWidget"),
            OrganizeDesktopNow: localize("ShellMenu.Background.OrganizeDesktopNow"),
            CreateManagedWidget: localize("ShellMenu.Background.CreateManagedWidget"),
            ToggleAllWidgets: toggleLabel,
            MapCurrentFolderAsWidget: localize("ShellMenu.Background.MapCurrentFolderAsWidget"),
            OpenSettings: localize("ShellMenu.Background.OpenSettings"));
    }

    public bool WriteSnapshot(bool force = false)
    {
        ShellMenuStateDocument document;
        try
        {
            document = _snapshotBuilder();
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[ShellMenu] Failed to build shell menu state snapshot: {ex.Message}");
            return false;
        }

        byte[] utf8 = JsonSerializer.SerializeToUtf8Bytes(
            document,
            ShellContextMenuJsonContext.Default.ShellMenuStateDocument);
        IReadOnlyList<string> targetPaths = _stateFilePathsProvider();
        if (targetPaths.Count == 0)
        {
            return false;
        }

        lock (_writeGate)
        {
            bool allTargetsExist = true;
            for (int i = 0; i < targetPaths.Count; i++)
            {
                if (!File.Exists(targetPaths[i]))
                {
                    allTargetsExist = false;
                    break;
                }
            }

            if (!force &&
                allTargetsExist &&
                _lastWrittenUtf8 is not null &&
                _lastWrittenUtf8.AsSpan().SequenceEqual(utf8))
            {
                return false;
            }

            bool wroteAny = false;
            foreach (string targetPath in targetPaths)
            {
                try
                {
                    ShellIntegrationFileOps.WriteJsonFileAtomically(targetPath, utf8);
                    wroteAny = true;
                }
                catch (Exception ex)
                {
                    _log?.Invoke($"[ShellMenu] Failed to write '{targetPath}': {ex.Message}");
                }
            }

            if (wroteAny)
            {
                _lastWrittenUtf8 = utf8;
            }

            return wroteAny;
        }
    }
}
