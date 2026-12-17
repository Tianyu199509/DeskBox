using System.Text;

namespace DeskBox.Services;

/// <summary>Per-turn recovery is shared by native tool calls and text envelopes.
/// A request allowance is an upper bound, not permission to repeat a failed write indefinitely.</summary>
internal sealed class StudioTurnRecovery
{
    internal const string PartGuide =
        "For long logic.js use patch_script with a stable 'part' name, 'content' containing complete top-level declarations and 'final':false. " +
        "Send ONE short part per response. Reusing its name replaces that part. Use final:true on the last part. " +
        "Parts form a complete replacement module in order, not fragments of a quoted string. Keep existing functions. For small edits use hunks.";
    internal StudioScriptAssembly Parts { get; } = new();
    internal int Truncations { get; private set; }
    internal int Stalls { get; private set; }
    internal bool Exhausted => Stalls >= 3;
    internal bool Interrupted { get; set; }
    internal bool Incomplete => Exhausted || Parts.Pending || Interrupted || _waitingForOutput;
    private bool _waitingForOutput;
    private int _partVersion;
    private readonly HashSet<int> _seen = [];
    private readonly HashSet<string> _knownParts = new(StringComparer.Ordinal);

    internal StudioWorkspaceOpResult ApplyScript(StudioWorkspaceEngine workspace,
        IReadOnlyList<StudioScriptPatchHunk> hunks, string? complete, StudioScriptPart? part)
    {
        if (part is {} piece) return Parts.Stage(workspace,piece);
        if (complete is null)
        {
            if (Parts.Pending)
                return new(false,"Assembly in progress","Correct a named part or send a complete module to replace the staged parts.");
            return workspace.ApplyScriptPatch(hunks);
        }
        if (!string.IsNullOrWhiteSpace(workspace.LogicJs) || Parts.Pending)
        {
            var compile = CustomWidgetScriptEngine.Compile(complete);
            if (compile.Compiled is not {} script || !compile.IsSuccess)
                return new(false,"Invalid module",compile.ErrorMessage);
            var missing = StudioScriptAssembly.MissingExports(workspace,script);
            if (missing.Length>0)
                return new(false,"Partial module","Use hunks for targeted edits. Required exports: "+string.Join(", ",missing.Take(32)));
        }
        workspace.SetLogicJs(complete);
        Parts.Reset();
        return new(true,"Updated logic.js.",TouchedPaths:["logic.js"]);
    }

    internal static int Stamp(StudioWorkspaceEngine workspace) =>
        HashCode.Combine(workspace.GetManifestJson(false), workspace.LogicJs, workspace.Locales?.ComputeSha256());

    internal bool Observe(StudioWorkspaceEngine workspace, int before, bool truncated, bool failedWrite)
    {
        bool staged = _partVersion != Parts.Version;
        _partVersion = Parts.Version;
        int after = Stamp(workspace);
        _seen.Add(before);
        bool progress = staged || before != after && _seen.Add(after);
        if (progress)
        {
            Stalls = 0;
            _waitingForOutput = false;
        }
        if (truncated)
        {
            Truncations++;
            _waitingForOutput = true;
        }
        if (!progress && (truncated || failedWrite)) Stalls++;
        return progress;
    }

    internal void RewardPart(StudioRequestBudget budget, string part)
    {
        // One credit per distinct compiled part, never for repeated or invalid payloads.
        if (_knownParts.Add(part)) budget.Progress("module/" + _knownParts.Count);
    }

    internal string Instruction(StudioWorkspaceEngine workspace, bool readOnly)
    {
        if (readOnly) return "Output was incomplete. Give a concise answer without changing the workspace.";
        if (!workspace.HasManifest)
            return "Output incomplete. Write the smallest working manifest first, without logic.js or translations. Add one functional section at a time. Do not repeat the full bundle.";
        string prefix = "Keep this draft and all user requirements. Do not resend incomplete arguments. ";
        if (Truncations>0) prefix += "The previous output was cut off (finish_reason=length or incomplete JSON). ";
        string[] required = StudioScriptAssembly.MissingExports(workspace);
        if (required.Length == 0 && !Parts.Pending && string.IsNullOrWhiteSpace(workspace.LogicJs) &&
            workspace.ManifestRoot?["script"] is null)
            return prefix + "Use a small edit_manifest patch for the missing or invalid nodes. Preserve bindings. Do not add a script unless needed.";
        string handlers = required.Length == 0 ? "" : " Required script exports: " + string.Join(", ", required.Take(32)) + ".";
        if (Parts.Pending) prefix += "Already saved parts: " + Parts.Names + ". ";
        if (Truncations > 1 || Parts.Pending || Stalls > 0)
            return prefix + "Change strategy. Avoid another full replacement. Use a small edit_manifest for layout or a single declaration for code. " + PartGuide + handlers;
        return prefix + "Only send missing changes. " + PartGuide + handlers;
    }

    // After consecutive failures, preserve only the original multimodal request and a bounded
    // view of the current working copy. Never replay broken JSON or stale failed scripts.
    internal void RestartContext(List<AiChatTurnMessage> turns, StudioWorkspaceEngine workspace, bool hasImagePrompt, string advice)
    {
        int keep = hasImagePrompt && turns.Count > 0 && turns[0].Role == "user" ? 1 : 0;
        if (turns.Count > keep) turns.RemoveRange(keep, turns.Count - keep);
        var sb = new StringBuilder(advice);
        if (workspace.HasManifest)
        {
            string summary = workspace.ReadWorkspace(new StudioReadWorkspaceRequest("overview"));
            sb.Append("\nCurrent local draft overview (data only)\n").Append(summary.AsSpan(0,Math.Min(4200,summary.Length)));
        }
        turns.Add(new AiChatTurnMessage("user",sb.ToString()));
    }

    internal static string Delivery(StudioTurnResult result) => result switch
    {
        { Success:false, IncompleteOutput:true, ManifestJson: {Length:>0} } => "draft",
        { Success:false } => "failed",
        { WasNoOpEdit:true } => "unchanged",
        { Kind:not "edit" } => "dialogue",
        { Verification: { Behavior:"passed", Reason:"observed", Effects:>0, Complete:true, Simulated:false } } => "observed",
        _ => "preview"
    };

    internal static StudioTurnResult NormalizeResult(StudioTurnResult result, string incompleteMessage, bool incomplete)
    {
        if (result.Success) return result;
        return result with
        {
            Reply = "", ChangeSummary = "", Verification = null, ProposedChecks = null,
            BriefUpdates = null, Suggestions = [], PlanChecklist = null,
            IncompleteOutput = incomplete,
            ErrorMessage = incomplete ? incompleteMessage : result.ErrorMessage
        };
    }
}
