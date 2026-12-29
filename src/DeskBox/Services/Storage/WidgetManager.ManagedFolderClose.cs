using System.Diagnostics;
using DeskBox.Models;
using DeskBox.Platform;
using DeskBox.Services.Storage;

namespace DeskBox.Services;

internal sealed record ManagedFolderCloseTarget(
    string WidgetId,
    string RootPath,
    string FolderPath,
    WidgetFolderObjectIdentity Identity,
    int? EntryCount);

internal sealed class ManagedFolderNeedsConfirmationException(Exception? blocked = null)
    : IOException("An explicit folder close choice is required.", blocked)
{
    // Access denied, write-protected volume or an open directory handle.
    // Do not offer recycle or move as a workaround for these failures.
    internal bool KeepOnly => InnerException is not null;
    internal static bool IsRemovalBlocked(Exception error) =>
        error is UnauthorizedAccessException || error is IOException &&
        error.HResult is unchecked((int)0x80070005) or unchecked((int)0x80070013)
            or unchecked((int)0x80070020) or unchecked((int)0x80070021);
}

public sealed partial class WidgetManager
{
    internal async Task<ManagedFolderCloseTarget?> InspectManagedFolderForCloseAsync(string widgetId)
    {
        var config = FindConfig(widgetId);
        if (config is not { WidgetKind: WidgetKind.File, FollowsDefaultStoragePath: true } ||
            !IsDefaultManagedStorageFolder(config.MappedFolderPath))
        {
            return null;
        }

        string path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(config.MappedFolderPath!));
        string root = GetManagedStorageRootPath();
        if (!string.IsNullOrWhiteSpace(config.ManagedFolderName) &&
            !string.Equals(config.ManagedFolderName, Path.GetFileName(path), StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        bool hasIdentity = WidgetFolderIdentityService.TryGetPersistedIdentity(config, out var persisted);
        return await Task.Run(() =>
        {
            if (!WidgetFolderIdentityService.TryCaptureDirectoryIdentity(path, out var identity) ||
                (hasIdentity && persisted != identity) ||
                StorageMigrationNativeMethods.IsFileSystemLinkOrMountPoint(path))
            {
                return null;
            }

            int? entryCount = null;
            try
            {
                // Include hidden/system entries. The count is only a UI hint;
                // the kernel makes the final emptiness decision on the handle.
                entryCount = Directory.EnumerateFileSystemEntries(path).Count();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                App.Log($"[WidgetClose] Cannot verify emptiness: {ex.GetType().Name}");
            }

            return new ManagedFolderCloseTarget(widgetId, root, path, identity, entryCount);
        });
    }

    private bool MatchesCloseTarget(WidgetConfig? config, ManagedFolderCloseTarget target) =>
        config is { WidgetKind: WidgetKind.File, FollowsDefaultStoragePath: true } &&
        config.Id == target.WidgetId &&
        !string.IsNullOrWhiteSpace(config.MappedFolderPath) &&
        string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(config.MappedFolderPath)),
            target.FolderPath, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(GetManagedStorageRootPath(), target.RootPath, StringComparison.OrdinalIgnoreCase) &&
        ManagedStoragePathService.IsDirectChildOfRoot(target.FolderPath, target.RootPath) &&
        (!WidgetFolderIdentityService.TryGetPersistedIdentity(config, out var persisted) || persisted == target.Identity);

    private async Task CleanupManagedFolderBeforeRemovalAsync(
        WidgetConfig config, WidgetRemovalAction action, IntPtr owner, ManagedFolderCloseTarget? expected)
    {
        // A rename or storage migration must not retarget an in-flight close.
        await _storageMigrationGate.WaitAsync();
        try
        {
            await _widgetRenameGate.WaitAsync();
            try
            {
                await ApplyWidgetRemovalActionAsync(config, action, owner, expected);
            }
            finally
            {
                _widgetRenameGate.Release();
            }
        }
        finally
        {
            _storageMigrationGate.Release();
        }
    }

    private async Task ApplyWidgetRemovalActionAsync(
        WidgetConfig config, WidgetRemovalAction action, IntPtr owner, ManagedFolderCloseTarget? expected)
    {
        if (!ReferenceEquals(FindConfig(config.Id), config) || IsDeleted(config.Id))
        {
            throw new InvalidOperationException(LocalizeOrKey("Widget.Error.ManagedFolderDeleteFailed"));
        }

        string path = Path.GetFullPath(config.MappedFolderPath!);
        long started = Stopwatch.GetTimestamp();
        void Stage(string stage) => InteractionBreadcrumbRecorder.Record("managed-close",
            $"{action} {stage} hwnd=0x{owner.ToInt64():X} elapsedMs={Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0}");

        Stage("inspect");
        var target = expected ?? await InspectManagedFolderForCloseAsync(config.Id);
        if (target is null && expected is null &&
            await Task.Run(() => WidgetFolderIdentityService.ProbeLogicalDirectoryEntry(path)) == LogicalDirectoryEntryState.Missing)
        {
            return;
        }

        if (target is null || !MatchesCloseTarget(FindConfig(config.Id), target))
        {
            throw new IOException(LocalizeOrKey("Widget.Error.ManagedFolderDeleteFailed"));
        }

        try
        {
            Stage("stop-watchers");
            if (FindLoadedFileWidgetAdapter(config.Id) is { } adapter)
            {
                await adapter.ViewModel.SuspendFolderWatchersForCloseAsync();
            }
            Stage("validate");
            if (!MatchesCloseTarget(FindConfig(config.Id), target))
            {
                throw new IOException(LocalizeOrKey("Widget.Error.ManagedFolderDeleteFailed"));
            }

            string failure = LocalizeOrKey("Widget.Error.ManagedFolderDeleteFailed");
            string[] otherPaths = _settingsService.Settings.WidgetLayout.Widgets
                .Where(w => w.Id != config.Id && w.WidgetKind == WidgetKind.File &&
                            !IsDeleted(w.Id) && !string.IsNullOrWhiteSpace(w.MappedFolderPath))
                .Select(w => w.MappedFolderPath!).ToArray();
            await Task.Run(async () =>
            {
                if (otherPaths.Any(other => FileService.PathsOverlap(target.FolderPath, other)) ||
                    GetSiblingChannelProtectedFolderPaths().Contains(target.FolderPath) ||
                    ManagedStorageOwnershipFileOps.ReadSnapshot(target.RootPath).ForeignFolders.Contains(
                        Path.GetFileName(target.FolderPath)))
                {
                    throw new IOException(failure);
                }

                if (action == WidgetRemovalAction.DeleteEmptyManagedFolder)
                {
                    Stage("remove-empty");
                    try
                    {
                        if (!FileService.TryRemoveEmptyManagedFolder(target))
                            throw new ManagedFolderNeedsConfirmationException();
                    }
                    catch (Exception ex) when (ManagedFolderNeedsConfirmationException.IsRemovalBlocked(ex))
                    {
                        App.Log($"[WidgetClose] Empty folder retained hr=0x{ex.HResult:X8}");
                        throw new ManagedFolderNeedsConfirmationException(ex);
                    }
                    return;
                }

                if (action == WidgetRemovalAction.DeleteManagedFolder && _recycleManagedFolderDeletes)
                {
                    Stage("recycle-probe");
                    bool interactive = ShouldPassOwnerWindowForManagedDelete(target.FolderPath);
                    if (interactive && owner == IntPtr.Zero)
                    {
                        throw new IOException(failure);
                    }

                    Stage("shell-recycle");
                    if (!FileService.RecycleVerifiedManagedFolder(target, interactive ? owner : IntPtr.Zero))
                    {
                        throw new IOException(failure);
                    }
                    Stage("shell-complete");
                    return;
                }

                FileService.ValidateManagedFolder(target);
                if (action == WidgetRemovalAction.MoveManagedFolderContentsToDesktop)
                {
                    await MoveManagedFolderContentsToDesktopAsync(target.FolderPath);
                }
                else if (action != WidgetRemovalAction.DeleteManagedFolder ||
                         !await _fileService.DeleteEntryAsync(target.FolderPath, recycle: false))
                {
                    throw new IOException(failure);
                }
            });
            Stage("cleanup-complete");
        }
        catch
        {
            Stage("resume-watchers");
            try
            {
                await ResumeFileWidgetWatchersIfStoppedAsync(config.Id);
                // The watcher was detached while the disk operation ran.
                // Re-read changes missed during that gap after subscribing.
                if (FindLoadedFileWidgetAdapter(config.Id) is { } adapter)
                {
                    await adapter.ViewModel.RefreshFolderContentsAsync();
                }
            }
            catch (Exception ex)
            {
                App.Log($"[WidgetClose] Watcher recovery failed: {ex}");
            }
            throw;
        }
    }
}
