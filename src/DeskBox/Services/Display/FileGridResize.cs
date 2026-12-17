using Windows.Graphics;

namespace DeskBox.Services;

/// <summary>
/// A gesture snapshots the actual viewport in physical pixels. Measuring the frame
/// again while WinUI is reflowing would accumulate rounding error on every move.
/// </summary>
internal readonly record struct FileGridResize(double CellWidth, double CellHeight,
    double FrameWidth, double FrameHeight, double Scale)
{
    public static FileGridResize? Capture(RectInt32 window, double viewportWidth, double viewportHeight,
        double cellWidth, double cellHeight, double scale)
    {
        if (!(scale > 0 && cellWidth > 0 && cellHeight > 0 && viewportWidth > 0 && viewportHeight > 0) ||
            !double.IsFinite((cellWidth + cellHeight + viewportWidth + viewportHeight) * scale) ||
            viewportWidth * scale > window.Width + 1 || viewportHeight * scale > window.Height + 1)
            return null;
        return new FileGridResize(cellWidth * scale, cellHeight * scale,
            Math.Max(0, window.Width - viewportWidth * scale),
            Math.Max(0, window.Height - viewportHeight * scale), scale);
    }

    public FileGridResize AtScale(double scale)
    {
        if (!double.IsFinite(scale) || scale <= 0 || Math.Abs(scale - Scale) < .0001) return this;
        double ratio = scale / Scale;
        return new(CellWidth * ratio, CellHeight * ratio, FrameWidth * ratio, FrameHeight * ratio, scale);
    }

    internal readonly record struct Axis(double Cell, double Frame, int Minimum, int Maximum)
    {
        public int First => Math.Max(1, (int)Math.Floor((Minimum - 1 - Frame) / Cell + 1e-8) + 1);
        public int Last => (int)Math.Floor((Maximum - Frame) / Cell + 1e-8);
        public int Nearest(int size) => (int)Math.Round((size - Frame) / Cell, MidpointRounding.AwayFromZero);
        public int Pixels(int count) => (int)Math.Ceiling(Frame + count * Cell - 1e-6);

        public int Magnet(int proposed, double scale, ref int? held)
        {
            if (First > Last)
            {
                held = null;
                return Math.Max(Minimum, Math.Min(proposed, Maximum));
            }
            int size = Math.Clamp(proposed, Minimum, Maximum);
            int count = Math.Clamp(Nearest(size), First, Last);
            int target = Pixels(count);
            // Remain attached until the pointer leaves a wider band.
            double band = held == count ? Math.Min(Cell * .42, 18 * scale) : Math.Min(Cell * .3, 12 * scale);
            held = Math.Abs(target - size) <= band ? count : null;
            return held.HasValue ? target : size;
        }
    }

    public (Axis Columns, Axis Rows) Limits(int minWidth, int minHeight, int maxWidth, int maxHeight) =>
        (new(CellWidth, FrameWidth, minWidth, maxWidth), new(CellHeight, FrameHeight, minHeight, maxHeight));

    public RectInt32 Snap(RectInt32 bounds, string edge, int minWidth, int minHeight,
        bool horizontalTaken, bool verticalTaken, RectInt32? workArea, ref FileGridLatch latch)
    {
        bool left = edge.Contains("Left", StringComparison.Ordinal);
        bool top = edge.Contains("Top", StringComparison.Ordinal);
        int maxWidth = workArea is { } area
            ? left ? bounds.X + bounds.Width - area.X : area.X + area.Width - bounds.X
            : int.MaxValue;
        int maxHeight = workArea is { } screen
            ? top ? bounds.Y + bounds.Height - screen.Y : screen.Y + screen.Height - bounds.Y
            : int.MaxValue;
        var (cols, rows) = Limits(minWidth, minHeight, maxWidth, maxHeight);
        int width = bounds.Width, height = bounds.Height;
        if (!horizontalTaken && (left || edge.Contains("Right", StringComparison.Ordinal)))
            width = cols.Magnet(width, Scale, ref latch.Columns);
        else latch.Columns = null;
        if (!verticalTaken && (top || edge.Contains("Bottom", StringComparison.Ordinal)))
            height = rows.Magnet(height, Scale, ref latch.Rows);
        else latch.Rows = null;
        return new RectInt32(bounds.X + (left ? bounds.Width - width : 0),
            bounds.Y + (top ? bounds.Height - height : 0), width, height);
    }

    public (double Columns, double Rows) Measure(RectInt32 bounds) =>
        (Math.Max(0, Math.Round((bounds.Width - FrameWidth) / CellWidth, 1)),
         Math.Max(0, Math.Round((bounds.Height - FrameHeight) / CellHeight, 1)));
}

internal struct FileGridLatch
{
    public int? Columns;
    public int? Rows;
}
