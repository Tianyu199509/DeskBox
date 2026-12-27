using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using DeskBox.Controls;
using DeskBox.Helpers;
using DeskBox.Platform;
using static DeskBox.Platform.OleDragSourceNativeMethods;
using Windows.ApplicationModel.DataTransfer;

namespace DeskBox.Services.DragDrop;

// The experiment is inert without an isolated profile and a deliberately selected QA mode.
// The ordinary Win10 control, Win11 and all installed DeskBox profiles keep their own path.
internal static class FileDragTrial
{
    public static readonly string Mode =
        Environment.GetEnvironmentVariable("DESKBOX_QA_NATIVE_FILE_DRAG") ?? "";
    internal static bool UseNative(bool win11, bool isolated, string mode, int digitizer) =>
        !win11 && isolated && mode == "Mouse" && (digitizer & 15) == 0;

    internal static bool Enabled => Mode == "Mouse" && UseNative(WindowsCompatibilityService.IsWindows11OrLater,
        DeskBoxDataPathService.Current.IsDevelopmentRoot, Mode, Win32Helper.GetSystemMetrics(94));

    internal static bool IsTrialDirectory(string profile, string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || string.IsNullOrWhiteSpace(profile) ||
            !Path.IsPathFullyQualified(profile) || profile.StartsWith(@"\\", StringComparison.Ordinal) ||
            !string.Equals(Path.GetFileName(profile), "Profile", StringComparison.OrdinalIgnoreCase)) return false;
        string? run = Path.GetDirectoryName(profile);
        if (run == null || !Path.GetFileName(run).StartsWith("CTrial-", StringComparison.Ordinal) ||
            !string.Equals(Path.GetFileName(Path.GetDirectoryName(run)), "DeskBoxDragQA", StringComparison.OrdinalIgnoreCase)) return false;
        string batch = Path.GetFileName(run).Split('-')[^1];
        if (batch.Length != 6 || !batch.All(char.IsAsciiHexDigit)) return false;
        directory = Path.TrimEndingDirectorySeparator(directory);
        return string.Equals(directory, Path.Combine(run, "Source"), StringComparison.OrdinalIgnoreCase) ||
            string.Equals(directory, Path.Combine(run, "Dest"), StringComparison.OrdinalIgnoreCase);
    }

    // A Ctrl override requested before the drag begins cannot become an
    // implicit move if the button or modifier goes up during preparation.
    internal static uint AllowedEffects(bool control) => control ? 1u : 3u;

    internal static bool StayedOnRow(Windows.Foundation.Point point, double width, double height) =>
        point.X >= 0 && point.X < width && point.Y >= 0 && point.Y < height;

    // An HWND clip is half open. The first excluded pixel is ceil(end),
    // not floor(end), at fractional DPI. Use the same rule for the viewport.
    internal static int PixelBoundary(double dip, double scale) => checked((int)Math.Ceiling(dip * scale));

    // A destructive effect requires a known file manager. This check can veto
    // a transfer but it can neither invent a Drop nor delete a source.
    internal static bool CanDeliver(uint allowed, uint feedback, uint keys, OutboundMoveTargetTrust trust)
    {
        uint operation = feedback & 7;
        if (allowed is not (1 or 3) || operation == 0 || (operation & ~allowed) != 0) return false;
        if ((keys & 8) != 0 && operation != 1) return false;
        return operation == 1 || (allowed == 3 && operation is 2 or 3 &&
            trust is OutboundMoveTargetTrust.DesktopOrDeskBox or OutboundMoveTargetTrust.ExplorerFolderWindow);
    }

    internal static bool AllowedPaths(string profile, IReadOnlyList<string> paths)
    {
        if (paths.Count is < 1 or > 256 || !Path.IsPathFullyQualified(profile) || profile.StartsWith(@"\\", StringComparison.Ordinal))
            return false;
        try
        {
            var trial = Directory.GetParent(profile);
            if (trial is null || !trial.Name.StartsWith("CTrial-", StringComparison.Ordinal) ||
                !string.Equals(trial.Parent?.Name, "DeskBoxDragQA", StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(Path.GetFileName(profile), "Profile", StringComparison.OrdinalIgnoreCase)) return false;
            string batch = trial.Name.Split('-')[^1];
            if (batch.Length != 6 || !batch.All(char.IsAsciiHexDigit)) return false;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string? firstParent = null;
            foreach (var p in paths)
            {
                if (string.IsNullOrWhiteSpace(p) || !Path.IsPathFullyQualified(p) ||
                    p.StartsWith(@"\\", StringComparison.Ordinal)) return false;
                string full = Path.GetFullPath(p);
                string parent = Path.GetDirectoryName(full) ?? "";
                firstParent ??= parent;
                if (!string.Equals(full, p, StringComparison.OrdinalIgnoreCase) ||
                    full.AsSpan(2).Contains(':') ||
                    !string.Equals(parent, firstParent, StringComparison.OrdinalIgnoreCase)) return false;
                if (!seen.Add(full) ||
                    !(string.Equals(parent, Path.Combine(trial.FullName, "Source"), StringComparison.OrdinalIgnoreCase) ||
                      string.Equals(parent, Path.Combine(trial.FullName, "Dest"), StringComparison.OrdinalIgnoreCase)) ||
                    !Path.GetFileNameWithoutExtension(full).EndsWith("-" + batch, StringComparison.OrdinalIgnoreCase)) return false;
            }
            return true;
        }
        catch { return false; }
    }

    internal static bool Eligible(string action, bool elevated, bool mouse, bool popover, bool busy,
        bool stack, bool blockedOrigin, bool knownPaths) =>
        !elevated && mouse && !popover && !busy && !stack && !blockedOrigin && knownPaths &&
        string.Equals(action, SettingsService.ManagedDragOutActionMove, StringComparison.Ordinal);

    internal static bool IsTrialItem(string? path, string directory, string suffix)
    {
        if (string.IsNullOrWhiteSpace(path) || suffix.Length != 7 || suffix[0] != '-') return false;
        return Path.GetFileNameWithoutExtension(path.AsSpan()).EndsWith(suffix, StringComparison.OrdinalIgnoreCase) &&
            Path.GetDirectoryName(path.AsSpan()).Equals(Path.TrimEndingDirectorySeparator(directory.AsSpan()),
                StringComparison.OrdinalIgnoreCase);
    }

    internal static bool CanResume(int armed, int current, nint initialOwner, nint owner,
        string? initialFolder, string? folder, bool disposed, bool down, bool escaped) =>
        armed == current && initialOwner != 0 && initialOwner == owner &&
        string.Equals(initialFolder, folder, StringComparison.OrdinalIgnoreCase) &&
        !disposed && down && !escaped;

    internal static bool NormalSelection(IReadOnlyList<string> paths)
    {
        if (!AllowedPaths(DeskBoxDataPathService.Current.RootPath, paths)) return false;
        foreach (var path in paths)
        {
            if ((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Offline)) != 0) return false;
        }
        return !FileItemDragPackage.ContainsAppExecutionAliasSource(paths) &&
            !FileItemDragPackage.IsProtectedCopyOnlySource(paths) &&
            !FileItemDragPackage.IsDefaultCopySpecialMediaSource(paths);
    }
}

[GeneratedComInterface]
[Guid("00000121-0000-0000-C000-000000000046")]
internal partial interface IFileOleSource
{
    [PreserveSig] int QueryContinueDrag(int escape, uint keys);
    [PreserveSig] int GiveFeedback(uint effect);
}

[GeneratedComInterface]
[Guid("0000012B-0000-0000-C000-000000000046")]
internal partial interface IFileOleSourceNotify
{
    [PreserveSig] int DragEnterTarget(nint window);
    [PreserveSig] int DragLeaveTarget();
}

// An OLE target may still be the previous application if the mouse moved
// before the thread received a new DragOver. The cursor is only a veto. It
// can never select a new recipient or initiate a compensating file operation.
internal readonly record struct FileDragTarget(nint Window, uint ProcessId, uint ThreadId)
{
    internal static FileDragTarget Snapshot(nint hwnd)
    {
        if (hwnd == 0) return default;
        uint tid = Win32Helper.GetWindowThreadProcessId(hwnd, out uint pid);
        return pid == 0 || tid == 0 ? default : new(hwnd, pid, tid);
    }

    internal bool Matches(FileDragTarget current, nint hit, bool descendant) =>
        Window != 0 && ProcessId != 0 && ThreadId != 0 && current == this &&
        hit != 0 && (hit == Window || descendant);

    internal bool IsUnderPointer(out nint hit)
    {
        hit = Win32Helper.GetCursorPos(out var point) ? Win32Helper.WindowFromPoint(point) : 0;
        return StillContains(hit);
    }

    internal bool StillContains(nint hit) =>
        Matches(Snapshot(Window), hit, hit != 0 && Window != 0 &&
            hit != Window && MonitorAndBackdropInterop.IsChild(Window, hit) != 0);
}

[GeneratedComClass]
internal sealed partial class FileOleSource : IFileOleSource, IFileOleSourceNotify
{
    private FileDragTarget _lastTarget;
    private uint _lastFeedback;
    internal FileDragTarget LastTarget => _lastTarget;
    public int DragEnterTarget(nint window)
    {
        _lastTarget = default;
        _lastFeedback = 0;
        try { _lastTarget = FileDragTarget.Snapshot(window); }
        catch { }
        return 0;
    }

    public int DragLeaveTarget()
    {
        _lastTarget = default;
        _lastFeedback = 0;
        return 0;
    }

    internal const int Drop = 0x00040100;
    internal const int Cancel = 0x00040101;
    private const int DefaultCursors = 0x00040102;
    private readonly long _start = Stopwatch.GetTimestamp();
    private readonly CancellationToken _lifetime;
    private readonly List<uint> _feedback = new(8);
    internal int Queries { get; private set; }
    internal uint? FirstKeys { get; private set; }
    internal uint LastKeys { get; private set; }
    internal bool Escaped { get; private set; }
    internal long FirstQueryUs { get; private set; }
    internal string Effects => string.Join(",", _feedback);
    private readonly FileDragWatch? _watch;
    private readonly Func<bool>? _confirmSelection;
    internal FileOleSource(CancellationToken lifetime, FileDragWatch? watch = null,
        Func<bool>? confirmSelection = null)
    {
        _lifetime = lifetime;
        _watch = watch;
        _confirmSelection = confirmSelection;
    }
    internal static int Decide(bool escape, uint keys, bool stop) =>
        escape || stop || (keys & (2u | 16u)) != 0 ? Cancel : (keys & 1) != 0 ? 0 : Drop;
    public int QueryContinueDrag(int escape, uint keys)
    {
        try
        {
            if (++Queries == 1)
            {
                FirstKeys = keys;
                FirstQueryUs = Stopwatch.GetElapsedTime(_start).Ticks / 10;
                if (NativeFileOleSession.Current is { } session)
                    App.Log($"[DragC] stage=FirstQuery session={session.Id} tid={Win32Helper.GetCurrentThreadId()} keys={keys}");
            }
            LastKeys = keys;
            Escaped |= escape != 0;
            int action = Decide(Escaped, keys, _lifetime.IsCancellationRequested);
            if (action == Drop && _confirmSelection is not null && !_confirmSelection())
                action = Cancel;
            if (action == Drop && _watch is not null)
            {
                nint hit = 0;
                var target = _lastTarget;
                bool matches = target.IsUnderPointer(out hit);
                bool windowMatches = matches;
                matches = matches && NativeFileOleSession.Current is { } active &&
                    active.AcceptsRelease(target, hit, _lastFeedback, keys);
                App.Log($"[DragC] stage=TargetCheck session={NativeFileOleSession.Current?.Id} " +
                    $"announced={target.Window:X} hit={hit:X} matched={matches} window={windowMatches} feedback={_lastFeedback} keys={keys}");
                if (!matches) action = Cancel;
            }
            int decision = _watch?.Decide(action) ?? action;
            if (decision == Drop && _watch != null)
                NativeFileOleSession.Current?.SetReleaseTarget(_lastTarget);
            return decision;
        }
        catch { return Cancel; }
    }
    public int GiveFeedback(uint effect)
    {
        try
        {
            _lastFeedback = effect;
            if (_feedback.Count < 64 && (_feedback.Count == 0 || _feedback[^1] != effect))
                _feedback.Add(effect);
        }
        catch { }
        return DefaultCursors;
    }
}

internal readonly record struct FileOleOutcome(int HResult, uint Effect, uint LastKeys, bool Escaped)
{
    public bool DropRequested => HResult == FileOleSource.Drop && !Escaped;
    // A status returned by OLE is a hint for observation only. The source never moves or deletes paths.
    public DataPackageOperation ReportedOperation =>
        !DropRequested ? DataPackageOperation.None : (Effect & 7) switch
        {
            1 => DataPackageOperation.Copy,
            2 => DataPackageOperation.Move,
            _ => DataPackageOperation.None
        };
}

internal sealed class NativeFileOleSession
{
    private static NativeFileOleSession? s_current;
    internal static NativeFileOleSession? Current => Volatile.Read(ref s_current);
    internal const uint Both = 3;
    private const string Marker = "DeskBox.FileDrag.Ole.v1";
    internal string Id { get; }
    internal string WidgetId { get; }
    internal string[] Paths { get; }
    internal bool ObservedOwnTarget { get; private set; }
    internal string? ClaimedBy { get; private set; }
    internal string? Stamp { get; }
    internal uint Allowed { get; }
    internal NativeFileOleSession(string id, string widgetId, string[] paths, string? stamp = null, uint allowed = Both)
    {
        Id = id;
        WidgetId = widgetId;
        Paths = paths.ToArray();
        Stamp = stamp;
        Allowed = allowed is 1 or Both ? allowed : throw new ArgumentOutOfRangeException(nameof(allowed));
    }
    private FileDragTarget _releasedTarget;
    private Func<Task<bool>>? _deferred;
    private nint _lastLocalView;

    internal bool AcceptsRelease(FileDragTarget target, nint hit, uint feedback, uint keys)
    {
        if (hit == 0 || target.ProcessId == 0 || target.Window == 0 ||
            target.ProcessId == (uint)Environment.ProcessId && !IsView(target, _lastLocalView)) return false;
        var trust = (feedback & 7) == 1
            ? OutboundMoveTargetTrust.Untrusted
            : DesktopToastHudInterop.ClassifyHitMoveTargetTrust(hit, target.ProcessId);
        return FileDragTrial.CanDeliver(Allowed, feedback, keys, trust) &&
            target.StillContains(hit);
    }
    internal void SetReleaseTarget(FileDragTarget target) => _releasedTarget = target;
    internal bool IsReleaseTarget(nint host) => IsView(_releasedTarget, host);
    private static bool IsView(FileDragTarget w, nint host)
    {
        return host != 0 && w.Window != 0 && w.ProcessId == (uint)Environment.ProcessId &&
               w.ThreadId == Win32Helper.GetCurrentThreadId() &&
               w == FileDragTarget.Snapshot(w.Window) &&
               (host == w.Window || MonitorAndBackdropInterop.IsChild(host, w.Window) != 0);
    }
    internal bool Defer(string widgetId, Func<Task<bool>> work)
    {
        if (!ReferenceEquals(Current, this) || _deferred != null || ClaimedBy is { } owner && owner != widgetId) return false;
        Claim(widgetId);
        _deferred = work;
        return true;
    }
    internal async Task CompleteTargetAsync(FileOleOutcome result, CancellationToken lifetime)
    {
        var action = Interlocked.Exchange(ref _deferred, null);
        if (action == null) return;
        await Task.Yield();
        bool applied = false;
        try
        {
            if (result.DropRequested && result.ReportedOperation == DataPackageOperation.Copy &&
                !lifetime.IsCancellationRequested && Current == null)
                applied = await action();
        }
        catch (Exception ex)
        {
            App.Log($"[DragC] stage=InternalError session={Id} hr={ex.HResult:X8} message={ex.Message}");
        }
        finally
        {
            App.Log($"[DragC] stage=InternalCompleted session={Id} applied={applied} response={result.ReportedOperation}");
        }
    }

    internal bool Observe(DataPackageView view, nint receivingView = 0)
    {
        if (!ReferenceEquals(this, Current)) return false;
        bool mark;
        try { mark = view.Contains(Marker); } catch { return false; }
        if (mark && receivingView != 0) _lastLocalView = receivingView;
        if (!ObservedOwnTarget)
        {
            ObservedOwnTarget = true;
            App.Log($"[DragC] stage=OwnView session={Id} marker={mark} formats={string.Join("|", view.AvailableFormats.Take(16))}");
        }
        return mark;
    }
    internal void Claim(string widgetId)
    {
        if (!ReferenceEquals(this, Current) || string.IsNullOrWhiteSpace(widgetId) ||
            ClaimedBy is not null && ClaimedBy != widgetId) return;
        ClaimedBy = widgetId;
        ActiveDeskBoxDragRegistry.MarkClaimedByDeskBoxDropTarget(Id, widgetId);
    }
    internal static int Put(nint data, string name, ReadOnlySpan<byte> value)
    {
        var format = new NativeFormatEtc
        {
            ClipboardFormat = Win32Helper.GetRegisteredClipboardFormat(name),
            Aspect = 1,
            Index = -1,
            MediumType = 1
        };
        if (format.ClipboardFormat == 0 || !Win32Helper.TryCreateGlobalMemory(value, out nint handle))
            return unchecked((int)0x8007000e);
        try
        {
            var medium = new NativeStorageMedium { MediumType = 1, Content = handle };
            int hr = new NativeOleDataObject(data).SetData(ref format, ref medium, true);
            if (hr >= 0) handle = 0;
            return hr;
        }
        finally { Win32Helper.FreeGlobalMemory(handle); }
    }


    private static bool IsOurForeground(nint owner)
    {
        var fg = Win32Helper.GetForegroundWindow();
        return fg != 0 && Win32Helper.IsWindowInCurrentProcess(owner) &&
            Win32Helper.GetWindowThreadProcessId(owner, out var pid) == Win32Helper.GetCurrentThreadId() &&
            Win32Helper.GetWindowThreadProcessId(fg, out var focused) == Win32Helper.GetCurrentThreadId() &&
            focused == pid && (owner == fg || MonitorAndBackdropInterop.IsChild(fg, owner) != 0);
    }

    internal FileOleOutcome RunFromOriginalWindow(nint owner, CancellationToken lifetime)
    {
        if (!FileDragTrial.Enabled || owner == 0 || lifetime.IsCancellationRequested || !IsOurForeground(owner) ||
            !FileDragTrial.AllowedPaths(DeskBoxDataPathService.Current.RootPath, Paths) ||
            Interlocked.CompareExchange(ref s_current, this, null) is not null)
            return new(FileOleSource.Cancel, 0, 0, false);
        try { return Run(owner, lifetime); }
        finally { Interlocked.CompareExchange(ref s_current, null, this); }
    }

    [ThreadStatic]
    private static bool s_ready;
    internal static unsafe void PrepareOnOwnerThread()
    {
        if (s_ready || !FileDragTrial.Enabled) return;
        var source = new FileOleSource(CancellationToken.None);
        var pointer = ComInterfaceMarshaller<IFileOleSource>.ConvertToUnmanaged(source);
        if (pointer != null) ComInterfaceMarshaller<IFileOleSource>.Free(pointer);
        _ = Win32Helper.GetRegisteredClipboardFormat(Marker);
        _ = Win32Helper.GetRegisteredClipboardFormat("Preferred DropEffect");
        _ = GetCapture();
        s_ready = true;
    }

    private static OutboundMoveTargetTrust ClassifyRecipient() =>
        Win32Helper.GetCursorPos(out var pt)
            ? DesktopToastHudInterop.ClassifyPointMoveTargetTrust(pt)
            : OutboundMoveTargetTrust.Untrusted;

    internal static uint ResolvePreference(uint effect) =>
        TargetAwareDropEffectPolicy.ResolvePreferredDropEffect(effect, ClassifyRecipient);

    private unsafe FileOleOutcome Run(nint owner, CancellationToken lifetime)
    {
        if (owner == 0 || !ReferenceEquals(Current, this) || lifetime.IsCancellationRequested)
            return new(FileOleSource.Cancel, 0, 0, false);
        long begin = Stopwatch.GetTimestamp();
        int init = Win32Helper.InitializeOleOnCurrentThread();
        Marshal.ThrowExceptionForHR(init);
        nint shell = 0, guard = 0, dropSource = 0;
        FileDragSourceGuardDataObject? filter = null;
        FileOleSource? source = null;
        try
        {
            shell = NativeShellFileDragProvider.CreateShellDataObject(Paths, out var physical);
            if (shell == 0 || !physical.SequenceEqual(Paths, StringComparer.OrdinalIgnoreCase) ||
                !NativeShellFileDragProvider.HasFileDropFormat(shell))
                throw new InvalidOperationException("Incomplete Shell payload.");
            filter = new FileDragSourceGuardDataObject(shell, Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread(),
                preferredDropEffectResolver: ResolvePreference);
            guard = (nint)ComInterfaceMarshaller<INativeDataObject>.ConvertToUnmanaged(filter);
            if (guard == 0) throw new InvalidOperationException("No source guard.");
            Marshal.ThrowExceptionForHR(Put(guard, "Preferred DropEffect", BitConverter.GetBytes(Allowed == 1 ? 1u : 2u)));
            int marker = Put(guard, Marker, Guid.Parse(Id).ToByteArray());
            Marshal.ThrowExceptionForHR(marker);
            bool preview = ShellFileDragImage.TryAttach(guard, Paths, Win32Helper.GetDpiScaleForWindow(owner, null));
            if (preview)
            {
                // Shell drag image state belongs to this data object only.
                // No operation is inferred from the image or its description.
                _ = Put(guard, "IsShowingText", BitConverter.GetBytes(1));
                _ = Put(guard, "UsingDefaultDragImage", BitConverter.GetBytes(0));
            }
            using var watch = new FileDragWatch(lifetime);
            source = new FileOleSource(lifetime, watch, () =>
            {
                if (FileDragSelectionStamp.IsUnchangedLocalBatch(Paths, Stamp)) return true;
                App.Log($"[DragC] stage=RejectedChangedSelection session={Id}");
                return false;
            });
            dropSource = (nint)ComInterfaceMarshaller<IFileOleSource>.ConvertToUnmanaged(source);
            if (dropSource == 0) throw new InvalidOperationException("No drag source.");
            if (lifetime.IsCancellationRequested || !IsOurForeground(owner) || !Win32Helper.IsPrimaryMouseButtonDown() ||
                Win32Helper.IsAsyncKeyPressed(Windows.System.VirtualKey.Escape))
            {
                App.Log($"[DragC] stage=Aborted session={Id} reason=release-before-loop");
                return new(FileOleSource.Cancel, 0, 0, false);
            }
            App.Log($"[DragC] stage=BeginLoop session={Id} tid={Win32Helper.GetCurrentThreadId()}");
            long invocation = Stopwatch.GetTimestamp();
            int hr = SHDoDragDrop(owner, guard, dropSource, Allowed, out uint effect);
            watch.Dispose();
            App.Log($"[DragC] stage=Returned session={Id} mode={FileDragTrial.Mode} preview={preview} prepareUs={Stopwatch.GetElapsedTime(begin, invocation).Ticks / 10} loopMs={Stopwatch.GetElapsedTime(invocation).Ticks / 10000} marker=0x{marker:X8} hr=0x{hr:X8} effect={effect} first={source.FirstKeys} last={source.LastKeys} esc={source.Escaped} queries={source.Queries} firstUs={source.FirstQueryUs} feedback={source.Effects} claim={ClaimedBy ?? "-"}");
            return new(hr, effect, source.LastKeys, source.Escaped);
        }
        finally
        {
            if (dropSource != 0) ComInterfaceMarshaller<IFileOleSource>.Free((void*)dropSource);
            if (guard != 0) ComInterfaceMarshaller<INativeDataObject>.Free((void*)guard);
            NativeShellFileDragProvider.ReleaseInterface(shell);
            GC.KeepAlive(source);
            GC.KeepAlive(filter);
            OleDropTargetNativeMethods.OleUninitialize();
        }
    }
}
