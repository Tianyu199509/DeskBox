using DeskBox.Models;
using DeskBox.Platform;
using DeskBox.Services;

namespace DeskBox.Helpers;

public static partial class IconHelper
{
    private static Task<FileArtworkVersion?> ReadThumbnailVersionAsync(
        Microsoft.UI.Dispatching.DispatcherQueue dispatcher, string path) =>
        dispatcher.HasThreadAccess ? Task.Run(() => FileArtworkVersion.TryRead(path)) :
            Task.FromResult(FileArtworkVersion.TryRead(path));

    // Only call on a resolver worker. Cloud folders can have recall flags
    // because of their children and still have a locally available icon.
    private static bool IsOnlineOnlyFile(string path) =>
        DriveMediaInterop.HasUnhydratedCloudAttributesOnDisk(path) && !Directory.Exists(path);

    private static async Task<ResolvedWidgetIconResult> OnlineOnlyTypeAsync(string path, string? resource = null)
    {
        // A synthetic name keeps the real path out of Shell handlers as well
        // as the bitmap and failure caches. An external icon can hydrate
        // without any change to the shortcut itself.
        string extension = Path.GetExtension(path);
        string key = ShortcutHelper.IsShortcutPath(path) || extension.Length is 0 or > 32
            ? WidgetIconService.DocumentKey : extension;
        var type = await WidgetIconService.Shared.GetTypeAsync(key);
        return resource is null ? new(type, true, path) :
            new(type, true, path, IconLoadStatus.RetryLater,
                Environment.TickCount64 + IconSourceTimeoutRetryMs, resource);
    }

    // A shortcut and its target can both be unchanged when Explorer rebuilds
    // its icon list or a package registration changes. Scope only Shell results
    // to this revision. Old in-flight requests cannot populate the new keys.
    private static int s_shellArtworkRevision;
    internal static int ShellArtworkRevision => Volatile.Read(ref s_shellArtworkRevision);

    internal static string ShellCacheKey(string key, int revision) =>
        revision == 0 ? key : $"{key}:shell={revision}";

    internal static string ThumbnailPathPrefix(string scope, string path, bool media, int revision) =>
        media ? $"thumb:{scope}|{path}:" : ShellCacheKey($"shell-thumb:{scope}|{path}", revision) + ":";

    internal static int ArtworkSignature(WidgetItem item, int profile, bool showAsIcons, int revision)
    {
        if (item.ShortcutArtworkRevision != 0)
            profile = HashCode.Combine(profile, item.ShortcutArtworkRevision);
        if (revision == 0 || (!showAsIcons && !item.IsFolder && IsMediaFile(item.Path)))
            return profile;
        return HashCode.Combine(profile, revision);
    }

    internal static async Task InvalidateShellArtworkAsync()
    {
        ShellThumbnailProxy.InvalidateAssociations();
        // Discard the proxy snapshot before invalidating in-flight ledger
        // updates. The cold ledger must never be opened on the dispatcher.
        await Task.Run(() => ShellNoThumbnailLedger.Current.Clear());
        s_genericShellIcons.Clear();
        WidgetIconService.Shared.Trim();
        ResetTransientFailures();
        Interlocked.Increment(ref s_shellArtworkRevision);
    }

    internal static bool ObserveShortcutChanges(
        IReadOnlyCollection<WidgetItem> viewport, FolderChangeBatch batch, bool defer) =>
        RefreshShortcutDependencies(viewport, batch.Changes, defer,
            batch.RequiresFullReload || batch.Changes.Count == 0 ? batch.WatchedPath : null);

    internal static bool RefreshShortcutDependencies(
        IReadOnlyCollection<WidgetItem> viewport, IReadOnlyList<FolderChange> changes,
        bool defer = false, string? uncertainRoot = null)
    {
        if (viewport.Count == 0) return false;
        HashSet<string>? resources = null;
        foreach (var change in changes)
        {
            Collect(change.FullPath);
            if (change.OldFullPath is not null) Collect(change.OldFullPath);
        }
        if (resources is null && uncertainRoot is null) return false;

        bool dirty = false;
        foreach (var item in viewport)
        {
            if (!item.IsShortcut) continue;
            bool changedLink = resources?.Contains(item.Path) == true;
            string resource = item.IconResourcePath ?? item.TargetPath;
            // A lost watcher batch can only justify checking a known
            // dependency in that root. The versioned cache decides whether
            // the bitmap needs extracting again when the surface is visible.
            bool unknown = uncertainRoot is not null && item.IconResourcePath is not null &&
                Path.GetDirectoryName(resource.AsSpan()).Equals(
                    Path.TrimEndingDirectorySeparator(uncertainRoot.AsSpan()), StringComparison.OrdinalIgnoreCase);
            if (!changedLink && !unknown && resources?.Contains(resource) != true) continue;

            // Store no path history and do no I/O while hidden. The revision
            // also rejects a request that began just before the notification.
            item.ShortcutArtworkRevision++;
            item.PendingShortcutArtwork = true;
            item.PendingShortcutTarget |= changedLink;
            if (!defer) ApplyPendingShortcutArtwork(item);
            dirty = true;
        }
        return dirty;

        void Collect(string path)
        {
            if (Path.GetExtension(path).ToLowerInvariant() is ".dll" or ".icl" ||
                RequiresInstanceIcon(path) || IsImageFile(path))
                (resources ??= new(StringComparer.OrdinalIgnoreCase)).Add(path);
        }
    }

    internal static void ApplyPendingShortcutArtwork(WidgetItem item)
    {
        if (!item.PendingShortcutArtwork) return;
        item.PendingShortcutArtwork = false;
        item.IsProvisionalIcon = item.Icon is not null;
        item.HydratedIconRequestSignature = 0;
        WidgetIconService.Shared.Invalidate(item.Path);
        ShellThumbnailProxy.InvalidateIconRequest(item.Path);
        if (!item.PendingShortcutTarget) return;
        item.PendingShortcutTarget = false;
        ShortcutHelper.InvalidateStoredMetadataCache(item.Path);
        ResetShortcutTarget(item);
    }

    internal static void ResetShortcutTarget(WidgetItem item)
    {
        item.IconResourcePath = null;
        item.TargetPath = string.Empty;
        item.IsShortcutTargetLoaded = false;
        item.IsNamespaceShortcutKindResolved = false;
        item.NamespaceShortcutKind = NamespaceShortcutKind.None;
        item.NamespaceShortcutParsingName = string.Empty;
    }
}
