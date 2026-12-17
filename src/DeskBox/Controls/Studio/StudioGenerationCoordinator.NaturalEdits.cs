using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.Services.Studio;
using Microsoft.UI.Xaml.Controls;

namespace DeskBox.Controls.Studio;

internal sealed partial class StudioGenerationCoordinator
{
    private bool _localEditBusy;

    private async Task<bool> TryLocalPreviewEditAsync(string text)
    {
        if (_session.Page!=StudioPage.Preview || _session.IsCapsulePreviewMode || _session.IsAnyStudioJobRunning ||
            _session.CurrentManifestJson is not {Length:>0} raw || _session.ActivePlanContinuation is not null) return false;
        var input=text.Trim().TrimEnd('。','.','！','!');
        if (input.ToLowerInvariant() is "撤销" or "撤回刚才的修改" or "回到上一版" or "undo" or "恢复上一版" or "重做上一步" or "redo")
        {
            bool forward=input.ToLowerInvariant() is "redo" or "重做上一步";
            if (forward?_session.CanRedo:_session.CanUndo)
            {
                _shell.ChatPanel.StepRevision(forward?1:-1);
                if (_shell.ChatPanel.RefineTextBox is {} box) box.Text="";
            }
            return true;
        }
        var picked=_session.SelectedTargetNode;
        string? id=picked?.NodePath.StartsWith('#')==true ? picked.NodePath[1..] : null;
        if (picked is not null && string.IsNullOrEmpty(id)) return false;
        if (StudioQuickChange.Request(raw,id,input) is not { } request) return false;
        var bundle=new WidgetPreviewBundle(raw,_session.CurrentLogicJs,_session.CurrentLocales);
        string? target=_session.TargetWidgetId;
        _localEditBusy=true;
        try
        {
            var edit=new WidgetVisualEdit(bundle);
            edit.Apply(request);
            var candidate=edit.Build(_session.BriefMarkdown);
            var options=new WidgetPreviewPlan(0,0,"light",_session.PreviewSampleDataJson,[],false,null,null,
                ReviewMatrix:true) {AutoTest=true};
            var report=await WidgetPreviewRunner.RunAsync(candidate,options,CancellationToken.None);
            if (_shell.IsClosed || _session.IsAnyStudioJobRunning || target!=_session.TargetWidgetId ||
                _session.CurrentManifestJson!=raw || _session.ActiveRevision!=bundle.Revision || _session.SelectedTargetNode!=picked) return true;
            if (!WidgetDesignOptions.Verified(report)) return false;
            var parsed=CustomWidgetManifestParser.Parse(candidate.Manifest);
            if (parsed.Manifest is null) return false;
            if (_shell.ChatPanel.RefineTextBox is {} box && box.Text.Trim().TrimEnd('。','.','！','!')==input) box.Text="";
            _session.RefineDraftIdea=_shell.ChatPanel.RefineTextBox?.Text??"";
            ApplyValidatedEditTurn(candidate.Manifest,parsed,text,_loc.T("CustomWidget.Workshop.Simple.Edited"),
                null,null,null,null,raw,picked?.NodePath,picked?.DisplayLabel,null,"manual",
                previousLogicJs:bundle.Logic,nextLocales:bundle.Locales);
            return true;
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("@lock",StringComparison.Ordinal))
        {
            _shell.ShowPageMessage(InfoBarSeverity.Warning,_loc.T("CustomWidget.Workshop.Lock.Blocked"),ex.Message,null);
            return true;
        }
        catch (Exception ex)
        {
            _hostBridge.Log($"[Studio] Local edit unavailable ({ex.GetType().Name}).");
            return false;
        }
        finally { _localEditBusy=false; }
    }
}

/// <summary>Only complete, unambiguous requests can bypass model generation. Never strip a binding.</summary>
internal static partial class StudioQuickChange
{
    [GeneratedRegex("""^(?:(?:请|麻烦|帮我|把|让|将|这个|这里的|这里|选中的|这段|一下|the |please |make |move |this )\s*)*(?:(?<noun>按钮|文字|文本|字体|字号|字|数字|标题|卡片|button|font|text|title|label)\s*)?(?:改成|改为|改到|移到|放在|放到|调到|调整为|改|调|再|to )?\s*(?<value>左边|右边|靠左|靠右|左对齐|右对齐|居中|加粗|更突出|突出一点|大一点|大一些|小一点|小一些|更大|更小|\d{2}(?:px|号)|bold|bigger|larger|smaller|center|left|right)$""",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant)]
    private static partial Regex Picked();

    internal static JsonObject? Request(string raw,string? id,string input)
    {
        if (input.Length>72) return null;
        string key=input.Trim().ToLowerInvariant();
        string? density=key switch
        {
            "更紧凑" or "整体紧凑一点" or "把格子改得紧凑一点" or "make it more compact"=>"compact",
            "整体宽松一点" or "多一点留白" or "more breathing room"=>"comfortable",
            _=>null
        };
        if (density is not null && id is null) return new JsonObject { ["design"]=new JsonObject { ["density"]=density } };
        var match=Picked().Match(key);
        if (!match.Success || StudioWorkspaceEngine.ParsePermissiveJsonNode(raw)?["elements"] is not JsonObject elements) return null;
        string? target=match.Groups["noun"].Value switch
        {
            "按钮" or "button"=>"Button",
            "文字" or "文本" or "字体" or "字号" or "字" or "数字" or "标题" or "font" or "text" or "title" or "label"=>"Text",
            "卡片"=>"Card", _=>null
        };
        if (string.IsNullOrEmpty(id))
        {
            if (target is null) return null;
            var matches=elements.Where(e=>e.Value is JsonObject n && n["type"]?.ToString()==target).Take(2).ToArray();
            if (matches.Length!=1) return null;
            id=matches[0].Key;
        }
        if (elements[id] is not JsonObject node || (target is not null && node["type"]?.ToString()!=target)) return null;
        string? type=node["type"]?.ToString();
        if(type is null or "Component") return null;
        var fields=new JsonObject();
        string value=match.Groups["value"].Value;
        string? alignment=value switch
        {
            "左边" or "靠左" or "左对齐" or "left"=>"left",
            "右边" or "靠右" or "右对齐" or "right"=>"right",
            "居中" or "center"=>"center", _=>null
        };
        if (alignment is not null)
            fields[type=="Text"?"textAlignment":"horizontalAlignment"]=alignment;
        else if (type=="Button" && value is "更突出" or "突出一点") fields["variant"]="accent";
        else if(type=="Text")
        {
            if (value is "加粗" or "bold") fields["fontWeight"]="bold";
            else if (value is "更突出" or "突出一点") fields["style"]="title";
            else
            {
                if (WidgetVisualEdit.Bound(node,"fontSize")) return null;
                int current=int.TryParse(node["fontSize"]?.ToString(),out int n)?n:node["style"]?.ToString() switch
                    { "hero"=>24,"title" or "metric"=>19,"subtitle"=>16,"caption"=>12,_=>14 };
                int size=int.TryParse(value.TrimEnd('p','x','号'),out int exact)?exact:
                    current+(value is "小一点" or "小一些" or "更小" or "smaller"?-2:2);
                if (size is <10 or >96) return null;
                fields["fontSize"]=size;
            }
        }
        else return null;
        return new JsonObject {["id"]=id,["properties"]=fields};
    }
}
