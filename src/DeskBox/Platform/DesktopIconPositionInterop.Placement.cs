using System.Runtime.InteropServices;
using DeskBox.Helpers;
using Windows.Graphics;

namespace DeskBox.Platform;

// A short-lived, read-only hint for explicit creation. Never monitor, move or
// resolve the names of desktop items. A busy Shell simply opts out.
internal static class DesktopPlacementHints
{
    private static readonly BoundedStaOperationRunner Runner = new(1, 0,
        TimeSpan.FromMilliseconds(50), "DeskBox Desktop placement", idleKeepAlive: TimeSpan.FromSeconds(2));

    internal static async Task<RectInt32[]> ReadAsync()
    {
        try
        {
            var scan = Runner.RunAsync(DesktopIconPositionInterop.ReadPlacementCells, CancellationToken.None);
            var result = await scan.WaitAsync(TimeSpan.FromMilliseconds(100)).ConfigureAwait(false);
            return result.Value ?? [];
        }
        catch (Exception) { return []; }
    }
}

internal static unsafe partial class DesktopIconPositionInterop
{
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool LogicalToPhysicalPointForPerMonitorDPI(nint window, ref NativePoint point);

    internal static RectInt32[] ReadPlacementCells()
    {
        long start = Environment.TickCount64;
        if (!TryAcquireDesktopFolderView(out var handles)) return [];
        try
        {
            nint list = GetDesktopListView(handles.ShellView, out _);
            if (list == 0 || !Win32Helper.IsWindowVisible(list) ||
                ReadListViewCount(list) is not int count || count is <= 0 or > 256 ||
                !GetClientRect(list, out var bounds)) return [];
            nint view = handles.FolderView;
            var table = *(nint**)view;
            var spacing = (delegate* unmanaged[Stdcall]<nint, NativePoint*, int>)table[12];
            NativePoint cell = default;
            if (spacing(view, &cell) != 0 || cell.X is <= 0 or > 2048 || cell.Y is <= 0 or > 2048)
                return [];

            var cells = new List<RectInt32>(count);
            nint context = GetWindowDpiAwarenessContext(list);
            nint previous = context == 0 ? 0 : SetThreadDpiAwarenessContext(context);
            if (previous == 0) return [];
            try
            {
                for (int i = 0; i < count; i++)
                {
                    if (Environment.TickCount64 - start > 90 ||
                        ReadIconPosition(view, i) is not { } p ||
                        p.X < 0 || p.Y < 0 || p.X >= bounds.Right || p.Y >= bounds.Bottom) return [];
                    // The image origin may be to the right of the actual text label.
                    // USER32 refuses DPI conversion outside the list's client area.
                    var rect = IconCell(p, new(cell.X, cell.Y), bounds.Right, bounds.Bottom);
                    NativePoint a = new() { X = rect.X, Y = rect.Y };
                    NativePoint b = new() { X = rect.X + rect.Width - 1, Y = rect.Y + rect.Height - 1 };
                    if (!ToPhysicalScreen(list, ref a) || !ToPhysicalScreen(list, ref b)) return [];
                    cells.Add(new(Math.Min(a.X,b.X), Math.Min(a.Y,b.Y), Math.Abs(b.X-a.X) + 1, Math.Abs(b.Y-a.Y) + 1));
                }
            }
            finally { SetThreadDpiAwarenessContext(previous); }
            if (ReadListViewCount(list) != count || !Win32Helper.IsWindowVisible(list)) return [];
            return MergeIconColumns(cells);
        }
        finally { handles.Release(); }
    }

    internal static RectInt32 IconCell(DesktopIconPoint image, DesktopIconPoint spacing, int width, int height)
    {
        int left = Math.Max(0, image.X - spacing.X / 3);
        return new(left, image.Y, Math.Min(width, image.X + spacing.X) - left,
            Math.Min(spacing.Y, height - image.Y));
    }

    private static bool ToPhysicalScreen(nint list, ref NativePoint p) =>
        (MapWindowPoints(list, 0, ref p, 1) != 0 || Marshal.GetLastPInvokeError() == 0) &&
        LogicalToPhysicalPointForPerMonitorDPI(list, ref p);

    internal static RectInt32[] MergeIconColumns(List<RectInt32> cells)
    {
        // Bound the candidate search even on a desktop with irregular spacing.
        var columns = new List<RectInt32>();
        foreach (var cell in cells.OrderBy(c => c.X).ThenBy(c => c.Y))
        {
            if (columns.Count > 0 && columns[^1] is var last && last.X == cell.X &&
                last.Width == cell.Width && cell.Y <= last.Y + last.Height + 1)
            {
                last.Height = Math.Max(last.Height, cell.Y + cell.Height - last.Y);
                columns[^1] = last;
            }
            else columns.Add(cell);
            if (columns.Count > 48) return [];
        }
        return columns.ToArray();
    }
}
