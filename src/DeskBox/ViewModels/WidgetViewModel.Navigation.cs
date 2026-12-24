using DeskBox.Models;
using DeskBox.Services;
using Microsoft.UI.Xaml;

namespace DeskBox.ViewModels;

public partial class WidgetViewModel
{
    private readonly SemaphoreSlim _folderNavigationGate = new(1, 1);
    private CancellationTokenSource? _folderNavigationCancellation;
    private string? _currentFolderPath;
    private string? _mappedFolderTraversalPath;

    public string? CurrentFolderPath => _currentFolderPath ?? MappedFolderPath;

    private bool _browseOnce;

    public bool IsEmbeddedFolderNavigationEnabled => _browseOnce ||
        string.Equals(
            FileWidgetFolderOpenBehaviorNames.Resolve(
                _settingsService.Settings,
                Config),
            FileWidgetFolderOpenBehaviorNames.Embedded,
            StringComparison.Ordinal);

    public bool IsAtMappedRoot => IsMappedRootPath(CurrentFolderPath);

    private bool IsMappedRootPath(string? path) =>
        PathsEqual(path, _mappedFolderTraversalPath ?? MappedFolderPath);

    // The configured open mode controls new activations. An existing child must
    // keep its way out until a root snapshot has actually replaced its contents.
    public bool CanNavigateUp => !IsAtMappedRoot &&
        !string.IsNullOrWhiteSpace(CurrentFolderPath) && !string.IsNullOrWhiteSpace(MappedFolderPath);

    internal bool IsFolderReturnPending => CanNavigateUp && !IsEmbeddedFolderNavigationEnabled;

    internal async Task<bool> BrowseFolderOnceAsync(WidgetItem item, Action beforeItemsReplaced)
    {
        if (_isDisposed || !item.IsFolder || !Items.Contains(item)) return false;
        bool previous = _browseOnce;
        _browseOnce = true;
        try
        {
            bool loaded = await NavigateIntoFolderAsync(item, beforeItemsReplaced);
            if (!loaded || IsAtMappedRoot) _browseOnce = previous;
            return loaded;
        }
        catch
        {
            _browseOnce = previous;
            throw;
        }
    }

    internal void EndTemporaryBrowse() => _browseOnce = false;
    private Task<bool>? _modeReset;

    public bool TryGetParentNavigationFolderTarget(
        out string folderPath,
        out string displayName)
    {
        folderPath = string.Empty;
        displayName = string.Empty;
        if (!CanNavigateUp ||
            string.IsNullOrWhiteSpace(CurrentFolderPath) ||
            string.IsNullOrWhiteSpace(MappedFolderPath))
        {
            return false;
        }

        try
        {
            string rootPath = GetMappedFolderTraversalPath();
            DirectoryInfo? parent = Directory.GetParent(Path.GetFullPath(CurrentFolderPath));
            if (parent is null || !FileService.IsPathUnderDirectory(parent.FullName, rootPath))
            {
                return false;
            }

            folderPath = parent.FullName;
            displayName = PathsEqual(folderPath, rootPath)
                ? (string.IsNullOrWhiteSpace(Name) ? GetFolderDisplayName(MappedFolderPath) : Name)
                : GetFolderDisplayName(folderPath);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public bool TryGetRootNavigationFolderTarget(
        out string folderPath,
        out string displayName)
    {
        folderPath = string.Empty;
        displayName = string.Empty;
        if (!CanNavigateUp || string.IsNullOrWhiteSpace(MappedFolderPath))
        {
            return false;
        }

        try
        {
            string rootPath = GetMappedFolderTraversalPath();
            if (string.IsNullOrWhiteSpace(rootPath) || PathsEqual(CurrentFolderPath, rootPath))
            {
                return false;
            }

            folderPath = rootPath;
            displayName = string.IsNullOrWhiteSpace(Name)
                ? GetFolderDisplayName(MappedFolderPath)
                : Name;
            return true;
        }
        catch
        {
            return false;
        }
    }

    public Visibility FolderNavigationVisibility =>
        CanNavigateUp
            ? Visibility.Visible
            : Visibility.Collapsed;

    public string CurrentFolderDisplayName => IsAtMappedRoot
        ? GetFolderDisplayName(MappedFolderPath)
        : GetFolderDisplayName(CurrentFolderPath);

    internal FolderNavigationSession FolderSession { get; } = new();
    private long _navigationRequest;
    private bool _recoveringLocation;

    internal IReadOnlyList<FolderLocation> FolderTrail =>
        CanNavigateUp && CurrentFolderPath is { } current && MappedFolderPath is { } root
            ? FolderNavigationSession.Trail(_mappedFolderTraversalPath ?? root, Name, current)
            : [];

    public string CurrentFolderRelativePath => FolderTrail is { Count: > 0 } trail
        ? string.Join(" › ", trail.Select(node => node.Name))
        : CurrentFolderDisplayName;

    internal Task<bool> NavigateToAncestorAsync(string path, Action prepare) =>
        FolderTrail.SkipLast(1).Any(node => PathsEqual(node.Path, path))
            ? NavigateToFolderAsync(path, allowWhenEmbeddedNavigationDisabled: IsFolderReturnPending,
                beforeItemsReplaced: prepare)
            : Task.FromResult(false);

    internal async Task<bool> NavigateHistoryAsync(bool forward, Action prepare)
    {
        while (!_isDisposed && IsEmbeddedFolderNavigationEnabled &&
               FolderSession.Peek(forward) is { } path)
        {
            long request = _navigationRequest;
            bool exists = await Task.Run(() => Directory.Exists(path));
            if (_isDisposed || request != _navigationRequest ||
                !PathsEqual(path, FolderSession.Peek(forward)))
            {
                return false;
            }
            if (!exists || PathsEqual(path, CurrentFolderPath))
            {
                FolderSession.DiscardMissing(forward, path);
                continue;
            }

            return await NavigateToFolderAsync(path, beforeItemsReplaced: prepare,
                visit: forward ? FolderVisit.Forward : FolderVisit.Back);
        }
        return false;
    }

    // Watcher notifications can arrive during a switch or after a newer user action.
    // Only recover the still-active child and never treat it as a moved mapped root.
    private async Task RecoverFolderLocationAsync(string path)
    {
        if (_isDisposed || _recoveringLocation || !CanNavigateUp ||
            _folderNavigationCancellation is not null || !PathsEqual(path, CurrentFolderPath))
        {
            return;
        }

        _recoveringLocation = true;
        try
        {
            var trail = FolderTrail;
            long request = _navigationRequest;
            for (int i = trail.Count - 2; i >= 0; --i)
            {
                if (_isDisposed || !CanNavigateUp || !PathsEqual(path, CurrentFolderPath) ||
                    request != _navigationRequest)
                {
                    return;
                }
                if (await NavigateToFolderAsync(trail[i].Path,
                    allowWhenEmbeddedNavigationDisabled: IsFolderReturnPending, visit: FolderVisit.Recovery))
                {
                    return;
                }
                request++;
            }
        }
        catch (Exception ex)
        {
            App.Log($"[FolderNavigation] Recovery failed: {ex.Message}");
        }
        finally
        {
            _recoveringLocation = false;
        }
    }

    public Task<bool> NavigateIntoFolderAsync(
        WidgetItem item,
        Action? beforeItemsReplaced = null)
    {
        ArgumentNullException.ThrowIfNull(item);
        return item.IsFolder && IsEmbeddedFolderNavigationEnabled
            ? NavigateToFolderAsync(
                item.Path,
                beforeItemsReplaced: beforeItemsReplaced)
            : Task.FromResult(false);
    }

    public async Task<bool> NavigateIntoFolderShortcutAsync(
        WidgetItem item,
        Action? beforeItemsReplaced = null)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (_isDisposed ||
            !IsEmbeddedFolderNavigationEnabled ||
            !FolderNavigationPathPolicy.IsFolderShortcutCandidate(item) ||
            !Items.Contains(item))
        {
            return false;
        }

        string shortcutPath = item.Path;
        string storedTargetPath = await _fileService
            .GetStoredShortcutTargetAsync(shortcutPath);
        if (_isDisposed ||
            !IsEmbeddedFolderNavigationEnabled ||
            !Items.Contains(item) ||
            !string.Equals(
                item.Path,
                shortcutPath,
                StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // Refresh the runtime metadata after the activation-time read. The
        // shortcut stays a file item; only its activation target is hydrated.
        item.TargetPath = storedTargetPath;
        if (!FolderNavigationPathPolicy.TryNormalizeShortcutTargetPath(
                storedTargetPath,
                out string targetPath))
        {
            return false;
        }

        return await NavigateToFolderAsync(
            targetPath,
            beforeItemsReplaced: beforeItemsReplaced);
    }

    public Task<bool> NavigateUpAsync(Action? beforeItemsReplaced = null)
    {
        if (!CanNavigateUp ||
            string.IsNullOrWhiteSpace(CurrentFolderPath) ||
            string.IsNullOrWhiteSpace(MappedFolderPath))
        {
            return Task.FromResult(false);
        }

        string rootPath = GetMappedFolderTraversalPath();
        DirectoryInfo? parent = Directory.GetParent(
            Path.GetFullPath(CurrentFolderPath));
        if (parent is null ||
            !FileService.IsPathUnderDirectory(parent.FullName, rootPath))
        {
            return Task.FromResult(false);
        }

        return NavigateToFolderAsync(
            parent.FullName,
            allowWhenEmbeddedNavigationDisabled: IsFolderReturnPending,
            beforeItemsReplaced: beforeItemsReplaced);
    }

    public async Task<bool> RefreshFolderOpenBehaviorAsync(
        Action? beforeItemsReplaced = null)
    {
        if (IsFolderReturnPending)
        {
            // A widget override and a global settings notification can arrive
            // together. They must await the same operation, not cancel each other.
            var reset = _modeReset ??= ResetFolderNavigationToMappedRootAsync(beforeItemsReplaced);
            try
            {
                await reset;
            }
            finally
            {
                if (ReferenceEquals(_modeReset, reset))
                {
                    _modeReset = null;
                }
            }
        }

        UpdateFolderNavigationPresentation();
        return !IsFolderReturnPending;
    }

    public Task<bool> ResetFolderNavigationToMappedRootAsync(
        Action? beforeItemsReplaced = null)
    {
        return string.IsNullOrWhiteSpace(MappedFolderPath)
            ? Task.FromResult(false)
            : NavigateToFolderAsync(
                MappedFolderPath,
                allowWhenEmbeddedNavigationDisabled: true,
                beforeItemsReplaced: beforeItemsReplaced);
    }

    private async Task<bool> NavigateToFolderAsync(
        string folderPath,
        bool allowWhenEmbeddedNavigationDisabled = false,
        Action? beforeItemsReplaced = null,
        FolderVisit visit = FolderVisit.New)
    {
        if (_isDisposed ||
            (!allowWhenEmbeddedNavigationDisabled &&
             !IsEmbeddedFolderNavigationEnabled) ||
            string.IsNullOrWhiteSpace(MappedFolderPath) ||
            string.IsNullOrWhiteSpace(folderPath))
        {
            return false;
        }

        long request = ++_navigationRequest;
        string mappedFolderPath = MappedFolderPath;
        string? mappedFolderTraversalPath = _mappedFolderTraversalPath;
        FolderNavigationPathResolution? resolution = await Task.Run(() =>
            FolderNavigationPathPolicy.TryResolve(
                folderPath,
                mappedFolderPath,
                mappedFolderTraversalPath,
                out FolderNavigationPathResolution resolved)
                ? resolved
                : null);
        if (_isDisposed ||
            request != _navigationRequest ||
            resolution is null ||
            !PathsEqual(MappedFolderPath, mappedFolderPath) ||
            !string.Equals(
                _mappedFolderTraversalPath,
                mappedFolderTraversalPath,
                StringComparison.OrdinalIgnoreCase) ||
            (!allowWhenEmbeddedNavigationDisabled &&
             !IsEmbeddedFolderNavigationEnabled))
        {
            return false;
        }

        string requestedPath = resolution.RequestedPath;
        string rootPath = resolution.RootPath;
        string targetPath = resolution.TargetPath;
        bool mappedRootRequested = resolution.MappedRootRequested;

        if (string.IsNullOrWhiteSpace(_mappedFolderTraversalPath))
        {
            _mappedFolderTraversalPath = rootPath;
        }

        if (PathsEqual(CurrentFolderPath, targetPath))
        {
            if (PathsEqual(requestedPath, MappedFolderPath))
            {
                _mappedFolderTraversalPath = rootPath;
                UpdateFolderNavigationPresentation();
            }

            return true;
        }

        var cancellation = new CancellationTokenSource();
        CancellationTokenSource? previous =
            Interlocked.Exchange(
                ref _folderNavigationCancellation,
                cancellation);
        previous?.Cancel();

        bool gateEntered = false;
        string previousPath = CurrentFolderPath ?? rootPath;
        string? previousMappedTraversalPath = _mappedFolderTraversalPath;
        try
        {
            await _folderNavigationGate.WaitAsync(cancellation.Token);
            gateEntered = true;
            cancellation.Token.ThrowIfCancellationRequested();

            if (mappedRootRequested)
            {
                // ConfigureFolderWatchersAsync will pass the logical path to
                // FolderWatcherService, allowing a future reconnect to follow
                // a newly selected version of the junction.
                _mappedFolderTraversalPath = rootPath;
            }

            await ConfigureFolderWatchersAsync(
                targetPath,
                cancellation.Token);
            bool loaded = await ReloadFolderContentsAsync(
                targetPath,
                cancellationToken: cancellation.Token,
                beforeItemsReplaced: () =>
                {
                    beforeItemsReplaced?.Invoke();
                    if (PathsEqual(requestedPath, MappedFolderPath))
                    {
                        _mappedFolderTraversalPath = rootPath;
                    }

                    SetCurrentFolderPath(targetPath, replacingItems: true);
                },
                allowFolderPathTransition: true);
            if (!loaded)
            {
                _mappedFolderTraversalPath = previousMappedTraversalPath;
                await ConfigureFolderWatchersAsync(previousPath);
                return false;
            }

            if (PathsEqual(CurrentFolderPath, targetPath))
            {
                FolderSession.Commit(previousPath, targetPath,
                    IsEmbeddedFolderNavigationEnabled || IsFolderReturnPending ? visit : FolderVisit.Reset);
            }
            UpdateDependentProperties();
            return true;
        }
        catch (OperationCanceledException)
        {
            if (!_isDisposed &&
                ReferenceEquals(_folderNavigationCancellation, cancellation))
            {
                _mappedFolderTraversalPath = previousMappedTraversalPath;
                SetCurrentFolderPath(previousPath);
                try
                {
                    await ConfigureFolderWatchersAsync(previousPath);
                }
                catch
                {
                }
            }

            return false;
        }
        catch (Exception ex)
        {
            App.Log(
                $"[FolderNavigation] Failed widget={Config.Id} " +
                $"target='{targetPath}': {ex}");
            _mappedFolderTraversalPath = previousMappedTraversalPath;
            SetCurrentFolderPath(previousPath);
            try
            {
                await ConfigureFolderWatchersAsync(previousPath);
            }
            catch
            {
            }

            return false;
        }
        finally
        {
            if (gateEntered)
            {
                _folderNavigationGate.Release();
            }

            Interlocked.CompareExchange(
                ref _folderNavigationCancellation,
                null,
                cancellation);
            cancellation.Dispose();
        }
    }

    private string ResolveCurrentFolderForMappedRoot()
    {
        if (string.IsNullOrWhiteSpace(MappedFolderPath))
        {
            return string.Empty;
        }

        bool wasAtMappedRoot = PathsEqual(
            _currentFolderPath,
            _mappedFolderTraversalPath ?? MappedFolderPath);
        string rootPath;
        if (TryResolveMappedFolderTraversalPath(out string resolvedRootPath))
        {
            rootPath = resolvedRootPath;
            _mappedFolderTraversalPath = rootPath;
        }
        else
        {
            // Keep a previously resolved target during a transient provider
            // failure. Falling back to the logical junction here would make
            // the subsequent watcher/read attempt hit RedirectionGuard again.
            rootPath = _mappedFolderTraversalPath ?? Path.GetFullPath(MappedFolderPath);
        }

        if (wasAtMappedRoot)
        {
            return rootPath;
        }

        if (!string.IsNullOrWhiteSpace(_currentFolderPath) &&
            Directory.Exists(_currentFolderPath) &&
            FileService.TryIsPathUnderDirectoryResolved(
                _currentFolderPath,
                rootPath,
                out bool isUnderRoot) &&
            isUnderRoot)
        {
            return Path.GetFullPath(_currentFolderPath);
        }

        return rootPath;
    }

    private string ResolveMappedFolderTraversalPath()
    {
        if (string.IsNullOrWhiteSpace(MappedFolderPath))
        {
            return string.Empty;
        }

        string logicalPath = Path.GetFullPath(MappedFolderPath);
        return TryResolveMappedFolderTraversalPath(out string traversalPath)
            ? traversalPath
            : logicalPath;
    }

    private bool TryResolveMappedFolderTraversalPath(
        out string traversalPath) => TryResolveTraversalPath(MappedFolderPath, out traversalPath);

    private static bool TryResolveTraversalPath(string? mappedPath, out string traversalPath)
    {
        traversalPath = string.Empty;
        if (string.IsNullOrWhiteSpace(mappedPath))
        {
            return false;
        }

        try
        {
            return FileService.TryResolveExistingPathForTraversal(
                Path.GetFullPath(mappedPath),
                out traversalPath);
        }
        catch
        {
            return false;
        }
    }

    private string GetMappedFolderTraversalPath()
    {
        if (!string.IsNullOrWhiteSpace(_mappedFolderTraversalPath))
        {
            return _mappedFolderTraversalPath;
        }

        _mappedFolderTraversalPath = ResolveMappedFolderTraversalPath();
        return _mappedFolderTraversalPath;
    }

    private async Task<string?> RefreshMappedRootTraversalPathAsync(
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(CurrentFolderPath) || !IsAtMappedRoot)
        {
            return CurrentFolderPath;
        }

        string previousTraversalPath = CurrentFolderPath;
        string? mapping = MappedFolderPath;
        string? refreshedRoot = await Task.Run(
            () => TryResolveTraversalPath(mapping, out string path) ? path : null, cancellationToken)
            .WaitAsync(cancellationToken);
        if (_isDisposed || previousTraversalPath != CurrentFolderPath || mapping != MappedFolderPath)
            return null;
        if (refreshedRoot is null)
        {
            // A transient ACL/offline failure must not replace a still usable
            // physical target with the logical junction path and reintroduce
            // the guarded traversal on the next refresh.
            App.LogVerbose(
                $"[FolderNavigation] Mapped root could not be resolved; retaining '{CurrentFolderPath}'");
            return CurrentFolderPath;
        }

        _mappedFolderTraversalPath = refreshedRoot;
        if (!PathsEqual(previousTraversalPath, refreshedRoot))
        {
            if (WidgetPathRebaseHelper.RebaseFolderTree(
                    Config,
                    previousTraversalPath,
                    refreshedRoot,
                    rebaseMappedFolderPath: false))
            {
                ApplyStackSettings();
                _settingsService.UpdateWidget(Config, notifySubscribers: false);
                _settingsService.SaveDebounced(notifySubscribers: false);
            }
            SetCurrentFolderPath(refreshedRoot);
            await ConfigureFolderWatchersAsync(
                refreshedRoot,
                cancellationToken);
        }
        else
        {
            UpdateFolderNavigationPresentation();
        }

        return !_isDisposed && PathsEqual(CurrentFolderPath, refreshedRoot) ? CurrentFolderPath : null;
    }

    private void SetCurrentFolderPath(string? folderPath, bool replacingItems = false)
    {
        string? normalized = string.IsNullOrWhiteSpace(folderPath)
            ? null
            : Path.GetFullPath(folderPath);
        if (string.Equals(
                _currentFolderPath,
                normalized,
                StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _currentFolderPath = normalized;
        if (IsAtMappedRoot) _browseOnce = false;
        ScheduleStackDateBoundaryRefresh();
        if (replacingItems) ResetRenderWindow(leavingDirectory: true);
        else ResetRenderWindow();
        UpdateFolderNavigationPresentation();
    }

    private void UpdateFolderNavigationPresentation()
    {
        FolderSession.Bind(IsEmbeddedFolderNavigationEnabled || IsFolderReturnPending
            ? _mappedFolderTraversalPath ?? MappedFolderPath
            : null);
        OnPropertyChanged(nameof(CurrentFolderPath));
        OnPropertyChanged(nameof(IsEmbeddedFolderNavigationEnabled));
        OnPropertyChanged(nameof(IsAtMappedRoot));
        OnPropertyChanged(nameof(CanNavigateUp));
        OnPropertyChanged(nameof(IsFolderReturnPending));
        OnPropertyChanged(nameof(FolderNavigationVisibility));
        OnPropertyChanged(nameof(CurrentFolderDisplayName));
        OnPropertyChanged(nameof(CurrentFolderRelativePath));
        OnPropertyChanged(nameof(EffectiveSortMode));
        OnPropertyChanged(nameof(EffectiveSortDescending));
        OnPropertyChanged(nameof(SortModeLabel));
    }

    private string GetFolderDisplayName(string? folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath))
        {
            return _localizationService.T("Common.CurrentLocation");
        }

        var (userDesktop, publicDesktop) = FileService.GetDesktopPaths();
        if (PathsEqual(folderPath, userDesktop) ||
            PathsEqual(folderPath, publicDesktop))
        {
            return _localizationService.T("Common.Desktop");
        }

        string normalized = Path.TrimEndingDirectorySeparator(
            Path.GetFullPath(folderPath));
        string name = Path.GetFileName(normalized);
        return string.IsNullOrWhiteSpace(name) ? normalized : name;
    }

    private static bool PathsEqual(string? first, string? second)
    {
        if (string.IsNullOrWhiteSpace(first) ||
            string.IsNullOrWhiteSpace(second))
        {
            return false;
        }

        try
        {
            return string.Equals(
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(first)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(second)),
                StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }
}
