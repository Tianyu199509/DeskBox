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
        var visibleLabels = new Dictionary<string, string>(StringComparer.Ordinal);
        string Display(string id) => visibleLabels.GetValueOrDefault(id) ?? Label(id);

        void UpdateVisibleLabels(CustomWidgetViewModel model)
        {
            visibleLabels.Clear();
            var context = model.CreateEvaluationContext();
            foreach (var node in model.Manifest.EnumerateAllNodes())
            {
                if (string.IsNullOrWhiteSpace(node.Id) || edit.Node(node.Id) is null ||
                    (node.Text is null && node.Title is null && node.Placeholder is null)) continue;
                string value = CustomWidgetNativeRenderer.ResolveNodeInspectionSummary(node, context);
                if (value.Length == 0 || value.Contains("${", StringComparison.Ordinal) || value == node.Id ||
                    value == node.Type || value.StartsWith("@i18n:", StringComparison.OrdinalIgnoreCase)) continue;
                visibleLabels[node.Id] = CustomWidgetNativeRenderer.FormatPickedNodeTag(node.Type, value, _loc);
            }
        }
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
        var history = new StudioManualDraft(edit, _session.EffectivePreviewCultureName);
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
            done.IsEnabled = view.Ask.IsEnabled = false;
            candidate=null;
            try
            {
                var draft=history.Build();
                DisposeFrame();
                int width=manifest.DefaultSize.Width;
                int height=manifest.DefaultSize.Height;
                vm=new CustomWidgetViewModel(new WidgetConfig {Id="__editor_"+Guid.NewGuid().ToString("N"),
                    WidgetKind=WidgetKind.Custom,Width=width,Height=height},_loc,isPreviewOnly:true,dispatcherQueue:_shell.DispatcherQueue)
                { IsUntrustedStagePreview=true,PreviewRuntime=new WidgetPreviewRuntime(),AllowPreviewHostStandIns=false };
                vm.SetPreviewCultureOverride(_session.ActivePreviewCultureOverride);
                vm.ApplyPreviewBundle(draft.Manifest,draft.Logic,draft.Locales,preserveRuntimeData:false);
                if (_session.PreviewSampleDataJson is {Length:>0} sample) vm.ApplyPreviewSampleDataJson(sample);
                content=new CustomWidgetContent(vm) {IsNodeSelectionEnabled=play.IsChecked!=true,SelectedNodePath=play.IsChecked==true || selected==edit.Root ? null : "#"+selected};
                content.NodePicked+=node=>
                {
                    string next=SourceId(node.NodePath);
                    if (!closed) Select(next, false);
                };
                var frame=_shell.PreviewTheme.CreateWidgetFrame(vm.Manifest.Icon??"✨",vm.Manifest.ResolveLocalizedName(_session.EffectivePreviewCultureName),
                    content,new CustomWidgetSizeSpec {Width=width,Height=height},true,out _,out _,
                    existingWidgetId:target,previewTheme:_widgetFrame?.ActualTheme);
                preview.Child=frame;
                UpdateVisibleLabels(vm);
                candidate=draft;
                done.IsEnabled = view.Ask.IsEnabled = !blank || edit.Children(edit.Root).Length > 0;
                play.Visibility = StudioManualEditPolicy.CanTry(edit.Elements) ? Visibility.Visible : Visibility.Collapsed;
                view.Notice("");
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
            view.Undo.IsEnabled = history.CanUndo;
            view.Redo.IsEnabled = history.CanRedo;
            view.Selection.Text = Display(selected);
            refreshLibrary?.Invoke();
        }

        void RefreshGraph(string id, bool keepMode)
        {
            selected = edit.Node(id) is null ? edit.Root : id;
            Render();
            Select(selected, keepMode);
            if (blank && edit.Children(edit.Root).Length == 0) view.Show(InspectorPage.Components);
        }

        void Travel(bool forward)
        {
            if (closed || play.IsChecked == true) return;
            if (history.Travel(selected, forward) is not { } previous) return;
            debounce.Stop();
            RefreshGraph(previous, true);
        }

        void Change(Func<string> task, bool keepMode)
        {
            if (closed || building) return;
            debounce.Stop();
            string old = selected;
            try
            {
                string chosen = history.Change(old, task);
                RefreshGraph(chosen, keepMode);
                if (edit.Node(old) is null && view.Page == InspectorPage.Properties)
                    view.Show(InspectorPage.Layers);
            }
            catch (Exception ex)
            {
                RefreshGraph(old, true);
                view.Notice(BuilderLabel("Invalid"));
                _hostBridge.Log($"[Editor] Operation rejected ({ex.GetType().Name}).");
            }
        }

        debounce.Tick += (_, _) => { debounce.Stop(); Render(); RefreshRail(); };
        void Update(Action action, string? typingField = null)
        {
            if (building || closed) return;
            debounce.Stop();
            candidate = null;
            try
            {
                history.Update(selected, action, typingField);
                view.Undo.IsEnabled = history.CanUndo;
                view.Redo.IsEnabled = history.CanRedo;
                debounce.Start();
            }
            catch (ArgumentException)
            {
                done.IsEnabled = view.Ask.IsEnabled = false;
                view.Notice(BuilderLabel("Invalid"));
            }
        }
        void Select(string next, bool keepMode)
        {
            if (closed) return;
            history.EndTyping();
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

                Expander Section(string label, FrameworkElement child, Expander? previous, StackPanel? destination = null)
                {
                    var section = new Expander
                    {
                        Header = label,
                        HorizontalAlignment = HorizontalAlignment.Stretch,
                        HorizontalContentAlignment = HorizontalAlignment.Stretch,
                        Content = child,
                        IsExpanded = preserveSections && previous?.IsExpanded == true
                    };
                    (destination ?? fields).Children.Add(section);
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

                foreach (string key in new[] { "text", "placeholder", "icon" })
                {
                    if (!WidgetVisualEdit.Supports(type, key)) continue;
                    string actual = WidgetVisualEdit.ActualKey(node, key);
                    bool translated = history.TryReadTranslation(node[actual]?.ToString(), out string localeKey, out string localized);
                    if (!translated && StudioManualEditPolicy.IsDynamic(node, key))
                    {
                        if (key == "text")
                            fields.Children.Add(new TextBlock { Text = UX("Dynamic"), TextWrapping = TextWrapping.Wrap });
                        continue;
                    }
                    if (key == "text" && node[actual] is null && type is "Text" or "Badge") continue;
                    string initialValue = translated ? localized : node[actual]?.ToString() ?? "";
                    var text = new TextBox
                    {
                        Text = initialValue, MaxLength = 1024, TextWrapping = TextWrapping.Wrap, MaxHeight = 88
                    };
                    string lastValue = initialValue;
                    text.TextChanged += (_, _) =>
                    {
                        if (lastValue == text.Text || !text.IsLoaded) return;
                        lastValue = text.Text;
                        if (translated) Update(() => history.SetTranslation(localeKey, text.Text), key);
                        else Update(() => edit.Set(id, key, text.Text), key);
                    };
                    text.LostFocus += (_, _) => history.EndTyping();
                    var group = StudioManualEditPolicy.IsCommonField(type, key) ? common : extra;
                    string label = key == "placeholder" ? UX("Placeholder") : T(key);
                    group.Add(translated ? label + " · " + history.Culture : label, text, wide: key != "icon");
                }
                foreach (var (key, choices) in WidgetVisualEdit.Fields)
                {
                    if (!WidgetVisualEdit.Supports(type, key)) continue;
                    var targetFields = StudioManualEditPolicy.IsCommonField(type, key) ? common : extra;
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
                        SpinButtonPlacementMode = key == "fontSize" ? NumberBoxSpinButtonPlacementMode.Inline :
                            NumberBoxSpinButtonPlacementMode.Compact, IsEnabled = !WidgetVisualEdit.Bound(node, key)
                    };
                    if (int.TryParse(node[key]?.ToString(), out int number)) input.Value = number;
                    input.ValueChanged += (_, args) => Update(() => edit.Set(id, key,
                        double.IsNaN(args.NewValue) ? null : JsonValue.Create((int)Math.Round(args.NewValue))));
                    (key == "fontSize" ? common : extra).Add(T(key), input);
                }
                if (common.Panel.Children.Count > 0) fields.Children.Add(common.Panel);
                if (extra.Panel.Children.Count > 0)
                    advanced = Section(UX("MoreOptions"), extra.Panel, advanced);
                else if (common.Panel.Children.Count == 0)
                    fields.Children.Add(new TextBlock { Text = T("Component"), TextWrapping = TextWrapping.Wrap });

                view.Appearance.Children.Clear();
                var detail = new EditorFields();
                view.Appearance.Children.Add(new TextBlock
                {
                    Text = UX("WidgetLook"), Style = StudioUiPrimitives.TextStyle("BodyStrongTextBlockStyle")
                });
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
                    var options = key is "accent" or "density" ? appearance : detail;
                    options.Add(T(key), Choice(CustomWidgetDesign.Choices[key], edit.Document["design"]?[key]?.ToString(), value =>
                    {
                        Update(() => edit.Design(key, value));
                        building = true;
                        try { preset.SelectedIndex = Array.IndexOf(presets, edit.MatchingPreset()); }
                        finally { building = false; }
                    }));
                }
                view.Appearance.Children.Add(appearance.Panel);
                design = Section(UX("MoreOptions"), detail.Panel, design, view.Appearance);

                if (StudioManualEditPolicy.HasBindingEditor(type))
                {
                    var data = new StackPanel { Spacing = 8 };
                    string caption = type is "Button" or "IconButton" ? BuilderLabel("Action") : BuilderLabel("Bindings");
                    bindings = Section(caption, data, bindings);
                    void PopulateBindings()
                    {
                        if (!closed && data.Children.Count == 0)
                            BuildBindingFields(data, edit, id, task => Change(task, true));
                    }
                    bindings.Expanding += (_, _) => PopulateBindings();
                    if (bindings.IsExpanded) PopulateBindings();
                }
                else bindings = null;
            }
            finally { building = false; }
        }

        refreshLibrary = BindEditorLibrary(view, edit, () => selected, () => content, Display,
            id => Select(id, false), task => Change(task, false));
        view.Undo.Click += (_, _) => Travel(false);
        view.Redo.Click += (_, _) => Travel(true);
        void SwitchTest(bool test)
        {
            debounce.Stop();
            history.EndTyping();
            play.IsChecked = test;
            view.SetTesting(test);
            Render();
            if (candidate is null)
            {
                play.IsChecked = false;
                view.SetTesting(false);
            }
            RefreshRail();
            if (play.IsChecked == true) view.Undo.IsEnabled = view.Redo.IsEnabled = false;
        }
        play.Click += (_, _) => SwitchTest(play.IsChecked == true);
        view.ContinueEditing.Click += (_, _) => SwitchTest(false);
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
            if (!history.HasChanges) { CloseEditor(); return true; }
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
        _hasManualChanges = () => history.HasChanges;
        _cancelEditor=CloseEditor;
        _travelEditor = step => Travel(step > 0);
        done.Click += (_, _) =>
        {
            if (closed || _shell.IsClosed || !done.IsEnabled) return;
            Accept(returnToChat: true);
        };
        view.Ask.Click += (_, _) =>
        {
            // This only attaches a target to the existing composer. No prompt is sent.
            if (closed || _shell.IsClosed || !Accept(returnToChat: true)) return;
            var node = _previewVm?.Manifest.EnumerateAllNodes().FirstOrDefault(n => n.Id == selected);
            if (node is null || string.IsNullOrWhiteSpace(node.NodePath)) return;
            if (_session.IsCapsulePreviewMode)
            {
                _session.IsCapsulePreviewMode = false;
                RefreshStageViewportModeVisuals();
            }
            string name = Display(selected);
            string prefix = ComponentLabel(node.Type) + " · ";
            if (name.StartsWith(prefix, StringComparison.Ordinal)) name = name[prefix.Length..];
            OnPreviewNodePicked(new CustomWidgetPickedNode(node.NodePath, node.Type, name));
        };
        view.Cancel.Click += (_, _) => Cancel();
        try
        {
            _showEditor(view.Surface);
            Render();
            Select(selected, blank || _session.SelectedTargetNode is null);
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
