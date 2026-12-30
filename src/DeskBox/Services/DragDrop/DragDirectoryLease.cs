using DeskBox.Platform;
using Microsoft.Win32.SafeHandles;

namespace DeskBox.Services.DragDrop;

// The hover supplies a candidate, never permission to write. Bind the actual
// destination before acknowledging a drop. An absent directory is not a
// request to create a new one where a previously hovered folder used to be.
internal sealed record DragDirectoryTarget(string Folder, ManagedPath.FileIdentity Identity)
{
    internal static DragDirectoryTarget? Capture(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) return null;
            var folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            ManagedPath.CheckTree(folder);
            using var handle = Open(folder);
            return new(folder, ManagedPath.Identity(handle));
        }
        catch (Exception ex) when (IsUnavailable(ex)) { return null; }
    }

    internal static bool IsUnavailable(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or NotSupportedException or
            ArgumentException or System.Security.SecurityException;

    internal static SafeFileHandle Open(string directory)
    {
        var handle = ManagedPath.OpenDirectory(directory, follow: false, pinName: true);
        try
        {
            if (!FileTransferNativeMethods.GetFileInformationByHandle(handle, out var metadata) ||
                ((FileAttributes)metadata.FileAttributes &
                    (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Offline))
                    != FileAttributes.Directory)
                throw new IOException("The drop destination is not a plain directory.");
            return handle;
        }
        catch { handle.Dispose(); throw; }
    }
}

// A busy Shell STA can outlive its caller. Give it its own reference to
// the same handles, so a timeout cannot unlock a directory being used.
internal sealed class DragDirectoryLease : IDisposable
{
    private readonly List<SafeFileHandle> _handles = [];
    private int _owners = 1;
    private int _released;
    private readonly DragDirectoryTarget _target;

    internal DragDirectoryLease(DragDirectoryTarget target)
    {
        _target = target;
        try
        {
            var chain = new Stack<string>();
            for (string? part = target.Folder; part != null; part = Path.GetDirectoryName(part))
                chain.Push(part);
            foreach (string part in chain)
            {
                if (chain.Count > 1 && Path.GetDirectoryName(part) == null) continue;
                _handles.Add(DragDirectoryTarget.Open(part));
            }
            if (ManagedPath.Identity(_handles[^1]) != target.Identity)
                throw new FileTransferSources.ChangedException();
        }
        catch { Dispose(); throw; }
    }

    internal void Verify(string path)
    {
        if (Volatile.Read(ref _owners) == 0 || !ManagedPath.Same(Path.GetFullPath(path), _target.Folder))
            throw new FileTransferSources.ChangedException();
        using var check = DragDirectoryTarget.Open(_target.Folder);
        if (ManagedPath.Identity(check) != _target.Identity) throw new FileTransferSources.ChangedException();
    }

    internal IDisposable Retain()
    {
        int current = Volatile.Read(ref _owners);
        while (current != 0)
        {
            int previous = Interlocked.CompareExchange(ref _owners, current + 1, current);
            if (previous == current) return new Reference(this);
            current = previous;
        }
        throw new ObjectDisposedException(nameof(DragDirectoryLease));
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _released, 1) == 0) Release();
    }

    private void Release()
    {
        if (Interlocked.Decrement(ref _owners) != 0) return;
        for (int i = _handles.Count - 1; i >= 0; i--) _handles[i].Dispose();
    }

    private sealed class Reference(DragDirectoryLease lease) : IDisposable
    {
        private DragDirectoryLease? _lease = lease;
        public void Dispose() => Interlocked.Exchange(ref _lease, null)?.Release();
    }
}
