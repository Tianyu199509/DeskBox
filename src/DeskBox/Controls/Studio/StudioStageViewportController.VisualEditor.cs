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
        string[] ids=edit.Elements.Select(kv=>kv.Key).ToArray();
        string Label(string id) => DescribeElement(edit, id);
        if (blank) ShowPreviewPage(justLoaded:false, startBlank:true);
        if (_stageViewbox is not { } preview || _showEditor is null) return;
        var original = preview.Child;
        var fields = new StackPanel { Spacing=10 };
        var status = new TextBlock
        {
            TextWrapping=TextWrapping.Wrap, FontSize=12, MaxLines=3, Text=T("Hint"),
            Foreground=StudioUiPrimitives.ThemeBrush(_shell,"TextFillColorSecondaryBrush")
        };
        var selection = new ComboBox { ItemsSource=ids.Select(Label).ToList(), HorizontalAlignment=HorizontalAlignment.Stretch };
        AutomationProperties.SetName(selection,BuilderLabel("Tree"));
        var play = new ToggleButton { Content=BuilderLabel("Try"), MinWidth=64, Height=32 };
        var modes = new CommunityToolkit.WinUI.Controls.Segmented { SelectionMode=ListViewSelectionMode.Single, Height=32 };
        foreach (string caption in new[]{T("Node"),_loc.T("Settings.Nav.Appearance"),T("Order"),BuilderLabel("Bindings")})
            modes.Items.Add(new CommunityToolkit.WinUI.Controls.SegmentedItem { Content=caption });
        modes.SelectedIndex=0;
        WidgetSegmentedStyleHelper.ApplyNeutralPointerStates(modes);
        var tree = new StackPanel {Spacing=8};
        var components = new Expander { Header=BuilderLabel("Components"), IsExpanded=blank, HorizontalAlignment=HorizontalAlignment.Stretch };
        var layers = new Expander { Header=BuilderLabel("Tree"), HorizontalAlignment=HorizontalAlignment.Stretch };
        var filter = new TextBox { PlaceholderText=UX("FindControl") };
        AutomationProperties.SetName(filter,UX("FindControl"));
        filter.TextChanged+=(_,_) => (filter.Tag as Action)?.Invoke();
        var toolbar = new Grid();
        toolbar.Children.Add(tree);
        play.HorizontalAlignment=HorizontalAlignment.Right;
        toolbar.Children.Add(play);
        var sections = new StackPanel
        {
            Spacing=10,
            Children={components,layers,selection,modes,fields}
        };
        var scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility=ScrollBarVisibility.Auto, HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled,
            Content=sections, Padding=new Thickness(0,0,14,8)
        };
        var surface = new Grid { RowSpacing=10 };
        foreach (var height in new[]{GridLength.Auto,new GridLength(1,GridUnitType.Star),GridLength.Auto})
            surface.RowDefinitions.Add(new RowDefinition { Height=height });
        surface.Children.Add(toolbar);
        Grid.SetRow(scroll,1);
        surface.Children.Add(scroll);
        var done = new Button { Content=_loc.T("Common.Done"),MinWidth=80, HorizontalAlignment=HorizontalAlignment.Stretch };
        if (Application.Current.Resources.TryGetValue("AccentButtonStyle", out var resource) && resource is Style accent)
            done.Style=accent;
        var cancel = new Button { Content=_loc.T("Common.Cancel"),MinWidth=80 };
        var footer = new Grid { ColumnSpacing=12 };
        footer.ColumnDefinitions.Add(new ColumnDefinition());
        footer.ColumnDefinitions.Add(new ColumnDefinition {Width=GridLength.Auto});
        var actions = new StackPanel {Orientation=Orientation.Horizontal, Spacing=8, Children={cancel,done}};
        footer.Children.Add(status);
        Grid.SetColumn(actions,1);
        footer.Children.Add(actions);
        Grid.SetRow(footer,2);
        surface.Children.Add(footer);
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
                content=new CustomWidgetContent(vm) {IsNodeSelectionEnabled=play.IsChecked!=true,SelectedNodePath=play.IsChecked==true?null:"#"+selected};
                content.NodePicked+=node=>
                {
                    string next=SourceId(node.NodePath);
                    if (!closed && next!=selected)
                    {
                        Select(next,false);
                        selection.StartBringIntoView();
                    }
                };
                var frame=_shell.PreviewTheme.CreateWidgetFrame(vm.Manifest.Icon??"✨",vm.Manifest.ResolveLocalizedName(_loc.CurrentCultureName),
                    content,new CustomWidgetSizeSpec {Width=width,Height=height},true,out _,out _,
                    existingWidgetId:target,previewTheme:_widgetFrame?.ActualTheme);
                preview.Child=frame;
                candidate=draft;
                done.IsEnabled=true;
                status.Text=BuilderLabel(play.IsChecked==true?"Testing":"Drag");
            }
            catch(Exception ex)
            {
                status.Text=CreativeLabel("Unavailable");
                _hostBridge.Log($"[Editor] Invalid draft ({ex.GetType().Name}).");
            }
        }
        var debounce=new DispatcherTimer { Interval=TimeSpan.FromMilliseconds(140) };
        void RefreshRail()=>BuildTreeRail(tree,components,layers,filter,edit,selected,()=>content,id=>Select(id,true),
            task=>Change(task,false),()=>Travel(undo,redo),()=>Travel(redo,undo),undo.Count>0,redo.Count>0,status);
        void RefreshGraph(string id,bool keepMode)
        {
            ids=edit.Elements.Select(p=>p.Key).ToArray();
            building=true;
            selection.ItemsSource=ids.Select(Label).ToList();
            building=false;
            Select(edit.Node(id) is null?edit.Root:id,keepMode);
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
                status.Text=BuilderLabel("Applied")+" · "+Label(chosen);
            }
            catch(Exception ex)
            {
                edit.Restore(before);
                Render();
                status.Text=BuilderLabel("Invalid");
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
            catch (ArgumentException) { status.Text=CreativeLabel("Unavailable"); }
        }
        void Select(string next,bool keepMode)
        {
            selected=next;
            if (content is not null && play.IsChecked!=true) content.SelectedNodePath="#"+selected;
            building=true;
            selection.SelectedIndex=Array.IndexOf(ids,selected);
            if (!keepMode) modes.SelectedIndex=0;
            building=false;
            BuildFields();
            RefreshRail();
        }
        void Row(string label,FrameworkElement control)
        {
            var row=new Grid {ColumnSpacing=12};
            row.ColumnDefinitions.Add(new ColumnDefinition {Width=new GridLength(120)});
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.Children.Add(new TextBlock {Text=label,FontSize=14,VerticalAlignment=VerticalAlignment.Center,TextWrapping=TextWrapping.Wrap});
            AutomationProperties.SetName(control,label);
            Grid.SetColumn(control,1);
            control.HorizontalAlignment=HorizontalAlignment.Stretch;
            row.Children.Add(control);
            fields.Children.Add(row);
        }
        void Choice(string key,string[] values,string? active,Action<string?> onChange,bool locked=false)
        {
            string[] labels=[_loc.T("Weather.Layout.Auto"),..values.Select(EditorValue)];
            int index=Array.IndexOf(values,active);
            if (index<0 && active is not null) labels[0]=active;
            var combo=new ComboBox {ItemsSource=labels,SelectedIndex=index+1,IsEnabled=!locked,MinWidth=0};
            combo.SelectionChanged+=(_,_)=>{ if (combo.SelectedIndex>=0) onChange(combo.SelectedIndex==0?null:values[combo.SelectedIndex-1]); };
            Row(T(key),combo);
        }
        void BuildFields()
        {
            if (closed || building) return;
            building=true;
            try
            {
                fields.Children.Clear();
                string id=selected;
                var node=edit.Node(id)!;
                string type=node["type"]!.ToString();
                if (modes.SelectedIndex==3) BuildBindingFields(fields,edit,id,task=>Change(task,true));
                else if (modes.SelectedIndex==1)
                {
                    var presets=WidgetVisualEdit.Presets.Keys.ToArray();
                    var preset=new ComboBox
                    {
                        ItemsSource=presets.Select(EditorValue).ToList(),
                        PlaceholderText=_loc.T("Settings.Density.Custom"),
                        SelectedIndex=Array.IndexOf(presets,edit.MatchingPreset())
                    };
                    preset.SelectionChanged+=(_,_) =>
                    {
                        if (building || closed || preset.SelectedIndex<0) return;
                        Update(()=>edit.Preset(presets[preset.SelectedIndex]));
                        BuildFields();
                    };
                    Row(T("preset"),preset);
                    foreach (string key in WidgetVisualEdit.DesignKeys)
                        Choice(key,CustomWidgetDesign.Choices[key],edit.Document["design"]?[key]?.ToString(),value=>
                        {
                            Update(()=>edit.Design(key,value));
                            building=true;
                            try { preset.SelectedIndex=Array.IndexOf(presets,edit.MatchingPreset()); }
                            finally { building=false; }
                        });
                }
                else if (modes.SelectedIndex==2)
                {
                    string parent=id;
                    if (id!=edit.Root && StudioManifestInspector.TryGetParentNodePath(edit.Document,"#"+id,out string path))
                        parent=path.TrimStart('#');
                    string[] children=edit.Children(parent);
                    bool allowed=children.Length>1 && edit.Node(parent)?["type"]?.ToString() is "Stack" or "Grid" or "Card" or "Wrap" or "Tabs";
                    fields.Children.Add(new TextBlock {Text=allowed?T("Drag"):T("NoOrder"),FontSize=12,TextWrapping=TextWrapping.Wrap});
                    if (!allowed) return;
                    var rows=children.ToList();
                    var list=new StackPanel {Spacing=0};
                    var handles=new List<Border>();
                    var captions=new List<TextBlock>();
                    var accent=StudioUiPrimitives.ThemeBrush(_shell,"AccentFillColorDefaultBrush");
                    var transparent=new SolidColorBrush(Microsoft.UI.Colors.Transparent);
                    int currentRow=Math.Max(0,rows.IndexOf(id));
                    int dragging=-1;
                    double startY=0;
                    const int rowHeight=40;
                    void Paint(int destination=-1)
                    {
                        for(int i=0;i<handles.Count;i++)
                        {
                            captions[i].Text="≡   "+Label(rows[i]);
                            handles[i].BorderBrush=i==destination || i==currentRow ? accent : transparent;
                            handles[i].BorderThickness=i==destination && destination!=currentRow ?
                                new Thickness(0,destination<currentRow?2:0,0,destination>currentRow?2:0) : new Thickness(3,0,0,0);
                            handles[i].Opacity=dragging==i ? 0.75 : 1;
                        }
                    }
                    void FocusRow(int index)
                    {
                        currentRow=index;
                        selected=rows[index];
                        building=true;
                        selection.SelectedIndex=Array.IndexOf(ids,selected);
                        building=false;
                        if (content is not null) content.SelectedNodePath="#"+selected;
                        Paint();
                    }
                    void Move(int to)
                    {
                        if (to<0 || to>=rows.Count || currentRow==to) { Paint();return; }
                        string item=rows[currentRow];
                        rows.RemoveAt(currentRow);
                        rows.Insert(to,item);
                        FocusRow(to);
                        Update(()=>edit.Reorder(parent,rows));
                    }
                    int Destination(double y)=>Math.Clamp((int)Math.Floor(y/rowHeight),0,rows.Count-1);
                    for(int i=0;i<rows.Count;i++)
                    {
                        int index=i;
                        var caption=new TextBlock { VerticalAlignment=VerticalAlignment.Center,TextTrimming=TextTrimming.CharacterEllipsis };
                        var row=new Border {Height=rowHeight,Padding=new Thickness(9,0,6,0),Background=transparent,
                            Child=caption,ManipulationMode=Microsoft.UI.Xaml.Input.ManipulationModes.None};
                        row.PointerPressed+=(_,args)=>
                        {
                            var point=args.GetCurrentPoint(list);
                            if (closed || dragging>=0 || !point.Properties.IsLeftButtonPressed || !row.CapturePointer(args.Pointer)) return;
                            dragging=index;
                            startY=point.Position.Y;
                            FocusRow(index);
                            args.Handled=true;
                        };
                        row.PointerMoved+=(_,args)=>
                        {
                            if (dragging!=index) return;
                            Paint(Destination(args.GetCurrentPoint(list).Position.Y));
                            args.Handled=true;
                        };
                        row.PointerReleased+=(_,args)=>
                        {
                            if (dragging!=index) return;
                            double y=args.GetCurrentPoint(list).Position.Y;
                            dragging=-1;
                            row.ReleasePointerCapture(args.Pointer);
                            Move(Math.Abs(y-startY)<5?index:Destination(y));
                            args.Handled=true;
                        };
                        row.PointerCaptureLost+=(_,_)=>{if(dragging==index) { dragging=-1;Paint(); }};
                        captions.Add(caption);
                        handles.Add(row);
                        list.Children.Add(row);
                    }
                    Paint();
                    fields.Children.Add(new ScrollViewer { Content=list,MaxHeight=220,VerticalScrollBarVisibility=ScrollBarVisibility.Auto });
                    var actions=new StackPanel {Orientation=Orientation.Horizontal,Spacing=8};
                    foreach (int offset in new[] {-1,1})
                    {
                        var button=new Button {Content=_loc.T(offset<0?"Widget.Stack.MoveUp":"Widget.Stack.MoveDown")};
                        button.Click+=(_,_)=>Move(currentRow+offset);
                        actions.Children.Add(button);
                    }
                    fields.Children.Add(actions);
                }
                else
                {
                    foreach (string key in new[]{"text","icon"})
                    {
                        if (!WidgetVisualEdit.Supports(type,key) || key=="text" && node["text"] is null) continue;
                        var text=new TextBox { Text=node[key]?.ToString()??"",IsReadOnly=WidgetVisualEdit.Bound(node,key),MaxLength=1024,
                            TextWrapping=TextWrapping.Wrap,MaxHeight=88 };
                        text.TextChanged+=(_,_)=>Update(()=>edit.Set(id,key,text.Text));
                        Row(T(key),text);
                    }
                    foreach (var (key,choices) in WidgetVisualEdit.Fields)
                        if (WidgetVisualEdit.Supports(type,key))
                            Choice(key,choices,node[WidgetVisualEdit.ActualKey(node,key)]?.ToString(),
                                value=>Update(()=>edit.Set(id,key,value)),WidgetVisualEdit.Bound(node,key));
                    foreach (string key in new[]{"fontSize","width","height","collapseBelow"})
                    {
                        if (!WidgetVisualEdit.Supports(type,key)) continue;
                        var input=new NumberBox { Minimum=key=="fontSize"?10:1,Maximum=key=="fontSize"?96:1200,
                            PlaceholderText=node[key]?.ToString()??_loc.T("Weather.Layout.Auto"),
                            SpinButtonPlacementMode=NumberBoxSpinButtonPlacementMode.Compact,IsEnabled=!WidgetVisualEdit.Bound(node,key) };
                        if (int.TryParse(node[key]?.ToString(),out int number)) input.Value=number;
                        input.ValueChanged+=(_,args)=>Update(()=>edit.Set(id,key,double.IsNaN(args.NewValue)?null:JsonValue.Create((int)Math.Round(args.NewValue))));
                        Row(T(key),input);
                    }
                    if (fields.Children.Count==0) fields.Children.Add(new TextBlock {Text=T("Component"),TextWrapping=TextWrapping.Wrap});
                }
            }
            finally {building=false;}
        }
        selection.SelectionChanged+=(_,_)=>{ if(!closed && !building && selection.SelectedIndex>=0) Select(ids[selection.SelectedIndex],true); };
        modes.SelectionChanged+=(_,_)=>BuildFields();
        play.Click+=(_,_)=>Render();
        void CloseEditor()
        {
            if (closed) return;
            closed=true;
            debounce.Stop();
            DisposeFrame();
            preview.Child=original;
            _acceptEditor=null;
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
        bool Accept()
        {
            if (closed || _shell.IsClosed) return false;
            debounce.Stop();
            if (candidate is null) Render();
            if (candidate is null) return false;
            if (edit.Changes().Count==0 && !blank) { CloseEditor(); return true; }
            if (_session.TargetWidgetId!=target || _session.IsAnyStudioJobRunning ||
                (blank ? !string.IsNullOrWhiteSpace(_session.CurrentManifestJson) :
                _session.CurrentManifestJson is not { } now ||
                new WidgetPreviewBundle(now,_session.CurrentLogicJs,_session.CurrentLocales).Revision!=source.Revision))
            {
                status.Text=CreativeLabel("Conflict");
                return false;
            }
            _session.AddRevision(candidate.Manifest,UX("Edit")+" · "+Label(selected),isAiChange:false,source:"manual",
                logicJs:candidate.Logic,hasExplicitLogicJs:true,locales:candidate.Locales,hasExplicitLocales:true);
            CloseEditor();
            _session.PersistActiveDraftIfDirty();
            if (blank) ShowPreviewPage(justLoaded:true);
            else ApplyLivePreviewUpdateInPlace();
            _shell.ChatPanel.RefreshTargetNodePillChrome();
            return true;
        }
        _acceptEditor=Accept;
        _cancelEditor=CloseEditor;
        _travelEditor=step=>{ if (step<0) Travel(undo,redo); else Travel(redo,undo); };
        done.Click+=(_,_)=>Accept();
        cancel.Click+=(_,_)=>Cancel();
        try
        {
            _showEditor(surface);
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
