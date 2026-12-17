using System.Text;

namespace DeskBox.Services;

public enum StudioTurnIntent
{
    Edit,
    Confirm,
    Answer,
    Propose,
    Interpret
}

internal static class StudioDiscussionTurn
{
    internal static string SystemPrompt(StudioTurnIntent intent, string language, bool nativeTools)
    {
        string focus = intent == StudioTurnIntent.Propose
            ? "The user is exploring alternatives. Offer concrete, distinct directions, respecting any requested count."
            : "Answer the latest question directly. Choose the form that best serves it. Design advice may include alternatives.";
        string format = nativeTools
            ? "Use read_workspace or inspect_capabilities only when a fact requires it. Deliver the complete answer in finish_turn."
            : """For missing capability evidence use one deskbox-action fenced block containing {"tool":"inspectCapabilities","query":"..."}. Otherwise answer in one JSON object with kind, reply and optional questions.""";
        return $"""
            You are the DeskBox workshop assistant. This turn is read-only. Discuss possibilities freely, never edit or claim to have changed the widget. Use {language}.
            {focus} {format} Answer with kind=answer, or unsupported for a verified limitation with feasible alternatives.
            Use a single delivery channel: when using finish_turn, put the answer in reply and choices, not a second rendition in assistant content.
            The user sees reply and your optional choice cards. Include the actual advice, not a completion report or reference to an unseen artifact.
            When the user asks for alternatives, always deliver selectable choices in one questions group with header and options. Each label is a distinct short title. Each value is the visible, self-contained description of that direction: what appears, how it works and its trade-off. Choose the number and style to fit the request. Use reply for context, comparison or recommendation. Avoid repeating the cards verbatim.
            A choice or number alone continues the discussion. Explain the selected option. Do not ask for a configuration checklist or invent new alternatives unless useful. Preserve the numbering of the referenced group. If options are refined or combined, describe the result without building it. Suggestions are optional follow-ups, never the answer. Omit planChecklist and internal work notes.
            """;
    }

    internal static bool HasOptions(StudioChatMessage? message) =>
        message is { Role:"assistant", Kind:"answer" or "proposal" or "unsupported", ClarifyQuestions.Count:>0 };

    internal static int Count(IReadOnlyList<StudioClarifyQuestionSpec>? questions) =>
        questions?.Sum(q=>q.Options.Count) ?? 0;

    // Only visible prose outside the transport envelope can supplement a finish payload.
    // Never read reasoning, tool results or code from a proposed workspace mutation.
    internal static string MergeVisible(string? visible, string? reply)
    {
        string answer=reply?.Trim() ?? "";
        string text=visible?.Trim() ?? "";
        if (text.Length==0) return answer;
        StudioTurnResponseParser.ExtractTaggedFencedBlocks(text,out string outside);
        text=outside.Trim();
        if (text.Length==0 || text.StartsWith('{') || text.StartsWith('[') ||
            text.Contains("~~~",StringComparison.Ordinal) || text.Contains("```" ,StringComparison.Ordinal) ||
            text.Contains("<think",StringComparison.OrdinalIgnoreCase) ||
            text.Contains("<tool",StringComparison.OrdinalIgnoreCase) ||
            text.Contains("\"tool_calls\"",StringComparison.Ordinal) ||
            text.Contains("\"schemaVersion\"",StringComparison.Ordinal)) return answer;
        if (answer.Contains(text,StringComparison.Ordinal)) return answer;
        if (text.Contains(answer,StringComparison.Ordinal)) return text;
        if (SubstantiallySame(text,answer)) return text.Length>=answer.Length ? text : answer;
        return text+"\n\n"+answer;
    }

    // Compare local character sequences rather than language-dependent words. Small
    // strings need an exact match above: their differences can change the entire answer.
    private static bool SubstantiallySame(string first,string second)
    {
        static HashSet<int> Phrases(string source)
        {
            var found=new HashSet<int>();
            int a=-1,b=-1;
            foreach (var rune in source.EnumerateRunes())
            {
                if (!Rune.IsLetterOrDigit(rune)) continue;
                int c=Rune.ToUpperInvariant(rune).Value;
                if (a>=0) found.Add(HashCode.Combine(a,b,c));
                a=b;
                b=c;
                if (found.Count>=32768) break;
            }
            return found;
        }
        if (Math.Min(first.Length,second.Length)<80) return false;
        var left=Phrases(first);
        var right=Phrases(second);
        if (Math.Min(left.Count,right.Count)<48) return false;
        int common=left.Count(right.Contains);
        return common>=0.72*Math.Min(left.Count,right.Count) && common>=0.48*Math.Max(left.Count,right.Count);
    }

    internal static string UserPrompt(string message, string? target, string? manifest, string? script,
        string? brief, IReadOnlyList<StudioChatMessage>? history, AiContextBudget budget, string culture)
    {
        var prompt = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(brief)) prompt.AppendLine(brief[..Math.Min(2400,brief.Length)]);
        if (!string.IsNullOrWhiteSpace(target)) prompt.Append("Selected element: ").AppendLine(target);
        if (!string.IsNullOrWhiteSpace(manifest))
        {
            var workspace = new StudioWorkspaceEngine(manifest, script);
            prompt.AppendLine(workspace.ReadWorkspace(new StudioReadWorkspaceRequest("overview")));
            if (DeskBox.Models.CustomWidgetManifestParser.Parse(manifest).Manifest is {} model)
            {
                var types = model.EnumerateAllNodes().GroupBy(node=>node.Type).Select(group=>$"{group.Key} x{group.Count()}");
                prompt.Append("Components in the current draft: ").AppendLine(string.Join(", ",types));
            }
            prompt.AppendLine("Use read_workspace for specific nodes or handlers only if needed.");
        }
        prompt.Append(StudioConversation.Context(history, budget.MaxRecentChatMessages));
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
            // The routing choice controls permission, never the presence of visible options.
            ClarifyQuestions = result.ClarifyQuestions,
            BriefUpdates = null,
            PlanChecklist = null,
            ExecutionSteps = [],
            Verification = null,
            SampleDataJson = null
        };
    }
}
