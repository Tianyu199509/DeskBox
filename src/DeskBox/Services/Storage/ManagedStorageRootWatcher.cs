using DeskBox.Platform;
using Microsoft.UI.Dispatching;

namespace DeskBox.Services.Storage;

internal readonly record struct ManagedRootDirectoryChange(
    string? OldFullPath,
    string FullPath,
    WatcherChangeTypes ChangeType);

/// <summary>
/// Single-handle shared watcher on <c>DefaultManagedStorageRootPath</c> scoped
/// strictly to direct child directory name events (<see cref="NotifyFilters.DirectoryName"/>).
/// Catches Explorer, CLI (<c>ren</c> / PowerShell), and third-party renames of
/// managed widget folders even when a widget is collapsed, hibernated, or
/// currently navigated inside a subfolder. Explicitly stopped during storage
/// root migrations so the origin directory handle is never pinned open.
/// </summary>
internal sealed class ManagedStorageRootWatcher : IDisposable
{
    private const int DebounceDelayMs = 180;

    private readonly DispatcherQueue _dispatcherQueue;
    private readonly Action<IReadOnlyList<ManagedRootDirectoryChange>> _onChanges;
    private readonly DispatcherQueueTimer _debounceTimer;
    private readonly object _gate = new();
    private readonly List<ManagedRootDirectoryChange> _pending = [];
    private FileSystemWatcher? _watcher;
    private IDisposable? _shellSubscription;
    private string? _watchedRootPath;
    private int _generation;
    private int _restartQueued;
    private bool _isDisposed;

    public ManagedStorageRootWatcher(
        DispatcherQueue dispatcherQueue,
        Action<IReadOnlyList<ManagedRootDirectoryChange>> onChanges)
    {
        ArgumentNullException.ThrowIfNull(dispatcherQueue);
        ArgumentNullException.ThrowIfNull(onChanges);
        _dispatcherQueue = dispatcherQueue;
        _onChanges = onChanges;
        _debounceTimer = dispatcherQueue.CreateTimer();
        _debounceTimer.Interval = TimeSpan.FromMilliseconds(DebounceDelayMs);
        _debounceTimer.IsRepeating = false;
        _debounceTimer.Tick += OnDebounceTick;
    }

    public string? WatchedRootPath
    {
        get
        {
            lock (_gate)
            {
                return _watchedRootPath;
            }
        }
    }

    public void StartOrUpdate(string? rootPath)
    {
        if (_isDisposed)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(rootPath))
        {
            Stop();
            return;
        }

        string normalized;
        try
        {
            normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootPath));
        }
        catch
        {
            Stop();
            return;
        }

        if (!Directory.Exists(normalized))
        {
            Stop();
            return;
        }

        lock (_gate)
        {
            if (string.Equals(_watchedRootPath, normalized, StringComparison.OrdinalIgnoreCase) &&
                (_watcher is not null || _shellSubscription is not null))
            {
                return;
            }
        }

        Stop();

        int generation;
        lock (_gate)
        {
            if (_isDisposed)
            {
                return;
            }

            _watchedRootPath = normalized;
            generation = _generation;
        }

        TryStartNativeWatcher(normalized, generation);
        TryStartShellWatcher(normalized, generation);
    }

    public void Stop()
    {
        _debounceTimer.Stop();
        FileSystemWatcher? watcher;
        IDisposable? shellSub;
        lock (_gate)
        {
            _generation++;
            _watchedRootPath = null;
            _pending.Clear();
            watcher = _watcher;
            _watcher = null;
            shellSub = _shellSubscription;
            _shellSubscription = null;
        }

        shellSub?.Dispose();
        DisposeNativeWatcher(watcher);
    }

    private void TryStartNativeWatcher(string rootPath, int generation)
    {
        FileSystemWatcher? watcher = null;
        try
        {
            watcher = new FileSystemWatcher
            {
                Path = rootPath,
                NotifyFilter = NotifyFilters.DirectoryName,
                IncludeSubdirectories = false,
                InternalBufferSize = 16 * 1024,
                EnableRaisingEvents = false
            };

            watcher.Renamed += (_, e) => EnqueueChange(
                new ManagedRootDirectoryChange(e.OldFullPath, e.FullPath, WatcherChangeTypes.Renamed),
                generation);
            watcher.Deleted += (_, e) => EnqueueChange(
                new ManagedRootDirectoryChange(null, e.FullPath, WatcherChangeTypes.Deleted),
                generation);
            watcher.Created += (_, e) => EnqueueChange(
                new ManagedRootDirectoryChange(null, e.FullPath, WatcherChangeTypes.Created),
                generation);
            watcher.EnableRaisingEvents = true;

            lock (_gate)
            {
                if (_isDisposed || generation != _generation)
                {
                    DisposeNativeWatcher(watcher);
                    return;
                }

                _watcher = watcher;
                watcher = null;
            }
        }
        catch (Exception ex)
        {
            App.LogVerbose($"[ManagedRootWatcher] Native watcher unavailable for '{rootPath}': {ex.Message}");
            DisposeNativeWatcher(watcher);
        }
    }

    private void TryStartShellWatcher(string rootPath, int generation)
    {
        try
        {
            IDisposable? sub = ShellChangeNotificationService.Shared.Subscribe(
                rootPath,
                _dispatcherQueue,
                notification =>
                {
                    switch (notification.Kind)
                    {
                        case ShellFolderNotificationKind.Renamed
                            when !string.IsNullOrWhiteSpace(notification.OldPath) &&
                                 !string.IsNullOrWhiteSpace(notification.Path):
                            EnqueueChange(
                                new ManagedRootDirectoryChange(
                                    notification.OldPath,
                                    notification.Path,
                                    WatcherChangeTypes.Renamed),
                                generation);
                            break;

                        case ShellFolderNotificationKind.Deleted
                            when !string.IsNullOrWhiteSpace(notification.Path):
                            EnqueueChange(
                                new ManagedRootDirectoryChange(
                                    null,
                                    notification.Path,
                                    WatcherChangeTypes.Deleted),
                                generation);
                            break;
                    }
                });
            if (sub is null)
            {
                return;
            }

            lock (_gate)
            {
                if (_isDisposed || generation != _generation)
                {
                    sub.Dispose();
                    return;
                }

                _shellSubscription = sub;
            }
        }
        catch (Exception ex)
        {
            App.LogVerbose($"[ManagedRootWatcher] Shell subscription failed for '{rootPath}': {ex.Message}");
        }
    }

    private static void DisposeNativeWatcher(FileSystemWatcher? watcher)
    {
        if (watcher is null)
        {
            return;
        }

        try
        {
            watcher.EnableRaisingEvents = false;
        }
        catch
        {
        }

        try
        {
            watcher.Dispose();
        }
        catch
        {
        }
    }

    private void EnqueueChange(ManagedRootDirectoryChange change, int generation)
    {
        if (_isDisposed || string.IsNullOrWhiteSpace(change.FullPath))
        {
            return;
        }

        lock (_gate)
        {
            if (_isDisposed || generation != _generation || string.IsNullOrWhiteSpace(_watchedRootPath))
            {
                return;
            }

            _pending.Add(change);
        }

        if (Interlocked.Exchange(ref _restartQueued, 1) == 0 &&
            !_dispatcherQueue.TryEnqueue(RestartTimerOnUiThread))
        {
            Interlocked.Exchange(ref _restartQueued, 0);
        }
    }

    private void RestartTimerOnUiThread()
    {
        Interlocked.Exchange(ref _restartQueued, 0);
        if (_isDisposed)
        {
            return;
        }

        lock (_gate)
        {
            if (string.IsNullOrWhiteSpace(_watchedRootPath) || _pending.Count == 0)
            {
                return;
            }
        }

        _debounceTimer.Stop();
        _debounceTimer.Start();
    }

    private void OnDebounceTick(DispatcherQueueTimer sender, object args)
    {
        List<ManagedRootDirectoryChange> snapshot;
        lock (_gate)
        {
            if (_isDisposed || _pending.Count == 0 || string.IsNullOrWhiteSpace(_watchedRootPath))
            {
                return;
            }

            snapshot = [.. _pending];
            _pending.Clear();
        }

        IReadOnlyList<ManagedRootDirectoryChange> coalesced = CoalesceDirectoryChanges(snapshot);
        if (coalesced.Count > 0)
        {
            _onChanges(coalesced);
        }
    }

    /// <summary>
    /// Collapses duplicate notifications (FileSystemWatcher + ShellChangeNotify)
    /// and multi-hop renames (<c>A -> B</c> followed by <c>B -> C</c> becomes <c>A -> C</c>)
    /// while preserving multi-folder swap order when distinct folders trade names.
    /// </summary>
    internal static IReadOnlyList<ManagedRootDirectoryChange> CoalesceDirectoryChanges(
        IReadOnlyList<ManagedRootDirectoryChange> rawChanges)
    {
        if (rawChanges.Count <= 1)
        {
            return rawChanges;
        }

        var result = new List<ManagedRootDirectoryChange>(rawChanges.Count);
        foreach (ManagedRootDirectoryChange item in rawChanges)
        {
            string full = NormalizeKey(item.FullPath);
            if (string.IsNullOrEmpty(full))
            {
                continue;
            }

            if (item.ChangeType == WatcherChangeTypes.Renamed && !string.IsNullOrWhiteSpace(item.OldFullPath))
            {
                string old = NormalizeKey(item.OldFullPath);
                if (string.IsNullOrEmpty(old) || string.Equals(old, full, StringComparison.Ordinal))
                {
                    continue;
                }

                // Exact duplicate from native + shell channels.
                if (result.Any(existing =>
                        existing.ChangeType == WatcherChangeTypes.Renamed &&
                        string.Equals(existing.OldFullPath, old, StringComparison.Ordinal) &&
                        string.Equals(existing.FullPath, full, StringComparison.Ordinal)))
                {
                    continue;
                }

                // Chain A -> B followed by B -> C into A -> C when no later step reclaimed B.
                int chainIndex = result.FindLastIndex(existing =>
                    existing.ChangeType == WatcherChangeTypes.Renamed &&
                    string.Equals(existing.FullPath, old, StringComparison.OrdinalIgnoreCase));
                if (chainIndex >= 0)
                {
                    string origin = result[chainIndex].OldFullPath!;
                    result.RemoveAt(chainIndex);
                    if (!string.Equals(origin, full, StringComparison.Ordinal))
                    {
                        result.Add(new ManagedRootDirectoryChange(origin, full, WatcherChangeTypes.Renamed));
                    }

                    continue;
                }

                result.Add(new ManagedRootDirectoryChange(old, full, WatcherChangeTypes.Renamed));
                continue;
            }

            if (!result.Any(existing =>
                    existing.ChangeType == item.ChangeType &&
                    string.Equals(existing.FullPath, full, StringComparison.OrdinalIgnoreCase)))
            {
                result.Add(new ManagedRootDirectoryChange(null, full, item.ChangeType));
            }
        }

        return result;
    }

    private static string NormalizeKey(string path)
    {
        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        }
        catch
        {
            return string.Empty;
        }
    }

    public void Dispose()
    {
        if (_isDisposed)
        {
            return;
        }

        _isDisposed = true;
        Stop();
        _debounceTimer.Tick -= OnDebounceTick;
    }
}
