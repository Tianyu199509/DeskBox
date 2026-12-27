using System.Text;
using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Platform;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace DeskBox.Services;

public sealed record QuickCaptureMergeResult(
    QuickCaptureItem? MergedItem,
    IReadOnlyList<QuickCaptureDeletedItemSnapshot> SourceSnapshots);

public sealed partial class QuickCaptureService
{
    internal async Task<QuickCaptureStoreData?> GetLocalMirrorSnapshotAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await EnsureLoadedCoreAsync().ConfigureAwait(false);
            if (_store.IsReadOnly || _data is null || string.IsNullOrWhiteSpace(_data.MirrorFolderPath))
                return null;
            return Clone(_data);
        }
        finally { _gate.Release(); }
    }

    public async Task<string?> GetMirrorFolderPathAsync()
    {
        await EnsureLoadedAsync();
        await _gate.WaitAsync();
        try
        {
            return _data?.MirrorFolderPath;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SetMirrorFolderPathAsync(string? folderPath)
    {
        string? normalized = string.IsNullOrWhiteSpace(folderPath)
            ? null
            : Path.GetFullPath(folderPath.Trim());

        await _gate.WaitAsync();
        try
        {
            await EnsureLoadedCoreAsync();
            if (string.Equals(_data!.MirrorFolderPath, normalized, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            _data.MirrorFolderPath = normalized;
            await SaveCoreAsync(notify: true);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<QuickCaptureItem?> AddLinkedFileNoteAsync(string filePath, bool pin = false)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return null;
        }

        string fullPath = Path.GetFullPath(filePath);
        string fileName = Path.GetFileName(fullPath);
        string itemId = Guid.NewGuid().ToString("N");

        TodoAttachment? attachment = await AttachmentStorageService.ImportPathAsync(
            fullPath,
            Path.Combine(_store.AttachmentDirectory, itemId),
            copyToManagedStorage: false);
        if (attachment is null)
        {
            return null;
        }

        await _gate.WaitAsync();
        try
        {
            await EnsureLoadedCoreAsync();
            DateTimeOffset now = DateTimeOffset.UtcNow;
            string? primaryImagePath = string.Equals(attachment.Type, "image", StringComparison.OrdinalIgnoreCase)
                ? attachment.FilePath
                : null;
            var item = new QuickCaptureItem
            {
                Id = itemId,
                Title = fileName,
                Body = fullPath,
                ContentFormat = TextContentFormat.PlainText,
                Type = primaryImagePath is null ? QuickCaptureItemType.Text : QuickCaptureItemType.Image,
                ImagePath = primaryImagePath,
                Attachments = [attachment],
                Tags = QuickCaptureTagParser.MergeInlineTags(null, null, null, fileName, fullPath),
                SourceKind = QuickCaptureSourceKind.DragDrop,
                IsPinned = pin,
                SortOrder = 0,
                PinnedSortOrder = pin ? 0 : -1,
                CreatedAt = now,
                UpdatedAt = now
            };

            foreach (QuickCaptureItem existing in _data!.Items)
            {
                existing.SortOrder++;
                if (pin && existing.IsPinned)
                {
                    existing.PinnedSortOrder++;
                }
            }

            _data.Items.Insert(0, item);
            NormalizePinnedSortOrders(_data.Items);
            await SaveCoreAsync();
            return Clone(item);
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task<int> SetArchivedAsync(string itemId, bool archived)
    {
        return string.IsNullOrWhiteSpace(itemId)
            ? Task.FromResult(0)
            : SetArchivedAsync([itemId], archived);
    }

    internal async Task<bool> RepairAttachmentAsync(string noteId, TodoAttachment expected, string path)
    {
        var current = await GetLinkedNotesAsync([noteId]);
        if (!current.TryGetValue(noteId, out var source) ||
            !source.Attachments.Any(a => a.Id == expected.Id && a.FilePath == expected.FilePath)) return false;
        var replacement = await AttachmentStorageService.RecoverMissingPathAsync(expected, path, _store.AttachmentDirectory);
        if (replacement is null) return false;
        await _gate.WaitAsync();
        try
        {
            await EnsureLoadedCoreAsync();
            var note = _data!.Items.FirstOrDefault(row => row.Id == noteId && !row.IsDeleted);
            if (note is null || note.Attachments.Any(a =>
                string.Equals(a.FilePath, replacement.FilePath, StringComparison.OrdinalIgnoreCase))) return false;
            int index = note.Attachments.FindIndex(a => a.Id == expected.Id && a.FilePath == expected.FilePath);
            if (index < 0) return false;
            note.Attachments[index] = replacement;
            if (string.Equals(note.ImagePath, expected.FilePath, StringComparison.OrdinalIgnoreCase))
            {
                note.ImagePath = note.Attachments.FirstOrDefault(a => a.Type == "image")?.FilePath;
                note.ContentHash = null;
                if (note.ImagePath is null) note.Type = QuickCaptureItemType.Text;
            }
            note.UpdatedAt = DateTimeOffset.UtcNow;
            await SaveCoreAsync();
            return true;
        }
        finally { _gate.Release(); }
    }

    internal async Task<QuickCaptureItem?> ApplyChecklistReviewAsync(
        QuickCaptureItem expected, string body, Func<bool>? stillValid = null)
    {
        if (body.Length != expected.Body.Length || body == expected.Body) return null;
        await _gate.WaitAsync();
        try
        {
            await EnsureLoadedCoreAsync();
            var note = _data!.Items.FirstOrDefault(row => row.Id == expected.Id && !row.IsDeleted && !row.IsRecent);
            if (note is null || note.UpdatedAt != expected.UpdatedAt || note.Body != expected.Body ||
                note.ContentFormat != TextContentFormat.Markdown || IsBeingEdited(note.Id) ||
                stillValid?.Invoke() == false) return null;
            var before = ChecklistReview.Fingerprint(note);
            var adjusted = Clone(note);
            adjusted.Body = body;
            if (before is null || before != ChecklistReview.Fingerprint(adjusted)) return null;
            note.Body = body;
            note.UpdatedAt = DateTimeOffset.UtcNow;
            await SaveCoreAsync();
            return Clone(note);
        }
        finally { _gate.Release(); }
    }

    internal sealed record ArchiveChange(string Id, DateTimeOffset? PreviousArchive, int PreviousPin,
        DateTimeOffset WrittenAt, bool Archived);

    public async Task<int> SetArchivedAsync(IEnumerable<string> itemIds, bool archived) =>
        (await ChangeArchiveAsync(itemIds, archived)).Count;

    internal async Task<IReadOnlyList<ArchiveChange>> ChangeArchiveAsync(IEnumerable<string> itemIds, bool archived)
    {
        var ids = itemIds.Where(id => !string.IsNullOrWhiteSpace(id)).ToHashSet(StringComparer.Ordinal);
        if (ids.Count == 0) return [];
        await _gate.WaitAsync();
        try
        {
            await EnsureLoadedCoreAsync();
            var changes = new List<ArchiveChange>();
            var now = DateTimeOffset.UtcNow;
            foreach (var item in _data!.Items)
            {
                if (item.IsDeleted || item.IsRecent || !ids.Contains(item.Id) || item.ArchivedAt.HasValue == archived)
                    continue;
                changes.Add(new ArchiveChange(item.Id, item.ArchivedAt, item.IsPinned ? Math.Max(0, item.PinnedSortOrder) : -1, now, archived));
                item.ArchivedAt = archived ? now : null;
                if (archived)
                {
                    item.IsPinned = false;
                    item.PinnedSortOrder = -1;
                }
                item.UpdatedAt = now;
            }
            if (changes.Count == 0) return [];
            if (changes.Any(c => c.PreviousPin >= 0)) NormalizePinnedSortOrders(_data.Items);
            await SaveCoreAsync();
            return changes;
        }
        finally { _gate.Release(); }
    }

    internal async Task<int> UndoArchiveAsync(IReadOnlyList<ArchiveChange> changes)
    {
        if (changes.Count == 0) return 0;
        await _gate.WaitAsync();
        try
        {
            await EnsureLoadedCoreAsync();
            var selected = changes.ToDictionary(row => row.Id, StringComparer.Ordinal);
            var returning = new List<(QuickCaptureItem Item, int Index)>();
            int restored = 0;
            foreach (var item in _data!.Items)
            {
                if (item.IsDeleted || !selected.TryGetValue(item.Id, out var change) ||
                    item.UpdatedAt != change.WrittenAt || item.ArchivedAt.HasValue != change.Archived) continue;
                item.ArchivedAt = change.PreviousArchive;
                item.UpdatedAt = DateTimeOffset.UtcNow;
                if (change.PreviousPin >= 0 && item.ArchivedAt is null)
                    returning.Add((item, change.PreviousPin));
                restored++;
            }
            if (restored == 0) return 0;
            if (returning.Count > 0)
            {
                var order = _data.Items.Where(item => !item.IsDeleted && item.IsPinned && item.ArchivedAt is null)
                    .OrderBy(item => item.PinnedSortOrder).ToList();
                foreach (var (row, index) in returning.OrderBy(entry => entry.Index))
                {
                    row.IsPinned = true;
                    order.Insert(Math.Min(index, order.Count), row);
                }
                for (int i = 0; i < order.Count; i++) order[i].PinnedSortOrder = i;
            }
            await SaveCoreAsync();
            return restored;
        }
        finally { _gate.Release(); }
    }

    public async Task<QuickCaptureMergeResult> MergeItemsAsync(IReadOnlyList<string> orderedItemIds)
    {
        if (orderedItemIds is null || orderedItemIds.Count < 2)
        {
            return new QuickCaptureMergeResult(null, []);
        }

        var distinctOrder = new List<string>(orderedItemIds.Count);
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (string id in orderedItemIds)
        {
            if (!string.IsNullOrWhiteSpace(id) && seenIds.Add(id))
            {
                distinctOrder.Add(id);
            }
        }

        if (distinctOrder.Count < 2)
        {
            return new QuickCaptureMergeResult(null, []);
        }

        await _gate.WaitAsync();
        try
        {
            await EnsureLoadedCoreAsync();
            var byId = _data!.Items
                .Where(item => !item.IsDeleted && !item.IsRecent)
                .ToDictionary(item => item.Id, StringComparer.Ordinal);

            var sources = new List<QuickCaptureItem>(distinctOrder.Count);
            foreach (string id in distinctOrder)
            {
                if (byId.TryGetValue(id, out QuickCaptureItem? found))
                {
                    sources.Add(found);
                }
            }

            if (sources.Count < 2)
            {
                return new QuickCaptureMergeResult(null, []);
            }

            string mergedItemId = Guid.NewGuid().ToString("N");
            string mergedBucketDir = Path.Combine(_store.AttachmentDirectory, mergedItemId);
            var mergedAttachments = new List<TodoAttachment>();
            var seenAttachmentKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var mergedTags = new List<string>();
            var seenTags = new HashSet<string>(StringComparer.CurrentCultureIgnoreCase);
            var sectionBuilder = new StringBuilder();
            bool anyPinned = false;

            for (int index = 0; index < sources.Count; index++)
            {
                QuickCaptureItem source = sources[index];
                anyPinned |= source.IsPinned;

                if (index > 0 && sectionBuilder.Length > 0)
                {
                    sectionBuilder.AppendLine();
                    sectionBuilder.AppendLine();
                    sectionBuilder.AppendLine("---");
                    sectionBuilder.AppendLine();
                }

                bool hasTitle = !string.IsNullOrWhiteSpace(source.Title);
                if (hasTitle)
                {
                    sectionBuilder.Append("## ").AppendLine(source.Title!.Trim());
                    if (!string.IsNullOrWhiteSpace(source.Body))
                    {
                        sectionBuilder.AppendLine();
                    }
                }

                if (!string.IsNullOrWhiteSpace(source.Body))
                {
                    sectionBuilder.Append(source.Body.Trim());
                }

                foreach (string tag in source.Tags ?? [])
                {
                    string? normalizedTag = QuickCaptureTagParser.NormalizeTag(tag);
                    if (normalizedTag is not null && seenTags.Add(normalizedTag))
                    {
                        mergedTags.Add(normalizedTag);
                    }
                }

                foreach (TodoAttachment attachment in source.Attachments ?? [])
                {
                    if (string.IsNullOrWhiteSpace(attachment.FilePath))
                    {
                        continue;
                    }

                    TodoAttachment cloned = attachment.Clone();
                    if (cloned.IsManagedCopy &&
                        !IsPathInsideDirectory(cloned.FilePath, _store.ImageDirectory) &&
                        IsPathInsideDirectory(cloned.FilePath, _store.AttachmentDirectory))
                    {
                        string sourceAttachmentPath = cloned.FilePath;
                        string? copiedPath = await Task.Run(() =>
                        {
                            if (!File.Exists(sourceAttachmentPath))
                            {
                                return null;
                            }

                            Directory.CreateDirectory(mergedBucketDir);
                            string destPath = FileService.GetAvailablePath(
                                Path.Combine(mergedBucketDir, Path.GetFileName(sourceAttachmentPath)));
                            QuickCaptureStorageFileOps.CopyManagedFile(sourceAttachmentPath, destPath, overwrite: false);
                            return destPath;
                        });

                        if (copiedPath is not null)
                        {
                            cloned.FilePath = copiedPath;
                        }
                    }

                    string dedupeKey = $"{cloned.Type}|{cloned.DisplayName}|{cloned.FilePath}";
                    if (seenAttachmentKeys.Add(dedupeKey))
                    {
                        mergedAttachments.Add(cloned);
                    }
                }
            }

            string mergedBody = TruncateBody(sectionBuilder.ToString(), out _);
            if (string.IsNullOrWhiteSpace(mergedBody) && mergedAttachments.Count > 0)
            {
                mergedBody = string.Join(", ", mergedAttachments.Select(a => a.DisplayName));
            }

            mergedTags = QuickCaptureTagParser.MergeInlineTags(mergedTags, null, null, sources[0].Title, mergedBody);
            string? primaryImagePath = mergedAttachments
                .FirstOrDefault(a => string.Equals(a.Type, "image", StringComparison.OrdinalIgnoreCase))
                ?.FilePath;

            DateTimeOffset now = DateTimeOffset.UtcNow;
            var sourceSnapshots = sources
                .Select(source => new QuickCaptureDeletedItemSnapshot(Clone(source), IsRecent: false))
                .ToList();
            foreach (QuickCaptureDeletedItemSnapshot snapshot in sourceSnapshots)
            {
                RegisterUndoAttachmentProtectionCore(snapshot.Item);
            }

            foreach (QuickCaptureItem source in sources)
            {
                int idx = _data.Items.IndexOf(source);
                if (idx >= 0)
                {
                    _data.Items[idx] = CreateTombstoneStub(source, now, isRecent: false);
                }
            }

            var mergedItem = new QuickCaptureItem
            {
                Id = mergedItemId,
                Title = sources[0].Title,
                Body = mergedBody,
                ContentFormat = TextContentFormat.Markdown,
                Type = primaryImagePath is not null
                    ? QuickCaptureItemType.Image
                    : (TryDetectUrl(mergedBody, out string? url) ? QuickCaptureItemType.Link : QuickCaptureItemType.Text),
                Url = primaryImagePath is null && TryDetectUrl(mergedBody, out string? detectedUrl) ? detectedUrl : null,
                ImagePath = primaryImagePath,
                Attachments = mergedAttachments,
                Tags = mergedTags,
                AppearancePreset = sources[0].AppearancePreset,
                SourceKind = QuickCaptureSourceKind.Manual,
                IsPinned = anyPinned,
                SortOrder = 0,
                PinnedSortOrder = anyPinned ? 0 : -1,
                CreatedAt = now,
                UpdatedAt = now
            };

            _data.Items.Insert(0, mergedItem);
            NormalizeSortOrders(_data.Items);
            NormalizePinnedSortOrders(_data.Items);
            await SaveCoreAsync();
            return new QuickCaptureMergeResult(Clone(mergedItem), sourceSnapshots);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<QuickCaptureItem?> AddImageBytesItemAsync(
        byte[] imageBytes,
        string extension = ".png",
        bool pin = false)
    {
        if (imageBytes is not { Length: > 0 })
        {
            return null;
        }

        await _gate.WaitAsync();
        try
        {
            await EnsureLoadedCoreAsync();
            string normalizedExt = NormalizeImageExtension($"capture{extension}");
            string contentHash = ComputeContentHash(imageBytes);
            Directory.CreateDirectory(_store.ImageDirectory);
            string cachedImagePath = Path.Combine(_store.ImageDirectory, $"{contentHash}{normalizedExt}");
            if (!File.Exists(cachedImagePath))
            {
                await File.WriteAllBytesAsync(cachedImagePath, imageBytes);
            }

            await CreateImageThumbnailAsync(cachedImagePath);

            DateTimeOffset now = DateTimeOffset.UtcNow;
            var item = new QuickCaptureItem
            {
                Body = "Image",
                ContentFormat = TextContentFormat.PlainText,
                Type = QuickCaptureItemType.Image,
                ImagePath = cachedImagePath,
                ContentHash = contentHash,
                Attachments = [CreateImageAttachment(cachedImagePath, now)],
                SourceKind = QuickCaptureSourceKind.Clipboard,
                IsPinned = pin,
                IsRecent = false,
                SortOrder = 0,
                PinnedSortOrder = pin ? 0 : -1,
                CreatedAt = now,
                UpdatedAt = now
            };

            foreach (QuickCaptureItem existing in _data!.Items)
            {
                existing.SortOrder++;
                if (pin && existing.IsPinned)
                {
                    existing.PinnedSortOrder++;
                }
            }

            _data.Items.Insert(0, item);
            NormalizePinnedSortOrders(_data.Items);
            await SaveCoreAsync();
            CleanupUnusedImageCacheCore();
            return Clone(item);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<QuickCaptureItem?> AddImageBytesAttachmentAsync(
        string itemId,
        byte[] imageBytes,
        string? displayName = null)
    {
        if (string.IsNullOrWhiteSpace(itemId) || imageBytes is not { Length: > 0 })
        {
            return null;
        }

        string fileName = string.IsNullOrWhiteSpace(displayName)
            ? FormattableString.Invariant($"Screenshot-{DateTime.Now:yyyyMMdd-HHmmss}.png")
            : displayName;
        if (!IsImageFile(fileName))
        {
            fileName += ".png";
        }

        await using var memory = new MemoryStream(imageBytes, writable: false);
        TodoAttachment? attachment = await AttachmentStorageService.SaveStreamAsync(
            memory,
            fileName,
            Path.Combine(_store.AttachmentDirectory, itemId));
        if (attachment is null)
        {
            return null;
        }

        await _gate.WaitAsync();
        try
        {
            await EnsureLoadedCoreAsync();
            QuickCaptureItem? item = _data!.Items.FirstOrDefault(entry =>
                string.Equals(entry.Id, itemId, StringComparison.Ordinal) && !entry.IsDeleted);
            if (item is null)
            {
                return null;
            }

            item.Attachments.Add(attachment);
            item.ImagePath ??= attachment.FilePath;
            if (!string.IsNullOrWhiteSpace(item.ImagePath) && string.IsNullOrWhiteSpace(item.Body))
            {
                item.Type = QuickCaptureItemType.Image;
            }

            item.UpdatedAt = DateTimeOffset.UtcNow;
            await SaveCoreAsync();
            return Clone(item);
        }
        finally
        {
            _gate.Release();
        }
    }

    public static async Task<byte[]?> TryExtractClipboardPngBytesAsync(
        DataPackageView? dataView,
        long maxImageBytes = 32L * 1024 * 1024)
    {
        if (dataView is not null && Platform.ClipboardAccess.Contains(dataView, StandardDataFormats.Bitmap))
        {
            try
            {
                IRandomAccessStreamReference bmpRef = await Platform.ClipboardAccess.ReadBitmapAsync(dataView);
                using IRandomAccessStreamWithContentType stream = await bmpRef.OpenReadAsync();
                if (stream.Size > 0 && (long)stream.Size <= maxImageBytes * 4)
                {
                    byte[]? encoded = await TranscodeStreamToPngBytesAsync(stream);
                    if (encoded is { Length: > 0 })
                    {
                        return encoded;
                    }
                }
            }
            catch
            {
                // Fall back to Win32 CF_DIB probe below.
            }
        }

        try
        {
            if (await ClipboardAccess.ReadDibAsync(maxImageBytes) is { Length: > 0 } dibBmpBytes)
            {
                using var ms = new MemoryStream(dibBmpBytes, writable: false);
                using IRandomAccessStream winrtStream = ms.AsRandomAccessStream();
                return await TranscodeStreamToPngBytesAsync(winrtStream);
            }
        }
        catch
        {
            // Ignore clipboard contention.
        }

        return null;
    }

    private static async Task<byte[]?> TranscodeStreamToPngBytesAsync(IRandomAccessStream inputStream)
    {
        BitmapDecoder decoder = await BitmapDecoder.CreateAsync(inputStream);
        using SoftwareBitmap softwareBitmap = await decoder.GetSoftwareBitmapAsync(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Premultiplied,
            new BitmapTransform(),
            ExifOrientationMode.RespectExifOrientation,
            ColorManagementMode.ColorManageToSRgb);

        using var outputStream = new InMemoryRandomAccessStream();
        BitmapEncoder encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, outputStream);
        encoder.SetSoftwareBitmap(softwareBitmap);
        await encoder.FlushAsync();

        if (outputStream.Size == 0)
        {
            return null;
        }

        byte[] bytes = new byte[outputStream.Size];
        using Stream netStream = outputStream.AsStreamForRead();
        netStream.Position = 0;
        int offset = 0;
        while (offset < bytes.Length)
        {
            int read = await netStream.ReadAsync(bytes.AsMemory(offset, bytes.Length - offset));
            if (read == 0)
            {
                break;
            }

            offset += read;
        }

        return offset == bytes.Length ? bytes : bytes[..offset];
    }

    /// <summary>
    /// Stateless 128-byte tail probe for startup legacy migration: <see cref="QuickCaptureStoreData"/>
    /// always serializes <c>recentItems</c> as its final property (<c>..."recentItems":[]}</c>).
    /// When the tail confirms an empty <c>recentItems</c> array, cold startup skips hydrating notes;
    /// otherwise (including backups, WebDAV restores, or torn files) it falls back to full load.
    /// </summary>
    private async Task<bool> HasLegacyRecentItemsOnDiskAsync(CancellationToken cancellationToken)
    {
        string storePath = _store.StorePath;
        if (!File.Exists(storePath))
        {
            return File.Exists(storePath + ".bak");
        }

        try
        {
            await using var fs = new FileStream(
                storePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 256,
                FileOptions.Asynchronous);

            long length = fs.Length;
            if (length <= 0)
            {
                return File.Exists(storePath + ".bak");
            }

            int tailSize = (int)Math.Min(128, length);
            fs.Seek(length - tailSize, SeekOrigin.Begin);
            byte[] tail = new byte[tailSize];
            int read = await fs.ReadAtLeastAsync(tail, tailSize, throwOnEndOfStream: false, cancellationToken)
                .ConfigureAwait(false);
            return !TailEndsWithEmptyRecentItems(tail.AsSpan(0, read));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return true;
        }
    }

    private static bool TailEndsWithEmptyRecentItems(ReadOnlySpan<byte> tail)
    {
        // Trim trailing ASCII whitespace, then expect: '}' ']' '[' ':' '"recentItems"'
        static ReadOnlySpan<byte> TrimEndWs(ReadOnlySpan<byte> s)
        {
            int end = s.Length;
            while (end > 0 && s[end - 1] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
            {
                end--;
            }
            return s[..end];
        }

        tail = TrimEndWs(tail);
        if (tail.IsEmpty || tail[^1] != (byte)'}') return false;
        tail = TrimEndWs(tail[..^1]);
        if (tail.IsEmpty || tail[^1] != (byte)']') return false;
        tail = TrimEndWs(tail[..^1]);
        if (tail.IsEmpty || tail[^1] != (byte)'[') return false;
        tail = TrimEndWs(tail[..^1]);
        if (tail.IsEmpty || tail[^1] != (byte)':') return false;
        tail = TrimEndWs(tail[..^1]);
        return tail.EndsWith("\"recentItems\""u8);
    }

    public Task<bool> MoveItemAsync(string itemId, int targetIndex, string? tagFilter) =>
        MoveItemCoreAsync(itemId, targetIndex, tagFilter);

    public Task<bool> MovePinnedItemToIndexAsync(string itemId, int targetIndex, string? tagFilter) =>
        MovePinnedItemToIndexCoreAsync(itemId, targetIndex, tagFilter);

    public Task<bool> MovePinnedItemAsync(string itemId, int direction, string? tagFilter) =>
        MovePinnedItemCoreAsync(itemId, direction, tagFilter);

    private async Task<bool> MoveItemCoreAsync(string itemId, int targetIndex, string? tagFilter)
    {
        if (string.IsNullOrWhiteSpace(itemId))
        {
            return false;
        }

        await _gate.WaitAsync();
        try
        {
            await EnsureLoadedCoreAsync();
            List<QuickCaptureItem> orderedAll = _data!.Items
                .OrderBy(item => item.SortOrder)
                .ThenByDescending(item => item.UpdatedAt)
                .ToList();
            for (int i = 0; i < orderedAll.Count; i++)
            {
                orderedAll[i].SortOrder = i;
            }

            List<QuickCaptureItem> scopeItems = orderedAll
                .Where(item =>
                    !item.IsDeleted &&
                    !item.ArchivedAt.HasValue &&
                    ViewModels.QuickCaptureWidgetViewModel.ItemMatchesTagFilter(item, tagFilter))
                .ToList();
            int currentIndex = scopeItems.FindIndex(item =>
                string.Equals(item.Id, itemId, StringComparison.Ordinal));
            if (currentIndex < 0)
            {
                return false;
            }

            int[] slots = scopeItems.Select(item => item.SortOrder).ToArray();
            QuickCaptureItem movedItem = scopeItems[currentIndex];
            scopeItems.RemoveAt(currentIndex);
            scopeItems.Insert(Math.Clamp(targetIndex, 0, scopeItems.Count), movedItem);
            for (int i = 0; i < scopeItems.Count; i++)
            {
                scopeItems[i].SortOrder = slots[i];
            }

            _data.Items.Sort(static (left, right) => left.SortOrder.CompareTo(right.SortOrder));
            NormalizePinnedSortOrders(_data.Items);
            await SaveCoreAsync();
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<bool> MovePinnedItemToIndexCoreAsync(string itemId, int targetIndex, string? tagFilter)
    {
        if (string.IsNullOrWhiteSpace(itemId))
        {
            return false;
        }

        await _gate.WaitAsync();
        try
        {
            await EnsureLoadedCoreAsync();
            NormalizePinnedSortOrders(_data!.Items);

            List<QuickCaptureItem> scopePinned = _data.Items
                .Where(item =>
                    !item.IsDeleted &&
                    !item.ArchivedAt.HasValue &&
                    item.IsPinned &&
                    ViewModels.QuickCaptureWidgetViewModel.ItemMatchesTagFilter(item, tagFilter))
                .OrderBy(item => item.PinnedSortOrder)
                .ThenBy(item => item.SortOrder)
                .ThenByDescending(item => item.UpdatedAt)
                .ToList();
            int currentIndex = scopePinned.FindIndex(item =>
                string.Equals(item.Id, itemId, StringComparison.Ordinal));
            if (currentIndex < 0)
            {
                return false;
            }

            int[] slots = scopePinned.Select(item => item.PinnedSortOrder).ToArray();
            QuickCaptureItem movedItem = scopePinned[currentIndex];
            scopePinned.RemoveAt(currentIndex);
            scopePinned.Insert(Math.Clamp(targetIndex, 0, scopePinned.Count), movedItem);
            for (int i = 0; i < scopePinned.Count; i++)
            {
                scopePinned[i].PinnedSortOrder = slots[i];
            }

            NormalizePinnedSortOrders(_data.Items);
            await SaveCoreAsync();
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<bool> MovePinnedItemCoreAsync(string itemId, int direction, string? tagFilter)
    {
        if (string.IsNullOrWhiteSpace(itemId) || direction == 0)
        {
            return false;
        }

        await _gate.WaitAsync();
        try
        {
            await EnsureLoadedCoreAsync();
            NormalizePinnedSortOrders(_data!.Items);

            List<QuickCaptureItem> scopePinned = _data.Items
                .Where(item =>
                    !item.IsDeleted &&
                    !item.ArchivedAt.HasValue &&
                    item.IsPinned &&
                    ViewModels.QuickCaptureWidgetViewModel.ItemMatchesTagFilter(item, tagFilter))
                .OrderBy(item => item.PinnedSortOrder)
                .ThenBy(item => item.SortOrder)
                .ThenByDescending(item => item.UpdatedAt)
                .ToList();
            int currentIndex = scopePinned.FindIndex(item =>
                string.Equals(item.Id, itemId, StringComparison.Ordinal));
            if (currentIndex < 0)
            {
                return false;
            }

            int targetIndex = currentIndex + (direction < 0 ? -1 : 1);
            if (targetIndex < 0 || targetIndex >= scopePinned.Count)
            {
                return false;
            }

            (scopePinned[currentIndex].PinnedSortOrder, scopePinned[targetIndex].PinnedSortOrder) =
                (scopePinned[targetIndex].PinnedSortOrder, scopePinned[currentIndex].PinnedSortOrder);

            NormalizePinnedSortOrders(_data.Items);
            await SaveCoreAsync();
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }
}
