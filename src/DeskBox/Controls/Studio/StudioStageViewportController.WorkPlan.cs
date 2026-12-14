using DeskBox.Services;
using DeskBox.Services.Studio;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DeskBox.Controls.Studio;

internal sealed partial class StudioStageViewportController
{
    internal void OpenWorkPlan(string? request=null) => _=StudioUiPrimitives.SafeInvokeAsync(_shell,"WorkPlan",()=>ShowWorkPlanAsync(request));

    private async Task ShowWorkPlanAsync(string? request)
    {
        if (_shell.IsClosed || _shell.IsDialogOpen || _session.IsAnyStudioJobRunning) return;
        string T(string key)=>_loc.T("CustomWidget.Workshop.Plan."+key);
        var previous=_session.WorkPlan;
        string? target=_session.TargetWidgetId;
        string? revision=_session.ActiveRevision;
        var seed=previous?.Items.Select(s=>s.Title).ToArray() ?? [];
        if (seed.Length==0 && !string.IsNullOrWhiteSpace(request)) seed=StudioWorkPlan.Split(request);
        if (seed.Length==0) seed=_session.CurrentBrief.NextSteps.Take(StudioWorkPlan.Limit).ToArray();
        if (seed.Length==0)
            seed=_session.ChatMessages.LastOrDefault(m=>m.Kind is "clarify" or "proposal" && m.PlanChecklist.Count>0 && !m.IsSuperseded)?
                .PlanChecklist.Take(StudioWorkPlan.Limit).ToArray()??[];
        bool external=_session.ResolveEffectiveStudioChannel(out _)==StudioAiChannelKind.AgentMcp;
        var list=new TextBox
        {
            AcceptsReturn=true,MaxHeight=196,MinHeight=102,MaxLength=5000,TextWrapping=TextWrapping.Wrap,
            Text=string.Join(Environment.NewLine,seed),PlaceholderText=T("Hint")
        };
        ScrollViewer.SetVerticalScrollBarVisibility(list,ScrollBarVisibility.Auto);
        var report=new TextBlock { FontSize=12, TextWrapping=TextWrapping.Wrap,IsTextSelectionEnabled=true };
        var summary=new TextBlock {FontSize=12,TextWrapping=TextWrapping.Wrap,Text=external ? T("External") : T("Limit")};
        var tools=new StackPanel {Orientation=Orientation.Horizontal,Spacing=8};
        var split=new Button {Content=T("Split")};
        var save=new Button {Content=_loc.T("CustomWidget.Workshop.Footer.Save")};
        var verify=new Button {Content=T("Verify")};
        var planOnly=new Button {Content=T("Ask"),Visibility=external?Visibility.Collapsed:Visibility.Visible};
        tools.Children.Add(split);
        tools.Children.Add(save);
        tools.Children.Add(verify);
        var body=new StackPanel { Width=454,Spacing=10,Children={
            new TextBlock {Text=T("Hint"),TextWrapping=TextWrapping.Wrap},list,tools,planOnly,
            new ScrollViewer {MaxHeight=140,Content=report},summary }};
        var dialog=new ContentDialog
        {
            XamlRoot=_shell.ShellRootGrid.XamlRoot,RequestedTheme=StudioUiPrimitives.GetStudioExplicitTheme(_shell),
            Title=T("Title"),Content=body,PrimaryButtonText=T("RunOne"),SecondaryButtonText=external?"":T("RunAll"),
            CloseButtonText=_loc.T("Common.Cancel")
        };
        if (Application.Current.Resources.TryGetValue("DefaultContentDialogStyle",out var style) && style is Style dialogStyle)
            dialog.Style=dialogStyle;
        StudioWorkPlan? edited=null;
        string? action=null;
        void Refresh()
        {
            var lines=list.Text.ReplaceLineEndings("\n").Split('\n');
            try { edited=previous?.Revise(lines,revision)??StudioWorkPlan.Create(lines,revision); }
            catch(ArgumentException) { edited=null; }
            bool ready=edited is {Complete:false};
            dialog.IsPrimaryButtonEnabled=dialog.IsSecondaryButtonEnabled=ready;
            save.IsEnabled=edited is not null || previous is not null && string.IsNullOrWhiteSpace(list.Text);
            verify.IsEnabled=edited?.Active is { Attempts:>0 } current && revision!=null && revision!=current.Before;
            planOnly.IsEnabled=!string.IsNullOrWhiteSpace(list.Text) && previous is not {Complete:false};
            report.Text=edited is null ? T("Hint") : string.Join("\n",edited.Items.Select((step,i)=>
            {
                string label=step.Status switch { "passed"=>"✓","failed"=>"!","paused"=>"Ⅱ",_=>"○" };
                string receipt=step.Status=="passed" ? _loc.Format("CustomWidget.Workshop.Creative.Verified",step.Assertions) :
                    step.Reason??"";
                return $"{label}  {i+1}. {step.Title}"+(receipt.Length==0?"":"\n    "+receipt);
            }));
            if (edited is not null && edited.Head!=revision && edited.Next>0)
                report.Text+="\n"+T("Changed");
        }
        list.TextChanged+=(_,_)=>Refresh();
        split.Click+=(_,_)=>list.Text=string.Join(Environment.NewLine,StudioWorkPlan.Split(list.Text));
        save.Click+=(_,_)=>{action="save";dialog.Hide();};
        verify.Click+=(_,_)=>{action="verify";dialog.Hide();};
        planOnly.Click+=(_,_)=>{action="plan";dialog.Hide();};
        Refresh();
        _shell.IsDialogOpen=true;
        ContentDialogResult answer;
        try { answer=await dialog.ShowAsync(); }
        finally { _shell.IsDialogOpen=false; }
        if (_shell.IsClosed || _session.IsAnyStudioJobRunning || target!=_session.TargetWidgetId ||
            revision!=_session.ActiveRevision || !ReferenceEquals(previous,_session.WorkPlan)) return;
        if (action=="plan")
        {
            await _shell.Generation.BeginGenerationAsync(list.Text,planOnly:true);
            return;
        }
        if (action is null && answer==ContentDialogResult.None) return;
        _session.SaveWorkPlan(edited);
        _shell.ChatPanel.RefreshSuggestionChips();
        if (action=="save") return;
        await _shell.Generation.RunWorkPlanAsync(answer==ContentDialogResult.Secondary,verifyOnly:action=="verify");
    }
}
