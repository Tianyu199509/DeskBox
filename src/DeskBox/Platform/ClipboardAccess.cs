using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Streams;
using SystemClipboard = Windows.ApplicationModel.DataTransfer.Clipboard;

namespace DeskBox.Platform;

// A DataPackageView is lazy. Getting a view, enumerating formats and fetching
// the actual bytes can fail independently. Keep all retries on the caller's STA.
internal static class ClipboardAccess
{
    internal const int CannotOpen = unchecked((int)0x800401D0);
    private static readonly int[] WriteDelays = [40, 90, 160, 260];
    private static long s_writer;

    // Allocate once at the user action, before reading a file or yielding.
    // Shell HDROP, WinRT fallback and all their retries share this request.
    internal readonly record struct WriteRequest(long Order, uint Sequence)
    {
        internal bool IsCurrent => IsCurrentFor(ClipboardPlatformInterop.GetClipboardSequenceNumber());
        internal bool IsCurrentFor(uint sequence) =>
            Order != 0 && Order == Volatile.Read(ref s_writer) && sequence == Sequence;
    }

    internal static WriteRequest BeginWrite() =>
        new(Interlocked.Increment(ref s_writer), ClipboardPlatformInterop.GetClipboardSequenceNumber());

    internal static DataPackageView? TryGetContent() =>
        Inspect(SystemClipboard.GetContent, null, ClipboardStep.View);

    internal static bool Contains(DataPackageView view, string format) =>
        Inspect(() => view.Contains(format), false);

    internal static T Inspect<T>(Func<T> inspect, T fallback, ClipboardStep step = ClipboardStep.Formats)
    {
        CrashRecovery.Record(step);
        try { return inspect(); }
        catch (Exception ex)
        {
            CrashRecovery.Record(step, ex.HResult);
            return fallback;
        }
    }

    // Use the throwing variant inside an existing paste error boundary. A
    // failed read must not be mistaken for a successful paste of empty text.
    internal static Task<string> ReadTextAsync(DataPackageView view, CancellationToken token = default) =>
        ReadAsync(ClipboardStep.Text, () => view.GetTextAsync().AsTask(token), token);

    internal static Task<RandomAccessStreamReference> ReadBitmapAsync(DataPackageView view, CancellationToken token = default) =>
        ReadAsync(ClipboardStep.Bitmap, () => view.GetBitmapAsync().AsTask(token), token);

    internal static Task<IReadOnlyList<Windows.Storage.IStorageItem>> ReadFilesAsync(DataPackageView view) =>
        ReadAsync(ClipboardStep.FileDrop, () => view.GetStorageItemsAsync().AsTask(), default);

    internal static async Task<byte[]?> ReadDibAsync(long limit)
    {
        byte[]? bytes = null;
        return await TryOpenAsync(() => ClipboardPlatformInterop.TryReadClipboardDibAsBmpOnce(limit, out bytes),
            default, ClipboardStep.Dib) ? bytes : null;
    }

    private static async Task<T> ReadAsync<T>(ClipboardStep step, Func<Task<T>> read, CancellationToken token)
    {
        uint sequence = ClipboardPlatformInterop.GetClipboardSequenceNumber();
        for (int i = 0; ; i++)
        {
            token.ThrowIfCancellationRequested();
            CrashRecovery.Record(step);
            try { return await read(); }
            catch (Exception ex)
            {
                CrashRecovery.Record(step, ex.HResult);
                if (ex.HResult != CannotOpen || i >= ClipboardPlatformInterop.OpenRetryDelaysMs.Length)
                    throw;
                await Task.Delay(ClipboardPlatformInterop.OpenRetryDelaysMs[i], token);
                if (sequence != ClipboardPlatformInterop.GetClipboardSequenceNumber()) throw;
            }
        }
    }

    internal static async Task<bool> TryOpenAsync(Func<bool> attempt, CancellationToken token, ClipboardStep step)
    {
        uint sequence = ClipboardPlatformInterop.GetClipboardSequenceNumber();
        for (int i = 0; ; i++)
        {
            token.ThrowIfCancellationRequested();
            if (sequence != ClipboardPlatformInterop.GetClipboardSequenceNumber()) return false;
            CrashRecovery.Record(step);
            try
            {
                if (attempt()) return true;
                CrashRecovery.Record(step, CannotOpen);
            }
            catch (Exception ex)
            {
                CrashRecovery.Record(step, ex.HResult);
                if (ex.HResult != CannotOpen) throw;
            }
            if (i >= ClipboardPlatformInterop.OpenRetryDelaysMs.Length) return false;
            await Task.Delay(ClipboardPlatformInterop.OpenRetryDelaysMs[i], token);
        }
    }

    // Synchronous callbacks cannot sleep or pump the UI to await a retry.
    internal static bool TryWrite(DataPackage package, bool flush = true)
    {
        var request = BeginWrite();
        return request.IsCurrent &&
            TryCommit(() => SystemClipboard.SetContent(package), flush ? SystemClipboard.Flush : null, out _);
    }

    internal const string ExcludeFromMonitoring = "ExcludeClipboardContentFromMonitorProcessing";

    internal const string PrivateTextFormat = "DeskBox.PrivateText";

    internal static DataPackage PrivateTextPackage(string text)
    {
        var package = new DataPackage();
        package.SetText(text);
        package.SetData(ExcludeFromMonitoring, "1");
        package.SetData(PrivateTextFormat, "1");
        return package;
    }

    // A private copy must never fall back to a normal, history-enabled write.
    internal static bool TryWritePrivateText(string text)
    {
        var request = BeginWrite();
        return Inspect(() =>
        {
            var package = PrivateTextPackage(text);
            var options = new ClipboardContentOptions { IsAllowedInHistory = false, IsRoamable = false };
            return request.IsCurrent && SystemClipboard.SetContentWithOptions(package, options);
        }, false, ClipboardStep.Write);
    }

    internal static Task<bool> TryWriteAsync(DataPackage package, bool flush = true, CancellationToken token = default,
        WriteRequest? request = null)
    {
        var pending = request ?? BeginWrite();
        return TryWriteCoreAsync(() => SystemClipboard.SetContent(package), flush ? SystemClipboard.Flush : null,
            () => pending.IsCurrent, WriteDelays, token);
    }

    internal static async Task<bool> TryWriteCoreAsync(
        Action set, Action? flush, Func<bool> stillCurrent, int[] delays, CancellationToken token)
    {
        for (int i = 0; ; i++)
        {
            token.ThrowIfCancellationRequested();
            if (!stillCurrent()) return false;
            if (TryCommit(set, flush, out int hr)) return true;
            if (hr != CannotOpen || i >= delays.Length) return false;
            await Task.Delay(delays[i], token);
        }
    }

    private static bool TryCommit(Action set, Action? flush, out int hr)
    {
        hr = 0;
        CrashRecovery.Record(ClipboardStep.Write);
        try { set(); }
        catch (Exception ex)
        {
            hr = ex.HResult;
            CrashRecovery.Record(ClipboardStep.Write, hr);
            return false;
        }

        // Once published, never replay a write because Flush failed. Another
        // program may already have taken ownership of the clipboard.
        if (flush is not null)
        {
            CrashRecovery.Record(ClipboardStep.Flush);
            try { flush(); }
            catch (Exception ex) { CrashRecovery.Record(ClipboardStep.Flush, ex.HResult); }
        }
        return true;
    }
}
