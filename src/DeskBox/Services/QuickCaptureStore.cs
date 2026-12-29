using System.Text.Json;
using System.Text.Json.Serialization;
using DeskBox.Models;

namespace DeskBox.Services;

[JsonSourceGenerationOptions(
    GenerationMode = JsonSourceGenerationMode.Metadata,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true,
    DefaultBufferSize = 65536,
    WriteIndented = true)]
[JsonSerializable(
    typeof(QuickCaptureStoreData),
    TypeInfoPropertyName = "StoreData")]
[JsonSerializable(
    typeof(QuickCaptureItem),
    TypeInfoPropertyName = "QuickCaptureItem")]
internal sealed partial class QuickCaptureJsonContext : JsonSerializerContext
{
}

public sealed class QuickCaptureStore
{
    private const int CurrentVersion = 4;

    private readonly string _storePath;
    private readonly string _exportDirectory;

    public QuickCaptureStore()
        : this(
            Path.Combine(
                DeskBoxDataPathService.Current.DataDirectory,
                "quick-capture"),
            DeskBoxDataPathService.Current.IsDevelopmentRoot
                ? null
                : Path.Combine(DeskBox.Platform.DropStagingFileOps.GetStagingRootDirectory(), "QuickCaptureExports"))
    {
    }

    internal QuickCaptureStore(string dataDir, string? exportDirectory = null)
    {
        Directory.CreateDirectory(dataDir);
        _storePath = Path.Combine(dataDir, "quick-capture.json");
        _exportDirectory = string.IsNullOrWhiteSpace(exportDirectory)
            ? Path.Combine(Path.GetDirectoryName(_storePath)!, "exports")
            : Path.GetFullPath(exportDirectory);
    }

    internal string StorePath => _storePath;

    internal string ImageDirectory => Path.Combine(Path.GetDirectoryName(_storePath)!, "images");

    internal string ThumbnailDirectory => Path.Combine(Path.GetDirectoryName(_storePath)!, "thumbnails");

    internal string ExportDirectory => _exportDirectory;

    internal string AttachmentDirectory => Path.Combine(Path.GetDirectoryName(_storePath)!, "attachments");

    private bool _hasUnparseableFutureSchema;
    private bool _requiresReload;
    internal bool IsReadOnly => _requiresReload || _hasUnparseableFutureSchema;
    internal bool RequiresExplicitAttachmentRelease { get; private set; }

    public async Task<QuickCaptureStoreData> LoadAsync()
    {
        if (!File.Exists(_storePath))
        {
            _requiresReload = true;
            AttachmentRecoveryGuard.BeforeMissingList(_storePath, AttachmentDirectory, ImageDirectory);
        }
        string? inferredDataDir = TryInferDataDirectoryFromStorePath(_storePath);
        bool unparseableFuture = false;
        bool future = false;
        var result = await ResilientJsonStore.LoadWithResultAsync(
            _storePath,
            json => ResilientJsonStore.DeserializeWithFutureSchemaFallback(
                _storePath,
                json,
                CurrentVersion,
                raw => JsonSerializer.Deserialize(raw, QuickCaptureJsonContext.Default.StoreData),
                static d => d.Version,
                d =>
                {
                    future = d is { Version: > CurrentVersion };
                    return Normalize(d, inferredDataDir);
                },
                static ver => new QuickCaptureStoreData { Version = ver },
                out unparseableFuture),
            () => new QuickCaptureStoreData(),
            nameof(QuickCaptureStore));
        // The service caches the returned document for edits, mirror sync and
        // attachment cleanup. A temporary fallback cannot authorize any of them.
        _requiresReload = result.ReadIncomplete ||
            (result.Source == ResilientJsonLoadSource.DefaultAfterFailure &&
             (File.Exists(_storePath) || File.Exists(ResilientJsonStore.GetBackupPath(_storePath))));
        RequireCompleteRead();
        _hasUnparseableFutureSchema = unparseableFuture;
        RequiresExplicitAttachmentRelease = future || unparseableFuture ||
            result.Source is ResilientJsonLoadSource.Backup or ResilientJsonLoadSource.DefaultAfterFailure ||
            AttachmentRecoveryGuard.RequiresExplicitRelease(_storePath);
        return result.Value;
    }

    private void RequireCompleteRead()
    {
        if (_requiresReload)
            throw new IOException("Quick Capture data could not be read. Reload before saving.");
    }

    public Task SaveAsync(QuickCaptureStoreData data)
    {
        RequireCompleteRead();
        if (_hasUnparseableFutureSchema)
        {
            App.Log($"[QuickCaptureStore] Skipping write to preserve unparseable newer schema document '{_storePath}'.");
            return Task.CompletedTask;
        }

        data = Normalize(data, TryInferDataDirectoryFromStorePath(_storePath));
        data.Version = CurrentVersion;
        // Stream the UTF-8 directly into the temp file: materializing the
        // whole document as a string first doubles the transient footprint
        // on every save, and quick-capture autosave fires while the user
        // keeps typing.
        return ResilientJsonStore.SaveAsync(
            _storePath,
            async tempPath =>
            {
                await using var stream = new FileStream(
                    tempPath,
                    FileMode.Create,
                    FileAccess.Write,
                    FileShare.None);
                await JsonSerializer.SerializeAsync(
                    stream,
                    data,
                    QuickCaptureJsonContext.Default.StoreData);
            });
    }

    private static QuickCaptureStoreData Normalize(QuickCaptureStoreData? data, string? currentDataDirectory = null)
    {
        data ??= new QuickCaptureStoreData();
        data.Version = CurrentVersion;
        data.MirrorFolderPath = string.IsNullOrWhiteSpace(data.MirrorFolderPath)
            ? null
            : data.MirrorFolderPath.Trim();
        data.Items ??= [];
        data.RecentItems ??= [];

        NormalizeItems(data.Items, isRecent: false, currentDataDirectory);
        NormalizeItems(data.RecentItems, isRecent: true, currentDataDirectory);

        if (!IsOrderedSnapshot(data.Items))
            data.Items = data.Items.Where(IsValidItem).DistinctBy(item => item.Id, StringComparer.Ordinal)
                .OrderBy(item => item.SortOrder).ThenByDescending(item => item.UpdatedAt).ToList();
        data.Items = PruneTombstones(data.Items);
        NormalizePinnedSortOrders(data.Items);

        // Live entries fill the recent window on their own; tombstones ride
        // outside it (deduped by id, newest UpdatedAt wins) so loading cannot
        // squeeze delete protection out of the list. PruneTombstones still
        // caps the retained stub count.
        var liveRecentItems = data.RecentItems
            .Where(item => IsValidItem(item) && !item.IsDeleted)
            .GroupBy(GetDeduplicationKey, StringComparer.Ordinal)
            .Select(group => group.OrderBy(item => item.SortOrder).ThenByDescending(item => item.UpdatedAt).First())
            .OrderBy(item => item.SortOrder)
            .ThenByDescending(item => item.UpdatedAt)
            .Take(QuickCaptureService.MaxRecentLimit)
            .ToList();
        var tombstoneRecentItems = data.RecentItems
            .Where(item => item is not null && item.IsDeleted)
            .GroupBy(item => item.Id, StringComparer.Ordinal)
            .Select(group => group.OrderByDescending(item => item.UpdatedAt).First())
            .ToList();
        data.RecentItems = PruneTombstones(liveRecentItems
            .Concat(tombstoneRecentItems)
            .ToList());

        NormalizeSortOrders(data.Items);
        NormalizeSortOrders(data.RecentItems);
        return data;
    }

    private static void NormalizeItems(List<QuickCaptureItem> items, bool isRecent, string? currentDataDirectory = null)
    {
        int sortOrder = 0;
        foreach (var item in items.Where(item => item is not null))
        {
            if (string.IsNullOrWhiteSpace(item.Id))
            {
                item.Id = Guid.NewGuid().ToString("N");
            }

            // Sync-layer field: local records all originate from this device.
            item.DeviceId ??= DeviceIdentity.Id;

            item.ContentFormat = Enum.IsDefined(item.ContentFormat)
                ? item.ContentFormat
                : TextContentFormat.PlainText;
            item.Body = item.ContentFormat == TextContentFormat.Markdown
                ? (item.Body ?? string.Empty).Replace("\0", string.Empty, StringComparison.Ordinal)
                : item.Body?.Trim() ?? string.Empty;
            item.Title = string.IsNullOrWhiteSpace(item.Title) ? null : item.Title.Trim();
            item.Url = string.IsNullOrWhiteSpace(item.Url) ? null : item.Url.Trim();
            item.ImagePath = string.IsNullOrWhiteSpace(item.ImagePath) ? null : item.ImagePath.Trim();
            if (!string.IsNullOrWhiteSpace(item.ImagePath))
            {
                item.ImagePath = AttachmentStorageService.TryHealManagedDataPath(
                    item.ImagePath,
                    managedRelativePath: null,
                    currentDataDirectory,
                    out _);
            }
            item.ContentHash = string.IsNullOrWhiteSpace(item.ContentHash) ? null : item.ContentHash.Trim();
            item.Attachments ??= [];
            if (!string.IsNullOrWhiteSpace(item.ImagePath) &&
                !item.Attachments.Any(attachment =>
                    string.Equals(attachment.FilePath, item.ImagePath, StringComparison.OrdinalIgnoreCase)))
            {
                item.Attachments.Insert(0, new TodoAttachment
                {
                    FilePath = item.ImagePath,
                    ManagedRelativePath = AttachmentStorageService.TryComputeDataRelativePath(item.ImagePath, currentDataDirectory),
                    DisplayName = Path.GetFileName(item.ImagePath),
                    Type = "image",
                    StorageMode = TodoAttachment.ManagedStorageMode,
                    AddedAt = item.CreatedAt == default ? DateTimeOffset.UtcNow : item.CreatedAt
                });
            }
            if (item.Attachments.Count != 0)
                AttachmentStorageService.NormalizeAttachments(item.Attachments, currentDataDirectory);
            if (item.Attachments.Count > 0)
                item.ImagePath ??= item.Attachments
                    .FirstOrDefault(attachment => string.Equals(attachment.Type, "image", StringComparison.OrdinalIgnoreCase))
                    ?.FilePath;
            if (!string.IsNullOrWhiteSpace(item.ImagePath))
            {
                item.Type = QuickCaptureItemType.Image;
            }
            item.IsRecent = isRecent;
            item.Tags ??= [];
            if (item.Tags.Count == 1)
            {
                if (string.IsNullOrWhiteSpace(item.Tags[0])) item.Tags.Clear();
                else item.Tags[0] = item.Tags[0].Trim();
            }
            else if (item.Tags.Count > 1)
            {
                item.Tags = item.Tags.Where(tag => !string.IsNullOrWhiteSpace(tag))
                    .Select(tag => tag.Trim()).Distinct(StringComparer.CurrentCultureIgnoreCase).ToList();
            }
            if (isRecent)
            {
                item.ContentFormat = TextContentFormat.PlainText;
                item.AppearancePreset = QuickCaptureAppearancePreset.Default;
                item.SourceKind = QuickCaptureSourceKind.Clipboard;
            }
            if (item.CreatedAt == default)
            {
                item.CreatedAt = DateTimeOffset.UtcNow;
            }

            if (item.UpdatedAt == default)
            {
                item.UpdatedAt = item.CreatedAt;
            }

            if (item.SortOrder < 0)
            {
                item.SortOrder = sortOrder;
            }

            if (!item.IsPinned)
            {
                item.PinnedSortOrder = -1;
            }

            sortOrder++;
        }
    }

    private static bool IsOrderedSnapshot(List<QuickCaptureItem> items)
    {
        var ids = new HashSet<string>(items.Count, StringComparer.Ordinal);
        for (int i = 0; i < items.Count; i++)
        {
            var row = items[i];
            if (!IsValidItem(row) || row.SortOrder != i || !ids.Add(row.Id)) return false;
        }
        return true;
    }

    private static bool IsValidItem(QuickCaptureItem? item)
    {
        return item is not null &&
               (item.IsDeleted ||
                !string.IsNullOrWhiteSpace(item.Title) ||
                !string.IsNullOrWhiteSpace(item.Body) ||
                item.Attachments.Count > 0 ||
                (item.Type == QuickCaptureItemType.Image && !string.IsNullOrWhiteSpace(item.ImagePath)));
    }

    // Tombstones are the only records allowed to outlive their content —
    // cap them so delete-heavy stores do not accumulate stubs forever.
    private const int MaxRetainedTombstones = 500;

    private static List<QuickCaptureItem> PruneTombstones(List<QuickCaptureItem> items)
    {
        if (items.Count(item => item.IsDeleted) <= MaxRetainedTombstones)
        {
            return items;
        }

        var retainedIds = items
            .Where(item => item.IsDeleted)
            .OrderByDescending(item => item.UpdatedAt)
            .Take(MaxRetainedTombstones)
            .Select(item => item.Id)
            .ToHashSet(StringComparer.Ordinal);
        return items
            .Where(item => !item.IsDeleted || retainedIds.Contains(item.Id))
            .ToList();
    }

    private static string? TryInferDataDirectoryFromStorePath(string storePath)
    {
        try
        {
            string? qcDir = Path.GetDirectoryName(Path.GetFullPath(storePath));
            if (!string.IsNullOrWhiteSpace(qcDir) &&
                string.Equals(Path.GetFileName(qcDir), "quick-capture", StringComparison.OrdinalIgnoreCase))
            {
                return Path.GetDirectoryName(qcDir);
            }
        }
        catch
        {
        }

        return null;
    }

    private static string GetDeduplicationKey(QuickCaptureItem item)
    {
        // Stripped tombstones share empty content keys — dedup them by id
        // so distinct deletes never collapse into one record.
        if (item.IsDeleted)
        {
            return $"deleted:{item.Id}";
        }

        if (!string.IsNullOrWhiteSpace(item.ContentHash))
        {
            return item.ContentHash;
        }

        if (item.Type == QuickCaptureItemType.Image && !string.IsNullOrWhiteSpace(item.ImagePath))
        {
            return $"image:{item.ImagePath}";
        }

        return item.Body;
    }

    private static void NormalizeSortOrders(List<QuickCaptureItem> items)
    {
        for (int index = 0; index < items.Count; index++)
        {
            items[index].SortOrder = index;
        }
    }

    private static void NormalizePinnedSortOrders(List<QuickCaptureItem> items)
    {
        var pinnedItems = items
            .Where(item => item is not null && item.IsPinned)
            .OrderBy(item => item.PinnedSortOrder < 0 ? int.MaxValue : item.PinnedSortOrder)
            .ThenBy(item => item.SortOrder)
            .ThenByDescending(item => item.UpdatedAt)
            .ToList();

        for (int index = 0; index < pinnedItems.Count; index++)
        {
            pinnedItems[index].PinnedSortOrder = index;
        }

        foreach (var item in items.Where(item => item is not null && !item.IsPinned))
        {
            item.PinnedSortOrder = -1;
        }
    }
}
