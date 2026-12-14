using System.Text.Json.Nodes;
using DeskBox.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DeskBox.Controls.Studio;

internal sealed partial class StudioStageViewportController
{
    private void BuildBindingFields(StackPanel fields,WidgetVisualEdit edit,string id,Action<Func<string>> change)
    {
        var node=edit.Node(id)!;
        string type=node["type"]!.ToString();
        string T(string key)=>BuilderLabel(key);
        bool table=type is "Table" or "List" or "ItemsGrid";
        bool input=type is "Input" or "TextArea" or "NumberBox" or "Slider" or "Toggle" or "CheckBox" or "Select" or "Segmented";
        bool output=type is "Text" or "Badge" or "Button" or "ProgressBar" or "ProgressRing" or "ProgressRow";
        var operations=new List<string>();
        if (type is "Button" or "IconButton") operations.Add("Action");
        if (table || input || output) operations.Add("Bind");
        operations.AddRange(["State","Collection","Formula"]);
        var op=new ComboBox {ItemsSource=operations.Select(T).ToArray(),SelectedIndex=0,HorizontalAlignment=HorizontalAlignment.Stretch};
        var form = new EditorFields();
        form.Add(_loc.T("Search.Type.Action"), op);
        fields.Children.Add(form.Panel);
        var apply = new Button { Content = T("Set"), MinWidth = 104, HorizontalAlignment = HorizontalAlignment.Right };
        fields.Children.Add(apply);
        Func<JsonObject>? buildRequest = null;
        apply.Click += (_, _) =>
        {
            if (buildRequest is not { } build) return;
            change(() =>
            {
                var request = build();
                if (request["op"]!.ToString() is "action" or "bind") request["id"] = id;
                edit.Execute(request);
                return id;
            });
        };

        ComboBox Picker(string key,string[] values,string? initial=null,Func<string,string>? label=null)
        {
            var box=new ComboBox {ItemsSource=values.Select(v=>label?.Invoke(v)??v).ToArray(),
                SelectedIndex=values.Length==0?-1:Math.Max(0,Array.IndexOf(values,initial)),
                PlaceholderText=T("CreateFirst"),HorizontalAlignment=HorizontalAlignment.Stretch};
            form.Add(T(key), box, wide: key == "Expression");
            return box;
        }
        TextBox Input(string key,string initial="",string hint="")
        {
            var box=new TextBox {Text=initial,PlaceholderText=hint,MaxLength=512};
            form.Add(T(key), box, wide: key == "Expression");
            return box;
        }
        void Commit(Func<JsonObject> build,bool enabled=true)
        {
            buildRequest = build;
            apply.IsEnabled = enabled;
        }
        static string Pick(ComboBox box,string[] options)=>box.SelectedIndex>=0 && box.SelectedIndex<options.Length?
            options[box.SelectedIndex]:throw new ArgumentException("Choose a key.");
        void ClearAfter(int count)
        {
            buildRequest = null;
            apply.IsEnabled = false;
            form.Keep(count + 1);
        }
        void Setup()
        {
            ClearAfter(0);
            if (op.SelectedIndex<0) return;
            string mode=operations[op.SelectedIndex];
            if(mode is "State" or "Collection" or "Formula")
            {
                string section=mode=="State"?"state":mode=="Collection"?"collections":"computed";
                var existing=edit.Names(section).ToArray();
                var keys=new[]{"+"}.Concat(existing).ToArray();
                var choose=Picker("Key",keys,label:x=>x=="+"?T("New"):x);
                string example=mode=="State"?"count":mode=="Collection"?"rows":"total";
                var key=Input("Identifier","",example);
                TextBox? value=null;
                if(mode!="Collection") value=Input(mode=="State"?"Value":"Expression",mode=="State"?"0":"",
                    mode=="State"?"0":"state.count * 2");
                void Sync()
                {
                    if (choose.SelectedIndex<0) return;
                    string selected=Pick(choose,keys);
                    bool create=selected=="+";
                    key.IsReadOnly=!create;
                    key.Text=create?"":selected;
                    if (value is not null)
                        value.Text=create?(mode=="State"?"0":""):edit.Document[section]?[selected]?.ToString()??"";
                }
                choose.SelectionChanged+=(_,_)=>Sync();
                if(mode=="Formula")
                {
                    var examples=edit.Names("state").Select(s=>"state."+s+" * 2")
                        .Concat(edit.Names("collections").SelectMany(s=>new[]{"count("+s+")","sum("+s+",'amount')"})).ToArray();
                    if(examples.Length>0)
                    {
                        var formulas=Picker("Examples",examples);
                        formulas.SelectedIndex=-1;
                        formulas.SelectionChanged+=(_,_)=>{if(formulas.SelectedIndex>=0)value!.Text=Pick(formulas,examples);};
                    }
                }
                Commit(()=>
                {
                    var request=new JsonObject {["op"]=mode.ToLowerInvariant(),["key"]=key.Text.Trim()};
                    if(choose.SelectedIndex==0 && existing.Contains(key.Text.Trim()))throw new ArgumentException("Duplicate data key.");
                    if(mode=="State")request["value"]=WidgetVisualEdit.Scalar(value!.Text);
                    if(mode=="Formula")request["expression"]=value!.Text.Trim();
                    return request;
                });
            }
            else if(mode=="Bind")
            {
                string[] sources=table?["collections"]:input?["state"]:["state","computed","clock","calendar","deviceState"];
                string? current=(node[table?"collection":input?"bind":"text"]??node[table?"items":"progress"])?.ToString();
                var source=Picker("Source",sources,sources.FirstOrDefault(k=>current?.Contains(k+".",StringComparison.Ordinal)==true),
                    v=>T(v switch { "state"=>"State","computed"=>"Formula","collections"=>"Collection","clock"=>"Clock","calendar"=>"Calendar",_=>"Device" }));
                void SourceFields()
                {
                    if(source.SelectedIndex<0)return;
                    ClearAfter(1);
                    string kind=Pick(source,sources);
                    string[] names=WidgetVisualEdit.Sources.TryGetValue(kind,out var values)?values:edit.Names(kind).ToArray();
                    var key=Picker("Key",names,names.FirstOrDefault(k=>current==k || current?.Contains("."+k,StringComparison.Ordinal)==true));
                    bool text=type is "Text" or "Button" or "Badge";
                    var prefix=text?Input("Prefix"):null;
                    var suffix=text?Input("Suffix"):null;
                    var field=type is "List" or "ItemsGrid"?Input("Field","","text"):null;
                    Commit(()=>
                    {
                        var request=new JsonObject {["op"]="bind",["kind"]=kind,["key"]=Pick(key,names)};
                        if(prefix is not null) {request["prefix"]=prefix.Text;request["suffix"]=suffix!.Text;}
                        if(!string.IsNullOrWhiteSpace(field?.Text))request["field"]=field.Text.Trim();
                        return request;
                    },names.Length>0);
                }
                source.SelectionChanged+=(_,_)=>SourceFields();
                SourceFields();
            }
            else
            {
                var actions=WidgetVisualEdit.Actions;
                var old=node["onClick"] as JsonObject;
                string[] names=["Increment","Assign","Switch","Append","Emit"];
                var action=Picker("Action",actions,old?["type"]?.ToString(),s=>T(names[Array.IndexOf(actions,s)]));
                void ActionFields()
                {
                    if(action.SelectedIndex<0)return;
                    ClearAfter(1);
                    string kind=Pick(action,actions);
                    var keys=edit.Names(kind=="collection.append"?"collections":kind=="event.emit"?"events":"state").ToArray();
                    string? previous=(old?["key"]??old?["collection"]??old?["name"])?.ToString();
                    var key=Picker("Key",keys,previous?.StartsWith("state.",StringComparison.Ordinal)==true?previous[6..]:previous);
                    var field=kind=="collection.append"?Input("Field","text"):null;
                    var from=kind is "state.set" or "collection.append"?
                        Picker("Source",["—",..edit.Names("state")]):null;
                    var value=kind is "state.increment" or "state.set" or "collection.append" ?
                        Input("Value",kind=="state.increment"?"1":""):null;
                    if(from is not null) from.SelectionChanged+=(_,_)=>value!.IsEnabled=from.SelectedIndex<=0;
                    Commit(()=>
                    {
                        var request=new JsonObject {["op"]="action",["kind"]=kind,["key"]=Pick(key,keys)};
                        if (field is not null)request["field"]=field.Text.Trim();
                        if(from is { SelectedIndex:>0 }) request["from"]=from.SelectedItem!.ToString();
                        else if (value is not null)request["value"]=WidgetVisualEdit.Scalar(value.Text);
                        return request;
                    },keys.Length>0);
                }
                action.SelectionChanged+=(_,_)=>ActionFields();
                ActionFields();
            }
        }
        op.SelectionChanged+=(_,_)=>Setup();
        Setup();
    }
}
