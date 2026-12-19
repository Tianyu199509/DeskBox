using System.Buffers;

namespace DeskBox.Platform;

internal readonly record struct OfficialPackageSignatureCheckResult(
    bool IsTrustedOfficialRelease,
    int WinTrustStatus,
    string? SignerCommonName,
    string? RootThumbprint,
    string FailureReason);

/// <summary>
/// Platform file-mutation and Win32 Authenticode primitives for Explorer shell integration
/// (<c>shell-menu-state.json</c>, <c>pending-shell-imports</c>, and <c>DeskBox.Shell.msix</c>).
/// </summary>
internal static class ShellIntegrationFileOps
{
    internal static async Task<byte[]?> WithGenericIconProbeAsync(Func<string, Task<byte[]?>> readIcon)
    {
        // Use an unregistered extension and close the file before the proxy
        // opens it. Shell handlers need not share delete access.
        string path = Path.Combine(Path.GetTempPath(), $"DeskBox.{Guid.NewGuid():N}");
        File.Open(path, FileMode.CreateNew, FileAccess.Write, FileShare.None).Dispose();
        try
        {
            return await readIcon(path).ConfigureAwait(false);
        }
        finally
        {
            try { File.Delete(path); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    internal static void WriteJsonFileAtomically(string destinationFilePath, ReadOnlySpan<byte> utf8Bytes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationFilePath);
        if (!destinationFilePath.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Refusing to atomically replace a non-JSON shell state path.");
        }

        string fullDestination = Path.GetFullPath(destinationFilePath);
        string? directory = Path.GetDirectoryName(fullDestination);
        if (string.IsNullOrWhiteSpace(directory))
        {
            throw new InvalidOperationException("Shell state path must reside inside a directory.");
        }

        Directory.CreateDirectory(directory);
        string tempPath = Path.Combine(
            directory,
            $"{Path.GetFileName(fullDestination)}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(
                       tempPath,
                       FileMode.Create,
                       FileAccess.Write,
                       FileShare.None,
                       bufferSize: 4096,
                       FileOptions.WriteThrough))
            {
                stream.Write(utf8Bytes);
                stream.Flush();
            }

            File.Move(tempPath, fullDestination, overwrite: true);
        }
        catch
        {
            TryDeleteTempFile(tempPath);
            throw;
        }
    }

    internal static void RenamePendingQueueFile(string sourcePath, string destinationPath)
    {
        string source = Path.GetFullPath(sourcePath);
        string destination = Path.GetFullPath(destinationPath);
        string? directory = Path.GetDirectoryName(source);
        if (!IsPendingQueueDirectory(directory) ||
            !string.Equals(directory, Path.GetDirectoryName(destination), StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Pending shell imports must be renamed within their queue directory.");
        }

        File.Move(source, destination);
    }

    private static bool IsPendingQueueDirectory(string? directory) =>
        string.Equals(Path.GetFileName(directory), "pending-shell-imports", StringComparison.OrdinalIgnoreCase);

    internal static void TryDeletePendingQueueFile(string queueFilePath)
    {
        if (string.IsNullOrWhiteSpace(queueFilePath))
        {
            return;
        }

        string fullPath = Path.GetFullPath(queueFilePath);
        if (!IsPendingQueueDirectory(Path.GetDirectoryName(fullPath)) ||
            (!fullPath.EndsWith(".json", StringComparison.OrdinalIgnoreCase) &&
             !fullPath.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) &&
             !fullPath.EndsWith(".json.processing", StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        try
        {
            if (File.Exists(fullPath))
            {
                File.Delete(fullPath);
            }
        }
        catch
        {
        }
    }

    private static void TryDeleteTempFile(string tempPath)
    {
        if (string.IsNullOrWhiteSpace(tempPath) ||
            !tempPath.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        try
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
        catch
        {
        }
    }

    internal static unsafe string? TryGetCurrentPackageFullName()
    {
        const int appModelErrorNoPackage = 15700;
        const int errorInsufficientBuffer = 122;

        uint length = 0;
        int result = Kernel32NativeMethods.GetCurrentPackageFullName(ref length, null);
        if (result == appModelErrorNoPackage || result != errorInsufficientBuffer || length == 0 || length > 4096)
        {
            return null;
        }

        char[]? rented = null;
        Span<char> buffer = length <= 256
            ? stackalloc char[(int)length]
            : (rented = ArrayPool<char>.Shared.Rent((int)length)).AsSpan(0, (int)length);
        try
        {
            fixed (char* ptr = buffer)
            {
                if (Kernel32NativeMethods.GetCurrentPackageFullName(ref length, ptr) != 0)
                {
                    return null;
                }
            }

            ReadOnlySpan<char> valid = buffer[..(int)Math.Min(length, (uint)buffer.Length)];
            int nullIndex = valid.IndexOf('\0');
            if (nullIndex >= 0)
            {
                valid = valid[..nullIndex];
            }

            valid = valid.Trim();
            return valid.IsEmpty ? null : new string(valid);
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<char>.Shared.Return(rented);
            }
        }
    }

    internal static OfficialPackageSignatureCheckResult VerifyOfficialSignedPackageFile(string filePath)
    {
        AuthenticodeVerificationResult verified = AuthenticodeTrustVerifier.VerifyFile(filePath);
        return new OfficialPackageSignatureCheckResult(
            verified.IsTrustedOfficialRelease,
            verified.WinTrustStatus,
            verified.SignerCommonName,
            verified.RootThumbprint,
            verified.FailureReason);
    }
}
