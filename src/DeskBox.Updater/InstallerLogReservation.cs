using DeskBox.UpdaterPlatform;

namespace DeskBox.Updater;

// Inno aborts if /LOG cannot be opened. Reserve a new name before .ready,
// without truncating a previous attempt's evidence or following an old link.
internal sealed class InstallerLogReservation : IDisposable
{
    private FileStream? _stream;
    internal string LogPath { get; }

    internal InstallerLogReservation(string installer)
    {
        string folder = Path.GetDirectoryName(installer)!;
        string root = Path.GetDirectoryName(folder)!;
        ManagedPath.CheckTree(root);
        LogPath = UpdatePathPolicy.Child(root, $"installer-{Path.GetFileName(folder)}-{Guid.NewGuid():N}.log");
        var stream = new FileStream(LogPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read);
        try
        {
            // Opening an empty file alone can succeed even with no data space.
            stream.WriteByte(0);
            stream.Flush(flushToDisk: true);
            stream.SetLength(0);
            stream.Flush(flushToDisk: true);
            _stream = stream;
            Validate();
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    internal void Validate()
    {
        var stream = _stream ?? throw new InvalidOperationException("Log reservation already released.");
        ManagedPath.CheckTree(LogPath);
        using var current = File.OpenHandle(LogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        if (!ManagedPath.Same(ManagedPath.Final(stream.SafeFileHandle), LogPath) ||
            ManagedPath.Identity(stream.SafeFileHandle) != ManagedPath.Identity(current))
            throw new ManagedPathException("Installer log location changed.");
    }

    internal static bool HasOutput(string path)
    {
        try
        {
            ManagedPath.CheckTree(path);
            return new FileInfo(path).Length > 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    public void Dispose()
    {
        _stream?.Dispose();
        _stream = null;
    }
}
