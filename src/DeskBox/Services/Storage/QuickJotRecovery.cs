using DeskBox.Models;
using DeskBox.Platform;

namespace DeskBox.Services;

// Last resort when Windows has already closed the editor and the normal
// store rejected its write. Never feed this copy back into the store
// automatically or package it with outgoing feedback.
internal static class QuickJotRecovery
{
    internal static async Task<string> PreserveAsync(
        string recoveryDirectory, string text, TextContentFormat format, IReadOnlyList<DroppedFilePath> files,
        bool releaseAfterCopy = true)
    {
        string folder = Path.Combine(recoveryDirectory, "quick-jot",
            FormattableString.Invariant($"{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}"));
        ManagedPath.CheckTree(StoreMigrationPaths.Physical(folder));
        Directory.CreateDirectory(folder);
        using var owner = ManagedPath.OpenDirectory(folder, follow: false, pinName: true);
        ManagedPath.RejectLink(folder);
        string note = format == TextContentFormat.Markdown ? "note.md" : "note.txt";
        await WriteAsync(note, text).ConfigureAwait(false);
        var linked = files.Where(f => f.OwnedPasteFile is null).Select(f => f.Path).ToArray();
        if (linked.Length != 0) await WriteAsync("links.txt", string.Join(Environment.NewLine, linked)).ConfigureAwait(false);

        int number = 0;
        foreach (var file in files)
        {
            if (file.OwnedPasteFile is not { } staged) continue;
            using var pin = staged.Pin(file.Path);
            string name = (++number).ToString("D3", System.Globalization.CultureInfo.InvariantCulture);
            string destination = Path.Combine(folder, name + "-" + Path.GetFileName(file.Path));
            QuickCaptureStorageFileOps.CopyManagedFile(file.Path, destination, overwrite: false);
        }
        // A partial rescue must leave every remaining staged file alone.
        if (releaseAfterCopy) QuickCapturePaste.Release(files);
        return folder;

        async Task WriteAsync(string filename, string body)
        {
            await using var stream = new FileStream(Path.Combine(folder, filename), FileMode.CreateNew,
                FileAccess.Write, FileShare.None, 4096, FileOptions.Asynchronous);
            await stream.WriteAsync(System.Text.Encoding.UTF8.GetBytes(body)).ConfigureAwait(false);
        }
    }
}
