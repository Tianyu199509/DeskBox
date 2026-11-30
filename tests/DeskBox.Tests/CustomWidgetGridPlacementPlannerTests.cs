using DeskBox.Controls.Studio;
using DeskBox.Controls.WidgetContents;
using DeskBox.Models;
using DeskBox.Services;

namespace DeskBox.Tests;

/// <summary>
/// Root cause A ("verifier and renderer disagree"): the Grid placement planner is the single source of truth for the
/// native renderer and the health analyzer, every silent renderer fallback is surfaced as a diagnostic, overflow is
/// verified at several sizes, and the Studio render-tree geometry probe detects overlapping / clipped text.
/// </summary>
public sealed class CustomWidgetGridPlacementPlannerTests
{
    // Mirrors the real failing AI workshop manifest (b2ee006c…): root Grid rows "Auto,*,Auto", no columns,
    // five children without row/column → renderer stacks them all into one cell.
    private const string ReproManifestJson = """
    {
      "schemaVersion": 1,
      "id": "custom.workbench-hub",
      "name": "Workbench Hub",
      "defaultSize": { "width": 1080, "height": 1000 },
      "minSize": { "width": 680, "height": 480 },
      "root": "main",
      "elements": {
        "main": {
          "type": "Grid",
          "rows": "Auto,*,Auto",
          "rowSpacing": 4,
          "columnSpacing": 8,
          "padding": "8",
          "children": ["header_bar", "col_tasks", "col_metrics", "col_world", "footer_bar"]
        },
        "header_bar": { "type": "Stack", "orientation": "horizontal", "children": ["header_title"] },
        "header_title": { "type": "Text", "style": "title", "text": "Workbench" },
        "col_tasks": { "type": "Card", "children": ["tasks_title"] },
        "tasks_title": { "type": "Text", "text": "Tasks" },
        "col_metrics": { "type": "Card", "children": ["metrics_title"] },
        "metrics_title": { "type": "Text", "text": "Metrics" },
        "col_world": { "type": "Card", "children": ["world_title"] },
        "world_title": { "type": "Text", "text": "World" },
        "footer_bar": { "type": "Stack", "children": ["footer_text"] },
        "footer_text": { "type": "Text", "style": "caption", "text": "Footer" }
      }
    }
    """;

    private static CustomWidgetNodeSpec Child(
        string id,
        int? row = null,
        int? column = null,
        int rowSpan = 1,
        int columnSpan = 1,
        string? when = null) => new()
    {
        Type = "Text",
        Id = id,
        NodePath = $"#{id}",
        Row = row ?? 0,
        Column = column ?? 0,
        HasExplicitRow = row.HasValue,
        HasExplicitColumn = column.HasValue,
        RowSpan = rowSpan,
        ColumnSpan = columnSpan,
        When = when
    };

    private static CustomWidgetNodeSpec GridOf(string? columns, string? rows, params CustomWidgetNodeSpec[] children) => new()
    {
        Type = "Grid",
        Id = "g",
        NodePath = "#g",
        Columns = columns,
        Rows = rows,
        Children = children
    };

    private static CustomWidgetGridPlacementAnomaly Single(
        CustomWidgetGridPlacementPlan plan,
        CustomWidgetGridPlacementAnomalyKind kind) =>
        Assert.Single(plan.Anomalies, a => a.Kind == kind);

    [Fact]
    public void Planner_ReproRowsAutoStarAuto_FiveUnplacedChildren_ReportsCollisionAndCapacity()
    {
        CustomWidgetParseResult parse = CustomWidgetManifestParser.Parse(ReproManifestJson);
        Assert.NotNull(parse.Manifest);
        CustomWidgetNodeSpec root = parse.Manifest!.View;

        CustomWidgetGridPlacementPlan plan = CustomWidgetGridPlacementPlanner.PlanStatic(root);

        // Renderer behavior (unchanged): no columns → every unplaced child is clamped into row 0.
        Assert.Equal(3, plan.Rows.Count);
        Assert.Empty(plan.Columns);
        Assert.All(plan.Placements, p => Assert.Equal(0, p.Row));

        CustomWidgetGridPlacementAnomaly collision = Single(plan, CustomWidgetGridPlacementAnomalyKind.CellCollision);
        Assert.Equal(CustomWidgetGridPlacementPlanner.CellCollisionCode, collision.Code);
        Assert.Equal([0, 1, 2, 3, 4], collision.ChildIndices);
        Assert.Equal((0, 0), (collision.Row, collision.Column));

        CustomWidgetGridPlacementAnomaly capacity = Single(plan, CustomWidgetGridPlacementAnomalyKind.CapacityExceeded);
        Assert.Equal(CustomWidgetGridPlacementPlanner.CapacityExceededCode, capacity.Code);
        Assert.Equal(3, capacity.CellCapacity);
        Assert.Equal(5, capacity.AutoPlacedCount);
    }

    [Fact]
    public void Planner_FixedRowsOverflow_ClampsOntoLastRow_AndReportsOverflowCapacityAndCollision()
    {
        CustomWidgetNodeSpec grid = GridOf("*,*", "Auto", Child("a"), Child("b"), Child("c"));
        CustomWidgetGridPlacementPlan plan = CustomWidgetGridPlacementPlanner.Plan(grid, grid.Columns, grid.Rows);

        Assert.Equal(new CustomWidgetGridCellPlacement(0, 0, 1, 1), plan.Placements[2]); // idx % colCount fallback
        Assert.Equal([2], Single(plan, CustomWidgetGridPlacementAnomalyKind.FixedRowsOverflow).ChildIndices);
        Assert.Equal(2, Single(plan, CustomWidgetGridPlacementAnomalyKind.CapacityExceeded).CellCapacity);
        Assert.Equal([0, 2], Single(plan, CustomWidgetGridPlacementAnomalyKind.CellCollision).ChildIndices);
    }

    [Fact]
    public void Planner_OutOfRangeExplicitPlacement_IsCollapsedAndReported()
    {
        CustomWidgetNodeSpec grid = GridOf("*,*", "Auto,Auto", Child("a", 0, 0), Child("ghost", 0, 3), Child("low", 5, 1));
        CustomWidgetGridPlacementPlan plan = CustomWidgetGridPlacementPlanner.Plan(grid, grid.Columns, grid.Rows);

        Assert.Equal([false, true, true], plan.OutOfRange);
        Assert.Equal([1, 2], Single(plan, CustomWidgetGridPlacementAnomalyKind.OutOfRangeCollapsed).ChildIndices);
        Assert.DoesNotContain(plan.Anomalies, a => a.Kind == CustomWidgetGridPlacementAnomalyKind.CellCollision);
    }

    [Fact]
    public void Planner_ExplicitSameCellCollision_IsReported_ButMutuallyExclusiveWhenSiblingsAreNot()
    {
        CustomWidgetNodeSpec clash = GridOf("*,*", null, Child("a", 0, 1), Child("b", 0, 1), Child("c", 0, 0));
        Assert.Equal(
            [0, 1],
            Single(CustomWidgetGridPlacementPlanner.Plan(clash, clash.Columns, clash.Rows), CustomWidgetGridPlacementAnomalyKind.CellCollision).ChildIndices);

        CustomWidgetNodeSpec exclusive = GridOf(
            "*,*",
            null,
            Child("loading", 0, 0, when: "${state.loading}"),
            Child("loaded", 0, 0, when: "${!state.loading}"),
            Child("side", 0, 1));
        Assert.Empty(CustomWidgetGridPlacementPlanner.Plan(exclusive, exclusive.Columns, exclusive.Rows).Anomalies);
    }

    [Fact]
    public void Planner_WellFormedHeaderColumnsFooterLayout_HasNoAnomalies()
    {
        CustomWidgetNodeSpec grid = GridOf(
            "*,*,*",
            "Auto,*,Auto",
            Child("header", 0, 0, columnSpan: 3),
            Child("left", 1, 0),
            Child("middle", 1, 1),
            Child("right", 1, 2),
            Child("footer", 2, 0, columnSpan: 3));
        CustomWidgetGridPlacementPlan plan = CustomWidgetGridPlacementPlanner.Plan(grid, grid.Columns, grid.Rows);
        Assert.Empty(plan.Anomalies);

        CustomWidgetNodeSpec autoFlow = GridOf("*,*", null, Child("a"), Child("b"), Child("c"), Child("d"));
        CustomWidgetGridPlacementPlan autoPlan = CustomWidgetGridPlacementPlanner.Plan(autoFlow, autoFlow.Columns, autoFlow.Rows);
        Assert.Empty(autoPlan.Anomalies);
        Assert.Equal(2, autoPlan.Rows.Count);
    }

    [Fact]
    public void Planner_DynamicTracks_SuppressStaticAnomalies()
    {
        CustomWidgetNodeSpec grid = GridOf("${$computed.cols}", "${$computed.rows}", Child("a"), Child("b"), Child("c"));
        Assert.Empty(CustomWidgetGridPlacementPlanner.PlanStatic(grid).Anomalies);
    }

    [Fact]
    public void Renderer_GridPlan_IsIdenticalToLegacyPlacementAlgorithm_AcrossRandomizedSpecs()
    {
        var random = new Random(20261126);
        string?[] trackOptions = [null, string.Empty, "*", "*,*", "Auto,*,Auto", "1fr 2fr auto", "120,*,2*", "Auto", "*,*,*,*", "${$computed.x}"];
        for (int iteration = 0; iteration < 600; iteration++)
        {
            int childCount = random.Next(0, 9);
            var children = new CustomWidgetNodeSpec[childCount];
            for (int i = 0; i < childCount; i++)
            {
                bool explicitRow = random.Next(3) == 0;
                bool explicitCol = random.Next(3) == 0;
                children[i] = Child(
                    $"c{i}",
                    explicitRow ? random.Next(0, 5) : null,
                    explicitCol ? random.Next(0, 5) : null,
                    rowSpan: random.Next(4) == 0 ? random.Next(1, 4) : 1,
                    columnSpan: random.Next(4) == 0 ? random.Next(1, 5) : 1);
            }

            string? cols = trackOptions[random.Next(trackOptions.Length)];
            string? rows = trackOptions[random.Next(trackOptions.Length)];
            CustomWidgetNodeSpec grid = GridOf(cols, rows, children);

            CustomWidgetGridPlacementPlan plan = CustomWidgetGridPlacementPlanner.Plan(grid, cols, rows);
            LegacyPlan legacy = LegacyGridPlacement.Compute(grid, cols, rows);
            string context = $"iteration {iteration}: cols='{cols}' rows='{rows}' children={childCount}";

            Assert.True(legacy.Columns.SequenceEqual(plan.Columns), context);
            Assert.True(legacy.Rows.SequenceEqual(plan.Rows), context);
            Assert.True(legacy.Placements.SequenceEqual(plan.Placements), context);
            Assert.True(legacy.OutOfRange.SequenceEqual(plan.OutOfRange), context);
            Assert.Equal(legacy.HasStarRow, plan.HasStarRow);

            var rendererPlan = CustomWidgetNativeRenderer.ComputeGridTrackAndPlacementPlanCore(grid, cols, rows);
            Assert.Equal(plan.Columns.Select(CustomWidgetNativeRenderer.ToGridLength), rendererPlan.Columns);
            Assert.Equal(plan.Rows.Select(CustomWidgetNativeRenderer.ToGridLength), rendererPlan.Rows);
            Assert.Equal(plan.Placements.Select(p => (p.Row, p.Column, p.RowSpan, p.ColumnSpan)), rendererPlan.Placements);
            Assert.Equal(plan.OutOfRange, rendererPlan.OutOfRange);
        }
    }

    [Fact]
    public void HealthAnalyzer_ReproManifest_ReportsGridCollisionWithElementPath()
    {
        CustomWidgetManifest manifest = CustomWidgetManifestParser.Parse(ReproManifestJson).Manifest!;

        CustomWidgetHealthReport report = CustomWidgetHealthAnalyzer.AnalyzeHealth(ReproManifestJson, manifest, storePayload: null, cultureName: "en-US");
        CustomWidgetHealthIssue collision = Assert.Single(report.Issues, i => i.Code == CustomWidgetGridPlacementPlanner.CellCollisionCode);
        Assert.Equal("$.elements.main", collision.Path);
        Assert.Contains("header_bar", collision.Message, StringComparison.Ordinal);
        Assert.Contains("footer_bar", collision.Message, StringComparison.Ordinal);
        Assert.False(string.IsNullOrWhiteSpace(collision.SuggestedPrompt));
        Assert.Contains(report.Issues, i => i.Code == CustomWidgetGridPlacementPlanner.CapacityExceededCode);

        CustomWidgetHealthReport zhReport = CustomWidgetHealthAnalyzer.AnalyzeHealth(ReproManifestJson, manifest, storePayload: null, cultureName: "zh-CN");
        CustomWidgetHealthIssue zhCollision = Assert.Single(zhReport.Issues, i => i.Code == CustomWidgetGridPlacementPlanner.CellCollisionCode);
        Assert.Contains("重叠", zhCollision.Message, StringComparison.Ordinal);
        Assert.Contains("row/column", zhCollision.SuggestedPrompt!, StringComparison.Ordinal);
    }

    [Fact]
    public void Compiler_ReproManifest_EmitsActionableSoftGridDiagnostics_WithoutHardErrors()
    {
        CustomWidgetCompilerResult result = CustomWidgetCompilerPipeline.Compile(
            ReproManifestJson,
            runOnInitDryRun: false,
            cultureName: "en-US");

        Assert.False(result.HasHardErrors, string.Join(" | ", result.HardDiagnostics.Select(d => $"{d.Code}:{d.Message}")));
        CustomWidgetCompilerDiagnostic collision = Assert.Single(
            result.ActionableSoftDiagnostics,
            d => d.Code == CustomWidgetGridPlacementPlanner.CellCollisionCode);
        Assert.Equal("$.elements.main", collision.Path);
        Assert.False(collision.IsBlocking);
        Assert.False(string.IsNullOrWhiteSpace(collision.SuggestedPrompt));
        Assert.Contains(result.ActionableSoftDiagnostics, d => d.Code == CustomWidgetGridPlacementPlanner.CapacityExceededCode);

        const string overflowAndCollapsedJson = """
        {
          "schemaVersion": 1,
          "id": "custom.grid-anomalies-all",
          "name": "Grid Anomalies",
          "defaultSize": { "width": 400, "height": 300 },
          "root": "root_grid",
          "elements": {
            "root_grid": {
              "type": "Grid",
              "columns": "*,*",
              "rows": "Auto",
              "children": ["c0", "c1", "c2", "c_oob"]
            },
            "c0": { "type": "Text", "text": "Zero" },
            "c1": { "type": "Text", "text": "One" },
            "c2": { "type": "Text", "text": "Two" },
            "c_oob": { "type": "Text", "text": "OOB", "row": 0, "column": 5 }
          }
        }
        """;

        foreach (string culture in new[] { "en-US", "zh-CN" })
        {
            CustomWidgetCompilerResult allCodes = CustomWidgetCompilerPipeline.Compile(
                overflowAndCollapsedJson,
                runOnInitDryRun: false,
                cultureName: culture);
            Assert.False(allCodes.HasHardErrors);
            foreach (string expectedCode in CustomWidgetGridPlacementPlanner.AnomalyCodes)
            {
                CustomWidgetCompilerDiagnostic diag = Assert.Single(allCodes.ActionableSoftDiagnostics, d => d.Code == expectedCode);
                Assert.Equal("$.elements.root_grid", diag.Path);
                Assert.Contains("root_grid", diag.Message, StringComparison.Ordinal);
                Assert.False(string.IsNullOrWhiteSpace(diag.SuggestedPrompt));
                Assert.False(diag.IsBlocking);
            }
        }
    }

    [Fact]
    public void HealthAnalyzer_FixedRowsGridHeightEstimate_FollowsRendererPlacement()
    {
        // 1 declared row x 2 columns with 4 tall auto-placed children: the renderer clamps the overflow onto the
        // last row (overlap) instead of growing implicit rows, so the estimate must not count 2 stacked rows.
        const string json = """
        {
          "schemaVersion": 1,
          "id": "custom.fixed-rows-estimate",
          "name": "Fixed rows",
          "defaultSize": { "width": 400, "height": 300 },
          "root": "main",
          "elements": {
            "main": { "type": "Grid", "columns": "*,*", "rows": "Auto", "children": ["a", "b", "c", "d"] },
            "a": { "type": "Stack", "height": 200 },
            "b": { "type": "Stack", "height": 200 },
            "c": { "type": "Stack", "height": 200 },
            "d": { "type": "Stack", "height": 200 }
          }
        }
        """;
        CustomWidgetManifest manifest = CustomWidgetManifestParser.Parse(json).Manifest!;
        double estimated = CustomWidgetHealthAnalyzer.EstimateManifestLayoutHeight(manifest, out int overflowPx, out _);
        Assert.InRange(estimated, 199, 260);
        Assert.Equal(0, overflowPx);

        CustomWidgetHealthReport report = CustomWidgetHealthAnalyzer.AnalyzeHealth(json, manifest, storePayload: null, cultureName: "en-US");
        Assert.Contains(report.Issues, i => i.Code == CustomWidgetGridPlacementPlanner.FixedRowsOverflowCode && i.Path == "$.elements.main");
        Assert.Contains(report.Issues, i => i.Code == CustomWidgetGridPlacementPlanner.CellCollisionCode);
    }

    [Fact]
    public void HealthAnalyzer_MultiSize_ReportsMinSizeAndWideOverflowOnce_WithSizeInMessage()
    {
        static string BuildStarGrid(int defaultHeight, int minHeight) => $$"""
        {
          "schemaVersion": 1,
          "id": "custom.multi-size",
          "name": "Multi size",
          "defaultSize": { "width": 400, "height": {{defaultHeight}} },
          "minSize": { "width": 300, "height": {{minHeight}} },
          "root": "main",
          "elements": {
            "main": { "type": "Grid", "rows": "Auto,*,Auto", "children": ["a", "b", "c"] },
            "a": { "type": "Stack", "row": 0, "height": 120 },
            "b": { "type": "Stack", "row": 1, "height": 120 },
            "c": { "type": "Stack", "row": 2, "height": 120 }
          }
        }
        """;

        // Star-row root Grid renders without a viewport ScrollViewer: fits at defaultSize (500) but clips at minSize (260).
        string fitsDefault = BuildStarGrid(500, 260);
        CustomWidgetManifest manifest = CustomWidgetManifestParser.Parse(fitsDefault).Manifest!;
        CustomWidgetHealthReport report = CustomWidgetHealthAnalyzer.AnalyzeHealth(fitsDefault, manifest, storePayload: null, cultureName: "en-US");
        CustomWidgetHealthIssue overflow = Assert.Single(report.Issues, i => i.Code == "layout.vertical_overflow");
        Assert.Contains("minSize", overflow.Message, StringComparison.Ordinal);
        Assert.Contains("300×260", overflow.Message, StringComparison.Ordinal);
        Assert.Equal(0, report.VerticalOverflowPx); // metric stays defaultSize-based

        // Overflowing at defaultSize too: still exactly one issue, naming the defaultSize.
        string overflowsDefault = BuildStarGrid(300, 260);
        CustomWidgetManifest small = CustomWidgetManifestParser.Parse(overflowsDefault).Manifest!;
        CustomWidgetHealthReport smallReport = CustomWidgetHealthAnalyzer.AnalyzeHealth(overflowsDefault, small, storePayload: null, cultureName: "en-US");
        CustomWidgetHealthIssue defaultOverflow = Assert.Single(smallReport.Issues, i => i.Code == "layout.vertical_overflow");
        Assert.Contains("defaultSize 400×300", defaultOverflow.Message, StringComparison.Ordinal);

        // Without an explicit minSize the implicit 260×220 fallback is not verified.
        string noMin = fitsDefault.Replace("\"minSize\": { \"width\": 300, \"height\": 260 },", string.Empty, StringComparison.Ordinal);
        CustomWidgetManifest noMinManifest = CustomWidgetManifestParser.Parse(noMin).Manifest!;
        Assert.DoesNotContain(
            CustomWidgetHealthAnalyzer.AnalyzeHealth(noMin, noMinManifest, storePayload: null).Issues,
            i => i.Code == "layout.vertical_overflow");

        IReadOnlyList<(string Label, CustomWidgetSizeSpec Size)> sizes =
            CustomWidgetHealthAnalyzer.ResolveAdditionalVerificationSizes(fitsDefault, manifest);
        Assert.Equal(["minSize", "wide"], sizes.Select(s => s.Label));
        Assert.Equal(new CustomWidgetSizeSpec(300, 260), sizes[0].Size);
        Assert.Equal(new CustomWidgetSizeSpec(600, 500), sizes[1].Size);

        // Wide verification caps width at 1600px, and detects aspectRatio growth overflowing defaultSize.Height.
        string wideCapJson = fitsDefault.Replace("\"width\": 400", "\"width\": 1200", StringComparison.Ordinal);
        CustomWidgetManifest wideCapManifest = CustomWidgetManifestParser.Parse(wideCapJson).Manifest!;
        IReadOnlyList<(string Label, CustomWidgetSizeSpec Size)> cappedSizes =
            CustomWidgetHealthAnalyzer.ResolveAdditionalVerificationSizes(wideCapJson, wideCapManifest);
        Assert.Equal(new CustomWidgetSizeSpec(1600, 500), Assert.Single(cappedSizes, s => s.Label == "wide").Size);

        const string wideAspectOverflowJson = """
        {
          "schemaVersion": 1,
          "id": "custom.wide-aspect",
          "name": "Wide Aspect",
          "defaultSize": { "width": 400, "height": 340 },
          "root": "main",
          "elements": {
            "main": { "type": "Stack", "children": ["hero_media"] },
            "hero_media": { "type": "Image", "src": "https://example.com/banner.png", "aspectRatio": 1.4 }
          }
        }
        """;
        CustomWidgetManifest wideAspectManifest = CustomWidgetManifestParser.Parse(wideAspectOverflowJson).Manifest!;
        CustomWidgetHealthReport wideReport = CustomWidgetHealthAnalyzer.AnalyzeHealth(
            wideAspectOverflowJson,
            wideAspectManifest,
            storePayload: null,
            cultureName: "en-US");
        CustomWidgetHealthIssue wideOverflow = Assert.Single(wideReport.Issues, i => i.Code == "layout.vertical_overflow");
        Assert.Contains("wide", wideOverflow.Message, StringComparison.Ordinal);
        Assert.Contains("600×340", wideOverflow.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void BuiltInTemplates_HaveNoGridPlacementOrMultiSizeLayoutAnomalies()
    {
        foreach (string templateId in CustomWidgetTemplates.BuiltInTemplateIds)
        {
            CustomWidgetTemplateBundle bundle = CustomWidgetTemplates.GetTemplateBundle(templateId);
            CustomWidgetManifest manifest = CustomWidgetManifestParser.Parse(bundle.ManifestJson).Manifest!.WithLocales(bundle.Locales);
            IReadOnlyList<CustomWidgetHealthIssue> anomalies = CustomWidgetHealthAnalyzer.AnalyzeGridPlacementAnomalies(manifest, "en-US");
            Assert.True(anomalies.Count == 0, $"{templateId}: {string.Join(" | ", anomalies.Select(a => a.Message))}");

            CustomWidgetHealthReport health = CustomWidgetHealthAnalyzer.AnalyzeHealth(
                bundle.ManifestJson,
                manifest,
                storePayload: null,
                cultureName: "en-US",
                logicJs: bundle.LogicJs);
            Assert.DoesNotContain(health.Issues, i => i.Code.StartsWith("layout.", StringComparison.Ordinal));
        }
    }

    [Fact]
    public void GeometryProbe_DetectsOverlappingSiblingText_IgnoresAncestorsAndSeparatedText()
    {
        StudioProbeTextBox title = new(10, 10, 120, 20, "Workbench", "header_title", 1, 2, true, true);
        StudioProbeTextBox overlapping = new(20, 14, 100, 20, "Tasks", "tasks_title", 3, 4, true, true);
        StudioProbeTextBox separate = new(10, 60, 120, 20, "Footer", "footer_text", 5, 6, true, true);
        StudioProbeTextBox nested = new(12, 12, 50, 10, "Inline", null, 1, 2, true, true); // same subtree as title

        IReadOnlyList<CustomWidgetHealthIssue> issues = StudioPreviewGeometryProbe.AnalyzeTextGeometry(
            [title, overlapping, separate],
            rootWidth: 400,
            rootHeight: 300,
            cultureName: "en-US");
        CustomWidgetHealthIssue overlap = Assert.Single(issues);
        Assert.Equal(StudioPreviewGeometryProbe.RenderOverlapCode, overlap.Code);
        Assert.Equal("$.elements.header_title", overlap.Path);
        Assert.Contains("#tasks_title", overlap.Message, StringComparison.Ordinal);
        Assert.Contains("400×300", overlap.Message, StringComparison.Ordinal);

        StudioProbeTextBox parent = title with { TreeEnter = 0, TreeExit = 10 };
        Assert.Empty(StudioPreviewGeometryProbe.AnalyzeTextGeometry([parent, nested], 400, 300, "en-US"));

        // Tiny corner touches are below the meaningful-area threshold.
        StudioProbeTextBox corner = new(128, 28, 60, 20, "Edge", null, 7, 8, true, true);
        Assert.Empty(StudioPreviewGeometryProbe.AnalyzeTextGeometry([title, corner], 400, 300, "en-US"));
    }

    [Fact]
    public void GeometryProbe_DetectsClippedText_ButNotOnScrollableAxes()
    {
        StudioProbeTextBox clippedRight = new(300, 10, 160, 20, "A long headline that runs off", "headline", 1, 2, true, true);
        StudioProbeTextBox inVerticalScroll = new(10, 280, 100, 60, "Scrolled list row", "row", 3, 4, true, CanClipVertically: false);

        IReadOnlyList<CustomWidgetHealthIssue> issues = StudioPreviewGeometryProbe.AnalyzeTextGeometry(
            [clippedRight, inVerticalScroll],
            rootWidth: 400,
            rootHeight: 300,
            cultureName: "zh-CN");
        CustomWidgetHealthIssue clipped = Assert.Single(issues);
        Assert.Equal(StudioPreviewGeometryProbe.RenderClippedCode, clipped.Code);
        Assert.Equal("$.elements.headline", clipped.Path);
        Assert.Contains("右侧", clipped.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void GeometryProbe_MergeIntoReport_ReplacesStaleRuntimeFindings()
    {
        var staticIssue = new CustomWidgetHealthIssue("layout.vertical_overflow", "static", null);
        var staleRuntime = new CustomWidgetHealthIssue(StudioPreviewGeometryProbe.RenderOverlapCode, "old", null);
        var report = new CustomWidgetHealthReport(400, 300, 0, 0, 0, 0, [staticIssue, staleRuntime], string.Empty);
        var fresh = new CustomWidgetHealthIssue(StudioPreviewGeometryProbe.RenderClippedCode, "new", null);

        CustomWidgetHealthReport merged = StudioPreviewGeometryProbe.MergeIntoReport(report, [fresh])!;
        Assert.Equal(["static", "new"], merged.Issues.Select(i => i.Message));

        CustomWidgetHealthReport cleared = StudioPreviewGeometryProbe.MergeIntoReport(report, [])!;
        Assert.Equal(["static"], cleared.Issues.Select(i => i.Message));
        Assert.Null(StudioPreviewGeometryProbe.MergeIntoReport(null, [fresh]));
    }

    private sealed record LegacyPlan(
        List<CustomWidgetGridTrack> Columns,
        List<CustomWidgetGridTrack> Rows,
        List<CustomWidgetGridCellPlacement> Placements,
        List<bool> OutOfRange,
        bool HasStarRow);

    /// <summary>
    /// Verbatim port of the pre-planner <c>CustomWidgetNativeRenderer.ComputeGridTrackAndPlacementPlanCore</c>
    /// (commit 3300a647), with WinUI <c>GridLength</c> swapped for <see cref="CustomWidgetGridTrack"/>.
    /// </summary>
    private static class LegacyGridPlacement
    {
        public static LegacyPlan Compute(CustomWidgetNodeSpec spec, string? resolvedCols, string? resolvedRows)
        {
            string normalizedCols = CustomWidgetGridTrackNormalizer.NormalizeRuntimeTrackString(resolvedCols);
            string normalizedRows = CustomWidgetGridTrackNormalizer.NormalizeRuntimeTrackString(resolvedRows);

            var cols = new List<CustomWidgetGridTrack>();
            if (!string.IsNullOrWhiteSpace(normalizedCols) && !normalizedCols.Contains("${", StringComparison.Ordinal))
            {
                foreach (string colToken in normalizedCols.Split([',', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    cols.Add(CustomWidgetGridTrack.Parse(colToken));
                }
            }

            var rows = new List<CustomWidgetGridTrack>();
            bool hasStarRow = false;
            if (!string.IsNullOrWhiteSpace(normalizedRows) && !normalizedRows.Contains("${", StringComparison.Ordinal))
            {
                foreach (string rowToken in normalizedRows.Split([',', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    CustomWidgetGridTrack rowLen = CustomWidgetGridTrack.Parse(rowToken);
                    if (rowLen.IsStar)
                    {
                        hasStarRow = true;
                    }
                    rows.Add(rowLen);
                }
            }

            int colCount = cols.Count;
            int rowCount = rows.Count;
            bool hasFixedRows = !string.IsNullOrWhiteSpace(normalizedRows);

            var placements = new List<CustomWidgetGridCellPlacement>(spec.Children.Count);
            var outOfRange = new List<bool>(spec.Children.Count);

            if (colCount <= 0)
            {
                int maxRowExtent = rowCount;
                for (int idx = 0; idx < spec.Children.Count; idx++)
                {
                    CustomWidgetNodeSpec child = spec.Children[idx];
                    bool isChildOutOfRange = hasFixedRows && rowCount > 0 && child.Row >= rowCount;
                    int effectiveCol = Math.Max(0, child.Column);
                    int effectiveRow = hasFixedRows && rowCount > 0 ? Math.Clamp(child.Row, 0, rowCount - 1) : Math.Max(0, child.Row);
                    int effectiveColSpan = Math.Max(1, child.ColumnSpan);
                    int rawRowSpan = Math.Max(1, child.RowSpan);
                    int effectiveRowSpan = hasFixedRows && rowCount > 0 ? Math.Clamp(rawRowSpan, 1, Math.Max(1, rowCount - effectiveRow)) : rawRowSpan;
                    placements.Add(new(effectiveRow, effectiveCol, effectiveRowSpan, effectiveColSpan));
                    outOfRange.Add(isChildOutOfRange);
                    maxRowExtent = Math.Max(maxRowExtent, effectiveRow + effectiveRowSpan);
                }

                if (!hasFixedRows && spec.Children.Count > 0)
                {
                    while (rows.Count < maxRowExtent)
                    {
                        rows.Add(CustomWidgetGridTrack.Auto);
                    }
                }

                return new LegacyPlan(cols, rows, placements, outOfRange, hasStarRow);
            }

            var placedArray = new CustomWidgetGridCellPlacement[spec.Children.Count];
            var outOfRangeArray = new bool[spec.Children.Count];
            var occupied = new List<bool[]>();

            void EnsureOccupiedRows(int requiredRows)
            {
                while (occupied.Count < requiredRows)
                {
                    occupied.Add(new bool[colCount]);
                }
            }

            void MarkOccupied(int startRow, int startCol, int rowSpan, int colSpan)
            {
                EnsureOccupiedRows(startRow + rowSpan);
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

            static bool IsExplicitlyPlaced(CustomWidgetNodeSpec child) =>
                child.HasExplicitRow || child.HasExplicitColumn || child.Row > 0 || child.Column > 0;

            int maxExtent = rowCount;
            for (int idx = 0; idx < spec.Children.Count; idx++)
            {
                CustomWidgetNodeSpec child = spec.Children[idx];
                if (!IsExplicitlyPlaced(child))
                {
                    continue;
                }

                bool isChildOutOfRange = child.Column >= colCount || (hasFixedRows && rowCount > 0 && child.Row >= rowCount);
                int effectiveCol = Math.Clamp(child.Column, 0, colCount - 1);
                int effectiveRow = hasFixedRows && rowCount > 0 ? Math.Clamp(child.Row, 0, rowCount - 1) : Math.Max(0, child.Row);
                int rawColSpan = Math.Max(1, child.ColumnSpan);
                int effectiveColSpan = Math.Clamp(rawColSpan, 1, Math.Max(1, colCount - effectiveCol));
                int rawRowSpan = Math.Max(1, child.RowSpan);
                int effectiveRowSpan = hasFixedRows && rowCount > 0 ? Math.Clamp(rawRowSpan, 1, Math.Max(1, rowCount - effectiveRow)) : rawRowSpan;

                placedArray[idx] = new(effectiveRow, effectiveCol, effectiveRowSpan, effectiveColSpan);
                outOfRangeArray[idx] = isChildOutOfRange;
                MarkOccupied(effectiveRow, effectiveCol, effectiveRowSpan, effectiveColSpan);
                maxExtent = Math.Max(maxExtent, effectiveRow + effectiveRowSpan);
            }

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
                int maxSearchRow = hasFixedRows && rowCount > 0 ? rowCount - 1 : int.MaxValue;

                while (cursorRow <= maxSearchRow)
                {
                    if (cursorCol + desiredColSpan > colCount)
                    {
                        cursorRow++;
                        cursorCol = 0;
                        continue;
                    }

                    int effectiveSearchRowSpan = hasFixedRows && rowCount > 0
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
                    placedRow = hasFixedRows && rowCount > 0 ? rowCount - 1 : 0;
                    placedCol = idx % colCount;
                    desiredColSpan = Math.Clamp(desiredColSpan, 1, Math.Max(1, colCount - placedCol));
                }

                int finalRowSpan = hasFixedRows && rowCount > 0
                    ? Math.Clamp(desiredRowSpan, 1, Math.Max(1, rowCount - placedRow))
                    : desiredRowSpan;

                placedArray[idx] = new(placedRow, placedCol, finalRowSpan, desiredColSpan);
                outOfRangeArray[idx] = false;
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

            if (!hasFixedRows && spec.Children.Count > 0)
            {
                while (rows.Count < maxExtent)
                {
                    rows.Add(CustomWidgetGridTrack.Auto);
                }
            }

            placements.AddRange(placedArray);
            outOfRange.AddRange(outOfRangeArray);
            return new LegacyPlan(cols, rows, placements, outOfRange, hasStarRow);
        }
    }
}
