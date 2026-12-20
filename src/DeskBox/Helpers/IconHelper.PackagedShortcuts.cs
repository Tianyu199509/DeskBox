using System.Collections.Concurrent;
using DeskBox.Platform;
using DeskBox.Services;

namespace DeskBox.Helpers;

public static partial class IconHelper
{
    // Only the three quantized Shell sizes are used. A shared reference must be
    // produced by the same extractor as the candidate, not by a differently
    // scaled stock icon list, a hardcoded hash, or a test for white pixels.
    private static readonly ConcurrentDictionary<int, Lazy<Task<byte[]?>>> s_genericShellIcons = new();

    private static async Task<byte[]?> GetGenericShellIconAsync(int size)
    {
        var entry = s_genericShellIcons.GetOrAdd(size, static width =>
            new Lazy<Task<byte[]?>>(() => Task.Run(() => ReadGenericShellIconAsync(width))));
        byte[]? bytes = await entry.Value.ConfigureAwait(false);
        if (bytes is null) s_genericShellIcons.TryRemove(new KeyValuePair<int, Lazy<Task<byte[]?>>>(size, entry));
        return bytes;
    }

    private static async Task<byte[]?> ReadGenericShellIconAsync(int size)
    {
        try
        {
            var bytes = await ShellIntegrationFileOps.WithGenericIconProbeAsync(async path =>
                (await ShellThumbnailProxy.TryLoadIconAsync(path, size).ConfigureAwait(false)).Bytes).ConfigureAwait(false);
            return GenericShellIconMatcher.IsUsableReference(bytes) ? bytes : null;
        }
        catch (Exception ex)
        {
            App.LogVerbose($"[IconHelper] Generic icon reference unavailable: {ex.GetType().Name}");
            return null;
        }
    }

    // Called only for a link whose original Shell item is the icon source. Explicit
    // artwork, filesystem targets and native shortcut overlays have their own paths.
    internal static async Task<(byte[]? Bytes, IconLoadStatus Status)> RecoverPackagedShortcutIconAsync(
        string path, int size, byte[]? shellBytes, IconLoadStatus status)
    {
        var reference = shellBytes is { Length: > 0 }
            ? await GetGenericShellIconAsync(size).ConfigureAwait(false) : null;
        return await ResolvePackagedShortcutIconAsync(path, size, shellBytes, status, reference).ConfigureAwait(false);
    }

    internal static async Task<(byte[]? Bytes, IconLoadStatus Status)> ResolvePackagedShortcutIconAsync(
        string path, int size, byte[]? shellBytes, IconLoadStatus status, byte[]? genericReference)
    {
        var original = (shellBytes, status);
        bool distinctArtwork = false;
        if (shellBytes is { Length: > 0 } && genericReference is not null)
        {
            distinctArtwork = !GenericShellIconMatcher.Matches(shellBytes, genericReference);
            if (!distinctArtwork) shellBytes = null;
        }

        // Never replace a working icon with an empty slot when the comparison
        // or package lookup is unavailable. Keep uncertain results provisional.
        var deferred = (shellBytes, status == IconLoadStatus.ProxyUnavailable ? status : IconLoadStatus.RetryLater);
        string? appId;
        try
        {
            var lookup = await PackagedShortcutIdentity.ReadAsync(path).ConfigureAwait(false);
            if (!lookup.Completed) return deferred;
            appId = lookup.AppId;
        }
        catch (Exception ex)
        {
            App.LogVerbose($"[IconHelper] Package identity lookup failed: {ex.GetType().Name}");
            return deferred;
        }
        if (appId is null) return original;

        // A stale AppsFolder link can still produce a distinct Shell bitmap.
        // Confirm registration before caching either the first or larger frame.
        Windows.ApplicationModel.AppDisplayInfo? displayInfo;
        try
        {
            displayInfo = await Task.Run(() => TryGetPackagedDisplayInfo(appId))
                .WaitAsync(IconBytesLoadTimeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return deferred;
        }
        if (displayInfo is null) return deferred;
        if (distinctArtwork) return original;

        // Some packages lack a usable small Shell frame. Do not keep probing
        // other sizes when the proxy itself is unavailable or in cooldown.
        if (size < 96 && status == IconLoadStatus.Ready)
        {
            var larger = await ShellThumbnailProxy.TryLoadIconAsync(path, 96).ConfigureAwait(false);
            if (larger.Bytes is { Length: > 0 } frame &&
                await GetGenericShellIconAsync(96).ConfigureAwait(false) is { } reference &&
                !GenericShellIconMatcher.Matches(frame, reference))
            {
                IconDeliveryDiagnostics.RecordPackageRecovery(usedLogo: false);
                return (frame, IconLoadStatus.Ready);
            }
        }

        // AppInfo resolves the package registration, not a path supplied by the link.
        // An unavailable logo must never turn the generic document into a cache hit.
        try
        {
            byte[]? logo = await Task.Run(() => ReadPackagedAppLogoAsync(displayInfo, fitSearchIcon: true))
                .WaitAsync(IconBytesLoadTimeout).ConfigureAwait(false);
            if (logo is { Length: > 0 })
            {
                IconDeliveryDiagnostics.RecordPackageRecovery(usedLogo: true);
                return (logo, IconLoadStatus.Ready);
            }
        }
        catch (TimeoutException)
        {
            App.LogVerbose("[IconHelper] Package logo lookup timed out.");
        }
        return deferred;
    }
}
