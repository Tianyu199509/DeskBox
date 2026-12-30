using DeskBox.Platform;
using Windows.ApplicationModel.DataTransfer;

namespace DeskBox.Services;

/// <summary>
/// Read the original clipboard view once. Each draft owns independent
/// copies of temporary files before this payload is disposed.
/// </summary>
internal sealed class QuickCapturePaste : IDisposable
{
    private DroppedFileBatch? _batch;
    internal IReadOnlyList<DroppedFilePath> Files => _batch?.Files ?? [];
    internal byte[]? Image { get; private init; }
    internal bool IsEmpty => Files.Count == 0 && Image is null;
    public void Dispose() => _batch?.Dispose();

    internal static bool PreferText(DataPackageView view) =>
        !ClipboardAccess.Contains(view, StandardDataFormats.StorageItems) &&
        ClipboardAccess.Contains(view, StandardDataFormats.Text);

    internal static async Task<QuickCapturePaste> ReadAttachmentsAsync(DataPackageView view)
    {
        uint sequence = ClipboardPlatformInterop.GetClipboardSequenceNumber();
        if (ClipboardAccess.Contains(view, StandardDataFormats.StorageItems) ||
            (!ClipboardAccess.Contains(view, StandardDataFormats.Bitmap) &&
                ClipboardAccess.Inspect(() => DeskBoxDragData.HasDroppedFiles(view), false)))
        {
            var batch = await DeskBoxDragData.TryGetDroppedFilesAsync(view);
            if (batch.SkippedCount == 0 && batch.Files.Count > 0 &&
                sequence == ClipboardPlatformInterop.GetClipboardSequenceNumber())
                return new QuickCapturePaste { _batch = batch };
            batch.Dispose();
            return new QuickCapturePaste();
        }

        // HasDroppedFiles includes Bitmap. Decode screenshots as PNG rather
        // than persisting a provider's stream under a guessed extension.
        byte[]? image = await QuickCaptureService.TryExtractClipboardPngBytesAsync(view);
        return new QuickCapturePaste
        {
            Image = image is { Length: > 0 } && sequence == ClipboardPlatformInterop.GetClipboardSequenceNumber()
                ? image : null
        };
    }

    internal Task<bool> AppendToDraftAsync(List<DroppedFilePath> pending, Func<bool> stillEditing) =>
        AppendToDraftAsync(pending, Files, Image, stillEditing);

    internal static async Task<bool> AppendToDraftAsync(List<DroppedFilePath> pending,
        IReadOnlyList<DroppedFilePath> files, byte[]? image, Func<bool> stillEditing)
    {
        if (!stillEditing()) return false;
        var staged = new List<DroppedFilePath>();
        try
        {
            if (image is { Length: > 0 }) staged.Add(await StageImageAsync(image));
            foreach (var file in files)
            {
                if (!stillEditing()) return false;
                if (string.IsNullOrWhiteSpace(file.Path)) throw new IOException("Empty attachment path.");
                staged.Add(await StageFileAsync(file));
            }

            if (!stillEditing()) return false;
            var known = pending.Select(file => file.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var additions = staged.Where(file => known.Add(file.Path)).ToArray();
            pending.AddRange(additions);
            staged.Clear();
            return additions.Length > 0;
        }
        finally { Release(staged); }
    }

    internal static Task<DroppedFilePath> StageFileAsync(DroppedFilePath file)
    {
        if (!file.IsProviderTemporary) return Task.FromResult(file);
        return Task.Run(() =>
        {
            using var source = File.OpenRead(file.Path);
            file.OriginalSource?.Verify(file.Path, move: false);
            ManagedPath.RejectLink(file.Path);
            return MakeFile(file.DisplayName, QuickCapturePasteFile.Create(Path.GetFileName(file.Path), source));
        });
    }

    internal static Task<DroppedFilePath> StageImageAsync(byte[] image) => Task.Run(() =>
    {
        string name = FormattableString.Invariant($"Screenshot_{DateTimeOffset.Now:yyyyMMdd_HHmmss_fff}.png");
        using var source = new MemoryStream(image, writable: false);
        return MakeFile(name, QuickCapturePasteFile.Create(name, source));
    });

    private static DroppedFilePath MakeFile(string name, QuickCapturePasteFile file) =>
        new(file.FilePath, name, ForceManagedCopy: true) { OwnedPasteFile = file };

    internal static void Release(IEnumerable<DroppedFilePath> files)
    {
        foreach (var file in files) file.OwnedPasteFile?.TryDelete();
    }

    internal static int Remove(List<DroppedFilePath> pending, string path)
    {
        int before = pending.Count;
        for (int i = pending.Count - 1; i >= 0; --i)
        {
            if (!string.Equals(pending[i].Path, path, StringComparison.OrdinalIgnoreCase)) continue;
            pending[i].OwnedPasteFile?.TryDelete();
            pending.RemoveAt(i);
        }
        return before - pending.Count;
    }
}
