using DeskBox.Controls.Studio;
using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Services;

namespace DeskBox.Tests;

/// <summary>
/// Pins the Studio UX fixes: "repair all" planning (P0-4), the commit-gate blocking classification,
/// and the API reference click → detail resolution.
/// </summary>
public sealed class StudioHealthRepairAndPickerUxTests
{
    private static CustomWidgetManifest Ranking(string limit, int legacy = 0) =>
        CustomWidgetManifestParser.Parse("""
            {"schemaVersion":1,"name":"Ranking","id":"custom.rows","root":"rank","settings":[{"key":"processCount","type":"number","default":3}],
             "elements":{"rank":{"type":"BarList","collection":"rows","maxLines":LEGACY,"maxItems":LIMIT}}}
            """.Replace("LEGACY", legacy.ToString(System.Globalization.CultureInfo.InvariantCulture)).Replace("LIMIT", limit)).Manifest!;

    [Theory]
    [InlineData("1", 8, 1)]
    [InlineData("0", 5, 5)]
    [InlineData("100", 1, 30)]
    [InlineData("null", 0, 8)]
    public void BarList_LiteralOverridesLegacyWithBoundedFallback(string limit, int legacy, int expected)
    {
        Assert.Equal(expected, CustomWidgetBarList.ResolveLimit(Ranking(limit, legacy).View, null));
    }

    [Fact]
    public void BarList_SettingTracksChangesAndFixedReplacementIsARegression()
    {
        var bound = Ranking("\"${$settings.processCount}\"");
        var settings = new Dictionary<string, string> { ["processCount"] = "3" };
        var ctx = new CustomWidgetEvaluationContext { Settings = settings };
        Assert.Equal(3, CustomWidgetBarList.ResolveLimit(bound.View, ctx));
        settings["processCount"] = "5";
        Assert.Equal(5, CustomWidgetBarList.ResolveLimit(bound.View, ctx));
        Assert.Equal("rank", StudioHealthRepairPlanner.FindLostBarListBinding(bound, Ranking("3")));
        Assert.Null(StudioHealthRepairPlanner.FindLostBarListBinding(bound, bound));
    }

    [Theory]
    [InlineData(1, 290, 40, nameof(StudioRepairLoopDecision.Continue))]
    [InlineData(1, 290, 286, nameof(StudioRepairLoopDecision.NoProgress))]
    [InlineData(3, 290, 40, nameof(StudioRepairLoopDecision.RoundLimitReached))]
    [InlineData(1, 40, 290, nameof(StudioRepairLoopDecision.Regressed))]
    public void RepairComparesMagnitudeOnTheSameSurface(int round, int before, int after, string expected)
    {
        StudioRepairIssueItem Problem(int px) => new("layout.vertical_overflow", "overflow", null, true, true, null)
            { Path = "main", Overflow = new("defaultSize", 280, 400, px, true) };
        Assert.Equal(expected, StudioHealthRepairPlanner.CompareRound(round, [Problem(before)], [Problem(after)]).ToString());
        Assert.Equal(StudioRepairLoopDecision.Unverified, StudioHealthRepairPlanner.CompareRound(round, [Problem(before)], [], comparable: false));
        Assert.Equal(StudioRepairLoopDecision.Unverified, StudioHealthRepairPlanner.CompareRound(round, [Problem(before)], [], hasLiveMeasure: false));
        Assert.Equal(StudioRepairLoopDecision.Regressed, StudioHealthRepairPlanner.CompareRound(round, [Problem(before)], [], lostBinding: true));
        Assert.Equal(StudioRepairLoopDecision.NoProgress, StudioHealthRepairPlanner.CompareRound(round, [Problem(before)], [Problem(after) with { Path = "another-pane" }]));
    }

    [Fact]
    public void HealthReview_CarriesMeasuredOverflowAndProtectsAgainstNewBlockingIssues()
    {
        var manifest = Ranking("3");
        int body = manifest.DefaultSize.Height - 36;
        var health = CustomWidgetHealthAnalyzer.AnalyzeHealth("{}", manifest, null, measuredHeight: body + 290);
        var issues = StudioHealthRepairPlanner.CollectIssues(health, [], false);
        var overflow = Assert.Single(issues.Where(i => i.Code == "layout.vertical_overflow"));
        Assert.Equal(290, overflow.Overflow!.Pixels);
        Assert.True(overflow.Overflow.Measured);
        var collision = new StudioRepairIssueItem("layout.grid_cell_collision", "collision", null, true, true, "other");
        Assert.Equal(StudioRepairLoopDecision.Regressed, StudioHealthRepairPlanner.CompareRound(1, [overflow], [collision]));
        Assert.Equal(StudioRepairLoopDecision.Resolved, StudioHealthRepairPlanner.CompareRound(1, [overflow], []));
    }

    private static CustomWidgetHealthReport Report(params CustomWidgetHealthIssue[] issues) =>
        new(344, 396, 0, 0, 0, 0, issues, string.Empty);

    [Fact]
    public void CollectIssues_IncludesLayoutIssuesAndExcludesI18nAndStaleDiagnostics()
    {
        CustomWidgetHealthReport report = Report(
            new CustomWidgetHealthIssue("layout.vertical_overflow", "Content overflows by 206px", "Fit into one screen"),
            new CustomWidgetHealthIssue("i18n.incomplete", "Missing locales", "Translate"),
            new CustomWidgetHealthIssue("theme.hardcoded_hex", "Hard-coded colors", null));
        var diagnostics = new List<CustomWidgetValidationDiagnostic>
        {
            new("$.elements.col_world", "Element 'col_world' is not reachable", IsError: false, Code: "ElementGraphOrphanElement")
        };

        List<StudioRepairIssueItem> withDiagnostics = StudioHealthRepairPlanner.CollectIssues(report, diagnostics, diagnosticsBelongToCurrentRevision: true);
        Assert.Equal(3, withDiagnostics.Count);
        Assert.Contains(withDiagnostics, i => i.Code == "layout.vertical_overflow" && i.IsBlocking);
        Assert.Contains(withDiagnostics, i => i.Code == "theme.hardcoded_hex" && !i.IsBlocking);
        Assert.Contains(withDiagnostics, i => i.Code == "ElementGraphOrphanElement" && i.IsBlocking && i.ElementId == "col_world");
        Assert.DoesNotContain(withDiagnostics, i => i.Code == "i18n.incomplete");

        List<StudioRepairIssueItem> staleDiagnostics = StudioHealthRepairPlanner.CollectIssues(report, diagnostics, diagnosticsBelongToCurrentRevision: false);
        Assert.Equal(2, staleDiagnostics.Count);
    }

    [Theory]
    [InlineData("layout.grid_cell_collision", true)]
    [InlineData("layout.grid_fixed_rows_overflow", true)]
    [InlineData("layout.grid_capacity_exceeded", true)]
    [InlineData("layout.render_overlap", true)]
    [InlineData("layout.vertical_overflow", true)]
    [InlineData("layout.severe_vertical_overflow", true)]
    [InlineData("ElementGraphOrphanElement", true)]
    [InlineData("layout.some_future_unreachable_check", true)]
    [InlineData("layout.popover_overflow", false)]
    [InlineData("theme.hardcoded_hex", false)]
    [InlineData("", false)]
    public void IsBlockingCode_MatchesCommitGateCodes(string code, bool expected)
    {
        Assert.Equal(expected, StudioHealthRepairPlanner.IsBlockingCode(code));
    }

    [Fact]
    public void GroupIssues_PutsBlockingAndLargerGroupsFirst()
    {
        var items = new List<StudioRepairIssueItem>
        {
            new("theme.hardcoded_hex", "a", null, true, false, null),
            new("theme.hardcoded_hex", "b", null, true, false, null),
            new("theme.hardcoded_hex", "c", null, true, false, null),
            new("ElementGraphOrphanElement", "x", null, true, true, "x"),
            new("interaction.dead_button", "d", null, true, false, null)
        };

        IReadOnlyList<StudioRepairIssueGroup> groups = StudioHealthRepairPlanner.GroupIssues(items);

        Assert.Equal(["ElementGraphOrphanElement", "theme.hardcoded_hex", "interaction.dead_button"], groups.Select(g => g.Code));
        Assert.Equal(3, groups[1].Items.Count);
    }

    [Theory]
    [InlineData(1, 5, 0, nameof(StudioRepairLoopDecision.Resolved))]
    [InlineData(1, 5, 3, nameof(StudioRepairLoopDecision.Continue))]
    [InlineData(2, 3, 1, nameof(StudioRepairLoopDecision.Continue))]
    [InlineData(3, 3, 1, nameof(StudioRepairLoopDecision.RoundLimitReached))]
    [InlineData(1, 5, 5, nameof(StudioRepairLoopDecision.NoProgress))]
    [InlineData(1, 5, 81, nameof(StudioRepairLoopDecision.Regressed))]
    public void DecideAfterRound_ContinuesOnlyWhileStrictlyDecreasing(int round, int before, int after, string expected)
    {
        Assert.Equal(expected, StudioHealthRepairPlanner.DecideAfterRound(round, StudioHealthRepairPlanner.MaxRepairRounds, before, after).ToString());
    }

    [Theory]
    [InlineData("$.elements.header_bar", "header_bar")]
    [InlineData("$.elements.header_bar.children[2]", "header_bar")]
    [InlineData("$.elements.grid[0]", "grid")]
    [InlineData("$.root", null)]
    [InlineData(null, null)]
    public void TryExtractElementId_ParsesElementPaths(string? path, string? expected)
    {
        Assert.Equal(expected, StudioHealthRepairPlanner.TryExtractElementId(path));
    }

    [Fact]
    public void AggregatedDiagnostics_CoverEveryCodeWithoutTruncationAndStayBounded()
    {
        var diagnostics = new List<CustomWidgetValidationDiagnostic>();
        for (int i = 0; i < 81; i++)
        {
            diagnostics.Add(new($"$.elements.node_{i:D2}", $"Element 'node_{i:D2}' is declared in 'elements' but is not reachable from 'root'.", IsError: false, Code: "ElementGraphOrphanElement"));
        }

        for (int i = 0; i < 15; i++)
        {
            diagnostics.Add(new($"$.view.children[{i}]", $"Distinct warning {i}", IsError: false, Code: $"Warning{i:D2}"));
        }

        string section = StudioHealthRepairPlanner.BuildAggregatedDiagnosticsSection(diagnostics, maxChars: 4000);

        // Old prompt used Take(12): codes beyond the 12th diagnostic were silently dropped.
        Assert.Contains("[ElementGraphOrphanElement, blocking] x81", section, StringComparison.Ordinal);
        for (int i = 0; i < 15; i++)
        {
            Assert.Contains($"[Warning{i:D2}]", section, StringComparison.Ordinal);
        }

        Assert.Contains("node_00", section, StringComparison.Ordinal);
        Assert.Contains("more)", section, StringComparison.Ordinal);
        Assert.True(section.Length < 9000, $"Section should stay bounded, got {section.Length} chars.");
        // Grouping collapses 81 near-identical messages into one line instead of 81.
        Assert.Equal(16, section.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
    }

    [Fact]
    public void AppendHealthIssueLines_EmitsLayoutIssuesAndSkipsI18n()
    {
        var sb = new System.Text.StringBuilder();
        var emitted = new HashSet<string>(StringComparer.Ordinal);
        StudioHealthRepairPlanner.AppendHealthIssueLines(
            sb,
            [
                new CustomWidgetHealthIssue("layout.grid_cell_collision", "Overlap", "Give each child its own row"),
                new CustomWidgetHealthIssue("i18n.incomplete", "Missing", "Translate"),
                new CustomWidgetHealthIssue("theme.hardcoded_hex", "Hex colors", null)
            ],
            emitted);

        string text = sb.ToString();
        Assert.Contains("[layout.grid_cell_collision, blocking] Give each child its own row", text, StringComparison.Ordinal);
        Assert.Contains("[theme.hardcoded_hex] Hex colors", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Translate", text, StringComparison.Ordinal);
    }

    [Fact]
    public void ApiReference_ClickedRowContentResolvesToEntryId()
    {
        // WinUI reports the *Content* of a directly-added ListViewItem as ItemClickEventArgs.ClickedItem.
        // The old handler only accepted the container, so clicking an entry in the Studio drawer did nothing.
        object container = new();
        object rowContent = new();
        var map = new Dictionary<object, string>(ReferenceEqualityComparer.Instance)
        {
            [container] = "weather",
            [rowContent] = "weather"
        };

        Assert.Equal("weather", CustomWidgetApiDocsDialogHelper.ResolveClickedReferenceEntryId(rowContent, map));
        Assert.Equal("weather", CustomWidgetApiDocsDialogHelper.ResolveClickedReferenceEntryId(container, map));
        Assert.Equal("weather", CustomWidgetApiDocsDialogHelper.ResolveClickedReferenceEntryId("weather", map));
        Assert.Null(CustomWidgetApiDocsDialogHelper.ResolveClickedReferenceEntryId(new object(), map));
        Assert.Null(CustomWidgetApiDocsDialogHelper.ResolveClickedReferenceEntryId(null, map));
    }

    [Theory]
    [InlineData("zh-CN")]
    [InlineData("en-US")]
    public void ApiReference_AllTabsPopulateEntriesWithCompleteDetailContent(string culture)
    {
        foreach (CustomWidgetApiDocsDialogHelper.ReferenceSectionTab tab in Enum.GetValues<CustomWidgetApiDocsDialogHelper.ReferenceSectionTab>())
        {
            var entries = CustomWidgetApiDocsDialogHelper.BuildReferenceEntries(tab, searchQuery: string.Empty, culture);
            Assert.NotEmpty(entries);
            Assert.All(entries, entry =>
            {
                Assert.False(string.IsNullOrWhiteSpace(entry.Id));
                Assert.False(string.IsNullOrWhiteSpace(entry.Title));
                Assert.False(string.IsNullOrWhiteSpace(entry.Summary));
                Assert.True(
                    entry.Members.Count > 0 || !string.IsNullOrWhiteSpace(entry.SnippetJson),
                    $"API doc entry '{entry.Id}' on tab {tab} has neither members nor snippet.");
            });
        }
    }

    [Fact]
    public void ApiReference_CapabilityNavigationClearsIncompatibleSearchAndOpensDrawerDetail()
    {
        bool ok = CustomWidgetApiDocsDialogHelper.TryResolveCapabilityNavigation(
            capabilityId: "weather",
            currentTab: CustomWidgetApiDocsDialogHelper.ReferenceSectionTab.PublicEndpoints,
            currentSelectedId: "zhihu-daily",
            currentSearchQuery: "v2ex-only-filter",
            isSideDrawerMode: true,
            currentDetailOpen: false,
            out var nextTab,
            out string nextSelectedId,
            out string nextSearchQuery,
            out bool nextDetailOpen);

        Assert.True(ok);
        Assert.Equal(CustomWidgetApiDocsDialogHelper.ReferenceSectionTab.Capabilities, nextTab);
        Assert.Equal("weather", nextSelectedId);
        Assert.Equal(string.Empty, nextSearchQuery);
        Assert.True(nextDetailOpen);
    }

    [Fact]
    public void ApiReference_ComputeNavColumnWidth_ScalesForSideDrawerAndModalMasterDetail()
    {
        Assert.Equal(184, CustomWidgetApiDocsDialogHelper.ComputeNavColumnWidth(460, isSideDrawerMode: true));
        Assert.Equal(208, CustomWidgetApiDocsDialogHelper.ComputeNavColumnWidth(560, isSideDrawerMode: true));
        Assert.Equal(232, CustomWidgetApiDocsDialogHelper.ComputeNavColumnWidth(620, isSideDrawerMode: true));
        Assert.Equal(256, CustomWidgetApiDocsDialogHelper.ComputeNavColumnWidth(760, isSideDrawerMode: true));
        Assert.Equal(212, CustomWidgetApiDocsDialogHelper.ComputeNavColumnWidth(600, isSideDrawerMode: false));
        Assert.Equal(272, CustomWidgetApiDocsDialogHelper.ComputeNavColumnWidth(900, isSideDrawerMode: false));
    }

    [Fact]
    public void ChatStickToBottom_DoesNotReAnchorWhenExtentShrinksWhileReadingHistory()
    {
        // User scrolled up to 350 / 520 (wasStickingToBottom = false), then streaming card is replaced by a shorter bubble
        // so ScrollableHeight drops to 360 (within 24px of 350): must NOT jump/re-anchor to bottom.
        Assert.False(StudioUxInteractionHelper.ComputeNextChatStickToBottom(
            wasStickingToBottom: false,
            previousVerticalOffset: 350,
            previousScrollableHeight: 520,
            currentVerticalOffset: 350,
            currentScrollableHeight: 360));

        // User scrolled up and new streaming chunks grow ScrollableHeight to 780: stays false.
        Assert.False(StudioUxInteractionHelper.ComputeNextChatStickToBottom(
            wasStickingToBottom: false,
            previousVerticalOffset: 350,
            previousScrollableHeight: 520,
            currentVerticalOffset: 350,
            currentScrollableHeight: 780));

        // User actively scrolls down into the bottom zone: re-engages sticky scroll.
        Assert.True(StudioUxInteractionHelper.ComputeNextChatStickToBottom(
            wasStickingToBottom: false,
            previousVerticalOffset: 350,
            previousScrollableHeight: 520,
            currentVerticalOffset: 505,
            currentScrollableHeight: 520));

        // Sticking to bottom and content grows before queued scroll runs: stays true.
        Assert.True(StudioUxInteractionHelper.ComputeNextChatStickToBottom(
            wasStickingToBottom: true,
            previousVerticalOffset: 500,
            previousScrollableHeight: 500,
            currentVerticalOffset: 500,
            currentScrollableHeight: 590));

        // Sticking to bottom and user scrolls upward: disengages immediately.
        Assert.False(StudioUxInteractionHelper.ComputeNextChatStickToBottom(
            wasStickingToBottom: true,
            previousVerticalOffset: 500,
            previousScrollableHeight: 500,
            currentVerticalOffset: 420,
            currentScrollableHeight: 500));
    }

    [Theory]
    [InlineData("Model response timed out (no new data for 65s). Try disabling Deep Thinking or switching to a faster model.", true)]
    [InlineData("The model returned an empty response (reasoning may have exhausted max_tokens).", true)]
    [InlineData("模型未返回有效文本内容（可能思考消耗完了输出上限，可尝试关闭深度思考或切换模型）。", true)]
    [InlineData("finish_reason=length", true)]
    [InlineData("HTTP 401 invalid_api_key", false)]
    [InlineData("HTTP 429 rate limit exceeded", false)]
    public void IsThinkingOrTimeoutFailure_DetectsActionableCases(string error, bool expected)
    {
        Assert.Equal(expected, StudioUxInteractionHelper.IsThinkingOrTimeoutFailure(error));
    }

    [Fact]
    public void CanDisableThinkingForRetry_RespectsAlreadyDisabledAndReasoningOnlyModels()
    {
        CustomWidgetAiProviderPreset glm = DeskBoxAiService.FindProviderPreset("glm");
        Assert.True(StudioUxInteractionHelper.CanDisableThinkingForRetry(glm, "glm-5", AiThinkingMode.Enabled, null));
        Assert.True(StudioUxInteractionHelper.CanDisableThinkingForRetry(glm, "glm-5", AiThinkingMode.Auto, null));
        Assert.False(StudioUxInteractionHelper.CanDisableThinkingForRetry(glm, "glm-5", AiThinkingMode.Disabled, null));

        CustomWidgetAiProviderPreset openai = DeskBoxAiService.FindProviderPreset("openai");
        Assert.False(StudioUxInteractionHelper.CanDisableThinkingForRetry(openai, "o3-mini", AiThinkingMode.Enabled, null));
    }
}
