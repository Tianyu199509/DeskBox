using DeskBox.Models;
using DeskBox.Services;
using DeskBox.Services.Studio;
using Microsoft.UI.Xaml.Controls;

namespace DeskBox.Controls.Studio;

internal sealed partial class StudioGenerationCoordinator
{
    private CancellationTokenSource? _planRun;
    private StudioRequestBudget? _planAllowance;
    private bool _stepApplied;
    private StudioVerification? _stepProof;

    private async Task<StudioWorkPlan> VerifyStepAsync(StudioWorkPlan plan,CancellationToken token,bool checkpoint=true)
    {
        if (plan.Complete || _session.CurrentManifestJson is not {Length:>0} json) return plan.Pause("no_draft");
        var draft=new WidgetPreviewBundle(json,_session.CurrentLogicJs,_session.CurrentLocales);
        var checking=plan.Reviewing(draft.Revision);
        if (checkpoint) _session.SaveWorkPlan(checking);
        string? sample=_session.IsSampleDataMutedInPreview ? null : _session.PreviewSampleDataJson;
        var steps=_stepProof?.Matches(draft,sample,false)==true ? _stepProof.Replay : [];
        var options=new WidgetPreviewPlan(0,0,"light",sample,steps,false,null,draft.Revision,ReviewMatrix:true)
        {
            AutoTest=true, Proposed=steps.Count>0, Brief=_session.BriefMarkdown,
            Goal=WidgetCreationIntent.Read(plan.Active!.Title)
        };
        var result=await WidgetPreviewRunner.RunAsync(draft,options,token);
        token.ThrowIfCancellationRequested();
        if (_session.ActiveRevision!=draft.Revision || checkpoint && !ReferenceEquals(_session.WorkPlan,checking))
            return checking.Pause("revision_changed");
        return checking.Record(draft.Revision,result,json);
    }

    internal async Task ResumePendingWorkAsync(bool verifyOnly=false,string? confirmedRequest=null)
    {
        if (_shell.IsClosed || _session.IsAnyStudioJobRunning || _planRun is not null ||
            _session.WorkPlan is not { Complete:false } initial) return;
        using var runner=new CancellationTokenSource();
        var token=runner.Token;
        var budget=new StudioRequestBudget();
        _planRun=runner;
        _planAllowance=budget;
        _session.IsWorkPlanRunning=true;
        string? target=_session.TargetWidgetId;
        var plan=initial;
        bool SameSession()=>!_shell.IsClosed && _session.TargetWidgetId==target &&
            ReferenceEquals(_planRun,runner) && _session.IsWorkPlanRunning;
        void Save(StudioWorkPlan next)
        {
            plan=next;
            if (SameSession()) _session.SaveWorkPlan(plan);
        }
        try
        {
            _shell.ChatPanel.RefreshInPlaceGenerationChrome(refreshStream: false);
            bool retried=false;
            while (SameSession() && !plan.Complete)
            {
                token.ThrowIfCancellationRequested();
                var active=plan.Active!;
                bool pendingVerification=plan.NeedsLocalCheck(_session.ActiveRevision);
                if (verifyOnly || pendingVerification)
                {
                    if (_session.ActiveRevision is null || _session.ActiveRevision==active.Before)
                    {
                        Save(plan.Pause("no_change"));
                        break;
                    }
                    Save(await VerifyStepAsync(plan,token));
                    if (verifyOnly || plan.Active?.Status=="paused") break;
                    if (plan.Active?.Status=="failed")
                    {
                        if (!plan.CanRepair(retried,budget.Remaining)) break;
                        retried=true;
                    }
                    continue;
                }
                if (budget.Remaining<=0) {Save(plan.Pause("budget"));break;}
                var channel=_session.ResolveEffectiveStudioChannel(out _);
                if (plan.Head!=_session.ActiveRevision && plan.Next>0)
                {
                    // Preserve manual changes between runs. Recheck the current graph before editing it.
                    var prior=plan.Items.Take(plan.Next).ToArray();
                    prior[^1]=prior[^1] with {Status="pending",Before=null};
                    var recheck=await VerifyStepAsync(new StudioWorkPlan(prior),token,checkpoint:false);
                    if (!SameSession()) return;
                    if (!recheck.Complete) {Save(plan.Pause("revision_changed"));break;}
                    Save(plan with { Head=_session.ActiveRevision });
                }
                Save(plan.Begin(_session.ActiveRevision));
                string instruction=plan.Prompt();
                if (!string.IsNullOrWhiteSpace(confirmedRequest))
                    instruction+="\nUser direction (takes precedence over the internal sequence):\n"+confirmedRequest;
                _stepApplied=false;
                _stepProof=null;
                string label=active.Title;
                await BeginGenerationAsync(instruction,label,requestBudget:budget);
                if (!SameSession()) return;
                token.ThrowIfCancellationRequested();
                if (channel==StudioAiChannelKind.AgentMcp || _session.WaitingKind==WaitingKind.AgentMcp)
                {
                    Save(plan.Pause("awaiting_mcp"));
                    break;
                }
                if (!_stepApplied || _session.ActiveRevision==plan.Active!.Before)
                {
                    Save(plan.Pause("no_change"));
                    break;
                }
                Save(await VerifyStepAsync(plan,token));
                if (plan.Active?.Status=="failed")
                {
                    if (!plan.CanRepair(retried,budget.Remaining)) break;
                    retried=true;
                    continue;
                }
                if (plan.Active?.Status=="paused") break;
                retried=false;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { Save(plan.Pause("cancelled")); }
        catch (Exception ex)
        {
            _hostBridge.Log($"[Studio] Work plan paused ({ex.GetType().Name}).");
            Save(plan.Pause("interrupted"));
        }
        finally
        {
            bool active=SameSession();
            _planRun=null;
            _planAllowance=null;
            _stepProof=null;
            _session.IsWorkPlanRunning=false;
            if (active) _shell.ChatPanel.RefreshInPlaceGenerationChrome();
        }
    }
}
