using DeskBox.Models;

namespace DeskBox.Services;

public sealed class DesktopOrganizationScanner
{
    // Files up to and including 100 MiB are eligible for quick organization.
    // Keep the comparison in CreateSnapshot strictly greater-than so the
    // advertised limit is inclusive for the boundary file.
    public const long SlowItemThresholdBytes = 100L * 1024 * 1024;
    public const long QuickBatchSizeLimitBytes = 100L * 1024 * 1024;
    public const int QuickBatchItemLimit = 200;

    private static readonly string[] TemporarySuffixes =
    [
        ".tmp",
        ".temp",
        ".part",
        ".partial",
        ".crdownload",
        ".download",
        ".opdownload",
        ".aria2",
        ".!ut",
        ".bc!"
    ];

    private readonly DesktopOrganizationClassifier _classifier;
    private readonly Func<string> _desktopPathProvider;
    private readonly Func<string> _publicDesktopPathProvider;

    public DesktopOrganizationScanner(
        DesktopOrganizationClassifier classifier,
        Func<string>? desktopPathProvider = null,
        Func<string>? publicDesktopPathProvider = null)
    {
        _classifier = classifier;
        _desktopPathProvider = desktopPathProvider ??
            (() => Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
        _publicDesktopPathProvider = publicDesktopPathProvider ??
            (() => Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory));
    }

    public Task<DesktopOrganizationScanResult> ScanAsync(
        bool includeSlowItems = false,
        CancellationToken cancellationToken = default)
    {
        return Task.Run(() => Scan(includeSlowItems, cancellationToken), cancellationToken);
    }

    internal DesktopOrganizationFileSnapshot CreateAutoOrganizationSnapshot(string path) =>
        CreateSnapshot(
            path,
            NormalizeOptionalPath(_publicDesktopPathProvider()),
            includeSlowItems: false);

    internal DesktopOrganizationFileSnapshot CreatePublicShortcutOrganizationSnapshot(string path) =>
        CreateSnapshot(
            path,
            publicDesktopPath: string.Empty,
            includeSlowItems: false) with
        {
            SourceScope = DesktopOrganizationSourceScope.Public
        };

    private DesktopOrganizationScanResult Scan(bool includeSlowItems, CancellationToken cancellationToken)
    {
        string desktopPath = Path.GetFullPath(_desktopPathProvider());
        string publicDesktopPath = NormalizeOptionalPath(_publicDesktopPathProvider());
        var items = new List<DesktopOrganizationFileSnapshot>();

        ScanSource(desktopPath, DesktopOrganizationSourceScope.Personal);
        bool publicUnavailable = string.IsNullOrWhiteSpace(publicDesktopPath);
        if (!publicUnavailable && !string.Equals(
                Path.TrimEndingDirectorySeparator(desktopPath),
                Path.TrimEndingDirectorySeparator(publicDesktopPath),
                StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                publicUnavailable = !Directory.Exists(publicDesktopPath);
                ScanSource(publicDesktopPath, DesktopOrganizationSourceScope.Public);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                publicUnavailable = true;
                App.Log($"[DesktopOrganization] Public desktop scan unavailable: {ex.Message}");
            }
        }

        return new DesktopOrganizationScanResult
        {
            DesktopPath = desktopPath,
            PublicDesktopPath = publicDesktopPath,
            PublicDesktopUnavailable = publicUnavailable,
            Items = items
        };

        void ScanSource(string root, DesktopOrganizationSourceScope scope)
        {
            if (!Directory.Exists(root)) return;
            var sourceItems = new List<DesktopOrganizationFileSnapshot>();
            foreach (string path in Directory.EnumerateFileSystemEntries(root, "*", SearchOption.TopDirectoryOnly))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (string.Equals(Path.GetFileName(path), "desktop.ini", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                // Manual scanning can opt into public items. Auto organization
                // continues to pass the public root to CreateSnapshot and excludes it.
                var item = CreateSnapshot(path, string.Empty, includeSlowItems, cancellationToken) with { SourceScope = scope };
                if (scope == DesktopOrganizationSourceScope.Public && item.SourceIdentity is null &&
                    (item.IsEligible || item.CanOptIn))
                    item = item with { ExclusionReason = DesktopOrganizationExclusionReason.Unavailable };
                sourceItems.Add(item);
            }
            if (!includeSlowItems) ApplyQuickBatchLimit(sourceItems);
            items.AddRange(sourceItems);
        }
    }

    internal static void ApplyQuickBatchLimit(
        IList<DesktopOrganizationFileSnapshot> items,
        IReadOnlySet<string>? exemptSourcePaths = null)
    {
        long acceptedBytes = 0;
        int acceptedCount = 0;
        foreach (int index in items
                     .Select((item, index) => new { item, index })
                     .Where(entry =>
                         entry.item.IsEligible &&
                         (exemptSourcePaths is null || !exemptSourcePaths.Contains(entry.item.SourcePath)))
                     .OrderBy(entry => entry.item.Size)
                     .ThenBy(entry => entry.item.Name, StringComparer.OrdinalIgnoreCase)
                     .Select(entry => entry.index))
        {
            DesktopOrganizationFileSnapshot item = items[index];
            if (acceptedCount >= QuickBatchItemLimit ||
                acceptedBytes + item.Size > QuickBatchSizeLimitBytes)
            {
                items[index] = item with
                {
                    ExclusionReason = DesktopOrganizationExclusionReason.BatchLimit
                };
                continue;
            }

            acceptedCount++;
            acceptedBytes += item.Size;
        }
    }

    private DesktopOrganizationFileSnapshot CreateSnapshot(
        string path,
        string publicDesktopPath,
        bool includeSlowItems,
        CancellationToken cancellationToken = default)
    {
        string fullPath = Path.GetFullPath(path);
        string name = Path.GetFileName(fullPath);
        var classification = _classifier.Classify(fullPath);
        long size = 0;
        DateTime lastWriteTimeUtc = DateTime.MinValue;
        DesktopOrganizationExclusionReason reason;
        bool isDirectory = false;

        try
        {
            FileAttributes attributes = File.GetAttributes(fullPath);
            isDirectory = (attributes & FileAttributes.Directory) != 0;
            bool isHiddenOrSystem = (attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0 ||
                                    name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase) ||
                                    (!isDirectory && ManagedStorageDesktopShortcutService.IsManagedStorageShortcutFile(fullPath));
            bool isTemporary = (attributes & FileAttributes.Temporary) != 0 ||
                               HasTemporarySuffix(name);

            // Safety classifications take precedence over the optional folder
            // classification. A junction, hidden system folder, placeholder,
            // or temporary directory must never become selectable merely
            // because it also carries the Directory attribute. Locally hydrated
            // cloud files/folders (IO_REPARSE_TAG_CLOUD* with no unhydrated
            // recall flags) are permitted so OneDrive Desktop Backup users can
            // organize local files normally.
            const uint UnhydratedAttributeMask = 0x00001000u | 0x00040000u | 0x00400000u;
            DesktopOrganizationExclusionReason? reparseOrCloudExclusion = null;
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                if (!DeskBox.Platform.StorageMigrationNativeMethods.IsHydratedCloudReparsePoint(
                        fullPath,
                        out bool isUnhydratedCloud))
                {
                    reparseOrCloudExclusion = isUnhydratedCloud
                        ? DesktopOrganizationExclusionReason.OfflinePlaceholder
                        : DesktopOrganizationExclusionReason.ReparsePoint;
                }
            }
            else if (((uint)attributes & UnhydratedAttributeMask) != 0)
            {
                reparseOrCloudExclusion = DesktopOrganizationExclusionReason.OfflinePlaceholder;
            }

            reason = isHiddenOrSystem
                ? DesktopOrganizationExclusionReason.HiddenOrSystem
                : reparseOrCloudExclusion is { } cloudOrReparse
                    ? cloudOrReparse
                    : isTemporary
                        ? DesktopOrganizationExclusionReason.TemporaryOrDownloading
                        : IsUnderPath(fullPath, publicDesktopPath)
                            ? DesktopOrganizationExclusionReason.PublicDesktopItem
                            : isDirectory
                                ? DesktopOrganizationExclusionReason.Folder
                                : DesktopOrganizationExclusionReason.None;

            if (!isDirectory)
            {
                var file = new FileInfo(fullPath);
                size = file.Length;
                lastWriteTimeUtc = file.LastWriteTimeUtc;
                if (reason == DesktopOrganizationExclusionReason.None &&
                    !includeSlowItems &&
                    size > SlowItemThresholdBytes)
                {
                    reason = DesktopOrganizationExclusionReason.SlowItem;
                }
            }
            else
            {
                lastWriteTimeUtc = Directory.GetLastWriteTimeUtc(fullPath);
                if (reason is DesktopOrganizationExclusionReason.Folder or DesktopOrganizationExclusionReason.None)
                {
                    size = InspectDirectoryTreeSafe(
                        fullPath,
                        cancellationToken,
                        out bool containsDisallowedReparsePoint,
                        out bool containsOfflinePlaceholder);
                    if (containsDisallowedReparsePoint)
                    {
                        reason = DesktopOrganizationExclusionReason.ReparsePoint;
                    }
                    else if (containsOfflinePlaceholder)
                    {
                        reason = DesktopOrganizationExclusionReason.OfflinePlaceholder;
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            reason = DesktopOrganizationExclusionReason.Unavailable;
        }

        return new DesktopOrganizationFileSnapshot(
            fullPath,
            name,
            classification.Extension,
            size,
            lastWriteTimeUtc,
            classification.CategoryId,
            classification.SubtypeId,
            reason,
            isDirectory)
        {
            SourceIdentity = reason is DesktopOrganizationExclusionReason.None or
                DesktopOrganizationExclusionReason.Folder or DesktopOrganizationExclusionReason.SlowItem
                ? ReadIdentity(fullPath) : null
        };
    }

    internal static DesktopOrganizationSourceIdentity? ReadIdentity(string path) =>
        FileService.TryCaptureSourceIdentity(path) is { FileId: { } id } source
            ? new(source.VolumeSerialNumber, id.High, id.Low, source.CreationTimeUtc)
            : null;

    private static long InspectDirectoryTreeSafe(
        string rootDirectoryPath,
        CancellationToken cancellationToken,
        out bool containsDisallowedReparsePoint,
        out bool containsOfflinePlaceholder)
    {
        const uint UnhydratedAttributeMask = 0x00001000u | 0x00040000u | 0x00400000u;
        containsDisallowedReparsePoint = false;
        containsOfflinePlaceholder = false;
        long totalBytes = 0;
        var pendingDirectories = new Stack<string>();
        pendingDirectories.Push(rootDirectoryPath);
        while (pendingDirectories.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string currentDir = pendingDirectories.Pop();
            IEnumerable<FileSystemInfo> entries;
            try
            {
                entries = new DirectoryInfo(currentDir).EnumerateFileSystemInfos();
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                continue;
            }

            foreach (FileSystemInfo entry in entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    FileAttributes attrs = entry.Attributes;
                    if ((attrs & FileAttributes.ReparsePoint) != 0)
                    {
                        if (!DeskBox.Platform.StorageMigrationNativeMethods.IsHydratedCloudReparsePoint(
                                entry.FullName,
                                out bool childUnhydratedCloud))
                        {
                            if (childUnhydratedCloud)
                            {
                                containsOfflinePlaceholder = true;
                                continue;
                            }

                            containsDisallowedReparsePoint = true;
                            return totalBytes;
                        }
                    }
                    else if (((uint)attrs & UnhydratedAttributeMask) != 0)
                    {
                        containsOfflinePlaceholder = true;
                        continue;
                    }

                    if (entry is DirectoryInfo)
                    {
                        pendingDirectories.Push(entry.FullName);
                    }
                    else if (entry is FileInfo fileInfo)
                    {
                        totalBytes = checked(totalBytes + fileInfo.Length);
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (OverflowException)
                {
                    return long.MaxValue;
                }
                catch
                {
                }
            }
        }

        return totalBytes;
    }

    private static bool HasTemporarySuffix(string name) =>
        TemporarySuffixes.Any(suffix => name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));

    private static string NormalizeOptionalPath(string path) =>
        string.IsNullOrWhiteSpace(path) ? string.Empty : Path.GetFullPath(path);

    private static bool IsUnderPath(string candidate, string parent)
    {
        if (string.IsNullOrWhiteSpace(parent))
        {
            return false;
        }

        string normalizedParent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(parent));
        string normalizedCandidate = Path.GetFullPath(candidate);
        return normalizedCandidate.StartsWith(
            $"{normalizedParent}{Path.DirectorySeparatorChar}",
            StringComparison.OrdinalIgnoreCase);
    }
}
