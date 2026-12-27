using System.Security.Cryptography;
using System.Text;
using DeskBox.Helpers;

namespace DeskBox.Services.DragDrop;

// A compact representation of the ordered paths and stable local file identities.
// This is a metadata check, not a content hash and never authorizes a deletion.
internal static class FileDragSelectionStamp
{
    internal static string? Capture(IReadOnlyList<string> paths)
    {
        if (paths.Count is < 1 or > 256) return null;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var fields = new MemoryStream();
        using var writer = new BinaryWriter(fields, Encoding.Unicode, leaveOpen: true);
        writer.Write(paths.Count);
        try
        {
            foreach (string path in paths)
            {
                if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || !seen.Add(path) ||
                    FileService.TryCaptureSourceInfo(path, out var attributes) is not { } identity ||
                    (attributes & (FileAttributes.ReparsePoint | FileAttributes.Offline)) != 0 ||
                    identity.VolumeSerialNumber == 0 || identity.FileId is not { } id || id == default)
                    return null;
                writer.Write(path);
                writer.Write(identity.VolumeSerialNumber);
                writer.Write(id.High);
                writer.Write(id.Low);
                writer.Write(identity.Length);
                writer.Write(identity.LastWriteTimeUtc.Ticks);
                writer.Write(identity.CreationTimeUtc?.Ticks ?? 0L);
            }
            writer.Flush();
            return Convert.ToHexString(SHA256.HashData(fields.GetBuffer().AsSpan(0, (int)fields.Length)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or
            ArgumentException or System.Security.SecurityException)
        {
            return null;
        }
    }

    internal static bool IsSame(IReadOnlyList<string> paths, string? stamp) =>
        stamp is { Length: 64 } && string.Equals(stamp, Capture(paths), StringComparison.Ordinal);

    internal static bool IsUnchangedLocalBatch(IReadOnlyList<string> paths, string? stamp) =>
        paths.All(DesktopOutboundDropCoordinator.IsConfirmedLocalSource) && IsSame(paths, stamp);
}
