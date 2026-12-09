using System.Text;
using DeskBox.Models;

namespace DeskBox.Services;

/// <summary>
/// Grid placement verification backed by <see cref="CustomWidgetGridPlacementPlanner"/> (the same planner the native
/// renderer uses) plus multi-size vertical overflow verification.
/// </summary>
public static partial class CustomWidgetHealthAnalyzer
{
    private const int MaxGridPlacementIssues = 8;
    private const int MaxListedGridChildren = 6;
    private const int MaxGridWalkDepth = 64;
    private const double WideVerificationWidthFactor = 1.5;
    private const int MaxWideVerificationWidth = 1600;

    private static double EstimatePlannedGridChildrenHeight(
        CustomWidgetNodeSpec grid,
        List<double> colWidths,
        double gap,
        double padT,
        double padB,
        out string? tallestPath,
        CustomWidgetManifest? manifest)
    {
        tallestPath = grid.NodePath;
        CustomWidgetGridPlacementPlan plan = CustomWidgetGridPlacementPlanner.PlanStatic(grid);
        int colCount = Math.Max(1, colWidths.Count);
        var rowHeights = new Dictionary<int, double>();
        double maxContribution = 0;

        for (int i = 0; i < grid.Children.Count && i < plan.Placements.Count; i++)
        {
            if (plan.OutOfRange[i])
            {
                // The renderer collapses out-of-range children, so they never contribute height.
                continue;
            }

            CustomWidgetNodeSpec child = grid.Children[i];
            CustomWidgetGridCellPlacement placement = plan.Placements[i];
            int rowSpan = Math.Max(1, placement.RowSpan);
            double spanWidth = ResolvePlannedSpanWidth(placement, plan.Columns.Count, colWidths, gap);
            double childH = EstimateNodeHeightRecursive(child, spanWidth, colCount, out string? childPath, manifest);
            double perRowH = childH / rowSpan;
            for (int rr = placement.Row; rr < placement.Row + rowSpan; rr++)
            {
                if (!rowHeights.TryGetValue(rr, out double existingH) || perRowH > existingH)
                {
                    rowHeights[rr] = perRowH;
                }
            }

            if (childH > maxContribution)
            {
                maxContribution = childH;
                tallestPath = childPath ?? child.NodePath;
            }
        }

        // Fixed pixel rows render at their declared height regardless of content.
        for (int r = 0; r < plan.Rows.Count; r++)
        {
            if (plan.Rows[r].IsPixel)
            {
                rowHeights[r] = plan.Rows[r].Value;
            }
        }

        if (rowHeights.Count == 0)
        {
            return padT + padB;
        }

        double rowSpacing = grid.RowSpacing is { } explicitRowSpacing ? Math.Max(0, explicitRowSpacing) : gap;
        double totalRowsH = rowHeights.Values.Sum();
        double rowGap = Math.Max(0, rowHeights.Count - 1) * rowSpacing;
        return totalRowsH + rowGap + padT + padB;
    }

    private static double ResolvePlannedSpanWidth(
        CustomWidgetGridCellPlacement placement,
        int plannedColumnCount,
        List<double> colWidths,
        double gap)
    {
        if (colWidths.Count == 0)
        {
            return 0;
        }

        if (plannedColumnCount <= 0)
        {
            // No declared columns: WinUI uses one implicit column spanning the full inner width.
            return colWidths[0];
        }

        int start = Math.Clamp(placement.Column, 0, colWidths.Count - 1);
        int end = Math.Min(colWidths.Count, start + Math.Max(1, placement.ColumnSpan));
        double spanWidth = 0;
        for (int c = start; c < end; c++)
        {
            spanWidth += colWidths[c];
        }

        return spanWidth + (Math.Max(0, end - start - 1) * gap);
    }

    /// <summary>
    /// Surfaces every silent Grid placement fallback of the renderer (overlap, clamp, collapse, capacity) as a
    /// health issue with a <c>$.elements.&lt;id&gt;</c> path. Placement is size-independent, so one pass suffices.
    /// </summary>
    internal static IReadOnlyList<CustomWidgetHealthIssue> AnalyzeGridPlacementAnomalies(
        CustomWidgetManifest manifest,
        string? cultureName)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        var issues = new List<CustomWidgetHealthIssue>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var visited = new HashSet<CustomWidgetNodeSpec>(ReferenceEqualityComparer.Instance);
        bool isZh = IsChineseCulture(cultureName);

        void Walk(CustomWidgetNodeSpec? node, int depth)
        {
            if (node is null || depth > MaxGridWalkDepth || issues.Count >= MaxGridPlacementIssues || !visited.Add(node))
            {
                return;
            }

            if (string.Equals(node.Type, "Grid", StringComparison.OrdinalIgnoreCase) && node.Children.Count > 0)
            {
                CustomWidgetGridPlacementPlan plan = CustomWidgetGridPlacementPlanner.PlanStatic(node);
                foreach (CustomWidgetGridPlacementAnomaly anomaly in plan.Anomalies)
                {
                    string gridPath = ResolveElementDiagnosticPath(node);
                    if (issues.Count >= MaxGridPlacementIssues ||
                        !seen.Add($"{anomaly.Code}|{gridPath}|{string.Join(',', anomaly.ChildIndices)}"))
                    {
                        continue;
                    }

                    issues.Add(BuildGridAnomalyIssue(node, plan, anomaly, gridPath, isZh));
                }
            }

            foreach (CustomWidgetNodeSpec child in node.Children)
            {
                Walk(child, depth + 1);
            }

            Walk(node.ItemTemplate, depth + 1);
            Walk(node.Pane, depth + 1);
            Walk(node.ActionButton, depth + 1);
        }

        Walk(manifest.View, 0);
        foreach (CustomWidgetNodeSpec popover in manifest.Popovers)
        {
            Walk(popover, 0);
        }

        return issues;
    }

    internal static string ResolveElementDiagnosticPath(CustomWidgetNodeSpec node) =>
        !string.IsNullOrWhiteSpace(node.Id)
            ? $"$.elements.{node.Id.Trim()}"
            : node.NodePath;

    private static string DescribeNode(CustomWidgetNodeSpec node) =>
        !string.IsNullOrWhiteSpace(node.Id) ? node.Id.Trim() : node.NodePath;

    private static string DescribeChildren(CustomWidgetNodeSpec grid, IReadOnlyList<int> indices)
    {
        var sb = new StringBuilder();
        int listed = 0;
        foreach (int idx in indices)
        {
            if (idx < 0 || idx >= grid.Children.Count)
            {
                continue;
            }

            if (listed == MaxListedGridChildren)
            {
                sb.Append(", …");
                break;
            }

            if (listed > 0)
            {
                sb.Append(", ");
            }

            sb.Append(DescribeNode(grid.Children[idx]));
            listed++;
        }

        return sb.ToString();
    }

    private static CustomWidgetHealthIssue BuildGridAnomalyIssue(
        CustomWidgetNodeSpec grid,
        CustomWidgetGridPlacementPlan plan,
        CustomWidgetGridPlacementAnomaly anomaly,
        string gridPath,
        bool isZh)
    {
        string gridName = DescribeNode(grid);
        string children = DescribeChildren(grid, anomaly.ChildIndices);
        int rowCount = plan.HasFixedRows ? plan.Rows.Count : 0;
        int colCount = plan.Columns.Count;
        string colsLabel = colCount > 0
            ? colCount.ToString(System.Globalization.CultureInfo.InvariantCulture)
            : (isZh ? "1（未声明 columns）" : "1 (no columns declared)");
        string rowsRaw = grid.Rows ?? string.Empty;
        string colsRaw = grid.Columns ?? string.Empty;

        (string message, string prompt) = anomaly.Kind switch
        {
            CustomWidgetGridPlacementAnomalyKind.CellCollision => isZh
                ? ($"网格 {gridName} 的子节点 {children} 被放进了同一个单元格（第 {anomaly.Row} 行，第 {anomaly.Column} 列），渲染时会互相重叠。",
                   $"请为 {gridName} 的每个子节点显式设置不冲突的 row/column（必要时配合 rowSpan/columnSpan），并让 rows/columns 声明足够的轨道；确实需要叠放时请改用 ZStack 或给子节点加互斥的 when 条件。")
                : ($"Grid {gridName}: children {children} land in the same cell (row {anomaly.Row}, column {anomaly.Column}) and render on top of each other.",
                   $"Give every child of {gridName} a distinct explicit row/column (with rowSpan/columnSpan where needed) and declare enough rows/columns tracks; use ZStack or mutually exclusive `when` guards if stacking is intentional."),
            CustomWidgetGridPlacementAnomalyKind.FixedRowsOverflow => isZh
                ? ($"网格 {gridName} 只声明了 {rowCount} 行（rows=\"{rowsRaw}\"），自动排布的子节点 {children} 放不下，被渲染器强行压到最后一行，与其他内容重叠。",
                   $"请为 {gridName} 增加 rows 轨道或删除多余子节点，并给每个子节点显式设置 row/column，确保所有子节点都有独立的单元格。")
                : ($"Grid {gridName} declares only {rowCount} row(s) (rows=\"{rowsRaw}\"); auto-placed children {children} do not fit and are clamped onto the last row, overlapping other content.",
                   $"Add rows tracks to {gridName} (or remove surplus children) and set an explicit row/column on every child so each one gets its own cell."),
            CustomWidgetGridPlacementAnomalyKind.OutOfRangeCollapsed => isZh
                ? ($"网格 {gridName} 的子节点 {children} 的 row/column 超出了声明的轨道（rows=\"{rowsRaw}\"，columns=\"{colsRaw}\"），渲染器会直接隐藏它们。",
                   $"请修正 {children} 的 row/column 使其落在 {gridName} 的轨道范围内（行号、列号从 0 开始），或为 {gridName} 补充对应的 rows/columns 轨道。")
                : ($"Grid {gridName}: children {children} use a row/column outside the declared tracks (rows=\"{rowsRaw}\", columns=\"{colsRaw}\") and are silently hidden by the renderer.",
                   $"Fix the 0-based row/column of {children} so they fall inside {gridName}'s tracks, or add the missing rows/columns tracks."),
            _ => isZh
                ? ($"网格 {gridName} 声明了 {rowCount} 行 × {colsLabel} 列，共 {anomaly.CellCapacity} 个单元格，但有 {anomaly.AutoPlacedCount} 个子节点（{children}）没有写 row/column，单元格不够用。",
                   $"请为 {gridName} 的子节点显式设置 row/column，并把 rows/columns 轨道数调整到能容纳全部子节点（例如头部/底栏整行 columnSpan，中间多栏各占一列）。")
                : ($"Grid {gridName} declares {rowCount} row(s) × {colsLabel} column(s) = {anomaly.CellCapacity} cell(s) but has {anomaly.AutoPlacedCount} auto-placed children ({children}) without row/column.",
                   $"Set an explicit row/column on the children of {gridName} and size its rows/columns tracks to hold all of them (e.g. full-width header/footer via columnSpan, one column per pane).")
        };

        return new CustomWidgetHealthIssue(anomaly.Code, message, prompt, IsWarning: true, Path: gridPath);
    }

    /// <summary>
    /// Re-runs the static vertical-overflow estimate at the explicitly declared minSize and at a wide size when the
    /// defaultSize estimate is clean, so "adaptive" widgets are verified beyond a single size. Emits at most one
    /// issue (never duplicating the defaultSize issue) and names the failing size.
    /// </summary>
    private static CustomWidgetHealthIssue? AnalyzeAdditionalSizeOverflow(
        string? rawManifestJson,
        CustomWidgetManifest manifest,
        string? cultureName)
    {
        foreach ((string label, CustomWidgetSizeSpec size) in ResolveAdditionalVerificationSizes(rawManifestJson, manifest))
        {
            EstimateManifestLayoutHeightAtSize(manifest, size, out int overflowPx, out string? overflowPath);
            if (overflowPx <= 24)
            {
                continue;
            }

            bool isZh = IsChineseCulture(cultureName);
            string node = overflowPath ?? manifest.View.NodePath;
            return new CustomWidgetHealthIssue(
                Code: "layout.vertical_overflow",
                Message: isZh
                    ? $"在 {label} 尺寸 {size.Width}×{size.Height} 下内容预估纵向溢出约 {overflowPx}px（最高贡献节点 {node}）。"
                    : $"At {label} size {size.Width}×{size.Height} the content is estimated to overflow vertically by ~{overflowPx}px (tallest contributor {node}).",
                SuggestedPrompt: isZh
                    ? $"请让布局在 {size.Width}×{size.Height} 下也能完整显示：使用 star(*) 行或 Scroll/List 吸收剩余空间、压缩间距或折叠次要内容，不要只调大 defaultSize/minSize。"
                    : $"Make the layout fit at {size.Width}×{size.Height} too: let star (*) rows or a Scroll/List absorb remaining space, tighten spacing or collapse secondary content instead of just enlarging defaultSize/minSize.",
                Path: node)
            {
                Overflow = new(label, size.Width, size.Height, overflowPx, false)
            };
        }

        return null;
    }

    internal static IReadOnlyList<(string Label, CustomWidgetSizeSpec Size)> ResolveAdditionalVerificationSizes(
        string? rawManifestJson,
        CustomWidgetManifest manifest)
    {
        var sizes = new List<(string Label, CustomWidgetSizeSpec Size)>(2);
        CustomWidgetSizeSpec defaultSize = manifest.DefaultSize;

        // Only verify minSize when the author declared it; the implicit 260×220 fallback is not a layout contract.
        bool hasExplicitMinSize = !string.IsNullOrEmpty(rawManifestJson) &&
                                  rawManifestJson.Contains("\"minSize\"", StringComparison.Ordinal);
        CustomWidgetSizeSpec min = manifest.MinSize;
        if (hasExplicitMinSize &&
            min.Width > 0 && min.Height > 0 &&
            (min.Width < defaultSize.Width || min.Height < defaultSize.Height))
        {
            int minVerifyWidth = Math.Min(min.Width, defaultSize.Width);
            // Match CustomWidgetNativeRenderer: only root Grids with a star (*) row render un-scrolled at minSize;
            // Stack/Tabs/ModuleStack/non-star-Grid roots are wrapped in a viewport ScrollViewer when shrunk vertically,
            // so their minSize contract constrains width reflow against defaultSize.Height rather than minSize.Height.
            int minVerifyHeight = IsRootClampedWithoutViewportScroll(manifest.View)
                ? Math.Min(min.Height, defaultSize.Height)
                : defaultSize.Height;
            if (minVerifyWidth < defaultSize.Width || minVerifyHeight < defaultSize.Height)
            {
                sizes.Add(("minSize", new CustomWidgetSizeSpec(minVerifyWidth, minVerifyHeight)));
            }
        }

        int wideWidth = Math.Min(MaxWideVerificationWidth, (int)Math.Round(defaultSize.Width * WideVerificationWidthFactor));
        if (wideWidth > defaultSize.Width)
        {
            sizes.Add(("wide", new CustomWidgetSizeSpec(wideWidth, defaultSize.Height)));
        }

        return sizes;
    }

    private static bool IsRootClampedWithoutViewportScroll(CustomWidgetNodeSpec root) =>
        string.Equals(root.Type, "Grid", StringComparison.OrdinalIgnoreCase) &&
        CustomWidgetGridPlacementPlanner.PlanStatic(root).HasStarRow;

    private static string FormatVerificationSizeSuffix(string? cultureName, string label, CustomWidgetSizeSpec size) =>
        IsChineseCulture(cultureName)
            ? $"（{label} {size.Width}×{size.Height}）"
            : $" ({label} {size.Width}×{size.Height})";

    private static bool IsChineseCulture(string? cultureName) =>
        !string.IsNullOrWhiteSpace(cultureName) &&
        cultureName.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
}
