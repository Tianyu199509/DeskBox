namespace DeskBox.Platform;

/// <summary>Atomic replacement for app-owned state files. The destination stays intact on write failure.</summary>
internal static class LocalStateFileOps
{
    internal static void WriteBytesAtomically(string path, ReadOnlySpan<byte> bytes)
    {
        string temp = TemporaryPath(path);
        try
        {
            File.WriteAllBytes(temp, bytes);
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            TryDelete(temp);
            throw;
        }
    }

    internal static async Task WriteBytesAtomicallyAsync(string path, byte[] bytes, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string temp = TemporaryPath(path);
        try
        {
            await File.WriteAllBytesAsync(temp, bytes, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            TryDelete(temp);
            throw;
        }
    }

    internal static async Task WriteTextAtomicallyAsync(string path, string content, System.Text.Encoding encoding)
    {
        string temp = TemporaryPath(path);
        try
        {
            await File.WriteAllTextAsync(temp, content, encoding).ConfigureAwait(false);
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            TryDelete(temp);
            throw;
        }
    }

    private static string TemporaryPath(string path)
    {
        if (Path.GetDirectoryName(path) is { Length: > 0 } directory)
            Directory.CreateDirectory(directory);
        return $"{path}.{Guid.NewGuid():N}.tmp";
    }

    // Quarantine within the same directory. Neither step may overwrite a
    // file that has appeared since the previous check.
    internal static string SetAside(string path, bool quarantine = false)
    {
        ManagedPath.RejectLink(path);
        string retired = quarantine ? $"{path}.corrupt-{Guid.NewGuid():N}" : TemporaryPath(path);
        File.Move(path, retired);
        return retired;
    }

    internal static void RestoreAside(string retired, string name)
    {
        if (Path.GetFileName(name) != name) throw new ArgumentException(nameof(name));
        ManagedPath.RejectLink(retired);
        File.Move(retired, Path.Combine(Path.GetDirectoryName(retired)!, name));
    }

    internal static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
