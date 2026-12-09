using System.Globalization;

namespace DeskBox.Models;

public enum CustomWidgetGridTrackUnit
{
    Auto,
    Pixel,
    Star
}

/// <summary>UI-free equivalent of a WinUI <c>GridLength</c> track.</summary>
public readonly record struct CustomWidgetGridTrack(CustomWidgetGridTrackUnit Unit, double Value)
{
    public static CustomWidgetGridTrack Auto => new(CustomWidgetGridTrackUnit.Auto, 1);

    public bool IsAuto => Unit == CustomWidgetGridTrackUnit.Auto;

    public bool IsStar => Unit == CustomWidgetGridTrackUnit.Star;

    public bool IsPixel => Unit == CustomWidgetGridTrackUnit.Pixel;

    /// <summary>Parses one normalized track token exactly like the native renderer does.</summary>
    public static CustomWidgetGridTrack Parse(string token)
    {
        if (string.Equals(token, "Auto", StringComparison.OrdinalIgnoreCase))
        {
            return Auto;
        }

        if (token.EndsWith('*'))
        {
            string numPart = token[..^1];
            // double.TryParse also accepts "NaN" / "Infinity" / "1e400". The static validator rejects those, but
            // runtime-interpolated track strings reach this parser unsanitized and would hand a non-finite
            // value to GridLength, so they take the same fallback as any unparsable token.
            double weight = string.IsNullOrWhiteSpace(numPart)
                ? 1
                : double.TryParse(numPart, NumberStyles.Float, CultureInfo.InvariantCulture, out double w) && double.IsFinite(w)
                    ? w
                    : 1;
            return new CustomWidgetGridTrack(CustomWidgetGridTrackUnit.Star, Math.Max(0.1, weight));
        }

        if (double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out double px) &&
            double.IsFinite(px))
        {
            return new CustomWidgetGridTrack(CustomWidgetGridTrackUnit.Pixel, Math.Max(0, px));
        }

        return new CustomWidgetGridTrack(CustomWidgetGridTrackUnit.Star, 1);
    }
}

public readonly record struct CustomWidgetGridCellPlacement(int Row, int Column, int RowSpan, int ColumnSpan);

public enum CustomWidgetGridPlacementAnomalyKind
{
    /// <summary>Two or more always-visible children share at least one grid cell and render on top of each other.</summary>
    CellCollision,

    /// <summary>Auto-placed children did not fit the declared rows and were silently clamped onto the last row.</summary>
    FixedRowsOverflow,

    /// <summary>Children whose explicit row/column lies outside the declared tracks are silently collapsed (hidden).</summary>
    OutOfRangeCollapsed,

    /// <summary>The declared rows × columns provide fewer free cells than there are auto-placed children.</summary>
    CapacityExceeded
}

public sealed record CustomWidgetGridPlacementAnomaly(
    CustomWidgetGridPlacementAnomalyKind Kind,
    IReadOnlyList<int> ChildIndices,
    int Row,
    int Column,
    int CellCapacity = 0,
    int AutoPlacedCount = 0)
{
    public string Code => CustomWidgetGridPlacementPlanner.GetAnomalyCode(Kind);
}

public sealed record CustomWidgetGridPlacementPlan(
    IReadOnlyList<CustomWidgetGridTrack> Columns,
    IReadOnlyList<CustomWidgetGridTrack> Rows,
    IReadOnlyList<CustomWidgetGridCellPlacement> Placements,
    IReadOnlyList<bool> OutOfRange,
    bool HasStarRow,
    bool HasFixedRows,
    IReadOnlyList<CustomWidgetGridPlacementAnomaly> Anomalies)
{
    public bool HasAnomalies => Anomalies.Count > 0;
}

/// <summary>
/// Single source of truth for <c>Grid</c> track parsing and child placement. Both the native WinUI renderer and the
/// static health analyzer consume this planner so that verifier and renderer can never disagree. Every silent
/// renderer fallback (clamping, collapsing, overlapping) is surfaced as a <see cref="CustomWidgetGridPlacementAnomaly"/>.
/// </summary>
public static class CustomWidgetGridPlacementPlanner
{
    public const string CellCollisionCode = "layout.grid_cell_collision";
    public const string FixedRowsOverflowCode = "layout.grid_fixed_rows_overflow";
    public const string OutOfRangeCollapsedCode = "layout.grid_out_of_range_collapsed";
    public const string CapacityExceededCode = "layout.grid_capacity_exceeded";

    public static IReadOnlyList<string> AnomalyCodes { get; } =
    [
        CellCollisionCode,
        FixedRowsOverflowCode,
        OutOfRangeCollapsedCode,
        CapacityExceededCode
    ];

    public static string GetAnomalyCode(CustomWidgetGridPlacementAnomalyKind kind) => kind switch
    {
        CustomWidgetGridPlacementAnomalyKind.CellCollision => CellCollisionCode,
        CustomWidgetGridPlacementAnomalyKind.FixedRowsOverflow => FixedRowsOverflowCode,
        CustomWidgetGridPlacementAnomalyKind.OutOfRangeCollapsed => OutOfRangeCollapsedCode,
        _ => CapacityExceededCode
    };

    public static bool IsExplicitlyPlaced(CustomWidgetNodeSpec child) =>
        child.HasExplicitRow || child.HasExplicitColumn || child.Row > 0 || child.Column > 0;

    /// <summary>
    /// Plans tracks and placements for a <c>Grid</c> node using already-interpolated track strings.
    /// Track strings that still contain <c>${</c> are treated as undeclared, matching the renderer.
    /// </summary>
    public static CustomWidgetGridPlacementPlan Plan(
        CustomWidgetNodeSpec spec,
        string? resolvedCols,
        string? resolvedRows)
    {
        ArgumentNullException.ThrowIfNull(spec);
        string normalizedCols = CustomWidgetGridTrackNormalizer.NormalizeRuntimeTrackString(resolvedCols);
        string normalizedRows = CustomWidgetGridTrackNormalizer.NormalizeRuntimeTrackString(resolvedRows);

        List<CustomWidgetGridTrack> cols = ParseTracks(normalizedCols, out _);
        List<CustomWidgetGridTrack> rows = ParseTracks(normalizedRows, out bool hasStarRow);

        int colCount = cols.Count;
        int rowCount = rows.Count;
        bool hasFixedRows = !string.IsNullOrWhiteSpace(normalizedRows);
        bool clampRows = hasFixedRows && rowCount > 0;
        int childCount = spec.Children.Count;

        var placements = new CustomWidgetGridCellPlacement[childCount];
        var outOfRange = new bool[childCount];
        var fixedRowsOverflow = new List<int>();

        if (colCount <= 0)
        {
            int maxRowExtent = rowCount;
            for (int idx = 0; idx < childCount; idx++)
            {
                CustomWidgetNodeSpec child = spec.Children[idx];
                bool isChildOutOfRange = clampRows && child.Row >= rowCount;
                int effectiveCol = Math.Max(0, child.Column);
                int effectiveRow = clampRows
                    ? Math.Clamp(child.Row, 0, rowCount - 1)
                    : Math.Max(0, child.Row);
                int effectiveColSpan = Math.Max(1, child.ColumnSpan);
                int rawRowSpan = Math.Max(1, child.RowSpan);
                int effectiveRowSpan = clampRows
                    ? Math.Clamp(rawRowSpan, 1, Math.Max(1, rowCount - effectiveRow))
                    : rawRowSpan;
                placements[idx] = new CustomWidgetGridCellPlacement(effectiveRow, effectiveCol, effectiveRowSpan, effectiveColSpan);
                outOfRange[idx] = isChildOutOfRange;
                maxRowExtent = Math.Max(maxRowExtent, effectiveRow + effectiveRowSpan);
            }

            if (!hasFixedRows && childCount > 0)
            {
                while (rows.Count < maxRowExtent)
                {
                    rows.Add(CustomWidgetGridTrack.Auto);
                }
            }
        }
        else
        {
            PlaceIntoColumns(spec, colCount, rowCount, hasFixedRows, placements, outOfRange, fixedRowsOverflow, out int maxExtent);
            if (!hasFixedRows && childCount > 0)
            {
                while (rows.Count < maxExtent)
                {
                    rows.Add(CustomWidgetGridTrack.Auto);
                }
            }
        }

        IReadOnlyList<CustomWidgetGridPlacementAnomaly> anomalies = DetectAnomalies(
            spec,
            colCount,
            rowCount,
            clampRows,
            placements,
            outOfRange,
            fixedRowsOverflow);

        return new CustomWidgetGridPlacementPlan(cols, rows, placements, outOfRange, hasStarRow, hasFixedRows, anomalies);
    }

    /// <summary>
    /// Plans a grid for static (non-runtime) analysis. Dynamic <c>${...}</c> column tracks fall back to a single
    /// star column and dynamic row tracks to implicit rows; anomalies are suppressed when any track is dynamic
    /// because the real tracks are only known at runtime.
    /// </summary>
    public static CustomWidgetGridPlacementPlan PlanStatic(CustomWidgetNodeSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        bool dynamicCols = spec.Columns?.Contains("${", StringComparison.Ordinal) == true;
        bool dynamicRows = spec.Rows?.Contains("${", StringComparison.Ordinal) == true;
        CustomWidgetGridPlacementPlan plan = Plan(
            spec,
            dynamicCols ? "*" : spec.Columns,
            dynamicRows ? string.Empty : spec.Rows);
        return dynamicCols || dynamicRows
            ? plan with { Anomalies = Array.Empty<CustomWidgetGridPlacementAnomaly>() }
            : plan;
    }

    private static List<CustomWidgetGridTrack> ParseTracks(string normalized, out bool hasStar)
    {
        hasStar = false;
        var tracks = new List<CustomWidgetGridTrack>();
        if (string.IsNullOrWhiteSpace(normalized) || normalized.Contains("${", StringComparison.Ordinal))
        {
            return tracks;
        }

        foreach (string token in normalized.Split([',', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            CustomWidgetGridTrack track = CustomWidgetGridTrack.Parse(token);
            hasStar |= track.IsStar;
            tracks.Add(track);
        }

        return tracks;
    }

    // Two-pass 2D CSS Grid occupancy placement:
    // Pass 1 reserves explicitly positioned items (preserving intentional $when overlaps);
    // Pass 2 flows implicit items left-to-right, top-to-bottom around occupied cells.
    private static void PlaceIntoColumns(
        CustomWidgetNodeSpec spec,
        int colCount,
        int rowCount,
        bool hasFixedRows,
        CustomWidgetGridCellPlacement[] placements,
        bool[] outOfRange,
        List<int> fixedRowsOverflow,
        out int maxExtent)
    {
        bool clampRows = hasFixedRows && rowCount > 0;
        var occupied = new List<bool[]>();

        void MarkOccupied(int startRow, int startCol, int rowSpan, int colSpan)
        {
            while (occupied.Count < startRow + rowSpan)
            {
                occupied.Add(new bool[colCount]);
            }

            for (int r = startRow; r < startRow + rowSpan; r++)
            {
                for (int c = startCol; c < startCol + colSpan && c < colCount; c++)
                {
                    occupied[r][c] = true;
                }
            }
        }

        bool IsSpanFree(int startRow, int startCol, int rowSpan, int colSpan)
        {
            if (startCol + colSpan > colCount)
            {
                return false;
            }

            for (int r = startRow; r < startRow + rowSpan; r++)
            {
                if (r >= occupied.Count)
                {
                    continue;
                }

                for (int c = startCol; c < startCol + colSpan; c++)
                {
                    if (occupied[r][c])
                    {
                        return false;
                    }
                }
            }

            return true;
        }

        maxExtent = rowCount;

        // Pass 1: explicit row/column children
        for (int idx = 0; idx < spec.Children.Count; idx++)
        {
            CustomWidgetNodeSpec child = spec.Children[idx];
            if (!IsExplicitlyPlaced(child))
            {
                continue;
            }

            bool isChildOutOfRange = child.Column >= colCount || (clampRows && child.Row >= rowCount);
            int effectiveCol = Math.Clamp(child.Column, 0, colCount - 1);
            int effectiveRow = clampRows
                ? Math.Clamp(child.Row, 0, rowCount - 1)
                : Math.Max(0, child.Row);

            int rawColSpan = Math.Max(1, child.ColumnSpan);
            int effectiveColSpan = Math.Clamp(rawColSpan, 1, Math.Max(1, colCount - effectiveCol));
            int rawRowSpan = Math.Max(1, child.RowSpan);
            int effectiveRowSpan = clampRows
                ? Math.Clamp(rawRowSpan, 1, Math.Max(1, rowCount - effectiveRow))
                : rawRowSpan;

            placements[idx] = new CustomWidgetGridCellPlacement(effectiveRow, effectiveCol, effectiveRowSpan, effectiveColSpan);
            outOfRange[idx] = isChildOutOfRange;
            MarkOccupied(effectiveRow, effectiveCol, effectiveRowSpan, effectiveColSpan);
            maxExtent = Math.Max(maxExtent, effectiveRow + effectiveRowSpan);
        }

        // Pass 2: implicit children flow via 2D cursor
        int cursorRow = 0;
        int cursorCol = 0;
        for (int idx = 0; idx < spec.Children.Count; idx++)
        {
            CustomWidgetNodeSpec child = spec.Children[idx];
            if (IsExplicitlyPlaced(child))
            {
                continue;
            }

            int desiredColSpan = Math.Clamp(Math.Max(1, child.ColumnSpan), 1, colCount);
            int desiredRowSpan = Math.Max(1, child.RowSpan);

            int placedRow = -1;
            int placedCol = -1;
            int maxSearchRow = clampRows ? rowCount - 1 : int.MaxValue;

            while (cursorRow <= maxSearchRow)
            {
                if (cursorCol + desiredColSpan > colCount)
                {
                    cursorRow++;
                    cursorCol = 0;
                    continue;
                }

                int effectiveSearchRowSpan = clampRows
                    ? Math.Clamp(desiredRowSpan, 1, Math.Max(1, rowCount - cursorRow))
                    : desiredRowSpan;

                if (IsSpanFree(cursorRow, cursorCol, effectiveSearchRowSpan, desiredColSpan))
                {
                    placedRow = cursorRow;
                    placedCol = cursorCol;
                    break;
                }

                cursorCol++;
            }

            if (placedRow < 0)
            {
                // Fixed-rows overflow fallback: clamp onto last declared row (surfaced as an anomaly).
                placedRow = clampRows ? rowCount - 1 : 0;
                placedCol = idx % colCount;
                desiredColSpan = Math.Clamp(desiredColSpan, 1, Math.Max(1, colCount - placedCol));
                fixedRowsOverflow.Add(idx);
            }

            int finalRowSpan = clampRows
                ? Math.Clamp(desiredRowSpan, 1, Math.Max(1, rowCount - placedRow))
                : desiredRowSpan;

            placements[idx] = new CustomWidgetGridCellPlacement(placedRow, placedCol, finalRowSpan, desiredColSpan);
            outOfRange[idx] = false;
            MarkOccupied(placedRow, placedCol, finalRowSpan, desiredColSpan);
            maxExtent = Math.Max(maxExtent, placedRow + finalRowSpan);

            cursorRow = placedRow;
            cursorCol = placedCol + desiredColSpan;
            if (cursorCol >= colCount)
            {
                cursorRow++;
                cursorCol = 0;
            }
        }
    }

    private static IReadOnlyList<CustomWidgetGridPlacementAnomaly> DetectAnomalies(
        CustomWidgetNodeSpec spec,
        int colCount,
        int rowCount,
        bool clampRows,
        CustomWidgetGridCellPlacement[] placements,
        bool[] outOfRange,
        List<int> fixedRowsOverflow)
    {
        int childCount = spec.Children.Count;
        if (childCount == 0)
        {
            return Array.Empty<CustomWidgetGridPlacementAnomaly>();
        }

        var anomalies = new List<CustomWidgetGridPlacementAnomaly>();

        var collapsed = new List<int>();
        for (int idx = 0; idx < childCount; idx++)
        {
            if (outOfRange[idx])
            {
                collapsed.Add(idx);
            }
        }

        if (collapsed.Count > 0)
        {
            anomalies.Add(new CustomWidgetGridPlacementAnomaly(
                CustomWidgetGridPlacementAnomalyKind.OutOfRangeCollapsed,
                collapsed,
                spec.Children[collapsed[0]].Row,
                spec.Children[collapsed[0]].Column,
                CellCapacity: Math.Max(1, colCount) * Math.Max(1, rowCount)));
        }

        if (clampRows)
        {
            int effectiveCols = Math.Max(1, colCount);
            int cellCapacity = rowCount * effectiveCols;
            var explicitCells = new HashSet<(int Row, int Col)>();
            var autoPlaced = new List<int>();
            for (int idx = 0; idx < childCount; idx++)
            {
                CustomWidgetNodeSpec child = spec.Children[idx];
                bool isExplicit = colCount <= 0
                    ? child.HasExplicitRow || child.Row > 0
                    : IsExplicitlyPlaced(child);
                if (!isExplicit)
                {
                    autoPlaced.Add(idx);
                    continue;
                }

                if (outOfRange[idx])
                {
                    continue;
                }

                CustomWidgetGridCellPlacement p = placements[idx];
                int startCol = colCount <= 0 ? 0 : p.Column;
                int span = colCount <= 0 ? 1 : p.ColumnSpan;
                for (int r = p.Row; r < p.Row + p.RowSpan; r++)
                {
                    for (int c = startCol; c < Math.Min(effectiveCols, startCol + span); c++)
                    {
                        explicitCells.Add((r, c));
                    }
                }
            }

            int freeCells = Math.Max(0, cellCapacity - explicitCells.Count);
            if (autoPlaced.Count > 1 && autoPlaced.Count > freeCells)
            {
                anomalies.Add(new CustomWidgetGridPlacementAnomaly(
                    CustomWidgetGridPlacementAnomalyKind.CapacityExceeded,
                    autoPlaced,
                    Row: rowCount - 1,
                    Column: 0,
                    CellCapacity: cellCapacity,
                    AutoPlacedCount: autoPlaced.Count));
            }
        }

        if (fixedRowsOverflow.Count > 0)
        {
            anomalies.Add(new CustomWidgetGridPlacementAnomaly(
                CustomWidgetGridPlacementAnomalyKind.FixedRowsOverflow,
                fixedRowsOverflow.ToArray(),
                Row: Math.Max(0, rowCount - 1),
                Column: 0,
                CellCapacity: rowCount * Math.Max(1, colCount)));
        }

        anomalies.AddRange(DetectCellCollisions(spec, colCount, placements, outOfRange));
        return anomalies;
    }

    private static List<CustomWidgetGridPlacementAnomaly> DetectCellCollisions(
        CustomWidgetNodeSpec spec,
        int colCount,
        CustomWidgetGridCellPlacement[] placements,
        bool[] outOfRange)
    {
        int childCount = spec.Children.Count;
        var result = new List<CustomWidgetGridPlacementAnomaly>();
        if (childCount < 2)
        {
            return result;
        }

        int[] parent = new int[childCount];
        for (int i = 0; i < childCount; i++)
        {
            parent[i] = i;
        }

        int Find(int x)
        {
            while (parent[x] != x)
            {
                parent[x] = parent[parent[x]];
                x = parent[x];
            }

            return x;
        }

        var collidingPairs = new List<(int A, int B, int Row, int Col)>();
        for (int a = 0; a < childCount; a++)
        {
            // Conditional ($when) children are commonly mutually exclusive by design; only always-visible
            // children can be proven to overlap statically. Collapsed out-of-range children never render.
            if (!IsCollisionCandidate(spec.Children[a], outOfRange[a]))
            {
                continue;
            }

            (int aRow, int aCol, int aRowEnd, int aColEnd) = CellRect(placements[a], colCount);
            for (int b = a + 1; b < childCount; b++)
            {
                if (!IsCollisionCandidate(spec.Children[b], outOfRange[b]))
                {
                    continue;
                }

                (int bRow, int bCol, int bRowEnd, int bColEnd) = CellRect(placements[b], colCount);
                int top = Math.Max(aRow, bRow);
                int left = Math.Max(aCol, bCol);
                if (top >= Math.Min(aRowEnd, bRowEnd) || left >= Math.Min(aColEnd, bColEnd))
                {
                    continue;
                }

                collidingPairs.Add((a, b, top, left));
                int rootA = Find(a);
                int rootB = Find(b);
                if (rootA != rootB)
                {
                    parent[Math.Max(rootA, rootB)] = Math.Min(rootA, rootB);
                }
            }
        }

        if (collidingPairs.Count == 0)
        {
            return result;
        }

        var groups = new SortedDictionary<int, (SortedSet<int> Members, int Row, int Col)>();
        foreach ((int a, int b, int row, int col) in collidingPairs)
        {
            int root = Find(a);
            if (!groups.TryGetValue(root, out var group))
            {
                group = (new SortedSet<int>(), row, col);
            }
            else if (row < group.Row || (row == group.Row && col < group.Col))
            {
                group = (group.Members, row, col);
            }

            group.Members.Add(a);
            group.Members.Add(b);
            groups[root] = group;
        }

        foreach ((_, (SortedSet<int> members, int row, int col)) in groups)
        {
            result.Add(new CustomWidgetGridPlacementAnomaly(
                CustomWidgetGridPlacementAnomalyKind.CellCollision,
                members.ToArray(),
                row,
                col));
        }

        return result;
    }

    private static bool IsCollisionCandidate(CustomWidgetNodeSpec child, bool isOutOfRange) =>
        !isOutOfRange && string.IsNullOrWhiteSpace(child.When);

    // Without declared columns WinUI renders a single implicit column, so every child lands in column 0.
    private static (int Row, int Col, int RowEnd, int ColEnd) CellRect(CustomWidgetGridCellPlacement p, int colCount)
    {
        int col = colCount <= 0 ? 0 : p.Column;
        int colEnd = colCount <= 0 ? 1 : Math.Min(colCount, p.Column + p.ColumnSpan);
        return (p.Row, col, p.Row + p.RowSpan, colEnd);
    }
}
