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
    private string PlanLabel(string name)=>_loc.T("CustomWidget.Workshop.Plan."+name);

    private async Task<StudioWorkPlan> VerifyStepAsync(StudioWorkPlan plan,CancellationToken token,bool checkpoint=true)
    {
        if (plan.Complete || _session.CurrentManifestJson is not {Length:>0} json) return plan.Pause("no_draft");
        var draft=new WidgetPreviewBundle(json,_session.CurrentLogicJs,_session.CurrentLocales);
        var checking=plan.Reviewing(draft.Revision);
        if (checkpoint) _session.SaveWorkPlan(checking);
        var options=new WidgetPreviewPlan(0,0,"light",_session.PreviewSampleDataJson,[],false,null,draft.Revision,
            ReviewMatrix:true) { AutoTest=true,Brief=_session.BriefMarkdown,Goal=WidgetCreationIntent.Read(plan.Active!.Title) };
        var result=await WidgetPreviewRunner.RunAsync(draft,options,token);
        token.ThrowIfCancellationRequested();
        if (_session.ActiveRevision!=draft.Revision || checkpoint && !ReferenceEquals(_session.WorkPlan,checking))
            return checking.Pause("revision_changed");
        return checking.Record(draft.Revision,result,json);
    }

    internal async Task RunWorkPlanAsync(bool continuous,bool verifyOnly=false,string? confirmedRequest=null)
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
                        if (!plan.CanRepair(continuous,retried,budget.Remaining)) break;
                        retried=true;
                    }
                    else if (!continuous) break;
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
                    instruction+="\nConfirmed requirements (use for context, implement only the current step):\n"+confirmedRequest;
                confirmedRequest=null;
                _stepApplied=false;
                string label=_loc.Format("CustomWidget.Workshop.Plan.Progress",plan.Next+1,plan.Items.Count)+" · "+active.Title;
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
                    if (!plan.CanRepair(continuous,retried,budget.Remaining)) break;
                    retried=true;
                    continue;
                }
                if (!continuous || plan.Active?.Status=="paused") break;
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
            _session.IsWorkPlanRunning=false;
            if (active)
            {
                _shell.ChatPanel.RefreshInPlaceGenerationChrome();
                _shell.ChatPanel.RefreshSuggestionChips();
                if (!_session.IsInPlaceGenerating)
                {
                    string message=_loc.Format("CustomWidget.Workshop.Plan.Progress",plan.Next,plan.Items.Count);
                    if (!plan.Complete) message+=" · "+plan.Active!.Title;
                    _shell.ShowPageMessage(plan.Complete?InfoBarSeverity.Success:InfoBarSeverity.Informational,
                        PlanLabel(plan.Complete?"Done":"Paused"),message,null);
                }
            }
        }
    }
}
