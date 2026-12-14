using System.Text.Json.Nodes;
using DeskBox.Controls.WidgetContents;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.Services.Studio;
using DeskBox.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Controls.Primitives;

namespace DeskBox.Controls.Studio;

internal sealed partial class StudioStageViewportController
{
    internal void OpenVisualEditor()=>_=StudioUiPrimitives.SafeInvokeAsync(_shell,"VisualEditor",() => { EditLayout(); return Task.CompletedTask; });

    private void EditLayout()
    {
        if (IsManualEditing || _shell.IsDialogOpen || _shell.IsClosed || _session.IsAnyStudioJobRunning) return;
        bool blank=string.IsNullOrWhiteSpace(_session.CurrentManifestJson);
        if (blank && _session.IsEditMode) return;
        string T(string key)=>_loc.T("CustomWidget.Workshop.Editor."+key);
        string? target=_session.TargetWidgetId;
        var source=blank?WidgetVisualEdit.Blank(_loc.T("Common.NewWidget")):
            new WidgetPreviewBundle(_session.CurrentManifestJson!,_session.CurrentLogicJs,_session.CurrentLocales);
        string current=source.Manifest;
        var edit=new WidgetVisualEdit(source);
        var manifest=CustomWidgetManifestParser.Parse(current).Manifest!;
        string selected=edit.Root;
        string SourceId(string path)
        {
            string id=StudioManifestInspector.FindManifestNodeByPath(manifest,path)?.Id??path.TrimStart('#');
            if (manifest.ComponentOrigins?.TryGetValue(id,out var origin)==true) id=origin.InstanceId;
            return edit.Node(id) is not null ? id : edit.Root;
        }
        if (_session.SelectedTargetNode is { } picked) selected=SourceId(picked.NodePath);
        bool building=false,closed=false;
        string Label(string id) => DescribeElement(edit, id);
        string title = blank ? _loc.T("Common.NewWidget") :
            (_nameText?.Text ?? manifest.ResolveLocalizedName(_loc.CurrentCultureName));
        var view = new EditorView(_loc.T, title, blank);
        var play = view.Try;
        var done = view.Done;
        if (blank) ShowPreviewPage(justLoaded: false, startBlank: true);
        if (_stageViewbox is not { } preview || _showEditor is null) return;
        var original = preview.Child;
        CustomWidgetViewModel? vm=null;
        CustomWidgetContent? content=null;
        WidgetPreviewBundle? candidate=null;
        var undo=new List<(JsonObject Graph,string Selected)>();
        var redo=new List<(JsonObject Graph,string Selected)>();
        void DisposeFrame()
        {
            preview.Child=null;
            content?.Dispose();
            vm?.Dispose();
            content=null;
            vm=null;
        }
        void Render()
        {
            if (closed || building) return;
            done.IsEnabled=false;
            candidate=null;
            try
            {
                var draft=edit.Build(null);
                DisposeFrame();
                int width=manifest.DefaultSize.Width;
                int height=manifest.DefaultSize.Height;
                vm=new CustomWidgetViewModel(new WidgetConfig {Id="__editor_"+Guid.NewGuid().ToString("N"),
                    WidgetKind=WidgetKind.Custom,Width=width,Height=height},_loc,isPreviewOnly:true,dispatcherQueue:_shell.DispatcherQueue)
                { IsUntrustedStagePreview=true,PreviewRuntime=new WidgetPreviewRuntime(),AllowPreviewHostStandIns=false };
                vm.ApplyPreviewBundle(draft.Manifest,draft.Logic,draft.Locales,preserveRuntimeData:false);
                if (_session.PreviewSampleDataJson is {Length:>0} sample) vm.ApplyPreviewSampleDataJson(sample);
                content=new CustomWidgetContent(vm) {IsNodeSelectionEnabled=play.IsChecked!=true,SelectedNodePath=play.IsChecked==true || selected==edit.Root ? null : "#"+selected};
                content.NodePicked+=node=>
                {
                    string next=SourceId(node.NodePath);
                    if (!closed) Select(next, false);
                };
                var frame=_shell.PreviewTheme.CreateWidgetFrame(vm.Manifest.Icon??"✨",vm.Manifest.ResolveLocalizedName(_loc.CurrentCultureName),
                    content,new CustomWidgetSizeSpec {Width=width,Height=height},true,out _,out _,
                    existingWidgetId:target,previewTheme:_widgetFrame?.ActualTheme);
                preview.Child=frame;
                candidate=draft;
                done.IsEnabled = !blank || edit.Children(edit.Root).Length > 0;
                view.Notice(play.IsChecked == true ? BuilderLabel("Testing") : "");
            }
            catch(Exception ex)
            {
                view.Notice(CreativeLabel("Unavailable"));
                _hostBridge.Log($"[Editor] Invalid draft ({ex.GetType().Name}).");
            }
        }
        var debounce=new DispatcherTimer { Interval=TimeSpan.FromMilliseconds(140) };
        Expander? advanced = null, design = null, bindings = null;
        Action? refreshLibrary = null;
        void RefreshRail()
        {
            view.Undo.IsEnabled = undo.Count > 0;
            view.Redo.IsEnabled = redo.Count > 0;
            view.Selection.Text = Label(selected);
            refreshLibrary?.Invoke();
        }

        void RefreshGraph(string id, bool keepMode)
        {
            Select(edit.Node(id) is null ? edit.Root : id, keepMode);
            Render();
        }
        void Travel(List<(JsonObject Graph,string Selected)> from,List<(JsonObject Graph,string Selected)> to)
        {
            if (closed || from.Count==0) return;
            debounce.Stop();
            to.Add((edit.Document.DeepClone().AsObject(),selected));
            var saved=from[^1];
            from.RemoveAt(from.Count-1);
            edit.Restore(saved.Graph);
            RefreshGraph(saved.Selected,true);
        }
        void Remember(JsonObject graph,string id)
        {
            if (JsonNode.DeepEquals(graph,edit.Document)) return;
            if (undo.Count>=24) undo.RemoveAt(0);
            undo.Add((graph,id));
            redo.Clear();
        }
        void Change(Func<string> task,bool keepMode)
        {
            if(closed||building) return;
            debounce.Stop();
            var before=edit.Document.DeepClone().AsObject();
            string old=selected;
            try
            {
                string chosen=task();
                edit.Build(null);
                Remember(before,old);
                RefreshGraph(chosen,keepMode);
                }
            catch(Exception ex)
            {
                edit.Restore(before);
                Render();
                view.Notice(BuilderLabel("Invalid"));
                _hostBridge.Log($"[Editor] Operation rejected ({ex.GetType().Name}).");
            }
        }
        debounce.Tick+=(_,_)=>{debounce.Stop();Render();RefreshRail();};
        void Update(Action action)
        {
            if (building || closed) return;
            debounce.Stop();
            done.IsEnabled=false;
            candidate=null;
            try
            {
                var before=edit.Document.DeepClone().AsObject();
                action();
                Remember(before,selected);
                debounce.Start();
            }
            catch (ArgumentException) { view.Notice(CreativeLabel("Unavailable")); }
        }
        void Select(string next, bool keepMode)
        {
            if (closed) return;
            bool different = selected != next;
            selected = next;
            if (content is not null && play.IsChecked != true) content.SelectedNodePath = selected == edit.Root ? null : "#" + selected;
            if (!keepMode) view.ShowProperties();
            BuildFields(keepMode && !different);
            RefreshRail();
        }

        void BuildFields(bool preserveSections)
        {
            if (closed || building) return;
            building = true;
            try
            {
                var fields = view.Fields;
                fields.Children.Clear();
                string id = selected;
                var node = edit.Node(id)!;
                string type = node["type"]!.ToString();
                var common = new EditorFields();
                var extra = new EditorFields();
                var appearance = new EditorFields();

                Expander Section(string label, FrameworkElement child, Expander? previous)
                {
                    var section = new Expander
                    {
                        Header = label,
                        HorizontalAlignment = HorizontalAlignment.Stretch,
                        HorizontalContentAlignment = HorizontalAlignment.Stretch,
                        Content = child,
                        IsExpanded = preserveSections && previous?.IsExpanded == true
                    };
                    fields.Children.Add(section);
                    return section;
                }
                ComboBox Choice(string[] values, string? active, Action<string?> onChange, bool locked = false)
                {
                    string[] labels = [_loc.T("Weather.Layout.Auto"), ..values.Select(EditorValue)];
                    int index = Array.IndexOf(values, active);
                    if (index < 0 && active is not null) labels[0] = active;
                    var combo = new ComboBox { ItemsSource = labels, SelectedIndex = index + 1, IsEnabled = !locked, MinWidth = 0 };
                    combo.SelectionChanged += (_, _) =>
                    {
                        if (!building && !closed && combo.SelectedIndex >= 0)
                            onChange(combo.SelectedIndex == 0 ? null : values[combo.SelectedIndex - 1]);
                    };
                    return combo;
                }

                foreach (string key in new[] { "text", "icon" })
                {
                    if (!WidgetVisualEdit.Supports(type, key) || key == "text" && node["text"] is null) continue;
                    bool bound = WidgetVisualEdit.Bound(node, key);
                    var text = new TextBox
                    {
                        Text = bound ? BuilderLabel("Bind") : node[key]?.ToString() ?? "",
                        IsReadOnly = bound, MaxLength = 1024, TextWrapping = TextWrapping.Wrap, MaxHeight = 88
                    };
                    if (bound) ToolTipService.SetToolTip(text, node[key]?.ToString());
                    else text.TextChanged += (_, _) => Update(() => edit.Set(id, key, text.Text));
                    common.Add(T(key), text, wide: key == "text");
                }
                foreach (var (key, choices) in WidgetVisualEdit.Fields)
                {
                    if (!WidgetVisualEdit.Supports(type, key)) continue;
                    var targetFields = key is "horizontalAlignment" or "verticalAlignment" or "margin" ? extra : common;
                    targetFields.Add(T(key), Choice(choices, node[WidgetVisualEdit.ActualKey(node, key)]?.ToString(),
                        value => Update(() => edit.Set(id, key, value)), WidgetVisualEdit.Bound(node, key)));
                }
                foreach (string key in new[] { "fontSize", "width", "height", "collapseBelow" })
                {
                    if (!WidgetVisualEdit.Supports(type, key)) continue;
                    var input = new NumberBox
                    {
                        Minimum = key == "fontSize" ? 10 : 1, Maximum = key == "fontSize" ? 96 : 1200,
                        PlaceholderText = node[key]?.ToString() ?? _loc.T("Weather.Layout.Auto"),
                        SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact, IsEnabled = !WidgetVisualEdit.Bound(node, key)
                    };
                    if (int.TryParse(node[key]?.ToString(), out int number)) input.Value = number;
                    input.ValueChanged += (_, args) => Update(() => edit.Set(id, key,
                        double.IsNaN(args.NewValue) ? null : JsonValue.Create((int)Math.Round(args.NewValue))));
                    (key == "fontSize" ? common : extra).Add(T(key), input);
                }
                if (common.Panel.Children.Count > 0) fields.Children.Add(common.Panel);
                else if (extra.Panel.Children.Count == 0)
                    fields.Children.Add(new TextBlock { Text = T("Component"), TextWrapping = TextWrapping.Wrap });
                if (extra.Panel.Children.Count > 0 && common.Panel.Children.Count == 0)
                    fields.Children.Add(extra.Panel);
                else if (extra.Panel.Children.Count > 0)
                    advanced = Section(UX("SizeAndAlignment"), extra.Panel, advanced);

                var presets = WidgetVisualEdit.Presets.Keys.ToArray();
                var preset = new ComboBox
                {
                    ItemsSource = presets.Select(EditorValue).ToList(),
                    PlaceholderText = _loc.T("Settings.Density.Custom"),
                    SelectedIndex = Array.IndexOf(presets, edit.MatchingPreset())
                };
                preset.SelectionChanged += (_, _) =>
                {
                    if (building || closed || preset.SelectedIndex < 0) return;
                    string name = presets[preset.SelectedIndex];
                    if (edit.MatchingPreset() == name) return;
                    Update(() => edit.Preset(name));
                    _shell.DispatcherQueue.TryEnqueue(() =>
                    {
                        if (!closed && preset.IsLoaded && selected == id) BuildFields(true);
                    });
                };
                appearance.Add(T("preset"), preset, wide: true);
                foreach (string key in WidgetVisualEdit.DesignKeys)
                {
                    appearance.Add(T(key), Choice(CustomWidgetDesign.Choices[key], edit.Document["design"]?[key]?.ToString(), value =>
                    {
                        Update(() => edit.Design(key, value));
                        building = true;
                        try { preset.SelectedIndex = Array.IndexOf(presets, edit.MatchingPreset()); }
                        finally { building = false; }
                    }));
                }
                design = Section(UX("WidgetLook"), appearance.Panel, design);

                var data = new StackPanel { Spacing = 8 };
                bindings = Section(BuilderLabel("Bindings"), data, bindings);
                void PopulateBindings()
                {
                    if (!closed && data.Children.Count == 0)
                        BuildBindingFields(data, edit, id, task => Change(task, true));
                }
                bindings.Expanding += (_, _) => PopulateBindings();
                if (bindings.IsExpanded) PopulateBindings();
            }
            finally { building = false; }
        }

        refreshLibrary = BindEditorLibrary(view, edit, () => selected, () => content,
            id => Select(id, false), task => Change(task, false));
        view.Undo.Click += (_, _) => Travel(undo, redo);
        view.Redo.Click += (_, _) => Travel(redo, undo);
        play.Click+=(_,_)=>Render();
        void CloseEditor()
        {
            if (closed) return;
            closed=true;
            debounce.Stop();
            DisposeFrame();
            preview.Child=original;
            _acceptEditor=null;
            _hasManualChanges=null;
            _cancelEditor=null;
            _travelEditor=null;
            _showEditor?.Invoke(null);
            _refreshStageZoomBadgeAction?.Invoke();
        }
        void Cancel()
        {
            CloseEditor();
            if (blank && !_shell.IsClosed) _shell.StartGallery.ShowStartPage(_session.StartDraftIdea);
        }
        bool Accept(bool returnToChat)
        {
            if (closed || _shell.IsClosed) return false;
            debounce.Stop();
            if (candidate is null) Render();
            if (candidate is null || (returnToChat && !done.IsEnabled)) return false;
            if (edit.Changes().Count == 0) { CloseEditor(); return true; }
            if (_session.TargetWidgetId!=target || _session.IsAnyStudioJobRunning ||
                (blank ? !string.IsNullOrWhiteSpace(_session.CurrentManifestJson) :
                _session.CurrentManifestJson is not { } now ||
                new WidgetPreviewBundle(now,_session.CurrentLogicJs,_session.CurrentLocales).Revision!=source.Revision))
            {
                view.Notice(CreativeLabel("Conflict"));
                return false;
            }
            _session.AddRevision(candidate.Manifest,UX("Edit")+" · "+Label(selected),isAiChange:false,source:"manual",
                logicJs:candidate.Logic,hasExplicitLogicJs:true,locales:candidate.Locales,hasExplicitLocales:true);
            CloseEditor();
            _session.PersistActiveDraftIfDirty();
            if (!returnToChat) return true;
            if (blank) ShowPreviewPage(justLoaded:true);
            else ApplyLivePreviewUpdateInPlace();
            _shell.ChatPanel.RefreshTargetNodePillChrome();
            return true;
        }
        _acceptEditor=Accept;
        _hasManualChanges=()=>edit.Changes().Count > 0;
        _cancelEditor=CloseEditor;
        _travelEditor=step=>{ if (step<0) Travel(undo,redo); else Travel(redo,undo); };
        done.Click += (_, _) =>
        {
            if (closed || _shell.IsClosed || !done.IsEnabled) return;
            Accept(returnToChat: true);
        };
        view.Cancel.Click += (_, _) => Cancel();
        try
        {
            _showEditor(view.Surface);
            Select(selected,true);
            Render();
        }
        catch
        {
            Cancel();
            throw;
        }
    }

    private string EditorValue(string token)
    {
        string key="CustomWidget.Workshop.Editor.Option."+token;
        var text=_loc.T(key);
        return text==key?token:text;
    }
}
