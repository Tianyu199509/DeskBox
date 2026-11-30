using System.Text;
using System.Text.RegularExpressions;

namespace DeskBox.Services;

/// <summary>One aggregated diagnostic group (all occurrences of a single code).</summary>
internal sealed record StudioAggregatedDiagnostic(
    string Code,
    int Count,
    IReadOnlyList<string> SubjectIds,
    string SampleMessage,
    string? SuggestedPrompt);

/// <summary>
/// Aggregates diagnostics by code with affected-element ID lists so repair feedback stays bounded in length
/// while still covering every code (root cause D: "81 orphan lines, model sees 4").
/// </summary>
internal static partial class StudioDiagnosticAggregator
{
    public const int DefaultMaxIdsPerCode = 120;
    public const int DefaultMaxMessageChars = 240;

    [GeneratedRegex(@"^\$\.elements\.([^.\[\]]+)")]
    private static partial Regex ElementsPathRegex();

    [GeneratedRegex(@"^#([^.\[\]\s]+)")]
    private static partial Regex HashPathRegex();

    [GeneratedRegex(@"'([A-Za-z0-9_\-:.]+)'")]
    private static partial Regex QuotedIdRegex();

    public static string? ExtractSubjectId(string? path, string? message = null)
    {
        if (!string.IsNullOrWhiteSpace(path))
        {
            string p = path.Trim();
            Match m = ElementsPathRegex().Match(p);
            if (m.Success)
            {
                return m.Groups[1].Value;
            }

            m = HashPathRegex().Match(p);
            if (m.Success)
            {
                return m.Groups[1].Value;
            }

            if (p.StartsWith("$.popovers.", StringComparison.Ordinal))
            {
                string rest = p["$.popovers.".Length..];
                int dot = rest.IndexOfAny(['.', '[']);
                return "popover:" + (dot > 0 ? rest[..dot] : rest);
            }
        }

        if (!string.IsNullOrWhiteSpace(message))
        {
            Match q = QuotedIdRegex().Match(message);
            if (q.Success)
            {
                return q.Groups[1].Value;
            }
        }

        return null;
    }

    public static IReadOnlyList<StudioAggregatedDiagnostic> Aggregate(
        IEnumerable<(string? Code, string? Path, string? Message, string? SuggestedPrompt)> items)
    {
        var order = new List<string>();
        var buckets = new Dictionary<string, (int Count, List<string> Ids, HashSet<string> Seen, string Sample, string? Suggested)>(StringComparer.Ordinal);
        foreach ((string? rawCode, string? path, string? message, string? suggested) in items)
        {
            string code = string.IsNullOrWhiteSpace(rawCode) ? "validation.warning" : rawCode.Trim();
            if (!buckets.TryGetValue(code, out var bucket))
            {
                bucket = (0, new List<string>(), new HashSet<string>(StringComparer.Ordinal), message?.Trim() ?? string.Empty, suggested);
                order.Add(code);
            }

            bucket.Count++;
            string? id = ExtractSubjectId(path, message);
            if (!string.IsNullOrWhiteSpace(id) && bucket.Seen.Add(id))
            {
                bucket.Ids.Add(id);
            }

            if (string.IsNullOrWhiteSpace(bucket.Sample) && !string.IsNullOrWhiteSpace(message))
            {
                bucket.Sample = message.Trim();
            }

            if (string.IsNullOrWhiteSpace(bucket.Suggested) && !string.IsNullOrWhiteSpace(suggested))
            {
                bucket.Suggested = suggested;
            }

            buckets[code] = bucket;
        }

        var result = new List<StudioAggregatedDiagnostic>(order.Count);
        foreach (string code in order)
        {
            var b = buckets[code];
            result.Add(new StudioAggregatedDiagnostic(code, b.Count, b.Ids, b.Sample, b.Suggested));
        }

        return result;
    }

    /// <summary>
    /// Formats groups as bounded markdown bullets. Every code appears exactly once; each line lists up to
    /// <paramref name="maxIdsPerCode"/> affected IDs followed by "(+N more)".
    /// </summary>
    public static string Format(
        IReadOnlyList<StudioAggregatedDiagnostic> groups,
        int maxIdsPerCode = DefaultMaxIdsPerCode,
        int maxMessageChars = DefaultMaxMessageChars)
    {
        if (groups.Count == 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder(groups.Count * 160);
        foreach (StudioAggregatedDiagnostic g in groups)
        {
            sb.Append("- [").Append(g.Code).Append(']');
            if (g.Count > 1)
            {
                sb.Append(" ×").Append(g.Count);
            }

            string sample = Clamp(g.SampleMessage, maxMessageChars);
            if (sample.Length > 0)
            {
                sb.Append(' ').Append(g.Count > 1 ? "e.g. " : string.Empty).Append(sample);
            }

            if (!string.IsNullOrWhiteSpace(g.SuggestedPrompt) &&
                !string.Equals(g.SuggestedPrompt.Trim(), g.SampleMessage, StringComparison.Ordinal))
            {
                sb.Append(" -> ").Append(Clamp(g.SuggestedPrompt, maxMessageChars));
            }

            bool singleAlreadyInSample = g.Count == 1 &&
                                         g.SubjectIds.Count == 1 &&
                                         g.SampleMessage.Contains(g.SubjectIds[0], StringComparison.Ordinal);
            if (g.SubjectIds.Count > 0 && !singleAlreadyInSample)
            {
                sb.Append(Environment.NewLine).Append("  affected: ").Append(FormatIdList(g.SubjectIds, maxIdsPerCode));
            }

            sb.AppendLine();
        }

        return sb.ToString().TrimEnd();
    }

    public static string FormatIdList(IReadOnlyList<string> ids, int maxIds = DefaultMaxIdsPerCode)
    {
        if (ids.Count == 0)
        {
            return string.Empty;
        }

        int shown = Math.Min(Math.Max(1, maxIds), ids.Count);
        string list = string.Join(", ", ids.Take(shown));
        return shown < ids.Count ? $"{list} … (+{ids.Count - shown} more)" : list;
    }

    private static string Clamp(string? text, int maxChars)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        string single = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return single.Length <= maxChars ? single : single[..Math.Max(16, maxChars - 1)].TrimEnd() + "…";
    }
}
