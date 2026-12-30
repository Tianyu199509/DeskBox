using System.Collections.Concurrent;
using DeskBox.Platform;

namespace DeskBox.Helpers;

// The proxy, its cooldowns, and the registration result belong to the same
// Windows association snapshot. A late worker can only affect its own snapshot.
internal sealed class ShellAssociationCache(Func<string, string?>? lookup = null)
{
    private readonly Func<string, string?> _lookup = lookup ?? Win32Helper.GetThumbnailProviderIdentity;
    private readonly ConcurrentDictionary<string, Lazy<Task<string?>>> _providers =
        new(StringComparer.OrdinalIgnoreCase);

    internal ShellImageRetryCache Failures { get; } = new(256);

    internal Task<string?> ResolveAsync(string extension) =>
        _providers.GetOrAdd(extension, static (ext, resolve) =>
            new Lazy<Task<string?>>(() => Task.Run(() => resolve(ext))), _lookup).Value;

    // Never start or wait on a cold registration probe while painting icons.
    internal bool TryRead(string extension, out string? identity)
    {
        identity = null;
        if (!_providers.TryGetValue(extension, out var lazy) ||
            !lazy.IsValueCreated || !lazy.Value.IsCompletedSuccessfully) return false;
        identity = lazy.Value.Result;
        return true;
    }
}
