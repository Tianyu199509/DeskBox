using System.Collections.Concurrent;
using DeskBox.Platform;
using DeskBox.Services;
using FrameKind = DeskBox.Helpers.GenericShellIconMatcher.FrameKind;

namespace DeskBox.Helpers;

public static partial class IconHelper
{
    // Keep a reference for each native frame size, using the same extractor
    // as the candidate. The generic document is not defined by its color.
    private readonly record struct GenericIconReference(byte[]? Bytes, long RetryAt);
    private static readonly ConcurrentDictionary<int, Lazy<Task<GenericIconReference>>> s_genericShellIcons = new();

    private static async Task<byte[]?> GetGenericShellIconAsync(int size)
    {
        // A busy proxy or inaccessible temp directory must not turn a folder
        // full of shortcuts into a separate failed probe for every item.
        while (true)
        {
            var entry = s_genericShellIcons.GetOrAdd(size, static width =>
                new Lazy<Task<GenericIconReference>>(() => Task.Run(async () =>
                {
                    byte[]? bytes = await ShellThumbnailProxy.WithDemand(false, default,
                        () => ReadGenericShellIconAsync(width)).ConfigureAwait(false);
                    return new GenericIconReference(bytes, Environment.TickCount64 + 1000);
                })));
            var result = await entry.Value.ConfigureAwait(false);
            if (result.Bytes is not null || Environment.TickCount64 < result.RetryAt) return result.Bytes;
            s_genericShellIcons.TryRemove(new KeyValuePair<int, Lazy<Task<GenericIconReference>>>(size, entry));
        }
    }

    private static async Task<byte[]?> ReadGenericShellIconAsync(int size)
    {
        try
        {
            var bytes = await ShellIntegrationFileOps.WithGenericIconProbeAsync(async path =>
                (await ShellThumbnailProxy.ReadReferenceFrameAsync(path, size).ConfigureAwait(false)).Bytes).ConfigureAwait(false);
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
            ? await GetGenericShellIconAsync(GenericShellIconMatcher.ReferenceSize(shellBytes, size))
                .ConfigureAwait(false) : null;
        return await ResolvePackagedShortcutIconAsync(path, size, shellBytes, status, reference).ConfigureAwait(false);
    }

    internal static async Task<(byte[]? Bytes, IconLoadStatus Status)> ResolvePackagedShortcutIconAsync(
        string path, int size, byte[]? shellBytes, IconLoadStatus status, byte[]? genericReference)
    {
        var kind = GenericShellIconMatcher.Compare(shellBytes, genericReference, packaged: true);
        var deferred = DeferPackageArtwork(shellBytes, status, kind);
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
        if (appId is null) return (shellBytes, status);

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
        return await SelectRegisteredPackageArtworkAsync(size, shellBytes, status, kind,
            width => ShellThumbnailProxy.TryLoadIconAsync(path, width), GetGenericShellIconAsync,
            () => Task.Run(() => ReadPackagedAppLogoAsync(displayInfo, fitSearchIcon: true, size))
                .WaitAsync(IconBytesLoadTimeout)).ConfigureAwait(false);
    }

    private static (byte[]? Bytes, IconLoadStatus Status) DeferPackageArtwork(
        byte[]? frame, IconLoadStatus status, FrameKind kind) =>
        (kind == FrameKind.Generic ? null : frame,
            status == IconLoadStatus.ProxyUnavailable ? status : IconLoadStatus.RetryLater);

    // Only the verified AppsFolder PIDL and current AppInfo registration
    // above authorize this fallback. An ordinary white shortcut is untouched.
    internal static async Task<(byte[]? Bytes, IconLoadStatus Status)> SelectRegisteredPackageArtworkAsync(
        int size, byte[]? shellBytes, IconLoadStatus status, FrameKind kind,
        Func<int, Task<ShellThumbnailProxy.ExtractionResult>> loadLarger,
        Func<int, Task<byte[]?>> readReference, Func<Task<byte[]?>> loadLogo)
    {
        if (kind == FrameKind.Artwork && shellBytes is not null &&
            !ShellThumbnailProxy.IsLikelyPaddedIconPayload(shellBytes))
            return (shellBytes, status);

        var deferred = DeferPackageArtwork(shellBytes, status, kind);

        // Some packages lack a usable small Shell frame. Do not keep probing
        // other sizes when the proxy itself is unavailable or in cooldown.
        if (size < 96 && status == IconLoadStatus.Ready)
        {
            var larger = await loadLarger(96).ConfigureAwait(false);
            if (!larger.Transient && larger.Bytes is { Length: > 0 } frame &&
                GenericShellIconMatcher.ReferenceSize(frame, 0) is >= 96 and var width &&
                !ShellThumbnailProxy.IsLikelyPaddedIconPayload(frame))
            {
                var reference = await readReference(width).ConfigureAwait(false);
                if (GenericShellIconMatcher.Compare(frame, reference, packaged: true) == FrameKind.Artwork)
                {
                    IconDeliveryDiagnostics.RecordPackageRecovery(usedLogo: false);
                    return (frame, IconLoadStatus.Ready);
                }
            }
        }

        // AppInfo resolves the package registration, not a path supplied by the link.
        // An unavailable logo must never turn the generic document into a cache hit.
        try
        {
            byte[]? logo = await loadLogo().ConfigureAwait(false);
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
