using System.Diagnostics;
using System.Globalization;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Text;

#if DESKBOX_UPDATER
namespace DeskBox.UpdaterPlatform;
#else
namespace DeskBox.Platform;
#endif

// The trace has no free-form fields. Never put text, formats, paths, user
// arguments or exception messages in the cross-process journal.
internal enum ClipboardStep
{
    NativeSnapshot, Dib, View, Formats, Text, Bitmap, Write, Flush, FileDrop, UiException, FatalException
}

// Shared by the Direct updater and the Store app's pre-XAML observer entry.
// The monitor waits on one process handle, without a timer or polling loop.
internal static partial class CrashRecovery
{
    internal const string WatchArgument = "--watch-primary";
    private const string ChainPrefix = "--recovery-chain=";
    internal const string LogFileName = "DeskBox.Crash.log";
    private const int WindowMs = 5 * 60 * 1000;
    private const int Slots = 16, Header = 64, Stride = 16, Size = Header + Slots * Stride;
    private const int StopOffset = 0, SessionOffset = 4, CountOffset = 8, FirstOffset = 16, LastOffset = 24;
    private const int ReadyOffset = 32;

    [LibraryImport("user32.dll")]
    private static partial int GetSystemMetrics(int index);

    private static string MapName(Guid nonce) => @"Local\DeskBox.Crash." + nonce.ToString("N");

#if !DESKBOX_UPDATER
    private static readonly Lock Gate = new();
    // Keep the named object alive until the observer has opened its handle.
    private static MemoryMappedFile? s_map;
    private static MemoryMappedViewAccessor? s_view;
    private static bool s_stopping;
    private static bool s_sessionEnding;
    private static Process? s_observer;
    private static string? s_observerPath;
    private static Guid s_nonce;
    private static bool s_supervising;
    private static long s_firstRetry, s_lastRetry;
    private static Action<string>? s_log;

    internal static bool Ready
    {
        get
        {
            lock (Gate)
                return !s_stopping && s_observer is { HasExited: false } && s_view?.ReadInt32(ReadyOffset) == 1;
        }
    }

    internal static void Arm(string observerPath, IReadOnlyList<string> args, Action<string>? log = null)
    {
        lock (Gate)
        {
            if (s_stopping || s_supervising) return;
            if (s_view is null)
            {
                s_nonce = Guid.NewGuid();
                s_map = MemoryMappedFile.CreateNew(MapName(s_nonce), Size);
                try
                {
                    var view = s_map.CreateViewAccessor();
                    var (first, last) = ParseChain(args);
                    view.Write(FirstOffset, first);
                    view.Write(LastOffset, last);
                    view.Write(SessionOffset, s_sessionEnding ? 1 : 0);
                    s_observerPath = observerPath;
                    s_log = log;
                    Volatile.Write(ref s_view, view);
                }
                catch
                {
                    s_map.Dispose();
                    s_map = null;
                    throw;
                }
            }
            StartSupervisorLocked();
        }
    }

    private static void StartSupervisorLocked()
    {
        if (s_supervising || s_view is null || s_stopping || s_sessionEnding) return;
        if (NextChain(s_firstRetry, s_lastRetry, Environment.TickCount64) is null) return;
        s_supervising = true;
        _ = Task.Run(SuperviseAsync);
    }

    // Observe the actual helper process, not just its one-time ready flag.
    // This budget is independent of the primary's crash-relaunch chain.
    private static async Task SuperviseAsync()
    {
        while (true)
        {
            int delay;
            lock (Gate)
            {
                if (s_stopping || s_sessionEnding || s_view is null)
                {
                    s_supervising = false;
                    return;
                }
                s_view.Write(ReadyOffset, 0);
                try
                {
                    using var current = Process.GetCurrentProcess();
                    s_observer = Process.Start(new ProcessStartInfo(s_observerPath!)
                    {
                        WorkingDirectory = AppContext.BaseDirectory,
                        UseShellExecute = false, CreateNoWindow = true,
                        ArgumentList =
                        {
                            WatchArgument, current.Id.ToString(CultureInfo.InvariantCulture),
                            current.StartTime.ToUniversalTime().Ticks.ToString(CultureInfo.InvariantCulture),
                            s_nonce.ToString("N")
                        }
                    });
                }
                catch (Exception ex) { s_log?.Invoke($"[Recovery] Observer start failed hr=0x{ex.HResult:X8}"); }
            }

            var child = s_observer;
            if (child is not null)
            {
                try { await child.WaitForExitAsync().ConfigureAwait(false); }
                catch (Exception ex)
                {
                    // Do not spawn another observer while the first may still be alive.
                    s_log?.Invoke($"[Recovery] Observer wait failed hr=0x{ex.HResult:X8}");
                    try { child.WaitForExit(); }
                    catch { return; }
                }
            }

            lock (Gate)
            {
                s_observer = null;
                child?.Dispose();
                if (s_stopping || s_sessionEnding || s_view is null)
                {
                    s_supervising = false;
                    return;
                }
                s_view.Write(ReadyOffset, 0);
                long now = Environment.TickCount64;
                if (NextChain(s_firstRetry, s_lastRetry, now) is null)
                {
                    s_supervising = false;
                    s_log?.Invoke("[Recovery] Observer restart limit reached.");
                    return;
                }
                s_firstRetry = s_lastRetry > 0 && now - s_lastRetry < WindowMs ? s_lastRetry : 0;
                s_lastRetry = now;
                delay = s_firstRetry == 0 ? 250 : 1000;
                s_log?.Invoke($"[Recovery] Observer exited early. Retrying in {delay} ms.");
            }
            await Task.Delay(delay).ConfigureAwait(false);
        }
    }

    internal static void Stop()
    {
        lock (Gate)
        {
            s_stopping = true;
            s_view?.Write(StopOffset, 1);
            Interlocked.Exchange(ref s_view, null)?.Dispose();
            s_map?.Dispose();
            s_map = null;
        }
    }

    internal static void SessionEnding(bool value)
    {
        lock (Gate)
        {
            s_sessionEnding = value;
            s_view?.Write(SessionOffset, value ? 1 : 0);
            if (!value) StartSupervisorLocked();
        }
    }

    internal static void Record(ClipboardStep step, int hr = 0)
    {
        if (Volatile.Read(ref s_view) is null) return;
        try
        {
            lock (Gate)
            {
                if (s_view is not { } view) return;
                int count = view.ReadInt32(CountOffset);
                int pos = Header + (count % Slots) * Stride;
                view.Write(pos, DateTime.UtcNow.Ticks);
                view.Write(pos + 8, (int)step);
                view.Write(pos + 12, hr);
                view.Write(CountOffset, count + 1);
            }
        }
        catch { /* Diagnostics must never fail a clipboard transaction. */ }
    }
#endif

    // Only recognized fatal statuses qualify. An ordinary nonzero exit, a
    // task-manager termination, setup's TerminateProcess(0) or a startup
    // failure must not be interpreted as an invitation to resurrect the app.
    internal static bool IsCrash(int code) => unchecked((uint)code) is
        0xC000027B or 0xC000027C or 0xC0000005 or 0xC0000409 or 0xC0000602 or
        0xC0000374 or 0xC00000FD or 0xE0434352 or 0x800401D0;

    internal static (long First, long Last) ParseChain(IReadOnlyList<string> args)
    {
        foreach (string arg in args)
        {
            if (!arg.StartsWith(ChainPrefix, StringComparison.Ordinal)) continue;
            var values = arg[ChainPrefix.Length..].Split(',');
            if (values.Length == 2 && long.TryParse(values[0], CultureInfo.InvariantCulture, out long first) &&
                long.TryParse(values[1], CultureInfo.InvariantCulture, out long last) && first >= 0 && last >= first)
                return (first, last);
        }
        return default;
    }

    internal static string? NextChain(long first, long last, long now)
    {
        if (first > 0 && now - first < WindowMs) return null;
        long keep = last > 0 && now - last < WindowMs ? last : 0;
        return FormattableString.Invariant($"{ChainPrefix}{keep},{now}");
    }

    internal static bool TryWatch(string[] args, out int result, string? reportFile = null)
    {
        result = 0;
        if (args.Length == 0 || args[0] != WatchArgument) return false;
        result = 1;
        try
        {
            if (args.Length != 4 ||
                !int.TryParse(args[1], CultureInfo.InvariantCulture, out int pid) || pid <= 0 || pid == Environment.ProcessId ||
                !long.TryParse(args[2], CultureInfo.InvariantCulture, out long started) ||
                !Guid.TryParseExact(args[3], "N", out Guid nonce))
                return true;

            // No executable path, restart arguments or log path from the command line.
            string app = Path.Combine(AppContext.BaseDirectory, "DeskBox.exe");
            using var self = Process.GetCurrentProcess();
            using var parent = Process.GetProcessById(pid);
            _ = parent.SafeHandle;
            if (parent.SessionId != self.SessionId || parent.StartTime.ToUniversalTime().Ticks != started ||
                !string.Equals(parent.MainModule?.FileName, app, StringComparison.OrdinalIgnoreCase))
                return true;
            using var claim = new Mutex(false, MapName(nonce) + ".observer", out bool unique);
            if (!unique) return true;
            using var map = MemoryMappedFile.OpenExisting(MapName(nonce), MemoryMappedFileRights.ReadWrite);
            using var view = map.CreateViewAccessor(0, Size);
            DateTime original = File.GetLastWriteTimeUtc(app);
            view.Write(ReadyOffset, 1);
            parent.WaitForExit();
            result = 0;
            if (!IsCrash(parent.ExitCode) || view.ReadInt32(StopOffset) != 0 ||
                view.ReadInt32(SessionOffset) != 0 || GetSystemMetrics(0x2000 /* SM_SHUTTINGDOWN */) != 0)
                return true;

            string? chain = NextChain(view.ReadInt64(FirstOffset), view.ReadInt64(LastOffset), Environment.TickCount64);
            string disposition = "failed";
            try
            {
                if (chain is null) { disposition = "limit"; return true; }
                if (!File.Exists(app) || File.GetLastWriteTimeUtc(app) != original)
                {
                    disposition = "installation-changed";
                    return true;
                }
                using var replacement = Process.Start(new ProcessStartInfo(app)
                {
                    WorkingDirectory = AppContext.BaseDirectory,
                    UseShellExecute = false,
                    ArgumentList = { "--startup", "--startup-source=restart", chain }
                });
                if (replacement is not null) disposition = "started";
                else result = 1;
            }
            finally
            {
                WriteReport(view, pid, parent.ExitCode, disposition, reportFile ?? ReportPath);
            }
        }
        catch { result = 1; }
        return true;
    }

    internal static string ReportPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DeskBox", LogFileName);

    private static void WriteReport(MemoryMappedViewAccessor view, int pid, int exit, string action, string file)
    {
        try
        {
            var text = new StringBuilder();
            text.AppendLine($"{DateTime.UtcNow:O} pid={pid} exit=0x{exit:X8} recovery={action}");
            int count = view.ReadInt32(CountOffset);
            for (int i = Math.Max(0, count - Slots); i < count; i++)
            {
                int pos = Header + (i % Slots) * Stride;
                DateTime utc = new(view.ReadInt64(pos), DateTimeKind.Utc);
                text.AppendLine($"{utc:O} step={(ClipboardStep)view.ReadInt32(pos + 8)} hr=0x{view.ReadInt32(pos + 12):X8}");
            }
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, text.ToString());
        }
        catch { /* A read-only profile must not prevent recovery. */ }
    }
}
