using System.Text.Json;

namespace DeskBox.Services;

/// <summary>Optional examples of the promised effect. A model supplies inputs and expectations,
/// never a result, a data source, a stage, or the authority to run anything outside preview.</summary>
internal static class StudioOutcomeChecks
{
    internal const int Limit = WidgetPreviewPlan.StepLimit;

    internal static void WriteSchema(Utf8JsonWriter writer)
    {
        WidgetPreviewPlan.WriteSequence(writer, "checks", Limit,
            "Optional replay of the main workflow. Start at the user entry and test a changed result with real IDs. " +
            WidgetPreviewPlan.AssertionGuide);
    }

    internal static IReadOnlyList<PreviewStep>? Read(string? arguments)
    {
        if (string.IsNullOrWhiteSpace(arguments) || !arguments.Contains("\"checks\"", StringComparison.Ordinal)) return null;
        try
        {
            using var envelope = JsonDocument.Parse(arguments);
            if (envelope.RootElement.ValueKind != JsonValueKind.Object ||
                !envelope.RootElement.TryGetProperty("checks", out var checks) ||
                checks.ValueKind != JsonValueKind.Array || checks.GetArrayLength() is < 2 or > Limit ||
                checks.GetRawText().Length > 12000) return null;
            // Parse only the steps through the regular bounded preview schema. In particular
            // an editor patch or a sample supplied alongside the checks can never take effect.
            using var raw = JsonDocument.Parse("{\"steps\":" + checks.GetRawText() + "}");
            var steps = WidgetPreviewPlan.Parse(raw.RootElement).Steps;
            bool acted = false, outcome = false;
            foreach (var step in steps)
            {
                if (step.Op == "resize") return null;
                if (WidgetScriptAcceptance.IsAction(step.Op)) acted = true;
                if (acted && step.Op == "assert" && (step.Id is null || step.Args.TryGetProperty("text", out _) ||
                    step.Args.TryGetProperty("containsText", out _) || step.Args.TryGetProperty("visibleNumber", out _) ||
                    step.Args.TryGetProperty("changed", out _) || step.Args.TryGetProperty("enabled", out _) || step.Args.TryGetProperty("tableTotal", out _) ||
                    (step.Args.TryGetProperty("visible", out _) && !steps.Any(a => a.Op != "assert" && a.Id == step.Id))))
                    outcome = true;
            }
            return outcome ? steps : null;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException or FormatException or OverflowException)
        {
            // Malformed model evidence cannot invalidate a valid draft or disable host inference.
        }
        return null;
    }

    internal static WidgetPreviewPlan? Replay(WidgetPreviewPlan? explicitTest, IReadOnlyList<PreviewStep>? proposed,
        string? sample, bool dark)
    {
        if (explicitTest is { Steps.Count: > 0 } || proposed is not { Count: > 0 }) return explicitTest;
        return new WidgetPreviewPlan(0, 0, dark ? "dark" : "light", sample, proposed, false, null, null)
            { Proposed = true };
    }
}
