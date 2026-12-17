using DeskBox.Models;

namespace DeskBox.Services;

internal sealed partial class StudioAiTurnOrchestrator
{
    /// <summary>
    /// Collects Studio gate facts from a compiler result: policy-blocking codes (grid collisions, render overlap…),
    /// soft groups (compiler-actionable soft diagnostics + Studio-reported extras such as orphans), orphan IDs and
    /// static overflow. Shared by the live gate and the pre-turn baseline score.
    /// </summary>
    internal static StudioGateFacts BuildGateFacts(
        CustomWidgetCompilerResult compiler,
        int smokeErrorCount,
        bool probeBlocking,
        bool skipResolvedVerticalOverflow)
    {
        var blocking = new List<(string?, string?, string?, string?)>();
        var soft = new List<(string?, string?, string?, string?)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var orphanIds = new List<string>();

        void Route(CustomWidgetCompilerDiagnostic d)
        {
            if (!seen.Add($"{d.Code}|{d.Path}|{d.Message}"))
            {
                return;
            }

            if (skipResolvedVerticalOverflow &&
                string.Equals(d.Code, StudioGateDiagnosticPolicy.VerticalOverflow, StringComparison.Ordinal))
            {
                return;
            }

            if (string.Equals(d.Code, StudioGateDiagnosticPolicy.OrphanElement, StringComparison.Ordinal) &&
                StudioDiagnosticAggregator.ExtractSubjectId(d.Path, d.Message) is { } orphanId)
            {
                orphanIds.Add(orphanId);
            }

            var item = ((string?)d.Code, (string?)d.Path, (string?)d.Message, d.SuggestedPrompt);
            if (d.IsBlocking || StudioGateDiagnosticPolicy.IsBlocking(d.Code))
            {
                blocking.Add(item);
            }
            else
            {
                soft.Add(item);
            }
        }

        foreach (CustomWidgetCompilerDiagnostic d in compiler.ActionableSoftDiagnostics)
        {
            Route(d);
        }

        foreach (CustomWidgetCompilerDiagnostic d in compiler.SoftDiagnostics)
        {
            if (d.IsBlocking || StudioGateDiagnosticPolicy.IsBlocking(d.Code) || StudioGateDiagnosticPolicy.IsAdditionalSoft(d.Code))
            {
                Route(d);
            }
        }

        int overflow = skipResolvedVerticalOverflow ? 0 : Math.Max(0, compiler.HealthReport?.VerticalOverflowPx ?? 0);
        return new StudioGateFacts(
            HardErrorCount: compiler.HardDiagnostics.Count + (compiler.Manifest is null ? 1 : 0),
            SmokeErrorCount: smokeErrorCount,
            ProbeBlocking: probeBlocking,
            BlockingGroups: StudioDiagnosticAggregator.Aggregate(blocking),
            SoftGroups: StudioDiagnosticAggregator.Aggregate(soft),
            OrphanIds: orphanIds,
            OverflowPx: overflow);
    }

    /// <summary>Facts for a structurally invalid candidate (hard errors only; no compile-time soft data).</summary>
    internal static StudioGateFacts BuildStructuralFacts(StudioTurnResult candidate)
    {
        IReadOnlyList<CustomWidgetValidationDiagnostic> diags = candidate.ParseResult?.Diagnostics ?? [];
        int hard = diags.Count(static d => d.IsError);
        if (candidate.ParseResult?.Manifest is null)
        {
            hard = Math.Max(1, hard);
        }

        var orphanIds = diags
            .Where(static d => string.Equals(d.Code, StudioGateDiagnosticPolicy.OrphanElement, StringComparison.Ordinal))
            .Select(static d => StudioDiagnosticAggregator.ExtractSubjectId(d.Path, d.Message))
            .Where(static id => !string.IsNullOrWhiteSpace(id))
            .Select(static id => id!)
            .ToList();
        return StudioGateFacts.Empty with { HardErrorCount = hard, OrphanIds = orphanIds };
    }

    /// <summary>
    /// Aggregated "all validation diagnostics" block (complete coverage, bounded length) used in repair feedback so
    /// every code reaches the model — the localized repair snippet only details the first few diagnostics.
    /// </summary>
    internal static string BuildAggregatedValidationBlock(IReadOnlyList<CustomWidgetValidationDiagnostic> diagnostics, bool isChinese)
    {
        if (diagnostics.Count <= 4)
        {
            return string.Empty;
        }

        IReadOnlyList<StudioAggregatedDiagnostic> groups = StudioDiagnosticAggregator.Aggregate(
            diagnostics
                .OrderByDescending(static d => d.IsError)
                .Select(static d => ((string?)(d.Code ?? (d.IsError ? "validation.error" : "validation.warning")), (string?)d.Path, (string?)d.Message, (string?)null)));
        string body = StudioDiagnosticAggregator.Format(groups);
        return string.IsNullOrWhiteSpace(body)
            ? string.Empty
            : (isChinese ? $"### 全部校验诊断（按类型聚合，共 {diagnostics.Count} 条）\n" : $"### All validation diagnostics (aggregated by code, {diagnostics.Count} total)\n") + body;
    }

    internal static string FormatTurnDoneQualitySuffix(StudioTurnGateOutcome? outcome) =>
        outcome is null
            ? " residualBlocking=0"
            : $" residualBlocking={outcome.ResidualBlocking} worseThanBaseline={outcome.WorseThanBaseline} rollbacks={outcome.Rollbacks} autoFixes={outcome.DeterministicFixes.Count} sizeReverted={outcome.SizeGrowthReverted}";

    internal static string BuildStudioUserPromptForTurn(
        string userMessage,
        string? currentManifestJson,
        string? briefMarkdown,
        IReadOnlyList<StudioChatMessage>? recentMessages,
        CustomWidgetHealthReport? healthReport,
        string? targetNodePath,
        string? preferredEmoji,
        bool allowSampleData,
        string effectiveLanguage,
        IReadOnlyList<string>? pinnedCapabilityIds,
        string? currentLogicJs,
        bool isCapsuleViewport,
        CustomWidgetLocaleCatalog? currentLocales,
        int defaultWidgetWidth,
        int defaultWidgetHeight,
        bool useNativeTools,
        string? existingSampleDataJson,
        AiContextBudget budget,
        string? runtimeTraceSummary,
        IReadOnlySet<string>? alreadyInjectedCapabilityIds,
        int referenceImageCount = 0, bool? directLocal = null, bool compactTools = false)
    {
        if (!string.IsNullOrWhiteSpace(currentManifestJson) &&
            StudioContextCompactor.IsSyntheticRepairOrSystemPrompt(userMessage))
        {
            string slimPrompt = StudioContextCompactor.BuildSlimRepairUserPrompt(
                userMessage,
                currentManifestJson,
                briefMarkdown,
                recentMessages,
                healthReport,
                targetNodePath,
                effectiveLanguage,
                currentLogicJs,
                currentLocales,
                defaultWidgetWidth,
                defaultWidgetHeight,
                existingSampleDataJson,
                budget,
                runtimeTraceSummary);
            if (referenceImageCount > 0)
            {
                bool isZh = CustomWidgetRemotePromptService.IsChineseCulture(effectiveLanguage);
                slimPrompt = $"{slimPrompt}\n\n{CustomWidgetTemplates.BuildReferenceImageTranslationGuideBlock(referenceImageCount, isZh)}";
            }

            return slimPrompt;
        }

        return CustomWidgetTemplates.BuildStudioCoCreationUserPrompt(
            userMessage,
            currentManifestJson,
            briefMarkdown,
            recentMessages,
            healthReport,
            targetNodePath,
            preferredEmoji,
            allowSampleData,
            effectiveLanguage,
            pinnedCapabilityIds,
            currentLogicJs: currentLogicJs,
            isCapsuleViewport: isCapsuleViewport,
            currentLocales: currentLocales,
            defaultWidgetWidth: defaultWidgetWidth,
            defaultWidgetHeight: defaultWidgetHeight,
            useNativeTools: useNativeTools,
            sampleDataJson: existingSampleDataJson,
            contextBudget: budget,
            runtimeTraceSummary: runtimeTraceSummary,
            alreadyInjectedCapabilityIds: alreadyInjectedCapabilityIds,
            referenceImageCount: referenceImageCount, localCreation: directLocal, compactTools: compactTools);
    }
}
