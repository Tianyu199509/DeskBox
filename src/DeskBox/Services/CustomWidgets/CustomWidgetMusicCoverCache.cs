using DeskBox.Platform;
using DeskBox.ViewModels;

namespace DeskBox.Services;

// Owned by one refresh worker. File names are shared across observers and process lifetimes.
internal sealed class CustomWidgetMusicCoverCache(Func<string> directory)
{
    private ulong _fingerprint;
    private string _path = string.Empty;
    private const int MaxBytes = 8 * 1024 * 1024;

    internal ulong KnownFingerprint =>
        string.Equals(Path.GetDirectoryName(_path), directory(), StringComparison.OrdinalIgnoreCase) && File.Exists(_path)
            ? _fingerprint : 0;

    internal async Task<string> ResolveAsync(MusicSessionInfo info)
    {
        if (info.ThumbnailUnchanged && info.ThumbnailFingerprint != 0 && info.ThumbnailFingerprint == KnownFingerprint)
            return _path;

        if (info.ThumbnailBytes is not { Length: > 0 and <= MaxBytes } bytes)
            return string.Empty;

        ulong fp = info.ThumbnailFingerprint != 0 ? info.ThumbnailFingerprint : MusicWidgetViewModel.ComputeThumbnailFingerprint(bytes);
        string root = directory();
        string path = Path.Combine(root, $"smtc-cover-{fp:x16}{Extension(bytes, info.ThumbnailContentType)}");
        try
        {
            Directory.CreateDirectory(root);
            if (!File.Exists(path))
            {
                string temp = $"{path}.{Guid.NewGuid():N}.tmp";
                try
                {
                    await File.WriteAllBytesAsync(temp, bytes).ConfigureAwait(false);
                    try { CustomWidgetStorageFileOps.MoveFileWithoutOverwrite(temp, path); }
                    catch (IOException) when (File.Exists(path)) { } // Another observer published identical artwork.
                }
                finally { CustomWidgetStorageFileOps.DeleteFileIfExists(temp); }
                Prune(root);
            }
            else if (path != _path)
            {
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
            }
            _path = path;
            _fingerprint = fp;
            return path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            App.LogVerbose($"[CustomWidgetMusic] Artwork cache unavailable: {ex.Message}");
            return string.Empty;
        }
    }

    private static string Extension(ReadOnlySpan<byte> bytes, string? contentType)
    {
        if (bytes.StartsWith(new byte[] { 0x89, 0x50, 0x4e, 0x47 })) return ".png";
        if (bytes.StartsWith("RIFF"u8) && bytes.Length >= 12 && bytes[8..12].SequenceEqual("WEBP"u8)) return ".webp";
        if (bytes.StartsWith("GIF8"u8)) return ".gif";
        if (bytes.StartsWith("BM"u8)) return ".bmp";
        return contentType?.Equals("image/png", StringComparison.OrdinalIgnoreCase) == true ? ".png" : ".jpg";
    }

    private static void Prune(string root)
    {
        foreach (FileInfo file in new DirectoryInfo(root).EnumerateFiles("smtc-cover-*")
                     .Where(IsCachedCover).OrderByDescending(f => f.LastWriteTimeUtc).Skip(32))
        {
            try { CustomWidgetStorageFileOps.DeleteFileIfExists(file.FullName); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static bool IsCachedCover(FileInfo file)
    {
        const string prefix = "smtc-cover-";
        string stem = Path.GetFileNameWithoutExtension(file.Name);
        return !file.Attributes.HasFlag(FileAttributes.ReparsePoint) &&
               file.Extension is ".png" or ".jpg" or ".gif" or ".webp" or ".bmp" &&
               stem.Length == prefix.Length + 16 && stem.StartsWith(prefix, StringComparison.Ordinal) &&
               stem.AsSpan(prefix.Length).IndexOfAnyExcept("0123456789abcdef") < 0;
    }
}
