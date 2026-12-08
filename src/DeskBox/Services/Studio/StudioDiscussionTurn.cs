using System.Text;

namespace DeskBox.Services;

public enum StudioTurnIntent
{
    Edit,
    Confirm,
    Answer,
    Propose
}

internal static class StudioDiscussionTurn
{
    internal static string SystemPrompt(StudioTurnIntent intent, string language, bool nativeTools)
    {
        string outcome = intent == StudioTurnIntent.Propose
            ? "Compare the requested design directions in reply. For each, describe what appears on the desktop, the main action, and its trade-off. Return kind=clarify with one single-select questions group: each option.label names a direction and option.value is its self-contained build brief (up to 300 characters). If refining a previous choice, update that direction using the conversation. The user can discuss or select it before building. Omit planChecklist."
            : "Answer the user's question directly with kind=answer. Use kind=unsupported for a verified capability limitation and explain feasible alternatives.";
        string format = nativeTools
            ? "Use read_workspace or inspect_capabilities as needed, then finish_turn."
            : """If capability evidence is missing, output one deskbox-action fenced block containing {"tool":"inspectCapabilities","query":"..."}. To finish, return a JSON object containing kind, reply and optional questions [{header, options:[{label,value}]}].""";
        return $"You are discussing a DeskBox desktop widget. This turn is read-only. Reply in {language}. Base answers on the selected element, current workspace and known capabilities. State uncertainty when evidence is missing. {outcome} {format}";
    }

    internal static string UserPrompt(string message, string? target, string? manifest, string? script,
        string? brief, IReadOnlyList<StudioChatMessage>? history, AiContextBudget budget, string culture)
    {
        bool chinese = CustomWidgetRemotePromptService.IsChineseCulture(culture);
        var prompt = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(brief))
            prompt.AppendLine(brief);
        if (!string.IsNullOrWhiteSpace(target))
            prompt.Append("Selected element: ").AppendLine(target);
        prompt.AppendLine(StudioWorkspaceEngine.BuildManifestPromptSection(manifest, chinese, target, message, contextBudget: budget));
        prompt.AppendLine(StudioWorkspaceEngine.BuildScriptPromptSection(script, chinese, target, message, false, manifest, budget));
        foreach (var turn in StudioContextCompactor.FilterAndClampRecentMessages(history, budget.MaxRecentChatMessages, uiLanguage: culture))
            prompt.Append(turn.Role).Append(": ").AppendLine(turn.Text);
        return prompt.Append("User: ").Append(message).ToString();
    }

    internal static StudioTurnResult Complete(StudioTurnIntent intent, StudioTurnResult result)
    {
        bool proposal = intent == StudioTurnIntent.Propose;
        return result with
        {
            Kind = result.Kind == "unsupported" ? "unsupported"
                : proposal ? "proposal" : "answer",
            ManifestJson = string.Empty,
            ParseResult = null,
            LogicJs = null,
            LogicJsPatchMode = StudioLogicJsPatchMode.KeepExisting,
            ClarifyQuestions = proposal && result.Kind != "unsupported" ? result.ClarifyQuestions : null,
            BriefUpdates = null,
            PlanChecklist = null,
            SampleDataJson = null
        };
    }
}
