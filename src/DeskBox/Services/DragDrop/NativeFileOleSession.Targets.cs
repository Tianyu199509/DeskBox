using DeskBox.Helpers;
using DeskBox.Platform;
using Microsoft.UI.Xaml;
using Windows.ApplicationModel.DataTransfer;
using Windows.ApplicationModel.DataTransfer.DragDrop;

namespace DeskBox.Services.DragDrop;

// The OLE callback only reserves a single action. Never pass a WinRT event,
// a provider or a live DataPackageView out of that callback. Copy is the
// transport acknowledgement, not permission for the source to delete.
internal sealed partial class NativeFileOleSession
{
    private uint _releaseKeys;
    private uint _releaseEffect;
    private string? _watchedFolder;
    private Task<DragDirectoryTarget?>? _folderIdentity;

    internal bool CopyOnly => MustCopy(Allowed, _releaseKeys);
    internal static bool MustCopy(uint allowed, uint releaseKeys) =>
        allowed == 1 || (releaseKeys & 8) != 0;
    internal bool ShiftAtRelease => (_releaseKeys & 4) != 0;

    internal FileDropIntent? LocalIntent(DragEventArgs e) => CopyOnly
        ? FileDropIntent.Copy
        : Views.ContentWidgetWindow.ResolveSnapshotForcedIntent(
            e.Modifiers.HasFlag(DragDropModifiers.Control),
            ShiftAtRelease || e.Modifiers.HasFlag(DragDropModifiers.Shift),
            e.Modifiers.HasFlag(DragDropModifiers.Alt), Allowed, false, Paths);

    internal static bool AllowsRecycle(uint offered, uint feedback, uint keys, DragDropModifiers modifiers) =>
        offered == Both && (feedback & 7) == 2 && (keys & (8u | 32u)) == 0 &&
        (modifiers & (DragDropModifiers.Control | DragDropModifiers.Alt)) == 0;

    internal void WatchFolder(string? folder)
    {
        if (string.IsNullOrWhiteSpace(folder) || !ReferenceEquals(Current, this) ||
            string.Equals(_watchedFolder, folder, StringComparison.OrdinalIgnoreCase)) return;
        // Only one outstanding provider probe. A slow share must not enqueue
        // unbounded work while the pointer crosses multiple folders.
        if (_folderIdentity is { IsCompleted: false }) return;
        _watchedFolder = folder;
        _folderIdentity = Task.Run(() => DragDirectoryTarget.Capture(folder));
    }

    private DragDirectoryTarget? BoundFolder(string folder)
    {
        if (string.Equals(folder, _watchedFolder, StringComparison.OrdinalIgnoreCase) &&
            _folderIdentity is { IsCompletedSuccessfully: true } task) return task.Result;
        // A very quick drop need not wait for the hover task. Only allow
        // this synchronous fallback on a local drive, never a network path.
        if (!Win10FileDragPolicy.LocalForm(folder) || new DriveInfo(folder[..3]).DriveType != DriveType.Fixed)
            return null;
        return DragDirectoryTarget.Capture(folder);
    }

    internal static nint Host(FrameworkElement element)
    {
        try
        {
            return element.XamlRoot?.ContentIslandEnvironment is { } island && island.AppWindowId.Value != 0
                ? Microsoft.UI.Win32Interop.GetWindowFromWindowId(island.AppWindowId) : 0;
        }
        catch { return 0; }
    }

    internal static bool IsRetired(DragEventArgs e)
    {
        if (!Win10FileDragPolicy.Enabled || Current != null) return false;
        try
        {
            if (!e.DataView.Contains(Marker)) return false;
            e.Handled = true;
            e.AcceptedOperation = DataPackageOperation.None;
            return true;
        }
        catch { return false; }
    }

    internal static bool TryReceive(DragEventArgs e, string widget, nint host,
        Func<bool> stillCurrent, Func<DroppedFileBatch, Task<bool>> commit,
        string? directory = null, bool recycle = false, Action? rejected = null)
    {
        if (Current is not { } session) return IsRetired(e);
        e.Handled = true;
        e.AcceptedOperation = DataPackageOperation.None;
        try
        {
            if (!session.IsReleaseTarget(host) || !session.Observe(e.DataView) || session.Stamp == null ||
                !e.AllowedOperations.HasFlag(DataPackageOperation.Copy) ||
                (recycle && (!RecycleDropPolicy.AllowsXaml(e.AllowedOperations, e.Modifiers) ||
                    !AllowsRecycle(session.Allowed, session._releaseEffect, session._releaseKeys, e.Modifiers))) ||
                !stillCurrent()) return true;
            var destination = directory == null ? null : session.BoundFolder(directory);
            if (directory != null && destination == null)
            {
                rejected?.Invoke();
                return true;
            }

            if (!session.Defer(widget, async () =>
            {
                bool CurrentTarget() => Current == null && session.IsReleaseTarget(host) && stillCurrent();
                try
                {
                    if (!CurrentTarget()) return false;
                    bool done = await CommitBoundAsync(session.Paths, session.Stamp, destination,
                        CurrentTarget, commit, session._sourceLifetime, rejected);
                    return done;
                }
                catch (Exception ex) when (DragDirectoryTarget.IsUnavailable(ex))
                {
                    if (CurrentTarget()) rejected?.Invoke();
                    App.Log($"[DragC] stage=Refused hr={ex.HResult:X8}");
                    return false;
                }
            })) return true;
            e.AcceptedOperation = DataPackageOperation.Copy;
            App.Log($"[DragC] stage=InternalQueued session={session.Id} widget={widget} folder={directory != null} recycle={recycle}");
        }
        catch (Exception ex)
        {
            App.Log($"[DragC] stage=QueueRejected hr={ex.HResult:X8}");
        }
        return true;
    }

    internal static async Task<bool> CommitBoundAsync(string[] paths, FileDragSelectionStamp original,
        DragDirectoryTarget? destination, Func<bool> current, Func<DroppedFileBatch, Task<bool>> commit,
        CancellationToken lifetime, Action? rejected = null)
    {
        if (lifetime.IsCancellationRequested || !current()) return false;
        using var held = await Task.Run(() => destination == null ? null : new DragDirectoryLease(destination), lifetime);
        bool unchanged = await Task.Run(() => FileDragSelectionStamp.IsUnchangedLocalBatch(paths, original), lifetime);
        if (lifetime.IsCancellationRequested || !current()) return false;
        if (!unchanged)
        {
            rejected?.Invoke();
            return false;
        }
        using var batch = original.Borrow(held);
        return await commit(batch);
    }
}

// Closing and taking the reservation is one atomic action. Even cancellation
// consumes it, so a late routed callback or an ambiguous receipt cannot replay it.
internal sealed class NativeDropReservation
{
    private Func<Task<bool>>? _work;
    private readonly object _gate = new();
    private bool _closed;

    internal bool TryReserve(Func<Task<bool>> work)
    {
        lock (_gate)
        {
            if (_closed || _work != null) return false;
            _work = work;
            return true;
        }
    }

    internal Func<Task<bool>>? Take(FileOleOutcome outcome, uint releaseKeys, CancellationToken lifetime)
    {
        lock (_gate)
        {
            if (_closed) return null;
            _closed = true;
            var work = _work;
            _work = null;
            return outcome.EnteredLoop && outcome.DropRequested &&
                outcome.ReportedOperation == DataPackageOperation.Copy &&
                !lifetime.IsCancellationRequested && releaseKeys == outcome.LastKeys &&
                (releaseKeys & (1u | 2u | 16u)) == 0
                ? work : null;
        }
    }
}
