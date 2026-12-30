using DeskBox.Controls;
using DeskBox.Controls.WidgetContents;
using DeskBox.Features.Search;
using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Platform;
using DeskBox.Services;
using DeskBox.Services.DragDrop;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.System;

namespace DeskBox.Views;

public sealed partial class SearchPopupWindow
{
    // The native menu runs in a separate process. Keep the popup alive through
    // the proxy's activation and the handoff to the host-owned rename dialog.
    private bool _resultShellMenuOpen;

    private FileItemMenuActions CreateResultFileMenuActions(
        SearchFileMenuSelection selection, FileMenuPreferences preferences, Win32Helper.POINT cursor, bool canElevate)
    {
        SearchResultItem item = selection.Results[0];
        bool single = selection.Files.Length == 1;
        long revision = _resultInputRevision;
        bool IsCurrent() => revision == _resultInputRevision && _viewModel.CanUseSelection(selection.Results);
        Task Run(Func<Task> execute) => IsCurrent() ? execute() : Task.CompletedTask;
        bool writableParent = selection.CommonParent is { } parent &&
            !StoreVirtualizedPathPolicy.IsWriteBlockedDestination(parent);
        return new FileItemMenuActions(
            Localize: _localizationService.T,
            OpenItemAsync: _ =>
            {
                if (IsCurrent() && _viewModel.ExecuteItem(item)) AutoHidePopup();
                return Task.CompletedTask;
            },
            CopySelectionToClipboardAsync: cut => Run(() => CopyResultFilesAsync(selection.Paths,
                cut ? DataPackageOperation.Move : DataPackageOperation.Copy)),
            RenameItemAsync: _ => Run(() => RenameFileSystemItemAsync(item)),
            CopySelectedPathsToClipboard: () => { if (IsCurrent()) CopyResultPathsToClipboard(selection.Paths); },
            ShowInExplorer: file => { if (IsCurrent()) ShellLaunchService.FireAndForgetRevealInExplorer(file.Path); },
            ShowProperties: _ =>
            {
                _restoreResultFocusAfterFlyout = false;
                if (IsCurrent()) ShowFileSystemItemProperties(item);
            },
            DeleteItemsAsync: _ =>
            {
                _restoreResultFocusAfterFlyout = false;
                return Run(() => single ? DeleteFileSystemItemAsync(item)
                    : DeleteFileSystemItemsCoreAsync(selection.Paths, clearMultiSelectionOnSuccess: true));
            },
            GetSelectedItems: () => selection.Files,
            ShowSystemContextMenuAsync: _ => Run(() => ShowResultSystemMenuAsync(item, cursor)),
            CanRunAsAdministrator: _ => canElevate,
            RunAsAdministratorAsync: _ =>
            {
                if (IsCurrent()) QueueRunItemAsAdministrator(item, hideOnLaunch: true);
                return Task.CompletedTask;
            },
            GetOpenWithMenuItems: file => FileOpenWithMenuBuilder.Build(
                file, RootGrid, _localizationService.T("Widget.OpenWith.ChooseApp"),
                async () =>
                {
                    if (IsCurrent() &&
                        !await ShellLaunchService.ShowChooseAppDialogAsync(_hwnd, file.Path))
                        ShowResultMenuFailure();
                }, ShowResultMenuFailure, canInvoke: IsCurrent),
            CanExtractArchive: file => writableParent && IsZipFile(file),
            ExtractArchiveAsync: file => Run(() => RunResultFileOperationAsync(() => ArchiveZipService.ExtractAllAsync(file.Path))),
            CanCompressSelection: files => writableParent && !(single && IsZipFile(files[0])),
            CompressSelectionAsync: (_, format) =>
                Run(() => RunResultFileOperationAsync(() => ArchiveZipService.CompressAsync(selection.Paths, format))),
            CreateItemShortcutAsync: writableParent ? file => Run(() => CreateResultShortcutAsync(file)) : null,
            AcquireMenuCloseRenameHandoff: () =>
            {
                _restoreResultFocusAfterFlyout = false;
                return null;
            },
            Preferences: preferences,
            CanPasteFiles: () => CanPasteIntoResultFolder(item.DetailPath!),
            PasteIntoFolderAsync: folder => Run(() => RunResultFileOperationAsync(() => PasteIntoResultFolderAsync(folder.Path))),
            ShareAsync: files => Run(() => RunResultFileOperationAsync(() => ShareResultFilesAsync(files), refresh: false)),
            CanInvokeExtension: _ => IsCurrent(),
            OnShellFailure: ShowResultMenuFailure)
        {
            AdditionalCommands = single ? GetResultFileCommands(item) : [],
            OpenSelectionAsync = () => OpenSelectedItemsWithGuardAsync(selection.Results),
            RunArchiveCommandAsync = writableParent
                ? (plan, action, files) => Run(() => RunResultArchiveCommandAsync(plan, action, files)) : null
        };
    }

    // These accelerators apply only with keyboard focus in the result list.
    private bool TryHandleResultFileKey(VirtualKey key)
    {
        if (HasOpenModalOrContextPopup() || ImeCompositionGuard.IsComposingOrWithinGrace() ||
            Win32Helper.IsKeyPressed(VirtualKey.Menu) || Win32Helper.IsKeyPressed(VirtualKey.Shift))
            return false;

        var selected = _multiSelectedItems.Count > 0
            ? _viewModel.CurrentResults.Where(_multiSelectedItems.Contains).ToArray()
            : _viewModel.SelectedItem is { } item ? [item] : Array.Empty<SearchResultItem>();
        if ((_multiSelectedItems.Count > 0 && selected.Length != _multiSelectedItems.Count) ||
            !_viewModel.CanUseSelection(selected) || !SearchFileMenuSelection.CanSelect(selected) ||
            (key == VirtualKey.F2 && selected.Length != 1) ||
            (key == VirtualKey.V && (selected is not [{ Kind: SearchResultKind.Folder }] ||
                !CanPasteIntoResultFolder(selected[0].DetailPath!))))
            return false;

        _ = ExecuteResultFileKeyAsync(key, selected);
        return true;
    }

    private bool IsFileRequestCurrent(int generation, SearchResultItem[] items, bool multi) =>
        _viewModel.CanUseSelection(items) && !HasOpenModalOrContextPopup() &&
        _fileRequests.Matches(generation, items, multi, _viewModel.SelectedItem, _multiSelectedItems);

    private async Task ExecuteResultFileKeyAsync(VirtualKey key, SearchResultItem[] selected, bool copyPaths = false)
    {
        int generation = _fileRequests.Begin();
        bool multi = _multiSelectedItems.Count > 0;
        uint sequence = ClipboardPlatformInterop.GetClipboardSequenceNumber();
        try
        {
            bool available = await SearchFileMenuSelection.CheckAsync(selected);
            if (!IsFileRequestCurrent(generation, selected, multi)) return;
            if (!available)
            {
                ShowResultMenuFailure();
                return;
            }

            if (key is VirtualKey.C or VirtualKey.X or VirtualKey.V &&
                sequence != ClipboardPlatformInterop.GetClipboardSequenceNumber()) return;
            string[] paths = selected.Select(item => item.DetailPath!).ToArray();
            switch (key)
            {
                case VirtualKey.C when copyPaths:
                    CopyResultPathsToClipboard(paths);
                    break;
                case VirtualKey.C:
                case VirtualKey.X:
                    await CopyResultFilesAsync(paths, key == VirtualKey.C ? DataPackageOperation.Copy : DataPackageOperation.Move);
                    break;
                case VirtualKey.Delete:
                    await DeleteFileSystemItemsCoreAsync(paths, clearMultiSelectionOnSuccess: true);
                    break;
                case VirtualKey.F2:
                    await RenameFileSystemItemAsync(selected[0], alreadyChecked: true);
                    break;
                case VirtualKey.V:
                    await RunResultFileOperationAsync(() => IsFileRequestCurrent(generation, selected, multi)
                        ? PasteIntoResultFolderAsync(paths[0], sequence) : Task.CompletedTask);
                    break;
            }
        }
        catch (Exception ex)
        {
            App.Log($"[SearchPopup] File command failed: {ex.Message}");
            if (_fileRequests.IsCurrent(generation)) ShowResultMenuFailure();
        }
    }

    private async Task ShowResultSystemMenuAsync(SearchResultItem item, Win32Helper.POINT cursor)
    {
        if (_resultShellMenuOpen || !CanActivateResult(item) || string.IsNullOrWhiteSpace(item.DetailPath))
            return;

        _restoreResultFocusAfterFlyout = false;
        _resultShellMenuOpen = true;
        long revision = _resultInputRevision;
        try
        {
            string path = StoreVirtualizedPathPolicy.ResolveOutboundShellSourcePath(item.DetailPath);
            var result = await ShellContextMenuProxy.ShowAsync(path, cursor.X, cursor.Y, _localizationService.T("Common.Rename"));
            if (revision != _resultInputRevision || !CanActivateResult(item)) return;
            if (result == ShellContextMenuProxy.MenuResult.CustomRename)
                await RenameFileSystemItemAsync(item);
            else if (result == ShellContextMenuProxy.MenuResult.Invoked)
                await RefreshResultsAfterFileOperationAsync(revision);
            else if (result != ShellContextMenuProxy.MenuResult.Cancelled)
                ShowResultMenuFailure();
        }
        catch (Exception ex)
        {
            App.Log($"[SearchPopup] Shell menu failed: {ex.Message}");
            ShowResultMenuFailure();
        }
        finally
        {
            _resultShellMenuOpen = false;
        }
    }

    private static bool IsZipFile(WidgetItem file) =>
        !file.IsFolder && file.Path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);

    private Task CreateResultShortcutAsync(WidgetItem file) => RunResultFileOperationAsync(() =>
    {
        string description = _localizationService.T("Widget.CreateShortcut");
        return Task.Run(() => FileSurfaceContent.CreateShortcutNextToItem(file, description));
    });

    private async Task ShareResultFilesAsync(IReadOnlyList<WidgetItem> files)
    {
        var storage = new List<IStorageItem>(files.Count);
        foreach (WidgetItem file in files)
        {
            string path = StoreVirtualizedPathPolicy.ResolveOutboundShellSourcePath(file.Path);
            storage.Add(await StorageFile.GetFileFromPathAsync(path));
        }

        if (IsPopupVisible && !_isWindowClosed)
            await FileShareInterop.ShowAsync(_hwnd, storage);
    }

    private static bool CanPasteIntoResultFolder(string destination) =>
        !StoreVirtualizedPathPolicy.IsWriteBlockedDestination(destination) &&
        (ShellClipboardHelper.HasFileDropList() || ClipboardAccess.TryGetContent() is { } package &&
            ClipboardAccess.Contains(package, StandardDataFormats.StorageItems));

    private async Task PasteIntoResultFolderAsync(string destination, uint? expectedSequence = null)
    {
        var fileService = CurrentApp?.FileService;
        uint sequence = ClipboardPlatformInterop.GetClipboardSequenceNumber();
        if (fileService is null || (expectedSequence.HasValue && expectedSequence.Value != sequence)) return;
        long revision = _resultInputRevision;
        var (paths, cut) = await ShellClipboardHelper.ReadFileDropListAsync();
        if (paths.Length == 0 && ClipboardAccess.TryGetContent() is { } package &&
            ClipboardAccess.Contains(package, StandardDataFormats.StorageItems))
        {
            var items = await ClipboardAccess.ReadFilesAsync(package);
            paths = items.Select(item => item.Path).Where(Path.IsPathFullyQualified)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            cut = ClipboardAccess.Inspect(() => package.RequestedOperation.HasFlag(DataPackageOperation.Move), false);
        }
        if (paths.Length == 0 || sequence != ClipboardPlatformInterop.GetClipboardSequenceNumber()) return;

        bool move = cut && await Task.Run(() =>
            FileSurfaceContent.ResolveSafePasteMoveFlag(true, false, PathOriginClassifier.ClassifySources(paths)) &&
            !DriveMediaInterop.IsProtectedDragOutSource(paths) &&
            !StoreVirtualizedPathPolicy.IsCopyOnlyVirtualizedSource(paths));
        if (!await Task.Run(() => Directory.Exists(destination)) ||
            !IsCurrentResultInput(revision) ||
            sequence != ClipboardPlatformInterop.GetClipboardSequenceNumber()) return;
        var completed = await fileService.TransferItemsWithResultAsync(
            paths, destination, move, useShellProgress: true, ownerWindowHandle: _hwnd);
        if (move && completed.Count == paths.Length && sequence != 0 &&
            sequence == ClipboardPlatformInterop.GetClipboardSequenceNumber())
            _ = ShellClipboardHelper.TryClearClipboard(sequence);
    }

    private Task RunResultArchiveCommandAsync(ArchiveMenuPlan plan, ArchiveAction action,
        IReadOnlyList<WidgetItem> files) => RunResultFileOperationAsync(async () =>
    {
        long revision = _resultInputRevision;
        if (!plan.StillMatches(files)) return;
        string? destination = null;
        if (action == ArchiveAction.ExtractTo)
        {
            destination = await FolderPickerService.PickFolderAsync(_hwnd, "Widget.Archive.ExtractTo");
            if (string.IsNullOrWhiteSpace(destination) || !IsCurrentResultInput(revision)) return;
            StoreVirtualizedPathPolicy.ThrowIfWriteBlockedDestination(destination);
        }

        bool installed = await Task.Run(() => File.Exists(plan.Tool.Executable));
        if (!IsCurrentResultInput(revision)) return;
        if (!installed)
        {
            ArchiveToolCatalog.Invalidate();
            if (action == ArchiveAction.Zip)
                await ArchiveZipService.CompressAsync(plan.Paths, ArchiveCompressionFormat.Zip);
            else if (action == ArchiveAction.ExtractNamed && files.Count == 1 && IsZipFile(files[0]))
                await ArchiveZipService.ExtractAllAsync(files[0].Path);
            else
                ShowResultMenuFailure();
            return;
        }

        await Task.Run(() => ArchiveToolRunner.RunAsync(plan, action, destination, CancellationToken.None));
    });

    private async Task RunResultFileOperationAsync(Func<Task> action, bool refresh = true)
    {
        long revision = _resultInputRevision;
        try
        {
            await Task.Yield();
            if (!IsCurrentResultInput(revision)) return;
            await action();
            if (refresh && IsCurrentResultInput(revision))
                await RefreshResultsAfterFileOperationAsync(revision);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            App.Log($"[SearchPopup] File menu operation failed: {ex.Message}");
            if (IsCurrentResultInput(revision)) ShowResultMenuFailure();
        }
    }

    private void ShowResultMenuFailure()
    {
        if (IsPopupVisible && !_isWindowClosed)
            ShowTransientStatus(_localizationService.T("Search.Action.FileOperationFailed"));
    }
}
