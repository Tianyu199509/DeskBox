using System.Collections.Concurrent;
using DeskBox.Platform;
using DeskBox.Services;
using DecodeResult = DeskBox.Helpers.WicBuiltInThumbnailDecoder.DecodeResult;
using DecodeStatus = DeskBox.Helpers.WicBuiltInThumbnailDecoder.DecodeStatus;

namespace DeskBox.Helpers;

/// <summary>
/// WebP is an optional Windows codec. Keep Explorer first, pin the Microsoft
/// decoder when present, and ship an independent reader in ThumbnailProxy.
/// Only the last stage decides whether a negative result is conclusive.
/// </summary>
internal static class WebpThumbnailDecoder
{
    private readonly record struct Failure(FileArtworkVersion Version, int Attempts, long RetryAt, bool Invalid);
    private static readonly ConcurrentDictionary<string, Failure> Failures = new(StringComparer.OrdinalIgnoreCase);
    private static readonly SemaphoreSlim NativeSlots = new(2, 2);
    private static readonly SemaphoreSlim CodecSlots = new(2, 2);
    private static readonly SemaphoreSlim ProxySlot = new(1, 1);

    internal static bool IsWebp(string path) =>
        string.Equals(Path.GetExtension(path), ".webp", StringComparison.OrdinalIgnoreCase);

    // Hold the slot until the WinRT call actually finishes. A hung provider
    // cannot create an unbounded backlog or suppress the bundled decoder.
    internal static Task<T> TryNativeAsync<T>(Func<Task<T>> request) where T : struct =>
        TryWindowsAsync(NativeSlots, request);

    private static async Task<T> TryWindowsAsync<T>(SemaphoreSlim slots, Func<Task<T>> request) where T : struct
    {
        if (!slots.Wait(0)) return default;
        var work = Task.Run(async () =>
        {
            try { return await request().ConfigureAwait(false); }
            catch (Exception ex)
            {
                App.LogVerbose($"[WebP] Windows preview unavailable (0x{ex.HResult:X8}).");
                return default;
            }
            finally { slots.Release(); }
        });
        try { return await work.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
        catch (TimeoutException) { return default; }
    }

    internal static Task<DecodeResult> DecodeAsync(string path, int size) =>
        DecodeAsync(path, size, WicBuiltInThumbnailDecoder.DecodeSystemWebpAsync);

    internal static async Task<DecodeResult> DecodeAsync(
        string path, int size, Func<string, int, Task<DecodeResult>> systemCodec)
    {
        if (!IsWebp(path)) return new(DecodeStatus.Unsupported);
        size = Math.Clamp(size, 24, 256);
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists) return new(DecodeStatus.Transient);
            if (Restricted(file)) return new(DecodeStatus.Restricted);
            string physical = Win32Helper.ResolveUnvirtualizedPhysicalPath(path);
            if (!string.Equals(file.FullName, physical, StringComparison.OrdinalIgnoreCase) && File.Exists(physical))
            {
                file = new FileInfo(physical);
                if (Restricted(file)) return new(DecodeStatus.Restricted);
            }
            path = file.FullName;
            var version = FileArtworkVersion.Read(file);
            bool known = Failures.TryGetValue(path, out var failure) && failure.Version == version;
            if (known && failure.RetryAt > Environment.TickCount64)
                return failure.Invalid ? new(DecodeStatus.Unsupported) : new(DecodeStatus.Transient, RetryAt: failure.RetryAt);

            var windows = await TryWindowsAsync(CodecSlots, () => systemCodec(path, size)).ConfigureAwait(false);
            if (windows.Status == DecodeStatus.Restricted) return windows;
            bool success = windows.Status == DecodeStatus.Success && Usable(windows.Bytes);
            IconDeliveryDiagnostics.RecordWic(success);
            if (success)
            {
                Failures.TryRemove(path, out _);
                return windows;
            }

            ShellThumbnailProxy.ExtractionResult result;
            await ProxySlot.WaitAsync().ConfigureAwait(false);
            try { result = await ShellThumbnailProxy.DecodeWebpAsync(path, size).ConfigureAwait(false); }
            finally { ProxySlot.Release(); }
            if (result.Restricted) return new(DecodeStatus.Restricted);
            App.LogVerbose($"[WebP] Bundled decoder bytes={result.Bytes?.Length ?? 0} transient={result.Transient} invalid={result.ConfirmedNoThumbnail}");
            if (Usable(result.Bytes))
            {
                Failures.TryRemove(path, out _);
                return new(DecodeStatus.Success, result.Bytes);
            }

            // A file still being written gets short hydration retries. Retain
            // a bounded cooldown for persistent errors, scoped to this version.
            if (result.Deferred) return new(DecodeStatus.Transient);
            int attempts = known ? failure.Attempts + 1 : 1;
            bool invalid = result.ConfirmedNoThumbnail;
            long retryAt = invalid || attempts >= 3 ? Environment.TickCount64 + 30_000 : 0;
            if (Failures.Count >= 256) Failures.Clear();
            Failures[path] = new(version, attempts, retryAt, invalid);
            return invalid ? new(DecodeStatus.Unsupported) : new(DecodeStatus.Transient, RetryAt: retryAt);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new(DecodeStatus.Transient);
        }
    }

    private static bool Restricted(FileInfo file) =>
        WicBuiltInThumbnailDecoder.IsRestricted(file.Length, (uint)file.Attributes);

    private static bool Usable(byte[]? bytes) =>
        bytes is { Length: > 0 } && ShellThumbnailProxy.IsVisibleBitmapPayload(bytes);

    internal static void Invalidate(string path) => Failures.TryRemove(path, out _);
    internal static void ClearFailures() => Failures.Clear();
}
