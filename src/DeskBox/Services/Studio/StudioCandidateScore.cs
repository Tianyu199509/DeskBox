using System.Text;

namespace DeskBox.Services;

/// <summary>
/// Lexicographic candidate quality score for the Studio AI repair loop (lower is better):
/// structural validity → blocking issues → regressions (edit-induced orphans / collisions / lost features)
/// → soft diagnostics → static overflow px.
/// </summary>
internal readonly record struct StudioCandidateScore(
    bool StructurallyInvalid,
    int Blocking,
    int Regressions,
    int Soft,
    int OverflowPx,
    bool ProbeBlocking = false) : IComparable<StudioCandidateScore>
{
    public int CompareTo(StudioCandidateScore other)
    {
        int c = StructurallyInvalid.CompareTo(other.StructurallyInvalid);
        if (c != 0) return c;
        c = Blocking.CompareTo(other.Blocking);
        if (c != 0) return c;
        c = Regressions.CompareTo(other.Regressions);
        if (c != 0) return c;
        c = Soft.CompareTo(other.Soft);
        if (c != 0) return c;
        return OverflowPx.CompareTo(other.OverflowPx);
    }

    public bool IsBetterThan(StudioCandidateScore other) => CompareTo(other) < 0;

    public bool IsWorseThan(StudioCandidateScore other) => CompareTo(other) > 0;

    /// <summary>Score without the network-probe component (used to compare against the probe-less baseline).</summary>
    public StudioCandidateScore WithoutProbe() =>
        ProbeBlocking ? this with { Blocking = Math.Max(0, Blocking - 1), ProbeBlocking = false } : this;

    public override string ToString() =>
        $"invalid={(StructurallyInvalid ? 1 : 0)} blocking={Blocking} regressions={Regressions} soft={Soft} overflowPx={OverflowPx}";
}

/// <summary>Raw gate facts collected while validating a candidate (no baseline knowledge).</summary>
internal sealed record StudioGateFacts(
    int HardErrorCount,
    int SmokeErrorCount,
    bool ProbeBlocking,
    IReadOnlyList<StudioAggregatedDiagnostic> BlockingGroups,
    IReadOnlyList<StudioAggregatedDiagnostic> SoftGroups,
    IReadOnlyList<string> OrphanIds,
    int OverflowPx)
{
    public static StudioGateFacts Empty { get; } = new(0, 0, false, [], [], [], 0);

    /// <summary>True when the candidate fails for reasons that existed before the Studio gate policy (smoke / probe).</summary>
    public bool LegacyBlocking => SmokeErrorCount > 0 || ProbeBlocking;

    public int PolicyBlockingCount => BlockingGroups.Sum(static g => g.Count);

    public int CollisionCount => BlockingGroups
        .Where(static g => StudioGateDiagnosticPolicy.IsCollision(g.Code))
        .Sum(static g => g.Count);

    public int SoftCountExcludingOrphans => SoftGroups
        // A model-authored expectation is useful feedback, not an independent defect.
        // It must not outweigh a repaired compiler warning or trigger rollback.
        .Where(static g => g.Code is not (StudioGateDiagnosticPolicy.OrphanElement or "behavior.proposed_check"))
        .Sum(static g => g.Count);
}

/// <summary>Scored evaluation of one candidate (facts + edit regressions vs baseline/best).</summary>
internal sealed record StudioCandidateEvaluation(
    StudioCandidateScore Score,
    StudioGateFacts Facts,
    StudioEditRegressionReport Regression,
    int NonInducedOrphanCount)
{
    public static StudioCandidateEvaluation Create(bool structurallyValid, StudioGateFacts facts, StudioEditRegressionReport regression)
    {
        var induced = new HashSet<string>(regression.EditInducedOrphanIds, StringComparer.Ordinal);
        int nonInducedOrphans = facts.OrphanIds.Count(id => !induced.Contains(id));

        int blocking = facts.HardErrorCount +
                       facts.SmokeErrorCount +
                       (facts.ProbeBlocking ? 1 : 0) +
                       facts.PolicyBlockingCount +
                       regression.EditInducedOrphanIds.Count;
        int regressions = regression.EditInducedOrphanIds.Count + facts.CollisionCount + regression.LostFeatures.Count;
        int soft = facts.SoftCountExcludingOrphans + nonInducedOrphans + regression.LostFeatures.Count;
        var score = new StudioCandidateScore(
            StructurallyInvalid: !structurallyValid,
            Blocking: blocking,
            Regressions: regressions,
            Soft: soft,
            OverflowPx: Math.Max(0, facts.OverflowPx),
            ProbeBlocking: facts.ProbeBlocking);
        return new StudioCandidateEvaluation(score, facts, regression, nonInducedOrphans);
    }

    /// <summary>Residual blocking issues of a delivered candidate (hard errors excluded once structurally valid).</summary>
    public int ResidualBlocking => Score.StructurallyInvalid ? Score.Blocking : Math.Max(0, Score.Blocking - Facts.HardErrorCount);

    /// <summary>Compact aggregated description of blocking issues (codes ×count: ids).</summary>
    public string DescribeBlocking(int maxIds = 12)
    {
        var parts = new List<string>();
        if (Facts.HardErrorCount > 0) parts.Add($"hard_errors ×{Facts.HardErrorCount}");
        if (Facts.SmokeErrorCount > 0) parts.Add($"behavioral_smoke ×{Facts.SmokeErrorCount}");
        if (Facts.ProbeBlocking) parts.Add("network_probe");
        foreach (StudioAggregatedDiagnostic g in Facts.BlockingGroups)
        {
            parts.Add(g.SubjectIds.Count > 0
                ? $"{g.Code} ×{g.Count}: {StudioDiagnosticAggregator.FormatIdList(g.SubjectIds, maxIds)}"
                : $"{g.Code} ×{g.Count}");
        }

        if (Regression.EditInducedOrphanIds.Count > 0)
        {
            parts.Add($"{StudioGateDiagnosticPolicy.EditInducedOrphan} ×{Regression.EditInducedOrphanIds.Count}: {StudioDiagnosticAggregator.FormatIdList(Regression.EditInducedOrphanIds, maxIds)}");
        }

        return string.Join("; ", parts);
    }

    /// <summary>Concrete list of what got worse compared to <paramref name="best"/> (feedback for the model after a rollback).</summary>
    public string DescribeRegressionAgainst(StudioCandidateEvaluation best, bool isChinese)
    {
        var sb = new StringBuilder();
        void Line(string zh, string en) => sb.Append("- ").AppendLine(isChinese ? zh : en);

        if (Score.StructurallyInvalid && !best.Score.StructurallyInvalid)
        {
            Line($"引入了 {Facts.HardErrorCount} 个结构错误（manifest 无法通过校验）", $"introduced {Facts.HardErrorCount} hard validation error(s) (manifest no longer valid)");
        }

        var bestInduced = new HashSet<string>(best.Regression.EditInducedOrphanIds, StringComparer.Ordinal);
        var newOrphans = Regression.EditInducedOrphanIds.Where(id => !bestInduced.Contains(id)).ToList();
        if (newOrphans.Count > 0)
        {
            Line($"新断开 {newOrphans.Count} 个元素（不再可达）：{StudioDiagnosticAggregator.FormatIdList(newOrphans)}",
                 $"detached {newOrphans.Count} element(s) from the view tree: {StudioDiagnosticAggregator.FormatIdList(newOrphans)}");
            string attribution = Regression.FormatAttribution(isChinese);
            if (attribution.Length > 0)
            {
                sb.AppendLine(attribution);
            }
        }

        foreach (StudioAggregatedDiagnostic g in Facts.BlockingGroups)
        {
            int before = best.Facts.BlockingGroups.FirstOrDefault(b => string.Equals(b.Code, g.Code, StringComparison.Ordinal))?.Count ?? 0;
            if (g.Count > before)
            {
                Line($"新增阻断问题 [{g.Code}] ×{g.Count - before}：{StudioDiagnosticAggregator.FormatIdList(g.SubjectIds)}",
                     $"new blocking issue [{g.Code}] ×{g.Count - before}: {StudioDiagnosticAggregator.FormatIdList(g.SubjectIds)}");
            }
        }

        if (Facts.SmokeErrorCount > best.Facts.SmokeErrorCount)
        {
            Line($"行为冒烟检查新增 {Facts.SmokeErrorCount - best.Facts.SmokeErrorCount} 个失败", $"{Facts.SmokeErrorCount - best.Facts.SmokeErrorCount} new behavioral smoke failure(s)");
        }

        var bestLost = new HashSet<string>(best.Regression.LostFeatures, StringComparer.Ordinal);
        var newLost = Regression.LostFeatures.Where(f => !bestLost.Contains(f)).ToList();
        if (newLost.Count > 0)
        {
            Line($"丢失了已有功能：{string.Join(", ", newLost.Take(16))}", $"lost existing features: {string.Join(", ", newLost.Take(16))}");
        }

        if (Score.Soft > best.Score.Soft)
        {
            var newCodes = Facts.SoftGroups
                .Where(g => !best.Facts.SoftGroups.Any(b => string.Equals(b.Code, g.Code, StringComparison.Ordinal)))
                .Select(static g => g.Code)
                .ToList();
            string extraZh = newCodes.Count > 0 ? "（新增：" + string.Join(", ", newCodes) + "）" : string.Empty;
            string extraEn = newCodes.Count > 0 ? " (new: " + string.Join(", ", newCodes) + ")" : string.Empty;
            Line($"软性问题从 {best.Score.Soft} 增加到 {Score.Soft}{extraZh}", $"soft issues rose from {best.Score.Soft} to {Score.Soft}{extraEn}");
        }

        if (Score.OverflowPx > best.Score.OverflowPx)
        {
            Line($"溢出从 {best.Score.OverflowPx}px 增加到 {Score.OverflowPx}px", $"overflow grew from {best.Score.OverflowPx}px to {Score.OverflowPx}px");
        }

        if (sb.Length == 0)
        {
            Line($"候选评分变差（{best.Score} → {Score}）", $"candidate score got worse ({best.Score} → {Score})");
        }

        return sb.ToString().TrimEnd();
    }
}
