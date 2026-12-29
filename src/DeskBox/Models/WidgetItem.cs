using CommunityToolkit.Mvvm.ComponentModel;
using DeskBox.Helpers;
using DeskBox.Services;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace DeskBox.Models;

/// <summary>
/// Runtime representation of a file, folder, or shortcut displayed inside a widget.
/// Observable so the UI can bind directly to property changes.
/// </summary>
public partial class WidgetItem : ObservableObject
{
    /// <summary>Display name (typically the filename without extension for shortcuts).</summary>
    [ObservableProperty]
    public partial string Name { get; set; } = string.Empty;

    /// <summary>Absolute path to the item on disk.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TypeText), nameof(ContentText))]
    [NotifyPropertyChangedFor(nameof(FullPath))]
    [NotifyPropertyChangedFor(nameof(DisplayIcon))]
    public partial string Path { get; set; } = string.Empty;

    public string FullPath => Path;

    // A lazy, in-memory lookup for tag filtering. Never authorizes a file operation.
    internal string? TagIdentity { get; set; }

    /// <summary>Resolved target path when the item is a .lnk shortcut.</summary>
    [ObservableProperty]
    public partial string TargetPath { get; set; } = string.Empty;

    /// <summary>Thumbnail / icon image for display in the widget.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayIcon))]
    public partial BitmapImage? Icon { get; set; }
    internal int? LastFailedIconVersion { get; set; }

    /// <summary>File size in bytes (0 for folders).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SizeText), nameof(ContentText))]
    [NotifyPropertyChangedFor(nameof(SecondaryInfo))]
    public partial long FileSize { get; set; }

    /// <summary>Number of visible direct children when this item represents a folder.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SecondaryInfo))]
    public partial int FolderItemCount { get; set; }

    /// <summary>Whether the visible child count has been loaded for a folder item.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SecondaryInfo))]
    public partial bool IsFolderItemCountLoaded { get; set; } = true;

    /// <summary>Last modification timestamp.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DateText), nameof(ContentText))]
    [NotifyPropertyChangedFor(nameof(SecondaryInfo))]
    public partial DateTime LastModified { get; set; }

    /// <summary>Filesystem creation timestamp, used by automatic date stacks.</summary>
    [ObservableProperty]
    public partial DateTime CreatedAt { get; set; }

    /// <summary>Time this item was first added to or observed by its DeskBox widget.</summary>
    [ObservableProperty]
    public partial DateTimeOffset AddedAt { get; set; }

    /// <summary>Windows Property System kind such as document, picture, music, or video.</summary>
    [ObservableProperty]
    public partial string ShellKind { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsShellKindLoaded { get; set; }

    /// <summary>Whether this item is a .lnk shortcut file.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayIcon))]
    public partial bool IsShortcut { get; set; }

    /// <summary>Whether this item represents a directory.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SecondaryInfo))]
    [NotifyPropertyChangedFor(nameof(DisplayIcon))]
    public partial bool IsFolder { get; set; }

    /// <summary>Display order within the parent widget.</summary>
    [ObservableProperty]
    public partial int SortOrder { get; set; }

    /// <summary>Whether the item is currently selected inside the widget.</summary>
    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    /// <summary>Whether the item is currently marked as cut.</summary>
    [ObservableProperty]
    public partial bool IsCut { get; set; }

    /// <summary>Temporary membership marker while a stack is expanded.</summary>
    [ObservableProperty]
    public partial bool IsStackChild { get; set; }

    /// <summary>
    /// Icon freshness ledger (internal, never bound): the file size and
    /// timestamp captured when <see cref="Icon"/> was extracted. Refresh
    /// merges compare these against the incoming snapshot; a mismatch means
    /// the file changed out-of-band and the icon reference must drop so the
    /// hydration universe re-fetches with the new cache key. Defaults make
    /// unstamped icons compare stale — one redundant re-fetch, then stable.
    /// </summary>
    internal long HydratedIconFileSize { get; set; } = -1;

    internal DateTime HydratedIconStamp { get; set; }

    internal long LastWriteTimeUtcTicks { get; set; }

    internal bool IsCloudUnhydrated { get; set; }

    internal bool IsSharedTypeIcon { get; set; }

    internal bool IsProvisionalIcon { get; set; }

    internal int HydratedIconRequestSignature { get; set; }

    internal string? ResolvedIconPath { get; set; }

    // Optional external artwork used by a shortcut (.ico, executable, etc.).
    // Keep this distinct from ResolvedIconPath, the canonical item location.
    internal string? IconResourcePath { get; set; }
    internal int ShortcutArtworkRevision { get; set; }
    internal bool PendingShortcutArtwork { get; set; }
    internal bool PendingShortcutTarget { get; set; }

    internal Helpers.FileThumbnailStamp CaptureThumbnailStamp() =>
        new(FileSize, LastWriteTimeUtcTicks, IsCloudUnhydrated);

    /// <summary>
    /// Shortcut-target freshness (internal, never bound): set once the
    /// shell link's stored target has been read; a failed (empty) read
    /// stays unloaded so later generations retry. Merge snapshots never
    /// read targets, so this flag is never copied from them.
    /// </summary>
    internal bool IsShortcutTargetLoaded { get; set; }

    /// <summary>
    /// Namespace classification (internal, never bound): filled by
    /// <c>NamespaceShortcutHelper.ResolveKind</c> on first menu build. A
    /// PIDL-only namespace link (This PC, Recycle Bin, Control Panel, …)
    /// changes which native verbs the item menu offers.
    /// </summary>
    internal NamespaceShortcutKind NamespaceShortcutKind { get; set; } =
        NamespaceShortcutKind.None;

    /// <summary>
    /// The namespace target's parsing name when
    /// <see cref="NamespaceShortcutKind"/> is not None (empty otherwise),
    /// kept so verbs can re-materialize the same target.
    /// </summary>
    internal string NamespaceShortcutParsingName { get; set; } = string.Empty;

    internal bool IsNamespaceShortcutKindResolved { get; set; }

    public string SizeText => IsFolder ? "—" : FormatFileSize(FileSize);
    public string DateText => LastModified == default ? "—" : LastModified.ToString("g");
    public string TypeText => IsFolder ? Localize("Common.NewFolder") :
        System.IO.Path.GetExtension(Path).TrimStart('.').ToUpperInvariant() is { Length: > 0 } ext
            ? ext : Localize("ExplorerMenu.NoExtension");
    public string ContentText => TypeText + "   ·   " + (IsFolder ? DateText : SizeText + Environment.NewLine + DateText);

    public string SecondaryInfo
    {
        get
        {
            if (IsFolder)
            {
                return IsFolderItemCountLoaded
                    ? LocalizeFormat("FileInfo.FolderItems", FolderItemCount)
                    : Localize("FileInfo.Folder");
            }

            string typeText = FormatFileSize(FileSize);
            return LastModified == default
                ? typeText
                : LocalizeFormat("FileInfo.FileModified", typeText, LastModified);
        }
    }

    // Display-only. The delivery pipeline still sees Icon == null until
    // an actual preview or resolved bitmap arrives.
    public ImageSource DisplayIcon => (ImageSource?)Icon ??
        FileIconArtwork.Current[FileIconArtwork.ForFile(Path, IsFolder, IsShortcut)];

    private static string FormatFileSize(long bytes)
    {
        if (bytes <= 0)
        {
            return Localize("FileInfo.File");
        }

        string[] units = ["B", "KB", "MB", "GB"];
        double value = bytes;
        int unitIndex = 0;
        while (value >= 1024 && unitIndex < units.Length - 1)
        {
            value /= 1024;
            unitIndex++;
        }

        return unitIndex == 0
            ? $"{bytes} B"
            : $"{value:0.#} {units[unitIndex]}";
    }

    private static string Localize(string key)
    {
        return TryGetLocalizationService()?.T(key) ?? LocalizationService.DefaultText(key);
    }

    private static string LocalizeFormat(string key, params object[] args)
    {
        return TryGetLocalizationService()?.Format(key, args) ?? LocalizationService.DefaultFormat(key, args);
    }

    private static LocalizationService? TryGetLocalizationService()
    {
        try
        {
            return global::DeskBox.App.Current?.LocalizationService;
        }
        catch
        {
            return null;
        }
    }
}
