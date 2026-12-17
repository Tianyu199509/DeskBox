using System.Text;
using DeskBox.Models;
using DeskBox.Services;

namespace DeskBox.Controls.Studio;

/// <summary>One repairable problem shown on the Studio health card (health issue or validation warning).</summary>
internal sealed record StudioRepairIssueItem(
    string Code,
    string Message,
    string? SuggestedPrompt,
    bool IsWarning,
    bool IsBlocking,
    string? ElementId)
{
    internal string? Path { get; init; }
    internal LayoutOverflowReading? Overflow { get; init; }
}

/// <summary>Issues of the same code, rendered as one expandable group on the health card.</summary>
internal sealed record StudioRepairIssueGroup(
    string Code,
    bool IsBlocking,
    IReadOnlyList<StudioRepairIssueItem> Items);

internal enum StudioRepairLoopDecision
{
    /// <summary>No issues remain; the loop is complete.</summary>
    Resolved,

    /// <summary>The issue count strictly decreased and rounds remain; run another round.</summary>
    Continue,

    /// <summary>The round did not reduce the issue count; stop to avoid burning tokens.</summary>
    NoProgress,

    /// <summary>The round made things worse (issue count increased); roll back to the previous revision.</summary>
    Regressed,

    /// <summary>The issue count decreased but the round budget is exhausted.</summary>
    RoundLimitReached,
    Unverified
}

/// <summary>
/// Pure (UI-free) planning for the Studio "repair all" flow (P0-4): collects every repairable issue,
/// groups them for the health card, classifies blocking codes for the commit gate, aggregates diagnostics
/// for the combined repair prompt with bounded length but complete code coverage, and decides whether a
/// repair loop should continue.
/// </summary>
internal static class StudioHealthRepairPlanner
{
    internal const int MaxRepairRounds = 3;
    internal const int DefaultDiagnosticsSectionMaxChars = 6000;
    internal const string I18nIncompleteCode = "i18n.incomplete";
    internal const string ValidationWarningCode = "validation.warning";
    internal const string OrphanElementDiagnosticCode = "ElementGraphOrphanElement";

    // Codes produced by the layout verifier (some are introduced in parallel by the layout engineer; they are
    // matched as plain strings so this file has no compile-time dependency on them).
    private static readonly HashSet<string> BlockingCodes = new(StringComparer.OrdinalIgnoreCase)
    {
        "layout.grid_cell_collision",
        "layout.grid_fixed_rows_overflow",
        "layout.grid_capacity_exceeded",
        "layout.render_overlap",
        "layout.vertical_overflow",
        "layout.severe_vertical_overflow",
        "layout.unreachable_element",
        "layout.orphan_element",
        OrphanElementDiagnosticCode
    };

    internal static bool IsBlockingCode(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return false;
        }

        return BlockingCodes.Contains(code) ||
               code.Contains("unreachable", StringComparison.OrdinalIgnoreCase) ||
               code.Contains("overlap", StringComparison.OrdinalIgnoreCase) ||
               code.Contains("collision", StringComparison.OrdinalIgnoreCase) ||
               code.Contains("capacity_exceeded", StringComparison.OrdinalIgnoreCase) ||
               code.Contains("fixed_rows_overflow", StringComparison.OrdinalIgnoreCase) ||
               code.Contains("vertical_overflow", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Collects every issue the "repair all" loop can address. <c>i18n.incomplete</c> is excluded because it is
    /// repaired by the locale batch (not by an LLM edit turn) and would otherwise keep the loop from converging.
    /// Validation warnings are only included when they belong to the revision currently on stage.
    /// </summary>
    // The live analyzer may repeat a parser finding. Prefer the current revision's
    // diagnostic and keep separate targets, even when their display text is identical.
    internal static IEnumerable<CustomWidgetHealthIssue> WithoutDiagnosticCopies(
        IEnumerable<CustomWidgetHealthIssue> health, IReadOnlyList<CustomWidgetValidationDiagnostic>? diagnostics)
    {
        foreach (var issue in health)
        {
            if (issue.Code=="ScriptSampleDataZeroEffect") continue;
            if (diagnostics?.Any(d => d.Message==issue.Message &&
                (issue.Code=="manifest.hint" || d.Code==issue.Code) &&
                (string.IsNullOrEmpty(issue.Path) || d.Path==issue.Path))==true) continue;
            yield return issue;
        }
    }

    internal static List<StudioRepairIssueItem> CollectIssues(
        CustomWidgetHealthReport? healthReport,
        IReadOnlyList<CustomWidgetValidationDiagnostic>? diagnostics,
        bool diagnosticsBelongToCurrentRevision)
    {
        var items = new List<StudioRepairIssueItem>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var healthIssues = WithoutDiagnosticCopies(healthReport?.Issues ?? [], diagnosticsBelongToCurrentRevision ? diagnostics : null);

        if (healthReport is { HasIssues: true })
        {
            foreach (CustomWidgetHealthIssue issue in healthIssues)
            {
                if (string.Equals(issue.Code, I18nIncompleteCode, StringComparison.OrdinalIgnoreCase) ||
                    string.IsNullOrWhiteSpace(issue.Message))
                {
                    continue;
                }

                string dedupeKey = "h|" + issue.Code + "|" + issue.Path + "|" + issue.Message;
                if (!seen.Add(dedupeKey))
                {
                    continue;
                }

                items.Add(new StudioRepairIssueItem(
                    issue.Code,
                    issue.Message,
                    issue.SuggestedPrompt,
                    issue.IsWarning,
                    IsBlockingCode(issue.Code),
                    ElementId: TryExtractElementId(issue.Path)) { Path = issue.Path, Overflow = issue.Overflow });
            }
        }

        if (diagnosticsBelongToCurrentRevision && diagnostics is { Count: > 0 })
        {
            foreach (CustomWidgetValidationDiagnostic diag in diagnostics)
            {
                // A nonempty sample can intentionally produce zero. This hint still reaches
                // the model through compiler diagnostics, but alone cannot justify a repair.
                if ((!diag.IsError && diag.Code=="ScriptSampleDataZeroEffect") || string.IsNullOrWhiteSpace(diag.Message))
                {
                    continue;
                }

                string code = string.IsNullOrWhiteSpace(diag.Code) ? ValidationWarningCode : diag.Code!;
                string dedupeKey = "d|" + code + "|" + diag.Path + "|" + diag.Message;
                if (!seen.Add(dedupeKey))
                {
                    continue;
                }

                items.Add(new StudioRepairIssueItem(
                    code,
                    diag.Message,
                    $"{diag.Path}: {diag.Message}",
                    IsWarning: !diag.IsError,
                    IsBlocking: diag.IsError || IsBlockingCode(code),
                    ElementId: TryExtractElementId(diag.Path)) { Path = diag.Path });
            }
        }

        return items;
    }

    /// <summary>Groups issues    /// <summary>Groups issues by code; blocking groups first, then larger groups, then by code for stability.</summary>
    internal static IReadOnlyList<StudioRepairIssueGroup> GroupIssues(IEnumerable<StudioRepairIssueItem> items)
    {
        return items
            .GroupBy(static i => i.Code, StringComparer.OrdinalIgnoreCase)
            .Select(static g => new StudioRepairIssueGroup(g.Key, g.Any(static i => i.IsBlocking), g.ToList()))
            .OrderByDescending(static g => g.IsBlocking)
            .ThenByDescending(static g => g.Items.Count)
            .ThenBy(static g => g.Code, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    internal static bool IsVisualSuggestion(StudioRepairIssueItem issue) =>
        !issue.IsBlocking && issue.IsWarning && issue.Code is
            "visual.alignment" or "visual.hierarchy" or "visual.unused_space" or "visual.primary_actions";

    internal static bool HasBlockingIssues(IEnumerable<StudioRepairIssueItem> items) =>
        items.Any(static i => i.IsBlocking);

    /// <summary>
    /// Decides what to do after a repair round. The loop only continues while issues remain AND the count
    /// strictly decreases, bounded by <paramref name="maxRounds"/>.
    /// </summary>
    internal static StudioRepairLoopDecision DecideAfterRound(
        int completedRound,
        int maxRounds,
        int issueCountBeforeRound,
        int issueCountAfterRound)
    {
        if (issueCountAfterRound <= 0)
        {
            return StudioRepairLoopDecision.Resolved;
        }

        if (issueCountAfterRound > issueCountBeforeRound)
        {
            return StudioRepairLoopDecision.Regressed;
        }

        if (issueCountAfterRound == issueCountBeforeRound)
        {
            return StudioRepairLoopDecision.NoProgress;
        }

        return completedRound >= maxRounds
            ? StudioRepairLoopDecision.RoundLimitReached
            : StudioRepairLoopDecision.Continue;
    }

    internal static StudioRepairLoopDecision CompareRound(
        int round, IReadOnlyList<StudioRepairIssueItem> before, IReadOnlyList<StudioRepairIssueItem> after,
        bool comparable = true, bool hasLiveMeasure = true, bool lostBinding = false)
    {
        if (lostBinding) return StudioRepairLoopDecision.Regressed;
        if (!comparable || (!hasLiveMeasure && before.Any(i => i.Overflow is not null)))
            return StudioRepairLoopDecision.Unverified;
        if (after.Count == 0) return StudioRepairLoopDecision.Resolved;
        if (after.Count > before.Count || after.Count(i => i.IsBlocking) > before.Count(i => i.IsBlocking))
            return StudioRepairLoopDecision.Regressed;

        bool improved = false;
        foreach (var issue in after)
        {
            if (issue.Overflow is not { } current) continue;
            var previous = FindComparableReading(before, issue);
            if (previous is null) continue;
            int delta = previous.Pixels - current.Pixels;
            int threshold = Math.Max(12, (int)Math.Ceiling(previous.Pixels * 0.05));
            if (delta <= -threshold) return StudioRepairLoopDecision.Regressed;
            improved |= delta >= threshold;
        }

        if (after.Any(a => a.IsBlocking && !before.Any(b => b.IsBlocking && b.Code == a.Code)))
            return StudioRepairLoopDecision.Regressed;
        if (after.Count == before.Count && improved && after.All(a => before.Any(b => SameIssue(a, b))))
            return round < MaxRepairRounds ? StudioRepairLoopDecision.Continue : StudioRepairLoopDecision.RoundLimitReached;
        return DecideAfterRound(round, MaxRepairRounds, before.Count, after.Count);
    }

    private static bool SameIssue(StudioRepairIssueItem a, StudioRepairIssueItem b) =>
        a.Code == b.Code && a.Path == b.Path && a.Overflow?.SizeKind == b.Overflow?.SizeKind &&
        a.Overflow?.Width == b.Overflow?.Width && a.Overflow?.Height == b.Overflow?.Height &&
        a.Overflow?.Measured == b.Overflow?.Measured;

    internal static LayoutOverflowReading? FindComparableReading(IReadOnlyList<StudioRepairIssueItem> before, StudioRepairIssueItem issue) =>
        before.FirstOrDefault(b => SameIssue(b, issue))?.Overflow;

    private static bool SameBinding(string a, string b)
    {
        static string Unwrap(string value) => value.StartsWith("${", StringComparison.Ordinal) && value.EndsWith('}')
            ? value[2..^1].Trim() : value.Trim();
        return Unwrap(a) == Unwrap(b);
    }

    internal static string? FindLostBarListBinding(CustomWidgetManifest? before, CustomWidgetManifest? after)
    {
        if (before is null || after is null) return null;
        var remaining = after.EnumerateAllNodes().Where(n => n.BarListRowLimitBinding is not null).ToList();
        foreach (var node in before.EnumerateAllNodes().Where(n => n.BarListRowLimitBinding is not null))
        {
            int match = remaining.FindIndex(n => SameBinding(n.BarListRowLimitBinding!, node.BarListRowLimitBinding!) &&
                (n.Collection ?? n.Items) == (node.Collection ?? node.Items));
            if (match < 0) return node.Id ?? node.NodePath;
            remaining.RemoveAt(match);
        }
        return null;
    }

    /// <summary>
    /// Extracts the element id from validation paths such as <c>$.elements.header_bar</c> or
    /// <c>$.elements.header_bar.children[2]</c>.
    /// </summary>
    internal static string? TryExtractElementId(string? path)
    {
        const string prefix = "$.elements.";
        if (string.IsNullOrWhiteSpace(path) || !path.StartsWith(prefix, StringComparison.Ordinal))
        {
            return null;
        }

        string rest = path[prefix.Length..];
        int end = rest.IndexOfAny(['.', '[']);
        string id = end < 0 ? rest : rest[..end];
        return id.Length == 0 ? null : id;
    }

    /// <summary>
    /// Emits every distinct health issue (layout issues included). Only <c>i18n.incomplete</c> is skipped
    /// because it is handled by the locale batch.
    /// </summary>
    internal static void AppendHealthIssueLines(
        StringBuilder sb,
        IEnumerable<CustomWidgetHealthIssue> issues,
        ISet<string> emitted)
    {
        foreach (CustomWidgetHealthIssue issue in issues)
        {
            if (string.Equals(issue.Code, I18nIncompleteCode, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string text = !string.IsNullOrWhiteSpace(issue.SuggestedPrompt) ? issue.SuggestedPrompt! : issue.Message;
            if (string.IsNullOrWhiteSpace(text) || !emitted.Add(text))
            {
                continue;
            }

            sb.Append("- [").Append(issue.Code).Append(IsBlockingCode(issue.Code) ? ", blocking" : string.Empty)
                .Append("] ").AppendLine(text);
        }
    }

    /// <summary>
    /// Aggregates validation diagnostics by code with the affected element-id list. Every code is always
    /// listed with its full count (complete coverage); only the per-code id lists and sample messages are
    /// shortened when the section would exceed <paramref name="maxChars"/>.
    /// </summary>
    internal static string BuildAggregatedDiagnosticsSection(
        IReadOnlyList<CustomWidgetValidationDiagnostic> diagnostics,
        int maxChars = DefaultDiagnosticsSectionMaxChars)
    {
        if (diagnostics.Count == 0)
        {
            return string.Empty;
        }

        var groups = diagnostics
            .Where(static d => !string.IsNullOrWhiteSpace(d.Message))
            .GroupBy(static d => string.IsNullOrWhiteSpace(d.Code) ? ValidationWarningCode : d.Code!, StringComparer.OrdinalIgnoreCase)
            .Select(static g => new
            {
                Code = g.Key,
                Items = g.ToList(),
                Blocking = g.Any(static d => d.IsError) || IsBlockingCode(g.Key)
            })
            .OrderByDescending(static g => g.Blocking)
            .ThenByDescending(static g => g.Items.Count)
            .ThenBy(static g => g.Code, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (groups.Count == 0)
        {
            return string.Empty;
        }

        // Fixed per-group header cost is always paid (complete coverage); the remaining budget is shared
        // evenly between groups for samples and element-id lists.
        int perGroupBudget = Math.Max(160, (maxChars / groups.Count) - 80);
        var sb = new StringBuilder();
        foreach (var group in groups)
        {
            int distinctMessages = group.Items.Select(static d => d.Message).Distinct(StringComparer.Ordinal).Count();
            sb.Append("- [").Append(group.Code)
                .Append(group.Blocking ? ", blocking" : string.Empty)
                .Append("] x").Append(group.Items.Count).Append(": ");

            List<string> elementIds = group.Items
                .Select(static d => TryExtractElementId(d.Path))
                .Where(static id => !string.IsNullOrWhiteSpace(id))
                .Select(static id => id!)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            List<string> otherPaths = group.Items
                .Where(static d => TryExtractElementId(d.Path) is null && !string.IsNullOrWhiteSpace(d.Path))
                .Select(static d => d.Path)
                .Distinct(StringComparer.Ordinal)
                .ToList();

            string sample = group.Items[0].Message.Trim();
            int sampleBudget = Math.Max(80, perGroupBudget / 2);
            if (sample.Length > sampleBudget)
            {
                sample = sample[..sampleBudget].TrimEnd() + "…";
            }

            if (distinctMessages > 1 && elementIds.Count == 0 && otherPaths.Count == 0)
            {
                sb.Append(sample).Append(" (+").Append(distinctMessages - 1).Append(" similar)");
            }
            else
            {
                sb.Append(distinctMessages > 1 ? "e.g. " : string.Empty).Append(sample);
            }

            AppendBoundedList(sb, " | elements: ", elementIds, perGroupBudget - sample.Length);
            AppendBoundedList(sb, " | paths: ", otherPaths, perGroupBudget / 3);
            sb.AppendLine();
        }

        return sb.ToString().TrimEnd();
    }

    private static void AppendBoundedList(StringBuilder sb, string label, IReadOnlyList<string> values, int budget)
    {
        if (values.Count == 0)
        {
            return;
        }

        int effectiveBudget = Math.Max(48, budget);
        sb.Append(label);
        int used = 0;
        int written = 0;
        foreach (string value in values)
        {
            int cost = value.Length + (written > 0 ? 2 : 0);
            if (written > 0 && used + cost > effectiveBudget)
            {
                break;
            }

            if (written > 0)
            {
                sb.Append(", ");
            }

            sb.Append(value);
            used += cost;
            written++;
        }

        if (written < values.Count)
        {
            sb.Append(" (+").Append(values.Count - written).Append(" more)");
        }
    }
}
