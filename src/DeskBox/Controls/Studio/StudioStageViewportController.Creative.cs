using DeskBox.Controls.WidgetContents;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.Services.Studio;
using DeskBox.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace DeskBox.Controls.Studio;

internal sealed partial class StudioStageViewportController
{
    private string CreativeLabel(string name) => _loc.T("CustomWidget.Workshop.Creative."+name);

    private IEnumerable<MenuFlyoutItemBase> CreativeActions()
    {
        var tasks=new MenuFlyoutItem {Text=_loc.T("CustomWidget.Workshop.Plan.Title"),Icon=new FontIcon {Glyph="\uE9D5"}};
        tasks.Click+=(_,_)=>OpenWorkPlan(_shell.ChatPanel.RefineTextBox?.Text);
        yield return tasks;
        foreach (string command in new[] {"Designs","Combine","Update"})
        {
            if (command=="Update" && !HasOfficialUpdate()) continue;
            var item=new MenuFlyoutItem { Text=CreativeLabel(command) };
            item.Click+=(_,_)=>OpenCreative(command);
            yield return item;
        }
    }

    private bool HasOfficialUpdate()
    {
        if (_session.CurrentManifestJson is not { Length: > 0 } json) return false;
        try
        {
            var root = System.Text.Json.Nodes.JsonNode.Parse(json);
            string? id = (root?["forkedFromId"] ?? root?["id"])?.ToString();
            string? version = (root?["forkedFromVersion"] ?? root?["version"])?.ToString();
            if (id is null || !id.StartsWith("deskbox.", StringComparison.Ordinal) ||
                !Version.TryParse(version, out var installed)) return false;
            return CustomWidgetRemoteCatalogService.Shared.GetMergedOfficialTemplates().Any(card =>
                !card.RequiresClientUpgrade && (card.Id == id || card.ManifestId == id) &&
                Version.TryParse(card.Version, out var available) && available > installed);
        }
        catch (System.Text.Json.JsonException) { return false; }
    }

    internal void OpenCreative(string mode="Designs") =>
        _=StudioUiPrimitives.SafeInvokeAsync(_shell,"CreativePreview",()=>CreativePreviewAsync(mode));

    private async Task CreativePreviewAsync(string mode)
    {
        if (_shell.IsClosed || _shell.IsDialogOpen || _session.IsAnyStudioJobRunning ||
            _session.CurrentManifestJson is not {Length:>0} raw) return;
        var source=new WidgetPreviewBundle(raw,_session.CurrentLogicJs,_session.CurrentLocales);
        string? target=_session.TargetWidgetId;
        string? revision=_session.Revisions.ElementAtOrDefault(_session.RevisionIndex)?.RevisionId;
        string brief=_session.BriefMarkdown;
        var choices=new List<(string Label,Func<CancellationToken,Task<WidgetPreviewBundle>> Resolve)>();
        void Add(string label,WidgetPreviewBundle draft)=>choices.Add((label,_=>Task.FromResult(draft)));
        Add(CreativeLabel("Original"),source);
        void Warn(string reason)=>_shell.ShowPageMessage(InfoBarSeverity.Warning,CreativeLabel(mode),reason,null);
        if (mode=="Designs")
        {
            foreach (var choice in WidgetDesignOptions.Generate(source,brief))
                Add(CreativeLabel(choice.Kind),choice.Bundle);
        }
        else if (mode=="Combine")
        {
            foreach (var other in _hostBridge.GetCustomWidgetInstances().Where(i=>i.Id!=target))
                choices.Add((other.Name,_=>
                {
                    string json=StudioManifestInspector.TryReadWidgetManifest(other.Id)??throw new InvalidDataException();
                    var additional=new WidgetPreviewBundle(json,StudioManifestInspector.TryReadWidgetLogicJs(other.Id),
                        StudioManifestInspector.TryReadWidgetLocales(other.Id));
                    return Task.FromResult(WidgetRemix.Combine(source,additional,brief));
                }));
            foreach (var card in CustomWidgetRemoteCatalogService.Shared.GetMergedOfficialTemplates().Where(c=>
                !c.RequiresClientUpgrade && (c.PackageRequired || (c.ManifestJson is {Length:>0} manifest &&
                    WidgetRemix.CanEmbed(new(manifest,c.LogicJs,c.Locales))))))
                choices.Add(("★ "+card.ResolveDisplayName(_loc),async token=>
                {
                    var additional=await CustomWidgetRemoteCatalogService.Shared.OpenMarketTemplateAsync(card.Id,token)
                        ?? throw new InvalidDataException();
                    return WidgetRemix.Combine(source,WidgetRemix.From(additional),brief);
                }));
        }
        else
        {
            var merged=await WidgetRemix.UpdateAsync(source,brief,CancellationToken.None);
            if (_shell.IsClosed || _shell.IsDialogOpen) return;
            if (merged is null) { Warn(CreativeLabel("NoUpdate")); return; }
            if (merged.Conflicts.Count>0)
            {
                Warn(CreativeLabel("Conflict")+"\n"+string.Join("\n",merged.Conflicts.Take(6)));
                return;
            }
            Add(CreativeLabel("Update")+" · "+merged.Version,merged.Draft);
        }
        if (choices.Count==1) { Warn(CreativeLabel("Unavailable")); return; }

        var selector=new ComboBox { HorizontalAlignment=HorizontalAlignment.Stretch,ItemsSource=choices.Select(c=>c.Label).ToList() };
        var sizes=new ComboBox { Width=110,ItemsSource=new[]{"280 DIP","480 DIP"},SelectedIndex=1 };
        var controls=new Grid { ColumnSpacing=10 };
        controls.ColumnDefinitions.Add(new ColumnDefinition());
        controls.ColumnDefinitions.Add(new ColumnDefinition {Width=GridLength.Auto});
        controls.Children.Add(selector);
        Grid.SetColumn(sizes,1);
        controls.Children.Add(sizes);
        var host=new Viewbox {Height=310,Stretch=Stretch.Uniform,StretchDirection=StretchDirection.DownOnly};
        var info=new TextBlock { TextWrapping=TextWrapping.Wrap,FontSize=12,MaxLines=4 };
        var busy=new ProgressBar {IsIndeterminate=true};
        var panel=new StackPanel {Spacing=12,Width=480,Children={controls,host,busy,info}};
        var dialog=new ContentDialog
        {
            XamlRoot=_shell.ShellRootGrid.XamlRoot,RequestedTheme=StudioUiPrimitives.GetStudioExplicitTheme(_shell),
            Title=CreativeLabel(mode),Content=panel,PrimaryButtonText=CreativeLabel("Apply"),IsPrimaryButtonEnabled=false,
            CloseButtonText=_loc.T("Common.Cancel")
        };
        if (Application.Current.Resources.TryGetValue("DefaultContentDialogStyle",out var resource) && resource is Style style)
            dialog.Style=style;
        CancellationTokenSource? pending=null;
        WidgetPreviewBundle? selected=null;
        CustomWidgetViewModel? model=null;
        CustomWidgetContent? content=null;
        int epoch=0;
        void Release()
        {
            host.Child=null;
            content?.Dispose();
            model?.Dispose();
            content=null;
            model=null;
        }
        async Task RefreshAsync()
        {
            int index=selector.SelectedIndex;
            if (index<0) return;
            int current=++epoch;
            pending?.Cancel();
            pending?.Dispose();
            pending=new CancellationTokenSource();
            var ct=pending.Token;
            dialog.IsPrimaryButtonEnabled=false;
            busy.Visibility=Visibility.Visible;
            info.Text=CreativeLabel("Checking");
            selected=null;
            Release();
            try
            {
                var choice=await choices[index].Resolve(ct);
                if (current!=epoch || _shell.IsClosed) return;
                int width=sizes.SelectedIndex==0 ? 280 : 480;
                int height=Math.Clamp(CustomWidgetManifestParser.Parse(choice.Manifest).Manifest?.DefaultSize.Height??300,160,560);
                var vm=new CustomWidgetViewModel(new WidgetConfig {Id="__design_"+Guid.NewGuid().ToString("N"),
                    WidgetKind=WidgetKind.Custom,Width=width,Height=height},_loc,
                    isPreviewOnly:true,dispatcherQueue:_shell.DispatcherQueue)
                    { PreviewRuntime=new WidgetPreviewRuntime(), IsUntrustedStagePreview=true, AllowPreviewHostStandIns=false };
                model=vm;
                vm.ApplyPreviewBundle(choice.Manifest,choice.Logic,choice.Locales,preserveRuntimeData:false);
                if (_session.PreviewSampleDataJson is {Length:>0} sample) vm.ApplyPreviewSampleDataJson(sample);
                content=new CustomWidgetContent(vm);
                host.Child=_shell.PreviewTheme.CreateWidgetFrame(vm.Manifest.Icon??"✨",
                    vm.Manifest.ResolveLocalizedName(_loc.CurrentCultureName),content,
                    new CustomWidgetSizeSpec {Width=width,Height=height},true,out _,out _);
                if (index==0) { info.Text=CreativeLabel("Original"); return; }
                var plan=new WidgetPreviewPlan(width,height,"light",_session.PreviewSampleDataJson,[],false,null,null,
                    ReviewMatrix:true) {AutoTest=true,Brief=brief,VisitPages=mode=="Designs" && choices[index].Label==CreativeLabel("pages")};
                var check=await WidgetPreviewRunner.RunAsync(choice,plan,ct);
                if (current!=epoch || _shell.IsClosed) return;
                bool ok=WidgetDesignOptions.Verified(check);
                info.Text=ok ? _loc.Format("CustomWidget.Workshop.Creative.Verified",check["assertions"]?.ToString()??"0")
                    : CreativeLabel("Unavailable")+" "+check["failure"]?.ToString();
                if (ok) selected=choice;
                dialog.IsPrimaryButtonEnabled=ok;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception ex)
            {
                if (current==epoch) info.Text=CreativeLabel("Unavailable");
                _hostBridge.Log($"[Studio] Creative option failed ({ex.GetType().Name}).");
            }
            finally { if (current==epoch) busy.Visibility=Visibility.Collapsed; }
        }
        selector.SelectionChanged+=(_,_)=>_ = RefreshAsync();
        sizes.SelectionChanged+=(_,_)=>_ = RefreshAsync();
        dialog.Opened+=(_,_)=>selector.SelectedIndex=1;
        _shell.IsDialogOpen=true;
        ContentDialogResult answer;
        try { answer=await dialog.ShowAsync(); }
        finally
        {
            epoch++;
            pending?.Cancel();
            pending?.Dispose();
            Release();
            _shell.IsDialogOpen=false;
        }
        if (answer!=ContentDialogResult.Primary || selected is null || _shell.IsClosed) return;
        if (_session.TargetWidgetId!=target || _session.Revisions.ElementAtOrDefault(_session.RevisionIndex)?.RevisionId!=revision ||
            _session.CurrentManifestJson is not { } now ||
            new WidgetPreviewBundle(now,_session.CurrentLogicJs,_session.CurrentLocales).Revision!=source.Revision ||
            _session.IsAnyStudioJobRunning ||
            WidgetEditConstraints.Check(_session.BriefMarkdown,raw,source.Logic,selected.Manifest,selected.Logic) is not null)
        {
            Warn(CreativeLabel("Conflict"));
            return;
        }
        _session.AddRevision(selected.Manifest,CreativeLabel(mode)+" · "+choices[selector.SelectedIndex].Label,
            isAiChange:false,source:"creative",logicJs:selected.Logic,hasExplicitLogicJs:true,
            locales:selected.Locales,hasExplicitLocales:true);
        _session.PersistActiveDraftIfDirty();
        ShowPreviewPage(justLoaded:true);
    }
}
