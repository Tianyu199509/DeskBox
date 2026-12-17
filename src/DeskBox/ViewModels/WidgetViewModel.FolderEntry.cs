namespace DeskBox.ViewModels;

public sealed partial class WidgetViewModel
{
    private FileSystemWatcher? _entryWatcher;
    private int _entryWatchGeneration;

    // Watching a directory reports changes to its children. Moving the directory
    // itself (especially an empty one) can produce no child or Shell event at all.
    // Watch only the active child's name in its parent, never a recursive tree.
    private async Task WatchFolderEntryAsync(string path)
    {
        if (_dispatcherQueue is null || _isDisposed ||
            PathsEqual(path, _mappedFolderTraversalPath ?? MappedFolderPath) ||
            !IsEmbeddedFolderNavigationEnabled)
        {
            return;
        }

        int generation = ++_entryWatchGeneration;
        var watcher = await Task.Run(() =>
        {
            FileSystemWatcher? candidate = null;
            try
            {
                var entry = new DirectoryInfo(path);
                if (entry.Parent is null)
                {
                    return null;
                }
                candidate = new FileSystemWatcher(entry.Parent.FullName, entry.Name)
                {
                    NotifyFilter = NotifyFilters.DirectoryName | NotifyFilters.Security,
                    IncludeSubdirectories = false
                };
                candidate.Deleted += OnFolderEntryLost;
                candidate.Renamed += OnFolderEntryRenamed;
                candidate.Changed += OnFolderEntrySecurityChanged;
                candidate.Error += OnFolderEntryWatcherError;
                candidate.EnableRaisingEvents = true;
                return candidate;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                or System.ComponentModel.Win32Exception)
            {
                candidate?.Dispose();
                // The parent can deny listing even when the child is accessible.
                App.LogVerbose($"[FolderNavigation] Parent watch unavailable: {ex.Message}");
                return null;
            }
        });
        if (_isDisposed || generation != _entryWatchGeneration)
        {
            watcher?.Dispose();
            return;
        }
        _entryWatcher = watcher;
    }

    private void StopFolderEntryWatcher()
    {
        _entryWatchGeneration++;
        var previous = _entryWatcher;
        _entryWatcher = null;
        previous?.Dispose();
    }

    private void OnFolderEntryLost(object sender, FileSystemEventArgs args) =>
        QueueFolderEntrySignal(sender, () => OnWatchedRootUnavailable(args.FullPath));

    private void OnFolderEntryRenamed(object sender, RenamedEventArgs args) =>
        QueueFolderEntrySignal(sender, () => OnWatchedRootRenamed(args.OldFullPath, args.FullPath));

    private void OnFolderEntrySecurityChanged(object sender, FileSystemEventArgs args) =>
        QueueFolderEntrySignal(sender, () => _ = RefreshFolderContentsAsync());

    private void OnFolderEntryWatcherError(object sender, ErrorEventArgs args) =>
        QueueFolderEntrySignal(sender, () => _ = RefreshFolderContentsAsync());

    private void QueueFolderEntrySignal(object sender, Action action)
    {
        _dispatcherQueue?.TryEnqueue(() =>
        {
            if (!_isDisposed && ReferenceEquals(_entryWatcher, sender) && CanNavigateUp)
            {
                action();
            }
        });
    }
}
