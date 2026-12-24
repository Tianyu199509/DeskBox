using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Platform;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Diagnostics;
using System.IO.Enumeration;
using System.Runtime.InteropServices;
using Windows.Storage;
using System.Collections.Concurrent;

namespace DeskBox.Services;

internal enum FolderSnapshotStatus
{
    SuccessWithItems,
    SuccessEmpty,
    Partial,
    Unavailable,
    AccessDenied,

    // Kept as a source-compatible alias for callers that only need to express
    // a successful (possibly non-empty) snapshot. New code should use the two
    // explicit success states above.
    Complete = SuccessWithItems
}

internal enum FolderEntryRefreshStatus
{
    Available,
    NotFound,
    Filtered,
    Unavailable,
    AccessDenied
}

internal enum SteamGameInstallState
{
    Installed,
    NotInstalled,
    Unknown
}

internal sealed record FolderPathSnapshot(
    FolderSnapshotStatus Status,
    IReadOnlySet<string> Paths);

internal sealed record FolderEnumerationResult(
    FolderSnapshotStatus Status,
    IReadOnlyList<WidgetItem> Items);

internal static class FolderSnapshotStatusPolicy
{
    public static bool IsSuccessful(FolderSnapshotStatus status) =>
        status is FolderSnapshotStatus.SuccessWithItems or
            FolderSnapshotStatus.SuccessEmpty;
}

/// <summary>
/// Provides file system operations: enumerate files, resolve shortcuts, get icons.
/// </summary>
public sealed partial class FileService
{
    private const string UnsafeFolderTransferFallbackMessage =
        "A folder cannot be copied or moved into itself or one of its subfolders.";
    private static readonly TimeSpan ShortcutMetadataTimeout =
        TimeSpan.FromMilliseconds(1500);
    internal const int MaxShellKindCacheEntries = 4096;
    private readonly LocalizationService? _localizationService;
    private static readonly ConcurrentDictionary<string, string> s_shellKindCache =
        new(StringComparer.OrdinalIgnoreCase);
    private static readonly Queue<string> s_shellKindCacheOrder = new();
    private static readonly object s_shellKindCacheGate = new();
    internal sealed record TransferOperation(
        string SourcePath,
        string DestinationPath,
        bool SourceIsDirectory = false)
    {
        internal Func<bool>? VerifyBeforeMove { get; init; }

        internal void ValidateReplay()
        {
            if (VerifyBeforeMove?.Invoke() == false)
                throw new IOException("The recorded source or destination has changed.");
        }
    }

    private sealed record FileSystemEntrySnapshot(
        string Path,
        string Name,
        bool IsFolder,
        bool IsShortcut,
        long? FileSize,
        DateTime? CreatedAt,
        DateTime? LastModified,
        int? FolderItemCount,
        bool IsFiltered = false,
        long LastWriteTimeUtcTicks = 0,
        bool IsCloudUnhydrated = false,
        bool IsReparsePoint = false);

    /// <summary>
    /// A source file that a directory move copied to the destination, with
    /// its size and write time captured BEFORE the copy started. Cleanup may
    /// only delete files whose current state still matches this record; a
    /// mismatch means someone wrote to the source mid-move and aborts the
    /// cleanup before anything is deleted.
    /// </summary>
    internal readonly record struct CopiedSourceFileRecord(
        string SourceFilePath,
        long Length,
        DateTime LastWriteTimeUtc,
        FileTransferSourceIdentity? Identity,
        string DestinationFilePath = "");

    /// <summary>
    /// A destination file this operation created, with the object identity
    /// captured from its own CreateNew handle. Partial-copy cleanup may
    /// only delete paths whose current object still matches this record —
    /// a foreign file dropped into the tree mid-copy fails the check and
    /// survives.
    /// </summary>
    internal readonly record struct CopiedDestinationFileRecord(
        string DestinationFilePath,
        FileTransferSourceIdentity? Identity);

    public sealed record FileTransferPlan(string SourcePath, string DestinationPath)
    {
        internal Func<bool>? VerifyBeforeMove { get; init; }
    }

    public enum FileTransferConflictPolicy
    {
        KeepBoth,
        AskUser
    }

    internal sealed class FileTransferBatchResult(
        IReadOnlyList<FileTransferResult> completed,
        IReadOnlySet<string> skippedSourcePaths) : IReadOnlyList<FileTransferResult>
    {
        internal IReadOnlySet<string> SkippedSourcePaths { get; } = skippedSourcePaths;
        public int Count => completed.Count;
        public FileTransferResult this[int index] => completed[index];
        public IEnumerator<FileTransferResult> GetEnumerator() => completed.GetEnumerator();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    public sealed record FileTransferResult(string SourcePath, string DestinationPath)
    {
        internal IReadOnlyList<FileTransferResult>? MergedLeafResults { get; init; }
        internal bool HadOverwrite { get; init; }
        internal bool FreshFolderCopy { get; init; }
        // Display metadata may follow a completed move. Never use these
        // observations as permission to overwrite, delete, or replay a file.
        internal IReadOnlyList<(FileTransferSourceIdentity Source, FileTransferSourceIdentity Destination)>? MovedIdentities { get; init; }
        internal HistoryStamp? WrittenStamp { get; init; }
        internal FolderCopyReceipt? CopiedTree { get; init; }

        internal FileTransferResult WithCopyReceipt()
        {
            if (HadOverwrite || MergedLeafResults is not null) return this;
            return this with
            {
                WrittenStamp = ReadHistoryStamp(DestinationPath),
                CopiedTree = Directory.Exists(DestinationPath) ? FolderCopyReceipt.Capture(DestinationPath) : null
            };
        }
    }

    public interface IFileTransferWithCompletedResults
    {
        IReadOnlyList<FileTransferResult> CompletedResults { get; }
    }

    public sealed class FileTransferSourceCleanupException : IOException,
        IFileTransferWithCompletedResults
    {
        internal FileTransferSourceCleanupException(
            string sourcePath,
            string destinationPath,
            Exception innerException)
            : base(
                "The files were copied successfully, but source cleanup did " +
                "not finish. The complete destination was kept to protect " +
                "the data.",
                innerException)
        {
            CompletedResults =
            [
                new FileTransferResult(sourcePath, destinationPath)
            ];
        }

        public IReadOnlyList<FileTransferResult> CompletedResults { get; }
    }

    /// <summary>
    /// A directory move's partial-copy cleanup could not remove every
    /// destination object this operation created: files are stranded at
    /// the destination. This must propagate past the per-item retry/skip
    /// decision — a "skip" answer would leave an unrecorded partial tree
    /// behind and the caller would report the batch as merely skipped.
    /// </summary>
    public sealed class FileTransferDestinationCleanupException : IOException
    {
        internal FileTransferDestinationCleanupException(
            string sourceDirectory,
            string destinationDirectory,
            Exception copyFailure,
            int strandedFileCount)
            : base(
                $"The directory move failed and its partial destination at " +
                $"'{destinationDirectory}' could not be fully cleaned " +
                $"({strandedFileCount} file(s) remain).",
                copyFailure)
        {
            SourceDirectory = sourceDirectory;
            DestinationDirectory = destinationDirectory;
            StrandedFileCount = strandedFileCount;
        }

        public string SourceDirectory { get; }

        public string DestinationDirectory { get; }

        public int StrandedFileCount { get; }
    }

    public sealed class FileTransferSourceChangedException : IOException,
        IFileTransferWithCompletedResults
    {
        internal FileTransferSourceChangedException(
            string sourcePath,
            string destinationPath)
            : base(
                "The source folder changed while its files were being " +
                "copied. Nothing was deleted; both copies were kept to " +
                "protect the data.")
        {
            CompletedResults =
            [
                new FileTransferResult(sourcePath, destinationPath)
            ];
        }

        public IReadOnlyList<FileTransferResult> CompletedResults { get; }
    }

    public sealed class FileTransferCanceledException : OperationCanceledException,
        IFileTransferWithCompletedResults
    {
        internal FileTransferCanceledException(
            IReadOnlyList<FileTransferResult> completedResults,
            CancellationToken cancellationToken)
            : base(
                "The Windows file operation was canceled after completing " +
                $"{completedResults.Count} item(s).",
                innerException: null,
                cancellationToken)
        {
            CompletedResults = completedResults;
        }

        public IReadOnlyList<FileTransferResult> CompletedResults { get; }
    }

    /// <summary>
    /// The caller's decision for one failed transfer item: run the same
    /// operation again, leave the source untouched and continue with the
    /// next item, or stop the whole batch.
    /// </summary>
    public enum FileTransferItemAction
    {
        Retry,
        Skip,
        Abort
    }

    /// <summary>
    /// One transfer item that failed, handed to the item-error callback so an
    /// interactive caller can ask the user for a retry/skip/abort decision.
    /// </summary>
    public sealed record FileTransferItemError(
        string SourcePath,
        string DestinationPath,
        Exception Exception);

    /// <summary>
    /// Why one transfer item could not move, classified so the UI can pick a
    /// localized reason instead of showing a raw (English) OS message.
    /// </summary>
    public enum FileTransferItemErrorKind
    {
        Unknown,
        InUse,
        AccessDenied,
        NotFound,
        DiskFull,
        PathTooLong
    }

    /// <summary>
    /// One item the caller chose to skip: it still exists at the source and
    /// never reached the destination. <see cref="Detail"/> keeps the raw
    /// exception text for diagnostics; <see cref="ErrorKind"/> drives the
    /// localized user-facing reason.
    /// </summary>
    public sealed record FileTransferSkippedItem(
        string SourcePath,
        string DestinationPath,
        FileTransferItemErrorKind ErrorKind,
        string Detail);

    /// <summary>
    /// Maps an item-level transfer failure to a coarse error kind. Unwraps
    /// the partial-failure wrapper so the real cause (e.g. a locked file's
    /// sharing violation) drives the classification.
    /// </summary>
    internal static FileTransferItemErrorKind ClassifyTransferError(Exception exception)
    {
        Exception inner =
            exception is FileTransferPartialFailureException { InnerException: { } partialInner }
                ? partialInner
                : exception;
        // Normalize to a raw Win32 error code: exceptions raised by the
        // runtime carry HRESULT_FROM_WIN32 (0x8007xxxx) while parts of this
        // service construct IOException(msg, rawWin32Code) directly.
        int hresult = inner.HResult;
        int win32 =
            (hresult & unchecked((int)0xFFFF0000)) == unchecked((int)0x80070000)
                ? hresult & 0xFFFF
                : hresult is >= 0 and <= 0xFFFF
                    ? hresult
                    : -1;
        return inner switch
        {
            PathTooLongException => FileTransferItemErrorKind.PathTooLong,
            FileNotFoundException or DirectoryNotFoundException =>
                FileTransferItemErrorKind.NotFound,
            UnauthorizedAccessException => FileTransferItemErrorKind.AccessDenied,
            _ => win32 switch
            {
                // ERROR_SHARING_VIOLATION / ERROR_LOCK_VIOLATION
                0x20 or 0x21 => FileTransferItemErrorKind.InUse,
                // ERROR_ACCESS_DENIED
                0x05 => FileTransferItemErrorKind.AccessDenied,
                // ERROR_FILE_NOT_FOUND / ERROR_PATH_NOT_FOUND
                0x02 or 0x03 => FileTransferItemErrorKind.NotFound,
                // ERROR_DISK_FULL / ERROR_HANDLE_DISK_FULL
                0x70 or 0x27 => FileTransferItemErrorKind.DiskFull,
                // ERROR_FILENAME_EXCED_RANGE
                0xCE => FileTransferItemErrorKind.PathTooLong,
                _ => FileTransferItemErrorKind.Unknown
            }
        };
    }

    public sealed class FileTransferPartialFailureException : IOException,
        IFileTransferWithCompletedResults
    {
        internal FileTransferPartialFailureException(
            IReadOnlyList<FileTransferResult> completedResults,
            Exception? innerException = null)
            : base(
                "The Windows file operation completed only part of the " +
                $"request ({completedResults.Count} item(s) completed).",
                innerException)
        {
            CompletedResults = completedResults;
        }

        public IReadOnlyList<FileTransferResult> CompletedResults { get; }
    }

    private const uint ShellDeleteRecycleOnDelete = 0x00080000;
    private const uint ShellDeleteWantNukeWarning = 0x4000;
    private const uint ShellDeleteShowElevationPrompt = 0x00040000;
    private const uint ShellDeleteNoConfirmation = 0x0010;
    private const uint ShellDeleteNoErrorUi = 0x0400;
    private const uint ShellDeleteSilent = 0x0004;

    public FileService(LocalizationService? localizationService = null)
    {
        _localizationService = localizationService;
    }

    /// <summary>
    /// Tracks active copy and move operations for all file surfaces that share
    /// this service instance. The registry is UI-only state and never owns a
    /// filesystem handle.
    /// </summary>
    public FileTransferSessionRegistry TransferSessions { get; } = new();

    /// <summary>
    /// Enumerate all files and folders in a directory and create WidgetItem models.
    /// </summary>
    public async Task<List<WidgetItem>> EnumerateDirectoryAsync(
        string directoryPath,
        bool hideShortcutArrowOverlay = false,
        bool showImageFilesAsIcons = false,
        bool showFileExtensions = false,
        bool hideShortcutExtensionWhenShowingFileExtensions = true,
        bool loadIcons = true,
        bool loadFolderItemCounts = true)
    {
        using var perfScope = PerformanceLogger.Measure("FileService.EnumerateDirectory", $"path={directoryPath}");
        var items = new List<WidgetItem>();

        if (!TryResolveExistingPathForTraversal(
                directoryPath,
                out string normalizedDirectoryPath))
        {
            return items;
        }

        var entries = await Task.Run(() => EnumerateEntrySnapshots(
            normalizedDirectoryPath,
            loadFolderItemCounts));

        int sortOrder = 0;
        foreach (var entry in entries)
        {
            var item = await CreateWidgetItemAsync(
                entry,
                hideShortcutArrowOverlay,
                showImageFilesAsIcons,
                showFileExtensions,
                hideShortcutExtensionWhenShowingFileExtensions,
                loadIcons,
                loadShortcutTarget: true);
            item.SortOrder = sortOrder++;
            items.Add(item);
        }

        return items;
    }

    internal async Task<FolderEnumerationResult> EnumerateDirectoryForRefreshAsync(
        string directoryPath,
        bool hideShortcutArrowOverlay = false,
        bool showImageFilesAsIcons = false,
        bool showFileExtensions = false,
        bool hideShortcutExtensionWhenShowingFileExtensions = true,
        bool loadIcons = false,
        bool loadFolderItemCounts = false)
    {
        if (!TryResolveExistingPathForTraversal(directoryPath, out string normalizedRoot))
        {
            return new FolderEnumerationResult(FolderSnapshotStatus.Unavailable, []);
        }

        // One directory-stream pass returns names, attributes, sizes, and
        // timestamps together on NTFS. The previous implementation listed
        // bare paths first and then re-stat'ed every entry five to six times,
        // which dominated large-folder load time (measured ~226 ms for 2088
        // items, roughly 0.1 ms per item).
        (List<FileSystemEntrySnapshot> Entries, FolderSnapshotStatus Status) enumeration =
            await Task.Run(() => EnumerateSnapshotsFromDirectoryStream(
                normalizedRoot,
                loadFolderItemCounts));
        if (!FolderSnapshotStatusPolicy.IsSuccessful(enumeration.Status))
        {
            return new FolderEnumerationResult(enumeration.Status, []);
        }

        // Stability pass, same contract as before: entries that changed
        // between the two passes mark the view partial instead of silently
        // showing a torn snapshot. Both sets are unfiltered; hidden entries
        // participate in the comparison and are dropped when items build.
        FolderPathSnapshot after = await CaptureDirectChildSnapshotAsync(directoryPath);
        bool partial = !FolderSnapshotStatusPolicy.IsSuccessful(after.Status) ||
            !after.Paths.SetEquals(enumeration.Entries.Select(static entry => entry.Path));

        var items = new List<WidgetItem>(enumeration.Entries.Count);
        var entries = enumeration.Entries;
        entries.RemoveAll(static entry => entry.IsFiltered);
        // NTFS often supplies a naturally sorted stream. Check it in linear
        // time; keep stable ordering of ties when the provider did not.
        IEnumerable<FileSystemEntrySnapshot> ordered = entries;
        for (int i = 1; i < entries.Count; i++)
        {
            var left = entries[i - 1];
            var right = entries[i];
            if (left.IsFolder != right.IsFolder ? left.IsFolder :
                NaturalStringComparer.CurrentCultureIgnoreCase.Compare(left.Name, right.Name) <= 0) continue;
            ordered = entries.OrderBy(static entry => !entry.IsFolder)
                .ThenBy(static entry => entry.Name, NaturalStringComparer.CurrentCultureIgnoreCase);
            break;
        }

        foreach (var entry in ordered)
        {
            // Browsing never needs a state machine or a log message per
            // entry. The caller schedules icons once the viewport is known.
            var item = loadIcons
                ? await CreateWidgetItemAsync(entry, hideShortcutArrowOverlay, showImageFilesAsIcons,
                    showFileExtensions, hideShortcutExtensionWhenShowingFileExtensions,
                    loadIcon: true, loadShortcutTarget: false)
                : CreateSnapshotItem(entry, showFileExtensions, hideShortcutExtensionWhenShowingFileExtensions);
            item.SortOrder = items.Count;
            items.Add(item);
        }

        FolderSnapshotStatus status = partial
            ? FolderSnapshotStatus.Partial
            : items.Count == 0
                ? FolderSnapshotStatus.SuccessEmpty
                : FolderSnapshotStatus.SuccessWithItems;
        return new FolderEnumerationResult(
            status,
            items);
    }

    /// <summary>
    /// Materializes direct-child snapshots from a single NTFS directory
    /// stream. The stream already carries attributes, sizes, and timestamps,
    /// including ordinary folders. A junction needs the timestamps of its
    /// target. Do not walk and re-stat every sibling to find those junctions.
    /// </summary>
    private static (List<FileSystemEntrySnapshot> Entries, FolderSnapshotStatus Status)
        EnumerateSnapshotsFromDirectoryStream(
            string normalizedRoot,
            bool loadFolderItemCounts)
    {
        var entries = new List<FileSystemEntrySnapshot>();
        try
        {
            var enumerable = new FileSystemEnumerable<FileSystemEntrySnapshot>(
                normalizedRoot,
                (ref FileSystemEntry entry) =>
                {
                    bool isFolder = entry.IsDirectory;
                    string fullPath = entry.ToFullPath();
                    string fileName = entry.FileName.ToString();
                    // Hidden entries and desktop.ini stay in the snapshot so
                    // the stability pass compares like-for-like path sets
                    // (the plain re-enumeration does not filter); they are
                    // dropped when the visible item list is built.
                    // Stale Steam game shortcuts (.url whose game is
                    // uninstalled) are deliberately NOT filtered: opening
                    // them launches Steam's install flow, so they remain
                    // useful and must stay visible in the box.
                    bool isFiltered = !IsVisibleEntry(entry.FileName, entry.Attributes);
                    return new FileSystemEntrySnapshot(
                        fullPath,
                        isFolder
                            ? fileName
                            : Path.GetFileNameWithoutExtension(fileName),
                        isFolder,
                        ShortcutHelper.IsShortcutPath(fullPath),
                        isFolder ? null : entry.Length,
                        entry.CreationTimeUtc.LocalDateTime,
                        entry.LastWriteTimeUtc.LocalDateTime,
                        null,
                        isFiltered,
                        LastWriteTimeUtcTicks: isFolder ? 0 : entry.LastWriteTimeUtc.UtcTicks,
                        IsCloudUnhydrated: !isFolder &&
                            DriveMediaInterop.HasUnhydratedCloudFileAttributes((uint)entry.Attributes),
                        IsReparsePoint: (entry.Attributes & System.IO.FileAttributes.ReparsePoint) != 0);
                },
                new EnumerationOptions
                {
                    RecurseSubdirectories = false,
                    // An unreadable entry is tolerated; the stability pass
                    // still reports it as reduced visibility via Partial.
                    IgnoreInaccessible = true,
                    AttributesToSkip = System.IO.FileAttributes.None,
                    ReturnSpecialDirectories = false,
                });

            foreach (FileSystemEntrySnapshot entry in enumerable)
            {
                entries.Add(entry);
            }

            for (int index = 0; index < entries.Count; index++)
            {
                FileSystemEntrySnapshot entry = entries[index];
                if (!entry.IsFolder || entry.IsFiltered || (!loadFolderItemCounts && !entry.IsReparsePoint))
                {
                    continue;
                }

                string folderAccessPath = entry.Path;
                _ = TryResolveExistingPathForTraversal(entry.Path, out folderAccessPath);
                try
                {
                    int? folderItemCount = loadFolderItemCounts
                        ? CountVisibleChildren(folderAccessPath)
                        : null;
                    entries[index] = entry with
                    {
                        FolderItemCount = folderItemCount,
                        CreatedAt = Directory.GetCreationTime(folderAccessPath),
                        LastModified = Directory.GetLastWriteTime(folderAccessPath),
                    };
                }
                catch
                {
                    entries[index] = entry with
                    {
                        FolderItemCount = loadFolderItemCounts ? 0 : null,
                    };
                }
            }

            return (entries, FolderSnapshotStatus.SuccessWithItems);
        }
        catch (UnauthorizedAccessException)
        {
            return (entries, FolderSnapshotStatus.AccessDenied);
        }
        catch (System.Security.SecurityException)
        {
            return (entries, FolderSnapshotStatus.AccessDenied);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException)
        {
            return (entries, FolderSnapshotStatus.Unavailable);
        }
    }

    internal static Task<FolderPathSnapshot> CaptureDirectChildSnapshotAsync(string directoryPath)
    {
        return Task.Run(() =>
        {
            try
            {
                if (!TryResolveExistingPathForTraversal(
                        directoryPath,
                        out string normalizedRoot))
                {
                    return new FolderPathSnapshot(
                        FolderSnapshotStatus.Unavailable,
                        new HashSet<string>(StringComparer.OrdinalIgnoreCase));
                }

                var paths = Directory.EnumerateFileSystemEntries(normalizedRoot)
                    .Select(Path.GetFullPath)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                return new FolderPathSnapshot(
                    paths.Count == 0
                        ? FolderSnapshotStatus.SuccessEmpty
                        : FolderSnapshotStatus.SuccessWithItems,
                    paths);
            }
            catch (UnauthorizedAccessException)
            {
                return new FolderPathSnapshot(
                    FolderSnapshotStatus.AccessDenied,
                    new HashSet<string>(StringComparer.OrdinalIgnoreCase));
            }
            catch (System.Security.SecurityException)
            {
                return new FolderPathSnapshot(
                    FolderSnapshotStatus.AccessDenied,
                    new HashSet<string>(StringComparer.OrdinalIgnoreCase));
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException)
            {
                return new FolderPathSnapshot(
                    FolderSnapshotStatus.Unavailable,
                    new HashSet<string>(StringComparer.OrdinalIgnoreCase));
            }
        });
    }

    internal static FolderEntryRefreshStatus ClassifyDirectChild(
        FolderPathSnapshot snapshot,
        string path)
    {
        if (!FolderSnapshotStatusPolicy.IsSuccessful(snapshot.Status))
        {
            return FolderEntryRefreshStatus.Unavailable;
        }

        string normalizedPath;
        try
        {
            normalizedPath = Path.GetFullPath(path);
        }
        catch
        {
            return FolderEntryRefreshStatus.Unavailable;
        }

        if (!snapshot.Paths.Contains(normalizedPath))
        {
            return FolderEntryRefreshStatus.NotFound;
        }

        try
        {
            return ClassifyExistingEntry(
                Path.GetFileName(normalizedPath),
                File.GetAttributes(normalizedPath));
        }
        catch (UnauthorizedAccessException)
        {
            return FolderEntryRefreshStatus.AccessDenied;
        }
        catch (System.Security.SecurityException)
        {
            return FolderEntryRefreshStatus.AccessDenied;
        }
        catch (IOException)
        {
            // A path that was present in a complete parent enumeration but cannot
            // now be read is a race/provider failure, not proof of deletion.
            return FolderEntryRefreshStatus.Unavailable;
        }
    }

    /// <summary>
    /// Classifies one direct child against the live file system with a single
    /// stat, replacing the per-batch full-root enumeration the incremental
    /// refresh path used to pay. A missing final path component is the same
    /// deletion proof the complete-parent snapshot provided; a missing
    /// ancestor directory stays Unavailable so an offline watched root can
    /// never be read as a mass deletion of its children.
    /// </summary>
    internal static FolderEntryRefreshStatus ClassifyDirectChild(string path)
    {
        string normalizedPath;
        try
        {
            normalizedPath = Path.GetFullPath(path);
        }
        catch
        {
            return FolderEntryRefreshStatus.Unavailable;
        }

        try
        {
            return ClassifyExistingEntry(
                Path.GetFileName(normalizedPath),
                File.GetAttributes(normalizedPath));
        }
        catch (FileNotFoundException)
        {
            // The leaf entry itself is gone while its parent enumerated - the
            // per-path equivalent of "absent from a complete snapshot".
            return FolderEntryRefreshStatus.NotFound;
        }
        catch (DirectoryNotFoundException)
        {
            return FolderEntryRefreshStatus.Unavailable;
        }
        catch (UnauthorizedAccessException)
        {
            return FolderEntryRefreshStatus.AccessDenied;
        }
        catch (System.Security.SecurityException)
        {
            return FolderEntryRefreshStatus.AccessDenied;
        }
        catch (IOException)
        {
            // A path that cannot be read right now is a race/provider failure,
            // not proof of deletion - the same contract as the snapshot-based
            // classification.
            return FolderEntryRefreshStatus.Unavailable;
        }
    }

    /// <summary>
    /// Runs the shared display-filter classification over an entry whose
    /// attributes were just read successfully.
    /// </summary>
    private static FolderEntryRefreshStatus ClassifyExistingEntry(
        string name,
        System.IO.FileAttributes attributes)
    {
        // Stale Steam game shortcuts (.url whose game is uninstalled) are
        // deliberately NOT filtered: opening them launches Steam's install
        // flow, so they remain useful and must stay visible in the box.
        if (name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase) ||
            (attributes & System.IO.FileAttributes.Hidden) != 0)
        {
            return FolderEntryRefreshStatus.Filtered;
        }

        return FolderEntryRefreshStatus.Available;
    }

    /// <summary>
    /// Async wrapper for <see cref="ClassifyDirectChild(string)"/>: the stat
    /// is blocking I/O and the refresh pipeline awaits it from the UI thread,
    /// so it hops to the thread pool exactly like the snapshot enumeration it
    /// replaced.
    /// </summary>
    internal static Task<FolderEntryRefreshStatus> ClassifyDirectChildAsync(string path)
    {
        return Task.Run(() => ClassifyDirectChild(path));
    }

    /// <summary>
    /// Create a WidgetItem from a file or folder path.
    /// </summary>
    public async Task<WidgetItem> CreateWidgetItemAsync(
        string path,
        bool hideShortcutArrowOverlay = false,
        bool showImageFilesAsIcons = false,
        bool showFileExtensions = false,
        bool hideShortcutExtensionWhenShowingFileExtensions = true,
        bool loadIcon = true,
        bool loadFolderItemCount = true,
        bool loadShortcutTarget = true)
    {
        FileSystemEntrySnapshot entry = await Task.Run(
            () => CaptureEntrySnapshot(path, loadFolderItemCount));
        return await CreateWidgetItemAsync(
            entry,
            hideShortcutArrowOverlay,
            showImageFilesAsIcons,
            showFileExtensions,
            hideShortcutExtensionWhenShowingFileExtensions,
            loadIcon,
            loadShortcutTarget);
    }

    private static WidgetItem CreateSnapshotItem(
        FileSystemEntrySnapshot entry, bool showFileExtensions, bool hideShortcutExtensionWhenShowingFileExtensions)
    {
        return new WidgetItem
        {
            Path = entry.Path,
            Name = GetDisplayName(
                entry.Path,
                entry.IsFolder,
                showFileExtensions,
                hideShortcutExtensionWhenShowingFileExtensions),
            IsFolder = entry.IsFolder,
            IsShortcut = entry.IsShortcut,
            FileSize = entry.FileSize ?? 0,
            CreatedAt = entry.CreatedAt ?? default,
            LastModified = entry.LastModified ?? default,
            LastWriteTimeUtcTicks = entry.LastWriteTimeUtcTicks,
            IsCloudUnhydrated = entry.IsCloudUnhydrated,
            FolderItemCount = entry.FolderItemCount ?? 0,
            IsFolderItemCountLoaded = !entry.IsFolder || entry.FolderItemCount.HasValue,
            TargetPath = entry.IsShortcut ? string.Empty : entry.Path
        };
    }

    private async Task<WidgetItem> CreateWidgetItemAsync(
        FileSystemEntrySnapshot entry,
        bool hideShortcutArrowOverlay = false,
        bool showImageFilesAsIcons = false,
        bool showFileExtensions = false,
        bool hideShortcutExtensionWhenShowingFileExtensions = true,
        bool loadIcon = true,
        bool loadShortcutTarget = true)
    {
        using var perfScope = PerformanceLogger.Measure("FileService.CreateWidgetItem", $"path={entry.Path}");
        var item = CreateSnapshotItem(entry, showFileExtensions, hideShortcutExtensionWhenShowingFileExtensions);

        if (item.IsShortcut && loadShortcutTarget)
        {
            item.TargetPath = await GetStoredShortcutTargetAsync(entry.Path);
        }

        if (loadIcon)
        {
            IconHelper.ResolvedWidgetIconResult resolvedIcon = await GetIconDetailedAsync(
                entry.Path,
                hideShortcutArrowOverlay,
                showImageFilesAsIcons);
            item.Icon = resolvedIcon.Icon;
            item.IsSharedTypeIcon = resolvedIcon.IsSharedTypeIcon;
            item.IsProvisionalIcon = resolvedIcon.Retryable;
            if (item.Icon is not null && !resolvedIcon.Retryable)
            {
                item.HydratedIconFileSize = item.FileSize;
                item.HydratedIconStamp = item.LastModified;
            }
        }

        return item;
    }

    public async Task<WidgetItem?> TryCreateWidgetItemAsync(
        string path,
        bool hideShortcutArrowOverlay = false,
        bool showImageFilesAsIcons = false,
        bool showFileExtensions = false,
        bool hideShortcutExtensionWhenShowingFileExtensions = true,
        bool loadIcon = true,
        bool loadFolderItemCount = true,
        bool loadShortcutTarget = true)
    {
        FileSystemEntrySnapshot? entry = await Task.Run(() =>
            ShouldDisplayEntry(path)
                ? CaptureEntrySnapshot(path, loadFolderItemCount)
                : null);
        if (entry is null)
        {
            return null;
        }

        return await CreateWidgetItemAsync(
            entry,
            hideShortcutArrowOverlay,
            showImageFilesAsIcons,
            showFileExtensions,
            hideShortcutExtensionWhenShowingFileExtensions,
            loadIcon,
            loadShortcutTarget);
    }

    // Folder badges and the directory snapshot use the very same visibility
    // rule. Directory enumeration already supplies both inputs.
    private static bool IsVisibleEntry(ReadOnlySpan<char> name, System.IO.FileAttributes attributes) =>
        (attributes & System.IO.FileAttributes.Hidden) == 0 &&
        !name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase);

    public static bool ShouldDisplayEntry(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        try
        {
            if (!File.Exists(path) && !Directory.Exists(path))
            {
                return false;
            }

            return IsVisibleEntry(Path.GetFileName(path), File.GetAttributes(path));
        }
        catch
        {
            return false;
        }
    }

    private static List<FileSystemEntrySnapshot> EnumerateEntrySnapshots(
        string directoryPath,
        bool loadFolderItemCounts)
    {
        return Directory.EnumerateFileSystemEntries(directoryPath)
            .Select(path => TryCreateEntrySnapshot(path, loadFolderItemCounts))
            .OfType<FileSystemEntrySnapshot>()
            .OrderBy(entry => !entry.IsFolder)
            .ThenBy(entry => entry.Name, NaturalStringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    private static FileSystemEntrySnapshot? TryCreateEntrySnapshot(string path, bool loadFolderItemCount)
    {
        if (!ShouldDisplayEntry(path))
        {
            return null;
        }

        return CaptureEntrySnapshot(path, loadFolderItemCount);
    }

    private static FileSystemEntrySnapshot CaptureEntrySnapshot(
        string path,
        bool loadFolderItemCount)
    {
        bool isFolder = Directory.Exists(path);
        bool isShortcut = ShortcutHelper.IsShortcutPath(path);
        string name = isFolder
            ? Path.GetFileName(path)
            : Path.GetFileNameWithoutExtension(path);
        long? fileSize = null;
        DateTime? createdAt = null;
        DateTime? lastModified = null;
        int? folderItemCount = null;
        long lastWriteTimeUtcTicks = 0;
        bool isCloudUnhydrated = false;

        if (!isFolder && File.Exists(path))
        {
            try
            {
                var fileInfo = new FileInfo(path);
                fileSize = fileInfo.Length;
                createdAt = fileInfo.CreationTime;
                lastModified = fileInfo.LastWriteTime;
                lastWriteTimeUtcTicks = fileInfo.LastWriteTimeUtc.Ticks;
                isCloudUnhydrated = DriveMediaInterop.HasUnhydratedCloudFileAttributes(
                    (uint)fileInfo.Attributes);
            }
            catch
            {
            }
        }
        else if (isFolder)
        {
            string folderAccessPath = path;
            _ = TryResolveExistingPathForTraversal(path, out folderAccessPath);
            try
            {
                if (loadFolderItemCount)
                {
                    folderItemCount = CountVisibleChildren(folderAccessPath);
                }

                createdAt = Directory.GetCreationTime(folderAccessPath);
                lastModified = Directory.GetLastWriteTime(folderAccessPath);
            }
            catch
            {
                folderItemCount = loadFolderItemCount ? 0 : null;
            }
        }

        return new FileSystemEntrySnapshot(
            path,
            name,
            isFolder,
            isShortcut,
            fileSize,
            createdAt,
            lastModified,
            folderItemCount,
            LastWriteTimeUtcTicks: lastWriteTimeUtcTicks,
            IsCloudUnhydrated: isCloudUnhydrated);
    }

    public static string GetDisplayName(
        string path,
        bool isFolder,
        bool showFileExtensions,
        bool hideShortcutExtensionWhenShowingFileExtensions = true)
    {
        bool shouldHideExtension = !showFileExtensions ||
            (hideShortcutExtensionWhenShowingFileExtensions &&
             ShortcutHelper.IsShortcutPath(path));

        if (isFolder || !shouldHideExtension)
        {
            return Path.GetFileName(path);
        }

        string nameWithoutExtension = Path.GetFileNameWithoutExtension(path);
        return string.IsNullOrWhiteSpace(nameWithoutExtension)
            ? Path.GetFileName(path)
            : nameWithoutExtension;
    }

    /// <summary>
    /// Thread-pool variant for callers inside hydration pipelines: the
    /// junction-aware double clear resolves path segments synchronously,
    /// which must not occupy the UI thread per retry round.
    /// </summary>
    public Task ClearIconCacheAsync(
        string path,
        bool hideShortcutArrowOverlay = false,
        bool showImageFilesAsIcons = false,
        bool resetTransientFailures = true)
    {
        return Task.Run(() => ClearIconCache(
            path,
            hideShortcutArrowOverlay,
            showImageFilesAsIcons,
            resetTransientFailures));
    }

    /// <summary>
    /// Resets icon retry-state markers without releasing caches; used by
    /// recovery refreshes that no longer blanket-clear icons (the freshness
    /// ledger at the refresh merge owns invalidation instead).
    /// </summary>
    public void ResetIconTransientFailures()
    {
        IconHelper.ResetTransientFailures();
    }

    public async Task<string> GetStoredShortcutTargetAsync(string shortcutPath)
    {
        BoundedBackgroundWorkResult<string> result =
            await BoundedBackgroundWorkScheduler.SharedShell.RunAsync(
                () => ShortcutHelper.ReadStoredMetadata(shortcutPath)?.TargetPath ??
                    string.Empty,
                ShortcutMetadataTimeout);
        if (result.Status == BoundedBackgroundWorkStatus.Completed)
        {
            return result.Value ?? string.Empty;
        }

        if (result.Status == BoundedBackgroundWorkStatus.ExecutionTimedOut)
        {
            App.Log(
                $"[FileService] Shortcut target read timed out " +
                $"timeoutMs={ShortcutMetadataTimeout.TotalMilliseconds:0} " +
                $"path={shortcutPath}");
        }
        else if (result.Exception is not null)
        {
            App.Log(
                $"[FileService] Shortcut target read failed " +
                $"path={shortcutPath}: {result.Exception.Message}");
        }

        return string.Empty;
    }

    private static readonly string[] s_systemKindPropertyNames = ["System.Kind"];

    private static readonly SemaphoreSlim KindReaders = new(2, 2);

    // Only the exception path uses StorageFile. Callers supply immutable
    // values and never carry a WinUI object into WinRT property retrieval.
    internal static async Task<string> ReadInstanceKindAsync(string path, bool shortcutTarget,
        string fallback, CancellationToken token)
    {
        await KindReaders.WaitAsync(token).ConfigureAwait(false);
        try
        {
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) ||
                path.StartsWith(@"\\", StringComparison.Ordinal)) return fallback;
            if (!shortcutTarget && TryResolveExistingPathForTraversal(path, out var resolved)) path = resolved;
            var info = new FileInfo(path);
            var attributes = info.Attributes;
            if (DriveMediaInterop.HasUnhydratedCloudFileAttributes((uint)attributes)) return fallback;
            if ((attributes & System.IO.FileAttributes.Directory) != 0) return "folder";
            if (shortcutTarget)
            {
                var decision = FileKindCatalog.Read().Resolve(path);
                if (!decision.RequiresInstance && decision.Kind.Length != 0) return decision.Kind;
            }
            string key = $"{path}|{FileArtworkVersion.Read(info).CacheKey}";
            if (s_shellKindCache.TryGetValue(key, out var cached)) return cached;
            var file = await StorageFile.GetFileFromPathAsync(path).AsTask(token).ConfigureAwait(false);
            var properties = await file.Properties.RetrievePropertiesAsync(s_systemKindPropertyNames)
                .AsTask(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (!properties.TryGetValue("System.Kind", out object? value)) return fallback;
            string kind = value switch
            {
                string text => text,
                IEnumerable<string> values => values.FirstOrDefault() ?? string.Empty,
                _ => string.Empty
            };
            kind = kind.Trim().ToLowerInvariant();
            if (kind.Length == 0) return fallback;
            CacheShellKind(key, kind);
            return kind;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception) { return fallback; }
        finally { KindReaders.Release(); }
    }

    internal static int ShellKindCacheEntryCount => s_shellKindCache.Count;

    internal static void CacheShellKind(string path, string kind)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(kind);

        lock (s_shellKindCacheGate)
        {
            if (!s_shellKindCache.TryAdd(path, kind))
            {
                return;
            }

            s_shellKindCacheOrder.Enqueue(path);
            while (s_shellKindCache.Count > MaxShellKindCacheEntries &&
                   s_shellKindCacheOrder.TryDequeue(out string? oldestPath))
            {
                s_shellKindCache.TryRemove(oldestPath, out _);
            }
        }
    }

    internal static void ClearShellKindCache()
    {
        _ = ReleaseHiddenShellKindCache();
    }

    internal static int ReleaseHiddenShellKindCache()
    {
        lock (s_shellKindCacheGate)
        {
            int released = s_shellKindCache.Count;
            s_shellKindCache.Clear();
            s_shellKindCacheOrder.Clear();
            return released;
        }
    }

    public Task<int> CountVisibleChildrenAsync(string folderPath) =>
        CountVisibleChildrenAsync(folderPath, CancellationToken.None);

    internal Task<int> CountVisibleChildrenAsync(string folderPath, CancellationToken token) =>
        Task.Run(() => CountVisibleChildren(folderPath, token), token);

    private static int CountVisibleChildren(string folderPath, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (!TryResolveExistingPathForTraversal(
                folderPath,
                out string resolvedFolderPath))
        {
            throw new DirectoryNotFoundException(folderPath);
        }

        // Stream direct children without constructing full paths, opening
        // individual children or following directory links below the target.
        // Surface access failures so a transient outage isn't cached as zero.
        var entries = new FileSystemEnumerable<bool>(
            resolvedFolderPath,
            static (ref FileSystemEntry entry) => IsVisibleEntry(entry.FileName, entry.Attributes),
            new EnumerationOptions
            {
                IgnoreInaccessible = false,
                AttributesToSkip = System.IO.FileAttributes.None,
                RecurseSubdirectories = false,
                ReturnSpecialDirectories = false
            });
        int count = 0;
        foreach (bool visible in entries)
        {
            token.ThrowIfCancellationRequested();
            if (visible) count++;
        }
        return count;
    }

    public async Task<IReadOnlyList<IStorageItem>> GetStorageItemsAsync(
        IEnumerable<string> sourcePaths, CancellationToken cancellationToken = default)
    {
        var items = new List<IStorageItem>();

        foreach (string path in sourcePaths
                     .Where(path => !string.IsNullOrWhiteSpace(path))
                     .Select(Path.GetFullPath)
                     .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                string accessPath = ResolveStorageAccessPath(path);
                if (Directory.Exists(accessPath))
                {
                    var folder = await TryGetStorageFolderAsync(accessPath);
                    if (folder is not null)
                    {
                        items.Add(folder);
                    }
                }
                else if (File.Exists(accessPath))
                {
                    var file = await TryGetStorageFileAsync(accessPath);
                    if (file is not null)
                    {
                        items.Add(file);
                    }
                }
            }
            catch (Exception ex)
            {
                App.Log($"[StorageItems] Failed to access '{path}': {ex.Message}");
            }
        }

        return items;
    }

    private static string ResolveStorageAccessPath(string path)
    {
        if (!ShortcutHelper.IsShortcutPath(path) &&
            TryResolveExistingPathForTraversal(path, out string resolvedPath))
        {
            return resolvedPath;
        }

        return path;
    }

    /// <summary>
    /// WinRT's StorageFile/StorageFolder APIs cannot access files or folders
    /// that carry <see cref="FileAttributes.Hidden"/> or
    /// <see cref="FileAttributes.System"/> attributes, failing with
    /// UNABLE_TO_MASK_PATH (0x8007016C).  This is especially common for
    /// .lnk shortcut files created by certain installers.
    ///
    /// This helper temporarily strips those blocking attributes, returns the
    /// original attribute set (so the caller can restore them), and logs the
    /// action for diagnostics.
    /// </summary>
    /// <summary>
    /// Serializes the strip/restore read-modify-write pairs across threads.
    /// Without the gate, a second stripper can read the already-stripped
    /// state as the "original" and restore it over the first one's restore,
    /// permanently dropping the file's Hidden/System attributes.
    /// </summary>
    private static readonly object s_attributeStripGate = new();
    private static readonly Dictionary<string, (System.IO.FileAttributes Original, int RefCount)> s_activeStrippedAttributes =
        new(StringComparer.OrdinalIgnoreCase);

    internal static System.IO.FileAttributes? StripBlockingAttributes(string path)
    {
        try
        {
            string normalized = Path.GetFullPath(path);
            lock (s_attributeStripGate)
            {
                if (s_activeStrippedAttributes.TryGetValue(normalized, out var existing))
                {
                    s_activeStrippedAttributes[normalized] = (existing.Original, existing.RefCount + 1);
                    return existing.Original;
                }

                string extended = StorageMigrationNativeMethods.Extended(normalized);
                var attrs = File.GetAttributes(extended);
                var blocking = attrs & (System.IO.FileAttributes.Hidden | System.IO.FileAttributes.System);
                if (blocking == 0)
                {
                    return null;
                }

                File.SetAttributes(extended, attrs & ~blocking);
                s_activeStrippedAttributes[normalized] = (attrs, 1);
                App.Log($"[StorageItems] Temporarily stripped {blocking} attributes from '{path}'");
                return attrs; // return original so caller can restore
            }
        }
        catch
        {
            return null;
        }
    }

    internal static void RestoreAttributes(string path, System.IO.FileAttributes? original)
    {
        if (original is null)
        {
            return;
        }

        try
        {
            string normalized = Path.GetFullPath(path);
            lock (s_attributeStripGate)
            {
                System.IO.FileAttributes toRestore = original.Value;
                if (s_activeStrippedAttributes.TryGetValue(normalized, out var existing))
                {
                    if (existing.RefCount > 1)
                    {
                        s_activeStrippedAttributes[normalized] = (existing.Original, existing.RefCount - 1);
                        return;
                    }

                    toRestore = existing.Original;
                    s_activeStrippedAttributes.Remove(normalized);
                }

                File.SetAttributes(StorageMigrationNativeMethods.Extended(normalized), toRestore);
            }
        }
        catch (Exception ex)
        {
            // Best-effort restore; the file may have been moved/deleted.
            App.Log(
                $"[StorageItems] Failed to restore attributes on '{path}': " +
                $"{ex.Message}");
        }
    }

    private static async Task<StorageFile?> TryGetStorageFileAsync(string path)
    {
        // WinRT broker cannot access files with Hidden/System attributes.
        var originalAttrs = StripBlockingAttributes(path);

        try
        {
            return await StorageFile.GetFileFromPathAsync(path);
        }
        catch (Exception directEx)
        {
            try
            {
                string? parentPath = Path.GetDirectoryName(path);
                string fileName = Path.GetFileName(path);
                if (string.IsNullOrWhiteSpace(parentPath) || string.IsNullOrWhiteSpace(fileName))
                {
                    App.Log($"[StorageItems] Failed to access '{path}': {directEx.Message}");
                    return null;
                }

                // Also strip attributes from the parent folder if needed.
                var parentAttrs = StripBlockingAttributes(parentPath);
                try
                {
                    var parent = await StorageFolder.GetFolderFromPathAsync(parentPath);
                    return await parent.GetFileAsync(fileName);
                }
                finally
                {
                    RestoreAttributes(parentPath, parentAttrs);
                }
            }
            catch (Exception parentEx)
            {
                App.Log($"[StorageItems] Failed to access '{path}': {directEx.Message}; parent lookup: {parentEx.Message}");
                return null;
            }
        }
        finally
        {
            RestoreAttributes(path, originalAttrs);
        }
    }

    private static async Task<StorageFolder?> TryGetStorageFolderAsync(string path)
    {
        var originalAttrs = StripBlockingAttributes(path);
        try
        {
            return await StorageFolder.GetFolderFromPathAsync(path);
        }
        catch (Exception ex)
        {
            App.Log($"[StorageItems] Failed to access folder '{path}': {ex.Message}");
            return null;
        }
        finally
        {
            RestoreAttributes(path, originalAttrs);
        }
    }

    /// <summary>
    /// Move or copy the given files or folders into a destination folder and return the realized destination paths.
    /// </summary>
    public async Task<IReadOnlyList<FileTransferResult>> TransferItemsWithResultAsync(
        IEnumerable<string> sourcePaths,
        string destinationFolder,
        bool move,
        IProgress<FileTransferProgress>? progress = null,
        CancellationToken cancellationToken = default,
        bool useShellProgress = false,
        IntPtr ownerWindowHandle = default,
        Func<FileTransferItemError, Task<FileTransferItemAction>>? onItemError = null,
        ICollection<FileTransferSkippedItem>? skippedItems = null)
    {
        // Directory.Exists/File.Exists can block for a disconnected UNC or
        // network provider. Keep all planning and probing off the UI thread.
        var plans = await Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            string normalizedDestinationFolder = Path.GetFullPath(destinationFolder);
            DragDrop.StoreVirtualizedPathPolicy.ThrowIfWriteBlockedDestination(normalizedDestinationFolder);
            var normalizedSourcePaths = sourcePaths
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .Select(Path.GetFullPath)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            List<string> transferableSourcePaths = normalizedSourcePaths
                .Where(path =>
                    (File.Exists(path) || Directory.Exists(path)) &&
                    !IsEntryDirectlyInDirectoryResolved(
                        path,
                        normalizedDestinationFolder))
                .ToList();

            bool allowShellLinkDelegation = useShellProgress && onItemError is null;
            EnsureSafeDirectoryTransfers(
                transferableSourcePaths.Select(path =>
                    new TransferOperation(path, normalizedDestinationFolder)),
                allowShellLinkDelegation);

            if (!Directory.Exists(normalizedDestinationFolder))
            {
                Directory.CreateDirectory(normalizedDestinationFolder);
            }

            var reservedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var reservedFilePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            return transferableSourcePaths
                .Select(path => new FileTransferPlan(
                    path,
                    ResolveTransferDestinationPath(
                        path,
                        normalizedDestinationFolder,
                        reservedPaths,
                        reservedFilePaths,
                        useShellProgress && onItemError is null
                            ? FileTransferConflictPolicy.AskUser
                            : FileTransferConflictPolicy.KeepBoth)))
                .ToList();
        }, cancellationToken);

        return await ExecuteTransferPlanAsync(
            plans,
            move,
            useShellProgress: useShellProgress,
            ownerWindowHandle: ownerWindowHandle,
            progress: progress,
            cancellationToken: cancellationToken,
            onItemError: onItemError,
            skippedItems: skippedItems);
    }

    /// <summary>
    /// Execute a precomputed transfer plan and return the realized destination paths.
    /// </summary>
    public async Task<IReadOnlyList<FileTransferResult>> ExecuteTransferPlanAsync(
        IEnumerable<FileTransferPlan> plans,
        bool move,
        bool useShellProgress = false,
        IntPtr ownerWindowHandle = default,
        IProgress<FileTransferProgress>? progress = null,
        CancellationToken cancellationToken = default,
        bool allowShellElevation = false,
        Action<FileTransferResult>? itemCompleted = null,
        Func<FileTransferItemError, Task<FileTransferItemAction>>? onItemError = null,
        ICollection<FileTransferSkippedItem>? skippedItems = null)
    {
        var operations = await Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var plannedOperations = plans
                .Where(plan => !string.IsNullOrWhiteSpace(plan.SourcePath) && !string.IsNullOrWhiteSpace(plan.DestinationPath))
                .Select(plan =>
                {
                    string sourcePath = Path.GetFullPath(plan.SourcePath);
                    if (plan.VerifyBeforeMove is not null && !File.Exists(sourcePath) && !Directory.Exists(sourcePath))
                        throw new FileNotFoundException("A recorded move source no longer exists.", sourcePath);
                    return new TransferOperation(
                        sourcePath,
                        Path.GetFullPath(plan.DestinationPath),
                        Directory.Exists(sourcePath)) { VerifyBeforeMove = plan.VerifyBeforeMove };
                })
                .Where(operation =>
                    (File.Exists(operation.SourcePath) || Directory.Exists(operation.SourcePath)) &&
                    !string.Equals(operation.SourcePath, operation.DestinationPath, StringComparison.OrdinalIgnoreCase))
                .ToList();

            foreach (TransferOperation operation in plannedOperations)
            {
                DragDrop.StoreVirtualizedPathPolicy.ThrowIfWriteBlockedDestination(
                    Path.GetDirectoryName(operation.DestinationPath));
            }

            bool allowShellLinkDelegation = allowShellElevation ||
                (useShellProgress && onItemError is null);
            EnsureSafeDirectoryTransfers(plannedOperations, allowShellLinkDelegation);
            return plannedOperations;
        }, cancellationToken);

        FileTransferSessionLease transferSession =
            TransferSessions.Begin(
                operations.Select(operation => new FileTransferRegistration(
                    operation.SourcePath,
                    operation.DestinationPath,
                    operation.SourceIsDirectory)),
                move);
        bool leaseOwnedByShellWorker = false;
        try
        {
            if (allowShellElevation)
            {
                if (ownerWindowHandle == IntPtr.Zero)
                    throw new InvalidOperationException("Interactive desktop transfers require an owner window.");
                leaseOwnedByShellWorker = true;
                return await ExecuteModernShellTransferPlanAsync(
                    operations, move, ownerWindowHandle, progress, cancellationToken,
                    keepBoth: true, itemCompleted: itemCompleted, showElevationPrompt: true,
                    activeSessionLease: transferSession);
            }

            if (useShellProgress && onItemError is null)
            {
                // Keep Shell UI for conflicts, directories, cloud placeholders, locked
                // files, or ACL-protected sources like Public Desktop (#138); route
                // clean writable regular files/shortcuts to the managed engine (#1443).
                bool bypassShell = ownerWindowHandle != IntPtr.Zero &&
                    await Task.Run(
                        () => CanBypassShellForInteractiveTransfer(operations, move, cancellationToken),
                        cancellationToken);
                if (!bypassShell)
                {
                    leaseOwnedByShellWorker = true;
                    return await ExecuteModernShellTransferPlanAsync(
                        operations,
                        move,
                        ownerWindowHandle,
                        progress,
                        cancellationToken,
                        showElevationPrompt: ownerWindowHandle != IntPtr.Zero,
                        activeSessionLease: transferSession);
                }

                App.Log($"[FileTransfer] Interactive fast-path routed to managed engine count={operations.Count} move={move}");
            }

            if (useShellProgress || progress is not null ||
                cancellationToken.CanBeCanceled || onItemError is not null)
            {
                // Keep synchronous filesystem probes, partial-file cleanup and
                // rollback off the caller's synchronization context. In the UI the
                // progress callback marshals updates back through DispatcherQueue.
                // Item-level retry/skip decisions only exist on the managed engine:
                // the Shell operations own their own error dialogs instead.
                return await Task.Run(
                    () => ExecuteManagedTransferPlanWithProgressAsync(
                        operations,
                        move,
                        progress,
                        cancellationToken,
                        onItemError,
                        skippedItems,
                        itemCompleted,
                        ownerWindowHandle),
                    CancellationToken.None);
            }

            if (move && operations.Any(operation => !CanUseAtomicMove(
                    operation.SourcePath,
                    operation.DestinationPath)))
            {
                // Headless callers such as desktop organization and storage
                // migration still need to avoid File.Move's opaque cross-volume
                // copy. They may not display byte progress, but the transfer stays
                // on DeskBox's chunked, logged and rollback-safe implementation.
                return await Task.Run(
                    () => ExecuteManagedTransferPlanWithProgressAsync(
                        operations,
                        move: true,
                        progress: null,
                        CancellationToken.None,
                        ownerWindowHandle: ownerWindowHandle),
                    CancellationToken.None);
            }

            var completedOperations = new List<TransferOperation>(operations.Count);
            var completedResults = new List<FileTransferResult>(operations.Count);
            try
            {
                foreach (var operation in operations)
                {
                    // Re-resolve both paths immediately before the filesystem
                    // operation. This closes the common check-then-replace window
                    // where a junction or SUBST alias is swapped during a drag.
                    await Task.Run(() => EnsureSafeDirectoryTransfers([operation]));
                    if (move)
                    {
                        IReadOnlyList<FileTransferResult>? mergedLeafResults = null;
                        await Task.Run(() =>
                        {
                            operation.ValidateReplay();
                            return MoveEntryAsync(operation.SourcePath, operation.DestinationPath,
                                leaves => mergedLeafResults = leaves);
                        });
                        completedOperations.Add(operation);
                        completedResults.Add(new FileTransferResult(
                            operation.SourcePath,
                            operation.DestinationPath)
                        {
                            MergedLeafResults = mergedLeafResults
                        });
                    }
                    else
                    {
                        var copy = await Task.Run(async () =>
                        {
                            await CopyEntryAsync(operation.SourcePath, operation.DestinationPath);
                            return new FileTransferResult(operation.SourcePath, operation.DestinationPath)
                                .WithCopyReceipt();
                        });
                        completedOperations.Add(operation);
                        completedResults.Add(copy);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Partial completion (Explorer semantics): completed items stay;
                // the completed results ride the exception for callers.
                var canceledSnapshot = completedResults.ToList();
                NotifyCompletedMoveShellViews(operations, canceledSnapshot, move);
                throw new FileTransferCanceledException(canceledSnapshot, CancellationToken.None);
            }
            catch (Exception exception)
            {
                // Partial completion: completed items stay; the failure
                // propagates with the completed results attached (including any
                // item-level receipts the inner exception already carries).
                App.Log($"[FileTransfer] Managed transfer failed after {completedOperations.Count} of {operations.Count} item(s): {exception}");
                var completedSnapshot = completedResults.ToList();
                if (exception is IFileTransferWithCompletedResults itemLevelResults)
                {
                    completedSnapshot.AddRange(itemLevelResults.CompletedResults);
                }

                NotifyCompletedMoveShellViews(operations, completedSnapshot, move);
                throw new FileTransferPartialFailureException(completedSnapshot, exception);
            }

            NotifyCompletedMoveShellViews(operations, completedResults, move);
            return completedResults;
        }
        finally
        {
            if (!leaseOwnedByShellWorker)
            {
                transferSession.Dispose();
            }
        }
    }

    internal static bool IsCompletedShellMove(string sourcePath, string destinationPath)
    {
        return (File.Exists(destinationPath) || Directory.Exists(destinationPath)) &&
               !File.Exists(sourcePath) &&
               !Directory.Exists(sourcePath);
    }

    /// <summary>
    /// Renames one file-system entry without falling back to a copy or a
    /// child-by-child move. A rename must either complete atomically or leave
    /// the source and destination untouched.
    /// </summary>
    public async Task RenameEntryAsync(string sourcePath, string destinationPath)
    {
        string normalizedSource = Path.GetFullPath(sourcePath);
        string normalizedDestination = Path.GetFullPath(destinationPath);
        DragDrop.StoreVirtualizedPathPolicy.ThrowIfWriteBlockedDestination(normalizedSource);
        DragDrop.StoreVirtualizedPathPolicy.ThrowIfWriteBlockedDestination(normalizedDestination);
        if (string.Equals(normalizedSource, normalizedDestination, StringComparison.Ordinal))
        {
            return;
        }

        if (IsCaseOnlyPathChange(normalizedSource, normalizedDestination))
        {
            await MoveCaseOnlyEntryAsync(normalizedSource, normalizedDestination);
            return;
        }

        EnsureSafeDirectoryTransfers([new TransferOperation(normalizedSource, normalizedDestination)]);

        await MoveEntryAtomicallyAsync(normalizedSource, normalizedDestination);
    }

    /// <summary>
    /// Deletes a file or directory. Interactive callers pass an owner window
    /// handle so the Windows Shell owns confirmation and progress UI, following
    /// the user's own Explorer settings; headless callers (rollback, storage
    /// cleanup) keep the handle zeroed and stay silent.
    /// Returns false when the user cancelled the Shell confirmation.
    /// </summary>
    public async Task<bool> DeleteEntryAsync(
        string path,
        bool recycle = true,
        IntPtr ownerHandle = default)
    {
        string normalizedPath = Path.GetFullPath(path);
        DragDrop.StoreVirtualizedPathPolicy.ThrowIfWriteBlockedDestination(normalizedPath);
        if (!File.Exists(normalizedPath) && !Directory.Exists(normalizedPath))
        {
            return true;
        }

        if (!recycle)
        {
            if (ownerHandle != IntPtr.Zero)
            {
                // Let the Shell ask "permanently delete?" according to the
                // user's own confirmation settings instead of a DeskBox dialog.
                return await Task.Run(() =>
                    DeleteEntryWithShell(normalizedPath, ownerHandle, allowUndo: false));
            }

            await DeleteEntryAsync(normalizedPath);
            return true;
        }

        return await Task.Run(() =>
        {
            if (ownerHandle == IntPtr.Zero &&
                (IsNetworkVolumePath(normalizedPath) ||
                 !FileOperationNativeMethods.CanHeadlessRecyclePath(normalizedPath)))
            {
                // Headless callers cannot consent to a permanent delete on
                // volumes without an active Recycle Bin (network shares,
                // removable USB/SD media, RAM disks, SUBST drives, or
                // NukeOnDelete=1). Refuse so callers may retry interactively.
                App.Log(
                    $"[FileService] Refused headless recycle on an unrecyclable volume: '{normalizedPath}'");
                return false;
            }

            return DeleteEntryWithShell(normalizedPath, ownerHandle, allowUndo: true);
        });
    }

    /// <summary>
    /// True when the path sits on a network volume (UNC share or mapped
    /// network drive) — i.e. a volume where FOF_ALLOWUNDO cannot guarantee
    /// a Recycle Bin and a "recycle" silently becomes a permanent delete.
    /// Detection failures deliberately report false: the caller falls back
    /// to the pre-existing behavior rather than blocking routine deletes.
    /// </summary>
    internal static bool IsNetworkVolumePath(
        string path,
        Func<string, DriveType>? driveTypeResolver = null)
    {
        try
        {
            string fullPath = Path.GetFullPath(path);
            if (fullPath.StartsWith(@"\\", StringComparison.Ordinal))
            {
                return true;
            }

            string root = Path.GetPathRoot(fullPath) ?? string.Empty;
            if (string.IsNullOrWhiteSpace(root) ||
                root.Length < 2 ||
                root[1] != Path.VolumeSeparatorChar)
            {
                return false;
            }

            DriveType driveType = driveTypeResolver is not null
                ? driveTypeResolver(root)
                : new DriveInfo(root).DriveType;
            return driveType == DriveType.Network;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Deletes multiple interactive items in one Shell operation so the user
    /// receives one confirmation dialog for the batch, matching Explorer's
    /// multi-selection behavior. The returned paths are the entries that no
    /// longer exist after the Shell returns; a partial user cancellation is
    /// therefore represented without turning the remaining entries into
    /// failures.
    /// </summary>
    public async Task<IReadOnlySet<string>> DeleteEntriesWithShellAsync(
        IEnumerable<string> paths,
        bool recycle,
        IntPtr ownerHandle)
    {
        string[] pathList = paths as string[] ?? paths.ToArray();
        foreach (string p in pathList)
        {
            if (!string.IsNullOrWhiteSpace(p))
            {
                DragDrop.StoreVirtualizedPathPolicy.ThrowIfWriteBlockedDestination(Path.GetFullPath(p));
            }
        }

        return await DeleteEntriesWithShellCoreAsync(
            pathList,
            recycle,
            ownerHandle,
            onOutcome: null);
    }

    internal async Task<IReadOnlySet<string>> DeleteEntriesWithShellAsync(
        IEnumerable<string> paths,
        bool recycle,
        IntPtr ownerHandle,
        Action<ShellDeleteOutcome>? onOutcome,
        bool requireAllSources = false,
        Func<string, bool>? verifyBeforeRecycle = null)
    {
        return await DeleteEntriesWithShellCoreAsync(
            paths, recycle, ownerHandle, onOutcome, requireAllSources, verifyBeforeRecycle);
    }

    private async Task<IReadOnlySet<string>> DeleteEntriesWithShellCoreAsync(
        IEnumerable<string> paths,
        bool recycle,
        IntPtr ownerHandle,
        Action<ShellDeleteOutcome>? onOutcome,
        bool requireAllSources = false,
        Func<string, bool>? verifyBeforeRecycle = null)
    {
        ArgumentNullException.ThrowIfNull(paths);
        if (ownerHandle == IntPtr.Zero)
        {
            throw new ArgumentException(
                "An owner window handle is required for an interactive Shell batch.",
                nameof(ownerHandle));
        }

        string[] normalizedPaths = paths
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(Path.GetFullPath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (normalizedPaths.Length == 0)
        {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        return await Task.Run(() =>
            DeleteEntriesWithShell(
                normalizedPaths,
                ownerHandle,
                allowUndo: recycle,
                onOutcome, requireAllSources, verifyBeforeRecycle: verifyBeforeRecycle));
    }

    private static bool DeleteEntryWithShell(
        string path,
        IntPtr ownerHandle,
        bool allowUndo)
    {
        IReadOnlySet<string> deletedPaths = DeleteEntriesWithShell(
            [path],
            ownerHandle,
            allowUndo);
        return deletedPaths.Contains(path);
    }

    internal static string[] SelectShellDeletePaths(
        IReadOnlyList<string> paths, bool requireAllSources, HashSet<string> completedPaths)
    {
        var existing = new List<string>(paths.Count);
        foreach (string path in paths)
        {
            if (File.Exists(path) || Directory.Exists(path))
                existing.Add(path);
            else if (requireAllSources)
                throw new FileNotFoundException("A dropped item is no longer available.", path);
            else
                completedPaths.Add(path);
        }
        return existing.ToArray();
    }

    private static IReadOnlySet<string> DeleteEntriesWithShell(
        IReadOnlyList<string> paths,
        IntPtr ownerHandle,
        bool allowUndo,
        Action<ShellDeleteOutcome>? onOutcome = null,
        bool requireAllSources = false,
        ManagedFolderCloseTarget? managedFolder = null,
        Func<string, bool>? verifyBeforeRecycle = null)
    {
        var completedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string[] existingPaths = SelectShellDeletePaths(paths, requireAllSources, completedPaths);
        if (existingPaths.Length == 0)
        {
            onOutcome?.Invoke(new ShellDeleteOutcome(
                completedPaths,
                new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                [],
                Canceled: false,
                PerformHResult: 0));
            return completedPaths;
        }

        // Interactive callers omit confirmation/error suppression so Explorer's
        // native Recycle Bin, permanent-delete, nuke-warning, UAC, and
        // File-In-Use dialogs own user consent; headless callers suppress UI
        // while PreDeleteItem blocks any silent permanent-delete fallback.
        bool interactive = ownerHandle != IntPtr.Zero;
        uint flags = allowUndo
            ? ShellDeleteRecycleOnDelete | ShellDeleteWantNukeWarning
            : 0u;
        if (interactive)
        {
            flags |= ShellDeleteShowElevationPrompt;
        }
        else
        {
            flags |= ShellDeleteNoConfirmation | ShellDeleteNoErrorUi | ShellDeleteSilent;
        }

        ShellDeleteOutcome outcome = ExecuteShellDeleteOnStaThread(
            existingPaths,
            ownerHandle,
            flags,
            allowUndo,
            managedFolder, verifyBeforeRecycle);
        foreach (string deleted in outcome.DeletedPaths)
        {
            completedPaths.Add(deleted);
        }

        onOutcome?.Invoke(outcome);

        if (outcome.Failures.Count > 0 && onOutcome is null)
        {
            Exception? error = Marshal.GetExceptionForHR(outcome.Failures[0].HResult);
            throw error ?? new IOException(
                $"Shell delete failed (hr=0x{outcome.Failures[0].HResult:X8}).");
        }

        if (outcome.PerformHResult < 0 &&
            !outcome.Canceled &&
            outcome.DeletedPaths.Count == 0 &&
            onOutcome is null)
        {
            Marshal.ThrowExceptionForHR(outcome.PerformHResult);
        }

        return completedPaths;
    }

    /// <summary>
    /// Move an entire folder to a new location. Falls back to moving its contents when a direct move is not possible.
    /// </summary>
    public async Task RelocateDirectoryAsync(string sourceFolder, string destinationFolder)
    {
        await RelocateDirectoryAsync(
            sourceFolder,
            destinationFolder,
            progress: null,
            CancellationToken.None,
            onItemError: null);
    }

    /// <summary>
    /// Interactive relocation variant: reports managed-engine progress, honors
    /// cancellation, and asks <paramref name="onItemError"/> for a
    /// retry/skip/abort decision whenever one entry fails. Skipped entries stay
    /// in the source folder and are returned in the report.
    /// </summary>
    public async Task<DirectoryMoveReport> RelocateDirectoryAsync(
        string sourceFolder,
        string destinationFolder,
        IProgress<FileTransferProgress>? progress,
        CancellationToken cancellationToken,
        Func<FileTransferItemError, Task<FileTransferItemAction>>? onItemError)
    {
        if (string.IsNullOrWhiteSpace(sourceFolder) || string.IsNullOrWhiteSpace(destinationFolder))
        {
            return new DirectoryMoveReport(0, []);
        }

        string normalizedSource = Path.GetFullPath(sourceFolder);
        string normalizedDestination = Path.GetFullPath(destinationFolder);
        if (string.Equals(normalizedSource, normalizedDestination, StringComparison.OrdinalIgnoreCase))
        {
            Directory.CreateDirectory(normalizedDestination);
            return new DirectoryMoveReport(0, []);
        }

        DragDrop.StoreVirtualizedPathPolicy.ThrowIfWriteBlockedDestination(normalizedDestination);
        EnsureSafeDirectoryTransfers([new TransferOperation(normalizedSource, normalizedDestination)]);

        if (!Directory.Exists(normalizedSource))
        {
            Directory.CreateDirectory(normalizedDestination);
            return new DirectoryMoveReport(0, []);
        }

        cancellationToken.ThrowIfCancellationRequested();
        Directory.CreateDirectory(Path.GetDirectoryName(normalizedDestination)!);

        try
        {
            if (!Directory.Exists(normalizedDestination))
            {
                int entryCount = Directory
                    .EnumerateFileSystemEntries(normalizedSource)
                    .Count();
                await Task.Run(
                    () => Directory.Move(normalizedSource, normalizedDestination),
                    CancellationToken.None);
                return new DirectoryMoveReport(Math.Max(entryCount, 1), []);
            }
        }
        catch (Exception ex) when (
            onItemError is not null ||
            IsCrossVolumeMoveError(ex) ||
            Directory.Exists(normalizedDestination))
        {
            // Cross-volume relocation, pre-existing destination merge, or an
            // interactive caller with per-item Retry/Skip/Cancel handling.
            // Headless same-volume locks rethrow instead of splitting the tree.
        }

        // Creation ownership must come from the atomic call itself: an
        // Exists-check first would still blame us for a directory a foreign
        // actor created in between.
        bool destinationCreatedByUs = TryCreateOwnedDirectory(normalizedDestination);
        var entries = Directory.EnumerateFileSystemEntries(normalizedSource).ToList();
        var skipped = new List<FileTransferSkippedItem>();
        IReadOnlyList<FileTransferResult> results;
        try
        {
            results = await TransferItemsWithResultAsync(
                entries,
                normalizedDestination,
                move: true,
                progress: progress,
                cancellationToken: cancellationToken,
                onItemError: onItemError,
                skippedItems: skipped);
        }
        catch
        {
            RemoveDestinationIfOursAndEmpty(normalizedDestination, destinationCreatedByUs);
            throw;
        }

        if (!Directory.EnumerateFileSystemEntries(normalizedSource).Any())
        {
            Directory.Delete(normalizedSource, recursive: false);
        }

        // A folder this call created but never populated (every entry skipped,
        // or a failure that left nothing behind) is litter, not a result.
        RemoveDestinationIfOursAndEmpty(normalizedDestination, destinationCreatedByUs);
        return new DirectoryMoveReport(results.Count, skipped);
    }

    /// <summary>
    /// Deletes <paramref name="destination"/> only when this operation
    /// provably created it and nothing remains inside. A folder that
    /// existed beforehand — whoever created it — or still holds entries is
    /// never touched.
    /// </summary>
    private static void RemoveDestinationIfOursAndEmpty(
        string destination,
        bool createdByUs)
    {
        if (!createdByUs)
        {
            return;
        }

        try
        {
            if (Directory.Exists(destination) &&
                !Directory.EnumerateFileSystemEntries(destination).Any())
            {
                Directory.Delete(destination, recursive: false);
            }
        }
        catch (Exception ex)
        {
            App.Log(
                $"[FileTransfer] Empty destination cleanup failed " +
                $"for '{destination}': {ex.Message}");
        }
    }

    /// <summary>
    /// Outcome of one folder relocation: how many top-level entries moved and
    /// which entries the caller chose to skip (still present at the source).
    /// </summary>
    public sealed record DirectoryMoveReport(
        int MovedItems,
        IReadOnlyList<FileTransferSkippedItem> SkippedItems);

    public static string SanitizeFileSystemName(string? name)
    {
        string sanitized = string.IsNullOrWhiteSpace(name)
            ? string.Empty
            : name.Trim();

        foreach (char invalidChar in Path.GetInvalidFileNameChars())
        {
            sanitized = sanitized.Replace(invalidChar, '-');
        }

        sanitized = sanitized.Trim().TrimEnd('.');
        return sanitized;
    }

    /// <summary>
    /// Resolves the destination file name for an inline rename. Folders and
    /// shortcuts always keep their original extension. With extensions hidden
    /// the input is treated as a name-only edit and the original extension is
    /// appended. With extensions visible a typed extension that differs from
    /// the original (compared with Path.GetExtension, case-insensitive) is
    /// honored, but only after the caller confirms it through
    /// <c>requiresExtensionChangeConfirmation</c>; an input without any
    /// extension is conservatively treated as a name-only edit. The input must
    /// already be sanitized via <see cref="SanitizeFileSystemName"/>.
    /// </summary>
    public static string ResolveRenameDestination(
        string originalFileName,
        string sanitizedName,
        bool isFolder,
        bool isShortcut,
        bool showFileExtensions,
        out bool requiresExtensionChangeConfirmation)
    {
        ArgumentNullException.ThrowIfNull(originalFileName);
        ArgumentNullException.ThrowIfNull(sanitizedName);

        requiresExtensionChangeConfirmation = false;
        if (isFolder)
        {
            return sanitizedName;
        }

        string originalExtension = Path.GetExtension(originalFileName);

        if (isShortcut || !showFileExtensions)
        {
            return AppendExtensionUnlessPresent(sanitizedName, originalExtension);
        }

        string inputExtension = Path.GetExtension(sanitizedName);
        if (string.Equals(inputExtension, originalExtension, StringComparison.OrdinalIgnoreCase))
        {
            return sanitizedName;
        }

        if (string.IsNullOrEmpty(inputExtension))
        {
            return AppendExtensionUnlessPresent(sanitizedName, originalExtension);
        }

        requiresExtensionChangeConfirmation = true;
        return sanitizedName;
    }

    private static string AppendExtensionUnlessPresent(string name, string extension)
    {
        if (string.IsNullOrEmpty(extension))
        {
            return name;
        }

        return name.EndsWith(extension, StringComparison.OrdinalIgnoreCase)
            ? name
            : name + extension;
    }

    /// <summary>
    /// Resolves the destination path for a file or folder transfer into
    /// <paramref name="destinationDirectory"/>. Matches Windows Explorer:
    /// real folders merge into an existing non-link folder of the same name
    /// rather than renaming to <c>Folder (2)</c>, whereas file collisions and
    /// folder-vs-file collisions allocate the next available name.
    /// </summary>
    public static string ResolveTransferDestinationPath(
        string sourcePath,
        string destinationDirectory,
        ISet<string>? reservedPaths = null,
        ISet<string>? reservedFilePaths = null,
        FileTransferConflictPolicy conflictPolicy = FileTransferConflictPolicy.KeepBoth)
    {
        string normalizedSource = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sourcePath));
        string normalizedDestinationDir = Path.GetFullPath(destinationDirectory);
        string entryName = Path.GetFileName(normalizedSource);
        string desiredPath = Path.Combine(normalizedDestinationDir, entryName);

        // Interactive operations preserve collisions, including two sources
        // with the same name in one batch, for the Windows conflict dialog.
        if (conflictPolicy == FileTransferConflictPolicy.AskUser)
        {
            return desiredPath;
        }

        bool sourceIsMergableDirectory =
            Directory.Exists(normalizedSource) &&
            !IsFileSystemLink(normalizedSource);
        if (sourceIsMergableDirectory)
        {
            string candidate = Path.GetFullPath(desiredPath);
            bool blockedByFile =
                File.Exists(candidate) ||
                (reservedFilePaths?.Contains(candidate) == true);
            bool blockedByLinkDirectory =
                Directory.Exists(candidate) &&
                IsFileSystemLink(candidate);
            if (!blockedByFile && !blockedByLinkDirectory)
            {
                reservedPaths?.Add(candidate);
                return candidate;
            }
        }

        string available = GetAvailablePath(desiredPath, reservedPaths);
        if (!sourceIsMergableDirectory)
        {
            reservedFilePaths?.Add(available);
        }

        return available;
    }

    internal static string ResolveNestedDirectoryDestinationPath(
        string parentDestinationDirectory,
        string subDirectoryName)
    {
        string candidate = Path.GetFullPath(
            Path.Combine(parentDestinationDirectory, subDirectoryName));
        bool blockedByFile = File.Exists(candidate);
        bool blockedByLinkDirectory =
            Directory.Exists(candidate) &&
            IsFileSystemLink(candidate);
        return !blockedByFile && !blockedByLinkDirectory
            ? candidate
            : GetAvailableDestinationPath(parentDestinationDirectory, subDirectoryName);
    }

    public static string GetAvailablePath(string desiredPath, ISet<string>? reservedPaths = null)
    {
        string normalizedPath = Path.GetFullPath(desiredPath);
        if (!PathExists(normalizedPath) && ReservePath(normalizedPath, reservedPaths))
        {
            return normalizedPath;
        }

        string trimmedDesired = Path.TrimEndingDirectorySeparator(normalizedPath);
        string? directoryPath = Path.GetDirectoryName(trimmedDesired);
        string name = Path.GetFileName(trimmedDesired);
        bool treatAsWholeName =
            normalizedPath.EndsWith(Path.DirectorySeparatorChar) ||
            normalizedPath.EndsWith(Path.AltDirectorySeparatorChar) ||
            Directory.Exists(trimmedDesired) ||
            (name.StartsWith('.') && name.IndexOf('.', 1) < 0);
        string extension = treatAsWholeName ? string.Empty : Path.GetExtension(name);
        string baseName = string.IsNullOrEmpty(extension)
            ? name
            : Path.GetFileNameWithoutExtension(name);

        if (string.IsNullOrWhiteSpace(directoryPath))
        {
            directoryPath = Directory.GetCurrentDirectory();
        }

        for (int index = 2; ; index++)
        {
            string candidateName = string.IsNullOrEmpty(extension)
                ? $"{baseName} ({index})"
                : $"{baseName} ({index}){extension}";
            string candidatePath = Path.Combine(directoryPath, candidateName);
            if (!PathExists(candidatePath) && ReservePath(candidatePath, reservedPaths))
            {
                return candidatePath;
            }
        }
    }

    public static bool IsPathUnderDirectory(string candidatePath, string directoryPath)
    {
        string normalizedCandidate = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidatePath));
        string normalizedDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directoryPath));

        if (string.Equals(normalizedCandidate, normalizedDirectory, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string prefix = normalizedDirectory.EndsWith(Path.DirectorySeparatorChar) ||
                        normalizedDirectory.EndsWith(Path.AltDirectorySeparatorChar)
            ? normalizedDirectory
            : normalizedDirectory + Path.DirectorySeparatorChar;
        return normalizedCandidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    public static bool PathsOverlap(string firstPath, string secondPath)
    {
        if (!TryResolvePathIdentity(firstPath, out string first) ||
            !TryResolvePathIdentity(secondPath, out string second))
        {
            // This predicate is also used for validating not-yet-created
            // mapping roots.  Keep its historical lexical behavior for paths
            // whose provider cannot expose an identity; actual directory
            // transfers use IsPathUnderDirectoryResolved below, which fails
            // closed instead.
            try
            {
                return IsPathUnderDirectory(firstPath, secondPath) ||
                       IsPathUnderDirectory(secondPath, firstPath);
            }
            catch
            {
                return true;
            }
        }

        return IsPathUnderDirectory(first, second) ||
               IsPathUnderDirectory(second, first);
    }

    /// <summary>
    /// Returns whether an entry is already a direct child of a destination
    /// directory after resolving junctions, symbolic links and filesystem
    /// aliases. If the physical identity cannot be resolved, an exact lexical
    /// parent match is retained as a conservative fallback.
    /// </summary>
    public static bool IsEntryDirectlyInDirectoryResolved(
        string entryPath,
        string directoryPath)
    {
        try
        {
            string normalizedEntry = Path.GetFullPath(entryPath);
            string? parentPath = Path.GetDirectoryName(normalizedEntry);
            if (string.IsNullOrWhiteSpace(parentPath))
            {
                return false;
            }

            if (TryResolvePathIdentity(parentPath, out string resolvedParent) &&
                TryResolvePathIdentity(directoryPath, out string resolvedDirectory))
            {
                return string.Equals(
                    resolvedParent,
                    resolvedDirectory,
                    StringComparison.OrdinalIgnoreCase);
            }

            return string.Equals(
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(parentPath)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(directoryPath)),
                StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Returns whether any source directory contains the destination directory
    /// after resolving junctions, symbolic links and filesystem aliases.
    /// Transfers matching this condition must be rejected before a Shell
    /// operation is started.
    /// </summary>
    internal static bool IsUnsafeDirectoryTransfer(
        IEnumerable<string> sourcePaths,
        string? destinationPath)
    {
        if (string.IsNullOrWhiteSpace(destinationPath))
        {
            return false;
        }

        string normalizedDestination;
        try
        {
            normalizedDestination = Path.GetFullPath(destinationPath);
        }
        catch
        {
            return false;
        }

        foreach (string sourcePath in sourcePaths)
        {
            if (string.IsNullOrWhiteSpace(sourcePath))
            {
                continue;
            }

            string normalizedSource;
            try
            {
                normalizedSource = Path.GetFullPath(sourcePath);
            }
            catch
            {
                continue;
            }

            if (Directory.Exists(normalizedSource) &&
                IsPathUnderDirectoryResolved(
                    normalizedDestination,
                    normalizedSource))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Pure lexical overlap guard for UI-thread drag-hover paths where touching
    /// disk or SMB shares (<c>Directory.Exists</c> / symlink handle resolution)
    /// would stall pointer input. Full junction-aware <see cref="IsUnsafeDirectoryTransfer"/>
    /// still runs off-UI-thread before any drop transfer commits.
    /// </summary>
    internal static bool IsLexicallyUnsafeDirectoryTransfer(
        IEnumerable<string> sourcePaths,
        string? destinationPath)
    {
        if (string.IsNullOrWhiteSpace(destinationPath))
        {
            return false;
        }

        string normalizedDestination;
        try
        {
            normalizedDestination = Path.GetFullPath(destinationPath);
        }
        catch
        {
            return false;
        }

        foreach (string sourcePath in sourcePaths)
        {
            if (string.IsNullOrWhiteSpace(sourcePath))
            {
                continue;
            }

            string normalizedSource;
            try
            {
                normalizedSource = Path.GetFullPath(sourcePath);
            }
            catch
            {
                continue;
            }

            if (IsPathUnderDirectory(normalizedDestination, normalizedSource))
            {
                return true;
            }
        }

        return false;
    }

    public static bool IsPathUnderDirectoryResolved(string candidatePath, string directoryPath)
    {
        if (!TryResolvePathIdentity(candidatePath, out string candidate) ||
            !TryResolvePathIdentity(directoryPath, out string directory))
        {
            // Fail closed for directory safety checks.  Returning false here
            // would allow an operation whose real filesystem identity could
            // not be verified.
            return true;
        }

        return IsPathUnderDirectory(
            candidate,
            directory);
    }

    public static bool TryIsPathUnderDirectoryResolved(
        string candidatePath,
        string directoryPath,
        out bool isUnderDirectory)
    {
        isUnderDirectory = false;
        if (!TryResolvePathIdentity(candidatePath, out string candidate) ||
            !TryResolvePathIdentity(directoryPath, out string directory))
        {
            return false;
        }

        isUnderDirectory = IsPathUnderDirectory(candidate, directory);
        return true;
    }

    /// <summary>
    /// Resolves existing junctions and symbolic-link directories before doing
    /// overlap checks. The final destination may not exist yet, so only the
    /// existing prefix is resolved and the missing suffix is preserved.
    /// </summary>
    internal static bool TryResolvePathIdentity(string path, out string resolvedPath)
    {
        if (!TryResolvePathWithMissingSuffix(path, out resolvedPath))
        {
            return false;
        }

        if ((Directory.Exists(resolvedPath) || File.Exists(resolvedPath)) &&
            Win32Helper.TryGetFinalPath(resolvedPath, out string finalPath))
        {
            resolvedPath = Path.TrimEndingDirectorySeparator(
                Path.GetFullPath(finalPath));
            return true;
        }

        // When the leaf destination does not exist yet (e.g. copying C:\Real\Box
        // into Z:\Box\Backup where Z: is a subst drive mapped to C:\Real), walk
        // up to the deepest existing ancestor so GetFinalPathNameByHandle resolves
        // DOS device / subst aliases on the existing prefix.
        string? currentAncestor = Path.GetDirectoryName(resolvedPath);
        while (!string.IsNullOrWhiteSpace(currentAncestor))
        {
            if (Directory.Exists(currentAncestor))
            {
                if (Win32Helper.TryGetFinalPath(currentAncestor, out string finalAncestor))
                {
                    string normalizedFinalAncestor = Path.TrimEndingDirectorySeparator(
                        Path.GetFullPath(finalAncestor));
                    string relativeSuffix = Path.GetRelativePath(currentAncestor, resolvedPath);
                    resolvedPath = Path.TrimEndingDirectorySeparator(
                        Path.GetFullPath(Path.Combine(normalizedFinalAncestor, relativeSuffix)));
                }

                break;
            }

            string? nextAncestor = Path.GetDirectoryName(currentAncestor);
            if (string.Equals(nextAncestor, currentAncestor, StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            currentAncestor = nextAncestor;
        }

        return true;
    }

    private void EnsureSafeDirectoryTransfers(
        IEnumerable<TransferOperation> operations,
        bool allowShellLinkDelegation = false)
    {
        foreach (var operation in operations)
        {
            if (!allowShellLinkDelegation && IsFileSystemLink(operation.SourcePath))
            {
                throw new InvalidOperationException(
                    _localizationService?.T("Widget.Error.UnsafeFolderTransfer") ??
                    UnsafeFolderTransferFallbackMessage);
            }

            if (!Directory.Exists(operation.SourcePath))
            {
                continue;
            }

            // IsPathUnderDirectoryResolved deliberately returns true when an
            // identity cannot be verified, so a directory transfer never
            // falls back to a lexical-only safety decision.
            if (IsPathUnderDirectoryResolved(operation.DestinationPath, operation.SourcePath))
            {
                throw new InvalidOperationException(
                    _localizationService?.T("Widget.Error.UnsafeFolderTransfer") ??
                    UnsafeFolderTransferFallbackMessage);
            }
        }
    }

    private static void EnsureSafeRecursiveDirectoryCopy(
        string sourceDirectory,
        string destinationDirectory,
        ISet<string> visitedSourceDirectories)
    {
        if (IsFileSystemLink(sourceDirectory) ||
            IsPathUnderDirectoryResolved(destinationDirectory, sourceDirectory) ||
            !TryResolvePathIdentity(sourceDirectory, out string sourceIdentity) ||
            !visitedSourceDirectories.Add(sourceIdentity))
        {
            throw new InvalidOperationException(
                UnsafeFolderTransferFallbackMessage);
        }
    }

    /// <summary>
    /// Copies one entry through the shared CreateNew-based core: a competing
    /// file at the planned destination fails the copy untouched, and this
    /// copy's own partial destination is cleaned up through its handle.
    /// </summary>
    private static async Task CopyEntryAsync(
        string sourcePath,
        string destinationPath)
    {
        if (File.Exists(sourcePath))
        {
            await CopyFileWithProgressAsync(
                sourcePath,
                destinationPath,
                new TransferProgressReporter(progress: null, totalItems: 1),
                CancellationToken.None);
            return;
        }

        if (Directory.Exists(sourcePath))
        {
            await CopyDirectoryAsync(
                sourcePath,
                destinationPath,
                new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                new List<CopiedSourceFileRecord>());
        }
    }

    private static async Task MoveEntryAsync(
        string sourcePath,
        string destinationPath,
        Action<IReadOnlyList<FileTransferResult>>? onMergedLeaves = null)
    {
        if (File.Exists(sourcePath))
        {
            await MoveFileAsync(sourcePath, destinationPath);
            return;
        }

        if (Directory.Exists(sourcePath))
        {
            await MoveDirectoryAsync(sourcePath, destinationPath, onMergedLeaves);
        }
    }

    private static Task MoveFileAsync(string sourceFilePath, string destinationFilePath)
    {
        // The progress path already tries the atomic rename first and then
        // runs the handle-held cross-volume transaction; headless callers
        // just pass a null reporter.
        return MoveFileWithProgressAsync(
            sourceFilePath,
            destinationFilePath,
            new TransferProgressReporter(progress: null, totalItems: 1),
            CancellationToken.None);
    }

    private static async Task MoveDirectoryAsync(
        string sourceDirectory,
        string destinationDirectory,
        Action<IReadOnlyList<FileTransferResult>>? onMergedLeaves = null)
    {
        IReadOnlyList<FileTransferResult>? mergedLeaves = await MoveDirectoryWithProgressAsync(
            sourceDirectory,
            destinationDirectory,
            estimate: null,
            new TransferProgressReporter(progress: null, totalItems: 1),
            CancellationToken.None);
        if (mergedLeaves is not null && onMergedLeaves is not null)
        {
            onMergedLeaves(mergedLeaves);
        }
    }

    internal static IReadOnlyList<FileTransferResult> BuildManagedMergedLeafResults(
        IReadOnlyList<FileTransferResult> copiedSubDirectories,
        IReadOnlyList<CopiedSourceFileRecord> copiedSourceFiles)
    {
        var merged = new List<FileTransferResult>(
            copiedSubDirectories.Count + copiedSourceFiles.Count);
        foreach (FileTransferResult dir in copiedSubDirectories)
        {
            if (!string.IsNullOrWhiteSpace(dir.SourcePath) &&
                !string.IsNullOrWhiteSpace(dir.DestinationPath))
            {
                merged.Add(dir);
            }
        }

        foreach (CopiedSourceFileRecord file in copiedSourceFiles)
        {
            if (!string.IsNullOrWhiteSpace(file.SourceFilePath) &&
                !string.IsNullOrWhiteSpace(file.DestinationFilePath))
            {
                merged.Add(new FileTransferResult(
                    file.SourceFilePath,
                    file.DestinationFilePath));
            }
        }

        return merged;
    }

    /// <summary>
    /// Deletes a moved directory's source tree strictly against the manifest
    /// of files that were copied to the destination. The current source tree
    /// must match the manifest exactly: a file that appeared, disappeared, or
    /// changed after the copy aborts the whole cleanup with
    /// <see cref="FileTransferSourceChangedException"/> before anything is
    /// deleted, so a concurrent writer can never lose data. Read-only files
    /// are cleared before their delete and restored when it fails, matching
    /// the single-file move path.
    /// </summary>
    internal static void DeleteSourceTreeByManifest(
        string sourceDirectory,
        string destinationDirectory,
        IReadOnlyList<CopiedSourceFileRecord> copiedFiles)
    {
        var exactManifest = new Dictionary<string, CopiedSourceFileRecord>(
            StringComparer.Ordinal);
        var caseInsensitiveManifest = new Dictionary<string, CopiedSourceFileRecord>(
            StringComparer.OrdinalIgnoreCase);
        var ambiguousCaseInsensitiveKeys = new HashSet<string>(
            StringComparer.OrdinalIgnoreCase);
        foreach (CopiedSourceFileRecord record in copiedFiles)
        {
            if (!exactManifest.TryAdd(record.SourceFilePath, record))
            {
                throw new FileTransferSourceChangedException(
                    sourceDirectory,
                    destinationDirectory);
            }

            if (!caseInsensitiveManifest.TryAdd(record.SourceFilePath, record))
            {
                ambiguousCaseInsensitiveKeys.Add(record.SourceFilePath);
            }
        }

        int currentFileCount = 0;
        var matchedManifestKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (string filePath in Directory.EnumerateFiles(
                     sourceDirectory,
                     "*",
                     SearchOption.AllDirectories))
        {
            currentFileCount++;
            if (!exactManifest.TryGetValue(filePath, out CopiedSourceFileRecord record) &&
                (ambiguousCaseInsensitiveKeys.Contains(filePath) ||
                 !caseInsensitiveManifest.TryGetValue(filePath, out record)))
            {
                throw new FileTransferSourceChangedException(
                    sourceDirectory,
                    destinationDirectory);
            }

            if (!matchedManifestKeys.Add(record.SourceFilePath))
            {
                throw new FileTransferSourceChangedException(
                    sourceDirectory,
                    destinationDirectory);
            }

            var currentInfo = new FileInfo(filePath);
            if (!currentInfo.Exists ||
                currentInfo.Length != record.Length ||
                currentInfo.LastWriteTimeUtc != record.LastWriteTimeUtc)
            {
                throw new FileTransferSourceChangedException(
                    sourceDirectory,
                    destinationDirectory);
            }
        }

        if (currentFileCount != exactManifest.Count ||
            matchedManifestKeys.Count != exactManifest.Count)
        {
            // Every remaining file matched, so a manifest entry is gone: the
            // source was manipulated during the copy. Fail closed.
            throw new FileTransferSourceChangedException(
                sourceDirectory,
                destinationDirectory);
        }

        foreach (CopiedSourceFileRecord record in copiedFiles)
        {
            string filePath = record.SourceFilePath;
            if (!File.Exists(filePath))
            {
                throw new IOException(
                    $"The copied source file disappeared before cleanup: '{filePath}'");
            }

            // Handle-bound deletion: the object at the path is deleted only
            // while its identity still matches the manifest record, closing
            // the gap between the tree validation above and each delete.
            // Without a recorded identity there is no deletion authority:
            // fail closed (both copies stay).
            if (record.Identity is not { } recordIdentity)
            {
                throw new FileTransferSourceCleanupException(
                    sourceDirectory,
                    destinationDirectory,
                    new IOException(
                        $"The copied source file has no recorded object identity: '{filePath}'"));
            }

            if (!TryDeleteFileByIdentity(filePath, recordIdentity))
            {
                // Could not delete through a verified handle (locked by
                // another process, or the object was swapped in the
                // narrow window after the tree validation): the complete
                // destination stays and the source is kept — fail closed
                // either way, reported as a cleanup failure.
                throw new FileTransferSourceCleanupException(
                    sourceDirectory,
                    destinationDirectory,
                    new IOException(
                        $"The copied source file could not be deleted through a verified handle: '{filePath}'"));
            }
        }

        // Empty directories (original and newly created ones alike) are safe
        // to remove: a non-empty directory fails the non-recursive delete, so
        // unmanifested content can only survive, never disappear.
        foreach (string directory in Directory.EnumerateDirectories(
                     sourceDirectory,
                     "*",
                     SearchOption.AllDirectories)
                     .OrderByDescending(path => path.Length))
        {
            Directory.Delete(directory, recursive: false);
        }

        Directory.Delete(sourceDirectory, recursive: false);
    }

    /// <summary>
    /// Captures the current file manifest of a directory tree. Used by
    /// best-effort deletions of DeskBox-owned copies, where "everything that
    /// is there right now" is the exact set to remove.
    /// </summary>
    internal static List<CopiedSourceFileRecord> CollectCurrentFileManifest(
        string directoryPath)
    {
        var records = new List<CopiedSourceFileRecord>();
        foreach (string filePath in Directory.EnumerateFiles(
                     directoryPath,
                     "*",
                     SearchOption.AllDirectories))
        {
            var info = new FileInfo(filePath);
            records.Add(new CopiedSourceFileRecord(
                filePath,
                info.Length,
                info.LastWriteTimeUtc,
                TryCaptureSourceIdentity(filePath)));
        }

        return records;
    }

    /// <summary>
    /// Merges a migrated directory copy back to its original location,
    /// conservatively: a child whose original is missing moves back; a child
    /// with an existing original twin is KEPT as a duplicate (content
    /// equality cannot be proven without deleting data, and this runs in a
    /// rollback where the original side may already have been partially
    /// deleted — a same-named subtree on the copy side can be the ONLY
    /// remaining copy of some of its files); same-named directories merge
    /// recursively. The copy directory disappears only once empty.
    /// </summary>
    internal static async Task RestoreMigratedDirectoryPreservingExistingAsync(
        string copiedDirectory,
        string originalDirectory)
    {
        if (!Directory.Exists(copiedDirectory))
        {
            return;
        }

        Directory.CreateDirectory(originalDirectory);
        var reporter = new TransferProgressReporter(progress: null, totalItems: 1);
        foreach (string copiedChild in Directory.EnumerateFileSystemEntries(copiedDirectory).ToList())
        {
            string originalChild = Path.Combine(
                originalDirectory,
                Path.GetFileName(copiedChild));
            try
            {
                if (File.Exists(originalChild))
                {
                    // Both copies stay: deciding "same content" from size and
                    // timestamp cannot authorize a delete, and the migration
                    // residue flow already offers the user manual cleanup.
                    App.Log(
                        $"[FileTransfer] Migration merge-back kept " +
                        $"'{copiedChild}' next to its original " +
                        $"'{originalChild}' (duplicates are never auto-deleted).");
                }
                else if (Directory.Exists(originalChild))
                {
                    if (Directory.Exists(copiedChild))
                    {
                        // Recurse child-by-child: never delete a same-named
                        // copied subtree wholesale — part of it may be the
                        // last remaining copy of files already deleted from
                        // the original during the failed source cleanup.
                        await RestoreMigratedDirectoryPreservingExistingAsync(
                            copiedChild,
                            originalChild);
                    }
                }
                else if (Directory.Exists(copiedChild))
                {
                    Directory.CreateDirectory(originalChild);
                    await RestoreMigratedDirectoryPreservingExistingAsync(
                        copiedChild,
                        originalChild);
                }
                else
                {
                    await MoveEntryWithProgressAsync(
                        copiedChild,
                        originalChild,
                        estimate: null,
                        reporter,
                        CancellationToken.None);
                }
            }
            catch (Exception ex)
            {
                App.Log(
                    $"[FileTransfer] Migration merge-back skipped " +
                    $"'{copiedChild}' -> '{originalChild}': {ex.Message}");
            }
        }

        if (Directory.Exists(copiedDirectory) &&
            !Directory.EnumerateFileSystemEntries(copiedDirectory).Any())
        {
            Directory.Delete(copiedDirectory, recursive: false);
        }
    }

    private static async Task DeleteEntryAsync(string path)
    {
        if (File.Exists(path))
        {
            await Task.Run(() => File.Delete(path));
            DeskBox.Platform.DesktopIconPositionInterop.NotifyShellItemDeleted(path, wasDirectory: false);
            return;
        }
        if (Directory.Exists(path))
        {
            await Task.Run(() => Directory.Delete(path, recursive: true));
            DeskBox.Platform.DesktopIconPositionInterop.NotifyShellItemDeleted(path, wasDirectory: true);
        }
    }

    private static string GetAvailableDestinationPath(string destinationFolder, string name) =>
        GetAvailablePath(Path.Combine(destinationFolder, name));

    /// <summary>
    /// Open a file or shortcut using the default application.
    /// </summary>
    public static OpenItemResult OpenItem(WidgetItem item, IntPtr ownerHwnd)
    {
        if (item is null)
        {
            return OpenItemResult.Failed;
        }

        string itemPath = item.Path;
        string targetPath = item.TargetPath;
        bool isShortcut = item.IsShortcut;
        OpenItemResult result = OpenItemCore(
            itemPath,
            targetPath,
            isShortcut,
            ownerHwnd,
            trace: null,
            out string resolvedTargetPath);

        // Keep the synchronous compatibility path's existing hydration
        // behavior, but never mutate a WidgetItem from the asynchronous launch
        // worker. The UI path uses OpenItemAsync below and only needs the result.
        if (ShortcutHelper.IsShellLinkPath(itemPath) &&
            string.IsNullOrWhiteSpace(item.TargetPath) &&
            !string.IsNullOrWhiteSpace(resolvedTargetPath))
        {
            item.TargetPath = resolvedTargetPath;
        }

        return result;
    }

    /// <summary>
    /// Show a file in Windows Explorer with it selected. On a shortcut,
    /// "open file location" means the TARGET's folder (like the native
    /// menu); unresolvable targets — url shortcuts, broken links, shell
    /// namespace items — fall back to the shortcut's own folder.
    /// </summary>
    public static void ShowInExplorer(WidgetItem item)
    {
        var path = item.Path;
        if (string.IsNullOrEmpty(path))
        {
            return;
        }

        ShellLaunchService.FireAndForgetRevealInExplorer(
            path,
            resolveShortcutTarget: true);
    }

    public enum OpenItemResult
    {
        OpenedOrHandled,

        /// <summary>
        /// The shortcut's stored target is missing, so the link was handed to
        /// Windows instead of being launched. Nothing was opened here, which is
        /// why this is not folded into <see cref="OpenedOrHandled"/>.
        /// </summary>
        ShortcutTargetMissing,
        ShortcutDeleted,
        Busy,

        /// <summary>
        /// No shell association exists for this item, so any Shell dispatch
        /// would spawn its own picker and report a dismissal as a silent
        /// success. The caller must show an observable picker instead.
        /// </summary>
        RequiresOpenWithPicker,

        Failed,
        ShortcutWorkingDirectoryTooLong,
        LongShortcutLaunchFailed,
        Unconfirmed
    }

    /// <summary>
    /// Get the desktop folder paths (user and public).
    /// </summary>
    public static (string UserDesktop, string PublicDesktop) GetDesktopPaths()
    {
        return (
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory)
        );
    }

    private static Task CopyDirectoryAsync(
        string sourceDirectory,
        string destinationDirectory)
    {
        return CopyDirectoryAsync(
            sourceDirectory,
            destinationDirectory,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            new List<CopiedSourceFileRecord>());
    }

    /// <summary>
    /// Copies one directory tree through the shared core. Completed children
    /// are never rolled back (Explorer semantics); the manifest of copied
    /// source files feeds the directory-move source cleanup, which runs only
    /// after the whole tree has copied and been verified.
    /// </summary>
    private static async Task CopyDirectoryAsync(
        string sourceDirectory,
        string destinationDirectory,
        ISet<string> visitedSourceDirectories,
        List<CopiedSourceFileRecord> copiedSourceFiles,
        List<FileTransferResult>? copiedSubDirectories = null)
    {
        EnsureSafeRecursiveDirectoryCopy(
            sourceDirectory,
            destinationDirectory,
            visitedSourceDirectories);
        Directory.CreateDirectory(destinationDirectory);

        foreach (string filePath in Directory.EnumerateFiles(sourceDirectory))
        {
            if (IsFileSystemLink(filePath))
            {
                throw new InvalidOperationException(
                    UnsafeFolderTransferFallbackMessage);
            }

            string destinationFilePath = GetAvailableDestinationPath(destinationDirectory, Path.GetFileName(filePath));
            // Capture the pre-copy state: a mismatch during cleanup means
            // the file changed while it was being copied. FileInfo stats
            // lazily on first property access, so read both values now.
            var sourceInfo = new FileInfo(filePath);
            long sourceLength = sourceInfo.Length;
            DateTime sourceLastWriteUtc = sourceInfo.LastWriteTimeUtc;
            // The source identity comes from the copy's own handle: it
            // describes the object that was actually read, never whatever
            // may have appeared at the path after the copy finished.
            (FileTransferSourceIdentity? sourceIdentity, _) =
                await CopyFileWithProgressAsync(
                    filePath,
                    destinationFilePath,
                    new TransferProgressReporter(progress: null, totalItems: 1),
                    CancellationToken.None);
            copiedSourceFiles.Add(new CopiedSourceFileRecord(
                filePath,
                sourceLength,
                sourceLastWriteUtc,
                sourceIdentity,
                destinationFilePath));
        }

        foreach (string subDirectory in Directory.EnumerateDirectories(sourceDirectory))
        {
            string folderName = Path.GetFileName(subDirectory);
            string destinationSubDirectory = ResolveNestedDirectoryDestinationPath(
                destinationDirectory,
                folderName);
            copiedSubDirectories?.Add(new FileTransferResult(
                subDirectory,
                destinationSubDirectory));
            await CopyDirectoryAsync(
                subDirectory,
                destinationSubDirectory,
                visitedSourceDirectories,
                copiedSourceFiles,
                copiedSubDirectories);
        }
    }

    private static bool PathExists(string path)
    {
        return File.Exists(path) || Directory.Exists(path);
    }

    private static bool ReservePath(string path, ISet<string>? reservedPaths)
    {
        if (reservedPaths is null)
        {
            return true;
        }

        return reservedPaths.Add(path);
    }

    // ─── Shell file operation bridge ──────────────────────────────────
    // The SHFileOperation declaration and its SHFILEOPSTRUCT marshaling
    // struct live in DeskBox.Platform.FileTransferNativeMethods.

    // ─── Copy-then-delete source identity ───────────────────────────────

    /// <summary>
    /// Identity of a source file captured before a copy-then-delete move.
    /// The NTFS file key survives path-based replacement (a new file created
    /// at the same path gets a new key), which length/timestamp comparison
    /// cannot detect. The key does NOT survive in-place edits: opening and
    /// rewriting a file keeps its key, so length and timestamp must still
    /// match before the source may be deleted. File systems that provide no
    /// stable file keys grant no deletion authority at all: matching never
    /// falls back to length + timestamp for destructive operations.
    /// </summary>
    /// <summary>
    /// A full 128-bit file system object id (FILE_ID_128). The legacy 64-bit
    /// nFileIndex from BY_HANDLE_FILE_INFORMATION is not guaranteed unique
    /// on ReFS, so identity comparisons use the full id from
    /// FileTransferNativeMethods.GetFileInformationByHandleEx(FileTransferNativeMethods.FileIdInfo).
    /// </summary>
    internal readonly record struct FileId128(ulong High, ulong Low);

    internal readonly record struct FileTransferSourceIdentity(
        long Length,
        DateTime LastWriteTimeUtc,
        ulong VolumeSerialNumber,
        FileId128? FileId,
        DateTime? CreationTimeUtc = null);

    internal static bool DirectoryFileIdMatches(
        FileTransferSourceIdentity current,
        FileTransferSourceIdentity expected) =>
        current.VolumeSerialNumber != 0 &&
        current.VolumeSerialNumber == expected.VolumeSerialNumber &&
        current.FileId is { } currentId &&
        expected.FileId is { } expectedId &&
        currentId == expectedId;

    // The BY_HANDLE view and the kernel32 handle-identity entry points live
    // in DeskBox.Platform.FileTransferNativeMethods.

    internal static FileTransferSourceIdentity? TryCaptureSourceIdentity(string path)
    {
        try
        {
            // Native open (not FileStream): FILE_FLAG_BACKUP_SEMANTICS makes
            // this work for DIRECTORIES as well as files, so recovery
            // receipts can identify folder items too.
            string extendedPath = StorageMigrationNativeMethods.Extended(Path.GetFullPath(path));
            using SafeFileHandle handle = FileTransferNativeMethods.CreateFileW(
                extendedPath,
                0,
                ShareRead | ShareWrite | ShareDelete,
                IntPtr.Zero,
                OpenExisting,
                FileFlagBackupSemantics | FileFlagOpenReparsePoint,
                IntPtr.Zero);
            if (handle.IsInvalid)
            {
                return null;
            }

            return IdentityFromHandle(handle);
        }
        catch
        {
            return null;
        }
    }

    internal static bool SourceFileMatchesIdentity(
        string path,
        FileTransferSourceIdentity expected)
    {
        return TryCaptureSourceIdentity(path) is { } current &&
            SourceIdentityMatches(current, expected);
    }

    /// <summary>
    /// Captures the durable undo receipt for a history item: the object
    /// identity of whatever this result's physical move just produced at its
    /// destination. Null means the file system could not provide one, and the
    /// entry gets no automatic undo authority.
    /// </summary>
    internal static Models.DesktopOrganizationDestinationIdentity? CaptureUndoReceiptIdentity(
        string destinationPath)
    {
        return TryCaptureSourceIdentity(destinationPath) is { } identity &&
            identity.FileId is { } fileId
                ? new Models.DesktopOrganizationDestinationIdentity
                {
                    VolumeSerialNumber = identity.VolumeSerialNumber,
                    FileIdHigh = fileId.High,
                    FileIdLow = fileId.Low,
                }
                : null;
    }

    /// <summary>
    /// True while the object at the history item's destination still carries
    /// the recorded receipt. Entries without a receipt (legacy history) have
    /// no automatic undo authority.
    /// </summary>
    internal static bool UndoReceiptStillMatches(
        string destinationPath,
        Models.DesktopOrganizationDestinationIdentity? receipt)
    {
        if (receipt is null)
        {
            return false;
        }

        return TryCaptureSourceIdentity(destinationPath) is { } current &&
            current.FileId is { } currentId &&
            currentId == new FileId128(receipt.FileIdHigh, receipt.FileIdLow) &&
            current.VolumeSerialNumber == receipt.VolumeSerialNumber;
    }

    internal static bool SourceIdentityMatches(
        FileTransferSourceIdentity current,
        FileTransferSourceIdentity expected)
    {
        if (expected.FileId is null && current.FileId is null)
        {
            // This file system provides no stable object ids: metadata
            // alone is not an ownership proof, so destructive operations
            // have no say here. (Copies still work; deletions do not.)
            return false;
        }

        if ((expected.FileId is null) != (current.FileId is null))
        {
            // The same file system answers file-id queries consistently for
            // the same object; one stat seeing an id and the other not means
            // the object at the path is no longer the one that was captured.
            return false;
        }

        if (expected.FileId is { } expectedId &&
            current.FileId is { } currentId &&
            expectedId != currentId)
        {
            // The path holds a different file object than the one copied.
            return false;
        }

        if (expected.VolumeSerialNumber != current.VolumeSerialNumber)
        {
            // The object now reports a different volume (reparse point swap).
            return false;
        }

        // A matching file key proves the same object, NOT that its content
        // is unchanged: an in-place edit keeps the key. Only an identical
        // length and write time together prove the copied content is still
        // current, so the source may not be deleted without all of them.
        return current.Length == expected.Length &&
            current.LastWriteTimeUtc == expected.LastWriteTimeUtc;
    }

    // ─── Handle-bound source deletion ─────────────────────────────────

    private const uint GenericReadAccess = 0x80000000;
    private const uint GenericWriteAccess = 0x40000000;
    private const uint DeleteAccess = 0x00010000;
    private const uint FileWriteAttributesAccess = 0x00000100;
    private const uint ShareRead = 0x00000001;
    private const uint ShareWrite = 0x00000002;
    private const uint ShareDelete = 0x00000004;
    private const uint ShareNone = 0;
    private const uint OpenExisting = 3;
    private const uint CreateNewDisposition = 1;
    private const uint FileFlagOverlapped = 0x40000000;
    private const int FileDispositionInfoClass = 4; // FILE_INFO_BY_HANDLE_CLASS.FileTransferNativeMethods.FileDispositionInfo
    private const int ErrorAccessDenied = 5;
    private const int ErrorSharingViolation = 32;
    private const int ErrorAlreadyExists = 183;

    // CreateFileW / SetFileInformationByHandle / SetFileBasicInfoByHandle /
    // GetFileInformationByHandleEx and their marshaling structures live in
    // DeskBox.Platform.FileTransferNativeMethods.

    private const int FileBasicInfoClass = 0;
    private const int FileAttributeTagInfoClass = 9;
    private const int FileIdInfoClass = 18; // FILE_INFO_BY_HANDLE_CLASS.FileTransferNativeMethods.FileIdInfo
    private const uint ReadOnlyAttribute = 0x00000001;
    private const uint FileAttributeNormal = 0x00000080;
    private const uint ReparsePointAttribute = 0x00000400;
    private const uint FileFlagOpenReparsePoint = 0x00200000;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint FileFlagSequentialScan = 0x08000000;

    /// <summary>
    /// Opens <paramref name="path"/> while atomically rejecting filesystem
    /// links and mount points so cross-volume copy/move and source-cleanup
    /// passes can never follow a symbolic link to read or delete an external
    /// target. Uses a zero-access metadata probe handle first so online-only
    /// (dehydrated) OneDrive/cloud placeholders are never opened with
    /// <c>FILE_OPEN_REPARSE_POINT | FILE_READ_DATA</c> (which <c>cldflt.sys</c>
    /// rejects with <c>ERROR_CLOUD_FILE_INVALID_REQUEST</c>), while verifying
    /// 128-bit object identity across the normal filter-attached reopen.
    /// </summary>
    internal static SafeFileHandle OpenSourceHandleRejectingLinks(
        string path,
        uint desiredAccess,
        uint shareMode,
        uint flagsAndAttributes,
        out bool rejectedAsLink,
        out int lastWin32Error,
        bool includeWriteAttributesWhenReadOnly = false)
    {
        rejectedAsLink = false;
        lastWin32Error = 0;
        string extendedPath = StorageMigrationNativeMethods.Extended(Path.GetFullPath(path));

        SafeFileHandle probeHandle = FileTransferNativeMethods.CreateFileW(
            extendedPath,
            0,
            ShareRead | ShareWrite | ShareDelete,
            IntPtr.Zero,
            OpenExisting,
            FileFlagOpenReparsePoint | FileFlagBackupSemantics,
            IntPtr.Zero);
        if (probeHandle.IsInvalid)
        {
            lastWin32Error = Marshal.GetLastWin32Error();
            return probeHandle;
        }

        if (!FileTransferNativeMethods.GetFileInformationByHandle(
                probeHandle,
                out FileTransferNativeMethods.ByHandleFileInformation probeInfo))
        {
            lastWin32Error = Marshal.GetLastWin32Error();
            probeHandle.Dispose();
            return new SafeFileHandle(IntPtr.Zero, ownsHandle: true);
        }

        uint effectiveAccess = desiredAccess |
            (includeWriteAttributesWhenReadOnly && (probeInfo.FileAttributes & ReadOnlyAttribute) != 0
                ? FileWriteAttributesAccess
                : 0u);

        if ((probeInfo.FileAttributes & ReparsePointAttribute) == 0)
        {
            probeHandle.Dispose();

            SafeFileHandle directHandle = FileTransferNativeMethods.CreateFileW(
                extendedPath,
                effectiveAccess,
                shareMode,
                IntPtr.Zero,
                OpenExisting,
                flagsAndAttributes | FileFlagOpenReparsePoint,
                IntPtr.Zero);
            if (directHandle.IsInvalid)
            {
                lastWin32Error = Marshal.GetLastWin32Error();
                return directHandle;
            }

            if (!FileTransferNativeMethods.GetFileInformationByHandle(
                    directHandle,
                    out FileTransferNativeMethods.ByHandleFileInformation verifyInfo))
            {
                lastWin32Error = Marshal.GetLastWin32Error();
                directHandle.Dispose();
                return new SafeFileHandle(IntPtr.Zero, ownsHandle: true);
            }

            if ((verifyInfo.FileAttributes & ReparsePointAttribute) != 0)
            {
                rejectedAsLink = true;
                lastWin32Error = ErrorAccessDenied;
                directHandle.Dispose();
                return new SafeFileHandle(IntPtr.Zero, ownsHandle: true);
            }

            return directHandle;
        }

        int tagSize = Marshal.SizeOf<FileTransferNativeMethods.FileAttributeTagInfo>();
        if (!FileTransferNativeMethods.GetFileAttributeTagByHandle(
                probeHandle,
                FileAttributeTagInfoClass,
                out FileTransferNativeMethods.FileAttributeTagInfo tagInfo,
                tagSize) ||
            StorageMigrationNativeMethods.IsDisallowedLinkReparseTag(
                tagInfo.FileAttributes,
                tagInfo.ReparseTag))
        {
            rejectedAsLink = true;
            lastWin32Error = ErrorAccessDenied;
            probeHandle.Dispose();
            return new SafeFileHandle(IntPtr.Zero, ownsHandle: true);
        }

        if (IdentityFromHandle(probeHandle) is not { } reparseIdentity)
        {
            probeHandle.Dispose();
            rejectedAsLink = true;
            lastWin32Error = ErrorAccessDenied;
            return new SafeFileHandle(IntPtr.Zero, ownsHandle: true);
        }

        probeHandle.Dispose();

        SafeFileHandle normalHandle = FileTransferNativeMethods.CreateFileW(
            extendedPath,
            effectiveAccess,
            shareMode,
            IntPtr.Zero,
            OpenExisting,
            flagsAndAttributes,
            IntPtr.Zero);
        if (normalHandle.IsInvalid)
        {
            lastWin32Error = Marshal.GetLastWin32Error();
            return normalHandle;
        }

        if (IdentityFromHandle(normalHandle) is not { } normalIdentity ||
            normalIdentity.VolumeSerialNumber != reparseIdentity.VolumeSerialNumber ||
            normalIdentity.FileId != reparseIdentity.FileId)
        {
            rejectedAsLink = true;
            lastWin32Error = ErrorAccessDenied;
            normalHandle.Dispose();
            return new SafeFileHandle(IntPtr.Zero, ownsHandle: true);
        }

        return normalHandle;
    }

    /// <summary>
    /// Reads the object identity from an already-open handle. The identity
    /// describes exactly the object the handle is bound to, so callers that
    /// keep the handle open can validate and act without any path race. The
    /// id comes from FileTransferNativeMethods.FileIdInfo (full 128 bits — the 64-bit index is not
    /// unique on ReFS); length and timestamps come from the classic
    /// BY_HANDLE view in the same call sequence. A failed 128-bit query
    /// returns null: FileTransferNativeMethods.FileIdInfo is supported everywhere DeskBox runs, so a
    /// failure means an exotic provider, and identity authority is denied
    /// rather than degraded to the non-unique 64-bit index.
    /// </summary>
    internal static FileTransferSourceIdentity? IdentityFromHandle(SafeFileHandle handle)
    {
        if (!FileTransferNativeMethods.GetFileInformationByHandle(handle, out FileTransferNativeMethods.ByHandleFileInformation information))
        {
            return null;
        }

        long length = ((long)information.FileSizeHigh << 32) | information.FileSizeLow;
        long lastWrite =
            ((long)information.LastWriteTimeHigh << 32) | information.LastWriteTimeLow;
        long creation =
            ((long)information.CreationTimeHigh << 32) | information.CreationTimeLow;
        DateTime? creationUtc = creation > 0 ? DateTime.FromFileTimeUtc(creation) : null;
        unsafe
        {
            FileTransferNativeMethods.FileIdInfo idInfo = default;
            if (!FileTransferNativeMethods.GetFileInformationByHandleEx(
                    handle,
                    FileIdInfoClass,
                    out idInfo,
                    sizeof(FileTransferNativeMethods.FileIdInfo)))
            {
                int error = Marshal.GetLastWin32Error();
                return TryFallbackIdentityFromLegacyHandleInfo(
                    in information,
                    error,
                    length,
                    lastWrite,
                    creationUtc);
            }

            ulong low = *(ulong*)idInfo.FileId;
            ulong high = *(ulong*)(idInfo.FileId + 8);
            return new FileTransferSourceIdentity(
                length,
                DateTime.FromFileTimeUtc(lastWrite),
                idInfo.VolumeSerialNumber,
                new FileId128(high, low),
                creationUtc);
        }
    }

    internal static FileTransferSourceIdentity? TryFallbackIdentityFromLegacyHandleInfo(
        in FileTransferNativeMethods.ByHandleFileInformation information,
        int fileIdInfoWin32Error,
        long length,
        long lastWrite,
        DateTime? creationUtc = null)
    {
        // FAT32, exFAT, and legacy SMB dialects reject FileIdInfo (128-bit) with
        // ERROR_INVALID_FUNCTION (1), ERROR_NOT_SUPPORTED (50), or
        // ERROR_INVALID_PARAMETER (87), while populating a unique 64-bit file
        // index in BY_HANDLE_FILE_INFORMATION (ReFS is the only Windows FS with
        // >64-bit FileIds and always supports FileIdInfo). Fail closed if either
        // the volume serial or the 64-bit index is zero.
        const int ErrorInvalidFunction = 1;
        const int ErrorNotSupported = 50;
        const int ErrorInvalidParameter = 87;
        if (fileIdInfoWin32Error is not (ErrorInvalidFunction or ErrorNotSupported or ErrorInvalidParameter))
        {
            return null;
        }

        ulong legacyIndex = ((ulong)information.FileIndexHigh << 32) | information.FileIndexLow;
        if (information.VolumeSerialNumber == 0 || legacyIndex == 0)
        {
            return null;
        }

        return new FileTransferSourceIdentity(
            length,
            DateTime.FromFileTimeUtc(lastWrite),
            information.VolumeSerialNumber,
            new FileId128(0, legacyIndex),
            creationUtc);
    }

    /// <summary>
    /// Marks the object bound to the handle for POSIX-style deletion
    /// (effective when the last handle closes). Read-only objects are
    /// cleared through the same handle, so the deleted object is always the
    /// verified one.
    /// </summary>
    private static bool TrySetDispositionByHandle(
        SafeFileHandle handle,
        in FileTransferNativeMethods.ByHandleFileInformation information,
        string path)
    {
        var disposition = new FileTransferNativeMethods.FileDispositionInfo { Delete = true };
        int dispositionSize = Marshal.SizeOf<FileTransferNativeMethods.FileDispositionInfo>();
        if (FileTransferNativeMethods.SetFileInformationByHandle(
                handle,
                FileDispositionInfoClass,
                ref disposition,
                dispositionSize))
        {
            return true;
        }

        int error = Marshal.GetLastWin32Error();
        if (error != ErrorAccessDenied)
        {
            App.Log($"[FileTransfer] Disposition failed for '{path}' (win32={error}).");
            return false;
        }

        if ((information.FileAttributes & ReadOnlyAttribute) == 0 ||
            !TryClearReadOnlyByHandle(handle, in information))
        {
            App.Log(
                $"[FileTransfer] Read-only clear failed for '{path}' " +
                $"(win32={Marshal.GetLastWin32Error()}, readonly={(information.FileAttributes & ReadOnlyAttribute) != 0}).");
            return false;
        }

        bool retryDeleted = FileTransferNativeMethods.SetFileInformationByHandle(
            handle,
            FileDispositionInfoClass,
            ref disposition,
            dispositionSize);
        if (!retryDeleted)
        {
            App.Log(
                $"[FileTransfer] Disposition retry after read-only clear failed for " +
                $"'{path}' (win32={Marshal.GetLastWin32Error()}).");
        }

        return retryDeleted;
    }

    private static bool TryClearReadOnlyByHandle(
        SafeFileHandle handle,
        in FileTransferNativeMethods.ByHandleFileInformation information)
    {
        // FILE_BASIC_INFO rewrites every field; zeros mean "keep current"
        // for ChangeTime, and the timestamps must be echoed back verbatim.
        // An attributes value of 0 also means "no change", so a file whose
        // only attribute was read-only must become FILE_ATTRIBUTE_NORMAL.
        uint clearedAttributes = information.FileAttributes & ~ReadOnlyAttribute;
        var basic = new FileTransferNativeMethods.FileBasicInfo
        {
            CreationTime = ((long)information.CreationTimeHigh << 32) | information.CreationTimeLow,
            LastAccessTime = ((long)information.LastAccessTimeHigh << 32) | information.LastAccessTimeLow,
            LastWriteTime = ((long)information.LastWriteTimeHigh << 32) | information.LastWriteTimeLow,
            ChangeTime = 0,
            FileAttributes = clearedAttributes == 0 ? FileAttributeNormal : clearedAttributes,
        };
        return FileTransferNativeMethods.SetFileBasicInfoByHandle(
            handle,
            FileBasicInfoClass,
            ref basic,
            Marshal.SizeOf<FileTransferNativeMethods.FileBasicInfo>());
    }

    /// <summary>
    /// Deletes the object at a path only while the handle opened at that
    /// path carries the expected identity: validation and deletion share the
    /// handle, so a file swapped in at the path cannot be deleted instead.
    /// Best-effort — false means the file was kept (mismatch, unavailable
    /// identity, or a failed disposition) and the caller decides how to
    /// surface that.
    /// </summary>
    internal static bool TryDeleteFileByIdentity(
        string path,
        FileTransferSourceIdentity expectedIdentity)
    {
        if (TryDeleteFileByIdentityPass(path, expectedIdentity))
        {
            return true;
        }

        // The delete check reads the read-only attribute snapshotted when
        // the handle was opened: an attribute cleared through the first
        // handle only takes effect for a fresh handle. Retry once after the
        // (verified) clear.
        return TryDeleteFileByIdentityPass(path, expectedIdentity);
    }

    private static bool TryDeleteFileByIdentityPass(
        string path,
        FileTransferSourceIdentity expectedIdentity)
    {
        try
        {
            using SafeFileHandle handle = OpenSourceHandleRejectingLinks(
                path,
                GenericReadAccess | DeleteAccess,
                ShareRead | ShareDelete,
                0,
                out bool rejectedAsLink,
                out int openError,
                includeWriteAttributesWhenReadOnly: true);
            if (handle.IsInvalid)
            {
                // A writer holding the file refuses us (or an unrelated
                // sharing conflict or a filesystem link swap): no deletion
                // without verified non-link exclusivity.
                App.Log(
                    rejectedAsLink
                        ? $"[FileTransfer] Kept '{path}': refused deletion because the path is a filesystem link."
                        : $"[FileTransfer] Kept '{path}': it could not be opened for deletion (win32={openError}).");
                return false;
            }

            if (!FileTransferNativeMethods.GetFileInformationByHandle(handle, out FileTransferNativeMethods.ByHandleFileInformation information) ||
                IdentityFromHandle(handle) is not { } currentIdentity)
            {
                App.Log($"[FileTransfer] Kept '{path}': its identity could not be read for deletion.");
                return false;
            }

            if (!SourceIdentityMatches(currentIdentity, expectedIdentity))
            {
                App.Log($"[FileTransfer] Kept '{path}': it no longer matches the recorded identity.");
                return false;
            }

            if (!TrySetDispositionByHandle(handle, in information, path))
            {
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            App.Log($"[FileTransfer] Kept '{path}': deletion failed ({ex.Message}).");
            return false;
        }
    }

    // ─── Steam dead-shortcut detection ───────────────────────────────────

    /// <summary>
    /// True when the path is a Steam game shortcut (.url) whose game is no
    /// longer installed. This is NOT a display filter: since 2026-09-13 such
    /// shortcuts stay visible because opening them launches Steam's install
    /// flow. The detection is kept as a data source for future organize-mode
    /// cleanup suggestions ("N shortcuts of uninstalled games were found").
    /// </summary>
    internal static bool IsDeadSteamShortcutUrl(string path)
    {
        return Path.GetExtension(path).Equals(".url", StringComparison.OrdinalIgnoreCase) &&
            IsDeadSteamShortcut(path);
    }

    /// <summary>
    /// True when a widget item list can never display this path: missing
    /// entries, desktop.ini, and hidden attributes are excluded by folder
    /// enumeration and watcher refreshes. Steam .url shortcuts - even for
    /// uninstalled games - are always displayable.
    /// </summary>
    internal static bool IsFilteredFromWidgetDisplay(string path)
    {
        return !ShouldDisplayEntry(path);
    }

    private static readonly object s_steamLibLock = new();
    private static SteamLibrarySnapshot? s_steamLibrarySnapshot;
    private static DateTime s_steamLibCacheTime;
    private static readonly TimeSpan SteamLibCacheDuration = TimeSpan.FromMinutes(5);

    private sealed record SteamLibrarySnapshot(
        string? SteamPath,
        string[] DeclaredLibraryPaths,
        long LibraryFileVersion,
        bool IsAuthoritative);

    /// <summary>
    /// Checks whether a .url file is a Steam game shortcut whose game is no longer installed.
    /// Returns true if the shortcut should be filtered out (dead link).
    /// </summary>
    private static bool IsDeadSteamShortcut(string urlFilePath)
    {
        try
        {
            // Quick read: only parse if the file contains "steam://rungameid/"
            string content = File.ReadAllText(urlFilePath);
            int idx = content.IndexOf("steam://rungameid/", StringComparison.OrdinalIgnoreCase);
            if (idx < 0)
            {
                return false; // Not a Steam game shortcut
            }

            // Extract the app ID
            int idStart = idx + "steam://rungameid/".Length;
            int idEnd = idStart;
            while (idEnd < content.Length && char.IsDigit(content[idEnd]))
            {
                idEnd++;
            }

            if (idEnd == idStart)
            {
                return false; // No valid app ID found
            }

            string appId = content[idStart..idEnd];
            return GetSteamGameInstallState(appId) ==
                SteamGameInstallState.NotInstalled;
        }
        catch
        {
            return false; // On any error, keep the shortcut visible
        }
    }

    /// <summary>
    /// Checks if a Steam game is installed by looking for its appmanifest file
    /// in all known Steam library folders.
    /// </summary>
    private static SteamGameInstallState GetSteamGameInstallState(
        string appId)
    {
        SteamLibrarySnapshot snapshot = GetSteamLibrarySnapshot();
        var evidence = new List<(bool IsAvailable, bool HasManifest)>();

        foreach (string libraryPath in snapshot.DeclaredLibraryPaths)
        {
            evidence.Add(InspectSteamLibraryManifest(libraryPath, appId));
        }

        return EvaluateSteamGameInstallState(
            snapshot.IsAuthoritative,
            evidence);
    }

    internal static SteamGameInstallState EvaluateSteamGameInstallState(
        bool snapshotIsAuthoritative,
        IReadOnlyList<(bool IsAvailable, bool HasManifest)> libraries)
    {
        if (libraries.Any(library => library.HasManifest))
        {
            return SteamGameInstallState.Installed;
        }

        if (!snapshotIsAuthoritative ||
            libraries.Count == 0 ||
            libraries.Any(library => !library.IsAvailable))
        {
            return SteamGameInstallState.Unknown;
        }

        return SteamGameInstallState.NotInstalled;
    }

    private static (bool IsAvailable, bool HasManifest)
        InspectSteamLibraryManifest(
            string libraryPath,
            string appId)
    {
        if (!Directory.Exists(libraryPath))
        {
            return (false, false);
        }

        string manifestPath = Path.Combine(
            libraryPath,
            "steamapps",
            $"appmanifest_{appId}.acf");
        try
        {
            System.IO.FileAttributes attributes = File.GetAttributes(manifestPath);
            return (true, !attributes.HasFlag(System.IO.FileAttributes.Directory));
        }
        catch (FileNotFoundException)
        {
            return (true, false);
        }
        catch (DirectoryNotFoundException)
        {
            return (true, false);
        }
        catch (Exception ex) when (
            ex is UnauthorizedAccessException or IOException or NotSupportedException)
        {
            // File.Exists collapses access errors into false, which could hide
            // a valid shortcut. Treat an unreadable library as unknown instead.
            return (false, false);
        }
    }

    /// <summary>
    /// Gets all Steam library folder paths (cached for 5 minutes).
    /// Reads from the registry and libraryfolders.vdf.
    /// </summary>
    private static SteamLibrarySnapshot GetSteamLibrarySnapshot()
    {
        lock (s_steamLibLock)
        {
            string? steamPath = TryGetSteamInstallPath();
            string? libraryFilePath = string.IsNullOrWhiteSpace(steamPath)
                ? null
                : Path.Combine(
                    steamPath,
                    "steamapps",
                    "libraryfolders.vdf");
            long libraryFileVersion = GetOptionalFileVersion(libraryFilePath);
            if (s_steamLibrarySnapshot is not null &&
                string.Equals(
                    s_steamLibrarySnapshot.SteamPath,
                    steamPath,
                    StringComparison.OrdinalIgnoreCase) &&
                s_steamLibrarySnapshot.LibraryFileVersion == libraryFileVersion &&
                DateTime.UtcNow - s_steamLibCacheTime < SteamLibCacheDuration)
            {
                return s_steamLibrarySnapshot;
            }

            var paths = new List<string>();
            bool isAuthoritative = true;

            try
            {
                if (string.IsNullOrEmpty(steamPath) || !Directory.Exists(steamPath))
                {
                    isAuthoritative = false;
                }
                else
                {
                    // Keep every declared path, including currently unavailable
                    // removable/network libraries. Their absence means the
                    // installation state is unknown, not that the game was
                    // uninstalled.
                    paths.Add(steamPath);

                    if (libraryFilePath is not null &&
                        File.Exists(libraryFilePath))
                    {
                        int parsedPathCount = 0;
                        foreach (string line in File.ReadLines(libraryFilePath))
                        {
                            string trimmed = line.Trim();
                            // Look for "path" entries: "path" "D:\\SteamLibrary"
                            if (trimmed.StartsWith(
                                    "\"path\"",
                                    StringComparison.OrdinalIgnoreCase))
                            {
                                int firstQuote = trimmed.IndexOf('"', 7);
                                int secondQuote = firstQuote >= 0
                                    ? trimmed.IndexOf('"', firstQuote + 1)
                                    : -1;
                                if (firstQuote >= 0 && secondQuote > firstQuote)
                                {
                                    string libraryPath =
                                        trimmed[(firstQuote + 1)..secondQuote]
                                            .Replace("\\\\", "\\");
                                    parsedPathCount++;
                                    if (!paths.Contains(
                                            libraryPath,
                                            StringComparer.OrdinalIgnoreCase))
                                    {
                                        paths.Add(libraryPath);
                                    }
                                }
                            }
                        }

                        // A current Steam library file normally contains at
                        // least its default path. Treat an unreadable/unknown
                        // format conservatively instead of hiding shortcuts.
                        if (parsedPathCount == 0)
                        {
                            isAuthoritative = false;
                        }
                    }
                    else
                    {
                        // Without the library registry Steam may still have
                        // games on secondary drives, so root-only evidence is
                        // insufficient to declare a shortcut dead.
                        isAuthoritative = false;
                    }
                }
            }
            catch (Exception ex)
            {
                isAuthoritative = false;
                App.Log($"[FileService] Failed to enumerate Steam libraries: {ex.Message}");
            }

            s_steamLibrarySnapshot = new SteamLibrarySnapshot(
                steamPath,
                paths.ToArray(),
                libraryFileVersion,
                isAuthoritative);
            s_steamLibCacheTime = DateTime.UtcNow;
            return s_steamLibrarySnapshot;
        }
    }

    private static string? TryGetSteamInstallPath()
    {
        string? userPath = null;
        try
        {
            using var currentUserKey =
                Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                    @"Software\Valve\Steam");
            if (currentUserKey?.GetValue("SteamPath") is string value &&
                !string.IsNullOrWhiteSpace(value))
            {
                userPath = value.Replace('/', '\\');
                if (Directory.Exists(userPath))
                {
                    return userPath;
                }
            }
        }
        catch
        {
            // Keep checking the machine-wide registration.
        }

        string? machinePath = null;
        try
        {
            using var localMachineKey =
                Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                    @"SOFTWARE\WOW6432Node\Valve\Steam");
            if (localMachineKey?.GetValue("InstallPath") is string value &&
                !string.IsNullOrWhiteSpace(value))
            {
                machinePath = value.Replace('/', '\\');
                if (Directory.Exists(machinePath))
                {
                    return machinePath;
                }
            }
        }
        catch
        {
            // Registry access is advisory. Unknown state keeps the shortcut.
        }

        return userPath ?? machinePath;
    }

    private static long GetOptionalFileVersion(string? path)
    {
        try
        {
            return !string.IsNullOrWhiteSpace(path) && File.Exists(path)
                ? File.GetLastWriteTimeUtc(path).Ticks
                : 0;
        }
        catch
        {
            return 0;
        }
    }
}
