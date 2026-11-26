using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using DeskBox.Models;

namespace DeskBox.Services;

/// <summary>
/// Attaches and queries <see cref="StudioTurnGateOutcome"/> on <see cref="StudioTurnResult"/> instances
/// without coupling <c>Services/Ai/AiGenerationContracts.cs</c> to Studio gate internals.
/// </summary>
public static class StudioTurnGateOutcomeExtensions
{
    private static readonly ConditionalWeakTable<StudioTurnResult, StudioTurnGateOutcome> Outcomes = new();

    public static StudioTurnGateOutcome? GetGateOutcome(this StudioTurnResult? result) =>
        result is not null && Outcomes.TryGetValue(result, out StudioTurnGateOutcome? outcome) ? outcome : null;

    public static int GetResidualBlockingCount(this StudioTurnResult? result) =>
        result.GetGateOutcome()?.ResidualBlocking ?? 0;

    internal static StudioTurnResult AttachGateOutcome(this StudioTurnResult result, StudioTurnGateOutcome? outcome)
    {
        if (outcome is not null)
        {
            Outcomes.AddOrUpdate(result, outcome);
        }

        return result;
    }
}

/// <summary>
/// Quality outcome of a delivered Studio edit turn so the UI can distinguish "ok" from
/// "ok but residual blocking issues" (P0-2 / item 9).
/// </summary>
/// <param name="ResidualBlocking">Blocking issues still present in the delivered candidate (0 when clean).</param>
/// <param name="ResidualSoft">Soft issues still present in the delivered candidate.</param>
/// <param name="ResidualSummary">Aggregated description of the residual blocking issues, or null.</param>
/// <param name="Score">Delivered candidate score (diagnostic string).</param>
/// <param name="BaselineScore">Pre-turn baseline score (probe-less), or null for initial creation.</param>
/// <param name="WorseThanBaseline">True when the delivered candidate scores worse than the pre-turn widget.</param>
/// <param name="Rollbacks">Number of regression rollbacks performed during the turn.</param>
/// <param name="DeterministicFixes">Deterministic (no-LLM) fixes that were kept.</param>
/// <param name="SizeGrowthReverted">True when unrequested defaultSize/minSize growth was reverted.</param>
public sealed record StudioTurnGateOutcome(
    int ResidualBlocking,
    int ResidualSoft,
    string? ResidualSummary,
    string? Score,
    string? BaselineScore,
    bool WorseThanBaseline,
    int Rollbacks,
    IReadOnlyList<string> DeterministicFixes,
    bool SizeGrowthReverted);

/// <summary>Result of <see cref="StudioCandidateTracker.ConsiderAsync"/>.</summary>
internal sealed record StudioCandidateDecision(
    StudioAiTurnOrchestrator.TwoTierGateEvaluation Gate,
    StudioTurnResult Candidate,
    bool RolledBack,
    string? RegressionSummary);

/// <summary>
/// Best-candidate selection for one Studio AI turn (root cause B): scores every validated candidate, applies the
/// size-intent guard and deterministic graph fixes before an LLM repair round, rolls the workspace back to the best
/// snapshot when a repair regresses, and selects the best deliverable candidate at the end of the turn.
/// </summary>
internal sealed class StudioCandidateTracker
{
    private const int MaxRegressionRetries = 1;

    private readonly StudioWorkspaceEngine _workspace;
    private readonly JsonObject? _baselineRoot;
    private readonly string? _baselineManifestJson;
    private readonly string? _baselineLogicJs;
    private readonly CustomWidgetLocaleCatalog? _baselineLocales;
    private readonly string? _existingSampleDataJson;
    private readonly string _language;
    private readonly bool _isInitialTurn;
    private readonly bool _isChinese;
    private readonly bool _removalRequested;
    private readonly string _userMessage;
    private readonly string? _briefMarkdown;
    private readonly bool _oneScreenConstraint;
    private readonly Action<string, StudioStreamStepState, string>? _onStep;
    private readonly Func<string, object[], string>? _translate;
    private readonly List<(StudioTurnResult Turn, StudioCandidateEvaluation Eval)> _history = [];
    private readonly List<string> _fixLog = [];

    private StudioWorkspaceSnapshot? _bestSnapshot;
    private StudioTurnResult? _bestDeliverable;
    private StudioCandidateEvaluation? _bestDeliverableEval;
    private int _regressionRetries;
    private bool _baselineComputed;
    private StudioCandidateScore? _baselineScore;

    public StudioCandidateTracker(
        StudioWorkspaceEngine workspace,
        string? baselineManifestJson,
        string? baselineLogicJs,
        CustomWidgetLocaleCatalog? baselineLocales,
        string? existingSampleDataJson,
        string? userMessage,
        string? briefMarkdown,
        bool isInitialTurn,
        string language,
        bool isChinese,
        Action<string, StudioStreamStepState, string>? onStep = null,
        Func<string, object[], string>? translate = null)
    {
        _workspace = workspace;
        _baselineManifestJson = baselineManifestJson;
        _baselineLogicJs = baselineLogicJs;
        _baselineLocales = baselineLocales;
        _existingSampleDataJson = existingSampleDataJson;
        _language = language;
        _isInitialTurn = isInitialTurn;
        _isChinese = isChinese;
        _userMessage = userMessage ?? string.Empty;
        _briefMarkdown = briefMarkdown;
        _removalRequested = StudioEditRegressionAnalyzer.RequestsRemoval(userMessage);
        _oneScreenConstraint = StudioSizeIntentGuard.BriefRequiresOneScreen(briefMarkdown) || StudioSizeIntentGuard.BriefRequiresOneScreen(userMessage);
        _onStep = onStep;
        _translate = translate;
        if (!isInitialTurn && !string.IsNullOrWhiteSpace(baselineManifestJson))
        {
            try
            {
                _baselineRoot = StudioWorkspaceEngine.ParsePermissiveJsonNode(baselineManifestJson) as JsonObject;
            }
            catch
            {
                _baselineRoot = null;
            }
        }
    }

    public StudioTurnResult? BestTurn { get; private set; }

    public StudioAiTurnOrchestrator.TwoTierGateEvaluation BestGate { get; private set; }

    public StudioCandidateEvaluation? BestEvaluation { get; private set; }

    public int Rollbacks { get; private set; }

    public bool SizeGrowthReverted { get; private set; }

    public IReadOnlyList<string> FixLog => _fixLog;

    /// <summary>
    /// Scores a freshly validated candidate. With <paramref name="allowMutation"/> the tracker may revert unrequested
    /// size growth, apply deterministic graph fixes (kept only when the score improves) and roll the workspace back to
    /// the best snapshot when the candidate regressed. Without it the tracker only observes (intermediate states).
    /// </summary>
    public async Task<StudioCandidateDecision> ConsiderAsync(
        StudioAiTurnOrchestrator.TwoTierGateEvaluation gate,
        StudioTurnResult candidate,
        bool isNoOp,
        bool allowMutation,
        Func<Task<(StudioAiTurnOrchestrator.TwoTierGateEvaluation Gate, StudioTurnResult CandidateTurn)>> revalidate)
    {
        if (isNoOp || string.IsNullOrWhiteSpace(candidate.ManifestJson))
        {
            return new StudioCandidateDecision(gate, candidate, false, null);
        }

        StudioCandidateEvaluation eval = Evaluate(gate, candidate);
        var infoNotes = new List<string>();
        var pendingFixes = new List<string>();
        bool pendingSizeReverted = false;

        if (allowMutation)
        {
            (gate, candidate, eval, pendingSizeReverted) = await TryRevertUnrequestedSizeGrowthAsync(gate, candidate, eval, revalidate, infoNotes).ConfigureAwait(false);
            (gate, candidate, eval) = await TryDeterministicGraphFixAsync(gate, candidate, eval, revalidate, infoNotes, pendingFixes).ConfigureAwait(false);
            if (pendingSizeReverted || pendingFixes.Count > 0)
            {
                candidate = candidate with { WasAutoRepaired = true };
            }
        }

        gate = ApplyStudioPolicy(gate, eval, infoNotes);
        _history.Add((candidate, eval));

        bool deliverable = StudioAiTurnOrchestrator.IsStructurallyValidEdit(candidate) && !eval.Facts.LegacyBlocking;
        if (deliverable && (_bestDeliverableEval is null || !eval.Score.IsWorseThan(_bestDeliverableEval.Score)))
        {
            _bestDeliverable = candidate;
            _bestDeliverableEval = eval;
        }

        if (BestEvaluation is null || !eval.Score.IsWorseThan(BestEvaluation.Score))
        {
            CommitPendingMutations(pendingSizeReverted, pendingFixes);
            BestTurn = candidate;
            BestGate = gate;
            BestEvaluation = eval;
            _bestSnapshot = _workspace.CaptureSnapshot();
            return new StudioCandidateDecision(gate, candidate, false, null);
        }

        App.Log($"[StudioAI] CandidateRegressed score=({eval.Score}) best=({BestEvaluation.Score}) rollback={allowMutation && _bestSnapshot is not null}");
        if (!allowMutation || _bestSnapshot is null || BestTurn is null)
        {
            return new StudioCandidateDecision(gate, candidate, false, null);
        }

        string regression = eval.DescribeRegressionAgainst(BestEvaluation, _isChinese);
        _workspace.RestoreSnapshot(_bestSnapshot);
        Rollbacks++;
        App.Log($"[StudioAI] RegressionRollback count={Rollbacks} restoredScore=({BestEvaluation.Score}) regressions={CompactOneLine(regression, 240)}");
        _onStep?.Invoke(
            $"rollback-{Rollbacks}",
            StudioStreamStepState.Warning,
            Translate(
                "CustomWidget.Workshop.Stream.StepRolledBack",
                _isChinese ? "修复出现退步，已自动回滚到本轮最佳版本" : "Repair regressed; rolled back to the best version"));

        string header = _isChinese
            ? "### 你上一次的修改导致退步，工作区已自动回滚到本轮此前的最佳版本\n退步明细："
            : "### Your last edit regressed — the workspace was rolled back to the best version from earlier in this turn\nRegressions:";
        string footer = _isChinese
            ? "请只针对下面仍存在的问题做小范围、定点的修改；不要整体替换容器（保留其 children / rows / columns 等结构字段）。"
            : "Re-apply only small, targeted fixes for the remaining issues below; never replace whole containers (keep their children / rows / columns).";
        string rolledFeedback = $"{header}\n{regression}\n{footer}";
        if (!string.IsNullOrWhiteSpace(BestGate.PreflightFeedback))
        {
            rolledFeedback += "\n\n" + BestGate.PreflightFeedback;
        }

        var rolledGate = BestGate with { PreflightFeedback = rolledFeedback };
        return new StudioCandidateDecision(rolledGate, BestTurn, true, regression);
    }

    /// <summary>Allows one extra LLM round after a rollback even when the regular repair budget is exhausted.</summary>
    public bool TryConsumeRegressionRetry()
    {
        if (_regressionRetries >= MaxRegressionRetries)
        {
            return false;
        }

        _regressionRetries++;
        return true;
    }

    /// <summary>Best structurally valid, non-legacy-blocking candidate of the turn; falls back to <paramref name="fallback"/>.</summary>
    public StudioTurnResult? SelectDeliverable(StudioTurnResult? fallback) => _bestDeliverable ?? fallback;

    public StudioCandidateEvaluation? FindEvaluation(StudioTurnResult turn)
    {
        for (int i = _history.Count - 1; i >= 0; i--)
        {
            if (ReferenceEquals(_history[i].Turn, turn))
            {
                return _history[i].Eval;
            }
        }

        if (!string.IsNullOrWhiteSpace(turn.ManifestJson))
        {
            for (int i = _history.Count - 1; i >= 0; i--)
            {
                if (string.Equals(_history[i].Turn.ManifestJson, turn.ManifestJson, StringComparison.Ordinal))
                {
                    return _history[i].Eval;
                }
            }
        }

        return null;
    }

    public StudioTurnGateOutcome BuildOutcome(StudioTurnResult delivered, StudioCandidateEvaluation? knownEval = null)
    {
        StudioCandidateEvaluation? eval = knownEval
            ?? FindEvaluation(delivered)
            ?? (delivered.Success ? (_bestDeliverableEval ?? BestEvaluation) : null);
        StudioCandidateScore? baseline = eval is not null ? GetBaselineScore() : null;
        bool worse = eval is not null && baseline is { } b && eval.Score.WithoutProbe().IsWorseThan(b);
        int residual = eval?.ResidualBlocking ?? 0;
        return new StudioTurnGateOutcome(
            ResidualBlocking: residual,
            ResidualSoft: eval?.Score.Soft ?? 0,
            ResidualSummary: residual > 0 ? eval!.DescribeBlocking() : null,
            Score: eval?.Score.ToString(),
            BaselineScore: baseline?.ToString(),
            WorseThanBaseline: worse,
            Rollbacks: Rollbacks,
            DeterministicFixes: _fixLog.ToArray(),
            SizeGrowthReverted: SizeGrowthReverted);
    }

    internal StudioCandidateEvaluation Evaluate(StudioAiTurnOrchestrator.TwoTierGateEvaluation gate, StudioTurnResult candidate)
    {
        StudioGateFacts facts = gate.Facts ?? StudioAiTurnOrchestrator.BuildStructuralFacts(candidate);
        JsonObject? bestRoot = _bestSnapshot?.Manifest;
        JsonObject? candidateRoot = _workspace.ManifestRoot;
        if (candidateRoot is null && !string.IsNullOrWhiteSpace(candidate.ManifestJson))
        {
            try
            {
                candidateRoot = StudioWorkspaceEngine.ParsePermissiveJsonNode(candidate.ManifestJson) as JsonObject;
            }
            catch
            {
                candidateRoot = null;
            }
        }

        string? candidateLogicJs = _workspace.HasManifest
            ? _workspace.LogicJs
            : StudioTurnResponseParser.ResolveEffectiveLogicJs(_baselineLogicJs, candidate.LogicJsPatchMode, candidate.LogicJs);
        StudioEditRegressionReport regression = StudioEditRegressionAnalyzer.Analyze(
            _baselineRoot,
            bestRoot,
            candidateRoot,
            _baselineLogicJs,
            candidateLogicJs,
            _removalRequested);
        return StudioCandidateEvaluation.Create(StudioAiTurnOrchestrator.IsStructurallyValidEdit(candidate), facts, regression);
    }

    private void CommitPendingMutations(bool pendingSizeReverted, List<string> pendingFixes)
    {
        if (pendingSizeReverted)
        {
            SizeGrowthReverted = true;
            _onStep?.Invoke(
                "size-guard",
                StudioStreamStepState.Warning,
                Translate(
                    "CustomWidget.Workshop.Stream.StepSizeReverted",
                    _isChinese ? "已撤销未请求的尺寸放大" : "Reverted unrequested size growth"));
        }

        if (pendingFixes.Count > 0)
        {
            _fixLog.AddRange(pendingFixes);
            int appliedCount = pendingFixes.Count(static f => !f.StartsWith("skipped", StringComparison.Ordinal));
            _onStep?.Invoke(
                $"autofix-{_fixLog.Count}",
                StudioStreamStepState.Completed,
                Translate(
                    "CustomWidget.Workshop.Stream.StepAutoFixedGraphFormat",
                    _isChinese ? "已自动修复 {0} 处结构连接问题" : "Auto-fixed {0} structural issue(s)",
                    appliedCount));
        }
    }

    private async Task<(StudioAiTurnOrchestrator.TwoTierGateEvaluation, StudioTurnResult, StudioCandidateEvaluation, bool)> TryRevertUnrequestedSizeGrowthAsync(
        StudioAiTurnOrchestrator.TwoTierGateEvaluation gate,
        StudioTurnResult candidate,
        StudioCandidateEvaluation eval,
        Func<Task<(StudioAiTurnOrchestrator.TwoTierGateEvaluation Gate, StudioTurnResult CandidateTurn)>> revalidate,
        List<string> infoNotes)
    {
        if (_baselineRoot is null || _workspace.ManifestRoot is not JsonObject live)
        {
            return (gate, candidate, eval, false);
        }

        if (!StudioSizeIntentGuard.ShouldGuard(
                _userMessage,
                _isInitialTurn,
                StudioSizeIntentGuard.CountElements(_baselineRoot),
                StudioSizeIntentGuard.CountElements(live),
                _briefMarkdown))
        {
            return (gate, candidate, eval, false);
        }

        StudioWorkspaceSnapshot snapshot = _workspace.CaptureSnapshot();
        IReadOnlyList<string> reverted = StudioSizeIntentGuard.RevertGrowth(live, _baselineRoot);
        if (reverted.Count == 0)
        {
            return (gate, candidate, eval, false);
        }

        (StudioAiTurnOrchestrator.TwoTierGateEvaluation g2, StudioTurnResult c2) = await revalidate().ConfigureAwait(false);
        StudioCandidateEvaluation e2 = Evaluate(g2, c2);
        if (e2.Score.StructurallyInvalid && !eval.Score.StructurallyInvalid)
        {
            _workspace.RestoreSnapshot(snapshot);
            App.Log($"[StudioAI] SizeGuard revert rejected (would invalidate manifest) reverted={string.Join(",", reverted)}");
            return (gate, candidate, eval, false);
        }

        App.Log($"[StudioAI] SizeGuard reverted unrequested growth {string.Join(", ", reverted)} overflowPx={e2.Score.OverflowPx}");
        infoNotes.Add(StudioSizeIntentGuard.BuildFeedback(reverted, _oneScreenConstraint, _isChinese));
        return (g2, c2, e2, true);
    }

    private async Task<(StudioAiTurnOrchestrator.TwoTierGateEvaluation, StudioTurnResult, StudioCandidateEvaluation)> TryDeterministicGraphFixAsync(
        StudioAiTurnOrchestrator.TwoTierGateEvaluation gate,
        StudioTurnResult candidate,
        StudioCandidateEvaluation eval,
        Func<Task<(StudioAiTurnOrchestrator.TwoTierGateEvaluation Gate, StudioTurnResult CandidateTurn)>> revalidate,
        List<string> infoNotes,
        List<string> pendingFixes)
    {
        if (!eval.Regression.HasFixableGraphIssues || _workspace.ManifestRoot is not JsonObject live)
        {
            return (gate, candidate, eval);
        }

        StudioWorkspaceSnapshot snapshot = _workspace.CaptureSnapshot();
        IReadOnlyList<string> fixes = StudioDeterministicGraphFixer.Apply(live, eval.Regression);
        if (!fixes.Any(static f => !f.StartsWith("skipped", StringComparison.Ordinal)))
        {
            _workspace.RestoreSnapshot(snapshot);
            if (fixes.Count > 0)
            {
                App.Log($"[StudioAI] DeterministicFix none-applied details={CompactOneLine(string.Join(" | ", fixes), 240)}");
            }

            return (gate, candidate, eval);
        }

        (StudioAiTurnOrchestrator.TwoTierGateEvaluation g2, StudioTurnResult c2) = await revalidate().ConfigureAwait(false);
        StudioCandidateEvaluation e2 = Evaluate(g2, c2);
        if (!e2.Score.IsBetterThan(eval.Score))
        {
            _workspace.RestoreSnapshot(snapshot);
            App.Log($"[StudioAI] DeterministicFix rejected before=({eval.Score}) after=({e2.Score}) fixes={CompactOneLine(string.Join(" | ", fixes), 240)}");
            return (gate, candidate, eval);
        }

        pendingFixes.AddRange(fixes);
        App.Log($"[StudioAI] DeterministicFix kept before=({eval.Score}) after=({e2.Score}) fixes={CompactOneLine(string.Join(" | ", fixes), 400)}");
        infoNotes.Add((_isChinese ? "### 工坊已自动修复（无需重复）：\n" : "### Studio auto-fixed (do not redo):\n") +
                      string.Join("\n", fixes.Select(static f => "- " + f)));
        return (g2, c2, e2);
    }

    private StudioAiTurnOrchestrator.TwoTierGateEvaluation ApplyStudioPolicy(
        StudioAiTurnOrchestrator.TwoTierGateEvaluation gate,
        StudioCandidateEvaluation eval,
        List<string> infoNotes)
    {
        StudioEditRegressionReport reg = eval.Regression;
        bool induced = reg.HasOrphans;
        bool lost = reg.LostFeatures.Count > 0;
        if (!induced && !lost && (gate.IsClean || infoNotes.Count == 0))
        {
            return gate;
        }

        var sb = new StringBuilder();
        if (induced)
        {
            sb.AppendLine(_isChinese
                ? $"### 本轮编辑导致 {reg.EditInducedOrphanIds.Count} 个元素脱离视图树（阻断，必须修复）[{StudioGateDiagnosticPolicy.EditInducedOrphan}]"
                : $"### This edit detached {reg.EditInducedOrphanIds.Count} element(s) from the view tree (BLOCKING) [{StudioGateDiagnosticPolicy.EditInducedOrphan}]");
            string attribution = reg.FormatAttribution(_isChinese);
            if (attribution.Length > 0)
            {
                sb.AppendLine(attribution);
            }

            sb.AppendLine(_isChinese
                ? $"全部受影响 ID：{StudioDiagnosticAggregator.FormatIdList(reg.EditInducedOrphanIds, StudioDiagnosticAggregator.DefaultMaxIdsPerCode)}。请把这些子节点按原位置重新挂回父节点的 children（upsertElements 时写出父节点完整的 children 数组，不要丢掉 rows/columns 等字段）。"
                : $"All affected IDs: {StudioDiagnosticAggregator.FormatIdList(reg.EditInducedOrphanIds, StudioDiagnosticAggregator.DefaultMaxIdsPerCode)}. Re-add these children to their parent's children at the listed index (when upserting a container, write its FULL children array and keep rows/columns).");
        }

        if (lost)
        {
            sb.AppendLine(_isChinese
                ? $"### 与当前组件相比被删掉的功能 [{StudioGateDiagnosticPolicy.LostFeature}]（用户没有要求删除，请恢复）：{string.Join(", ", reg.LostFeatures.Take(24))}"
                : $"### Features removed vs the current widget [{StudioGateDiagnosticPolicy.LostFeature}] (no removal was requested — restore them): {string.Join(", ", reg.LostFeatures.Take(24))}");
        }

        foreach (string note in infoNotes)
        {
            sb.AppendLine(note);
        }

        string feedback = sb.ToString().TrimEnd();
        if (!string.IsNullOrWhiteSpace(gate.PreflightFeedback))
        {
            feedback += "\n" + gate.PreflightFeedback;
        }

        if (induced)
        {
            return gate with { IsClean = false, HasBlockingFailure = true, HasSoftFailure = false, PreflightFeedback = feedback };
        }

        if (lost)
        {
            return gate with { IsClean = false, HasSoftFailure = !gate.HasBlockingFailure, PreflightFeedback = feedback };
        }

        return gate with { PreflightFeedback = feedback };
    }

    private StudioCandidateScore? GetBaselineScore()
    {
        if (_baselineComputed)
        {
            return _baselineScore;
        }

        _baselineComputed = true;
        if (_isInitialTurn || string.IsNullOrWhiteSpace(_baselineManifestJson))
        {
            return null;
        }

        try
        {
            CustomWidgetCompilerResult compiler = CustomWidgetCompilerPipeline.Compile(
                _baselineManifestJson,
                _baselineLogicJs,
                _baselineLocales,
                sampleDataJson: _existingSampleDataJson,
                cultureName: _language,
                runOnInitDryRun: true,
                normalizeDom: true,
                autoWireCapabilities: true);
            int smoke = compiler.Manifest is not null
                ? StudioBehavioralSmokeVerifier.Verify(
                    compiler.Manifest,
                    compiler.NormalizedManifestJson,
                    _baselineLogicJs,
                    _baselineLocales,
                    _existingSampleDataJson,
                    _language).Count
                : 0;
            StudioGateFacts facts = StudioAiTurnOrchestrator.BuildGateFacts(compiler, smoke, probeBlocking: false, skipResolvedVerticalOverflow: false);
            _baselineScore = StudioCandidateEvaluation.Create(!compiler.HasHardErrors, facts, StudioEditRegressionReport.Empty).Score;
        }
        catch (Exception ex)
        {
            App.Log($"[StudioAI] BaselineScore failed: {ex.GetType().Name}");
            _baselineScore = null;
        }

        return _baselineScore;
    }

    private string Translate(string key, string fallback, params object[] args)
    {
        if (_translate is not null)
        {
            try
            {
                string text = _translate(key, args);
                if (!string.IsNullOrWhiteSpace(text) && !string.Equals(text, key, StringComparison.Ordinal))
                {
                    return text;
                }
            }
            catch
            {
            }
        }

        return args.Length == 0 ? fallback : string.Format(System.Globalization.CultureInfo.InvariantCulture, fallback, args);
    }

    private static string CompactOneLine(string? text, int max)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        string single = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return single.Length <= max ? single : single[..max] + "…";
    }
}
