using System.Text.Json;
using System.Text.Json.Nodes;
using DeskBox.Controls.WidgetContents;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.Services.Studio;
using Xunit;

namespace DeskBox.Tests;

public sealed class StudioVisualEditorAndPlanTests
{
    private const string Original="""
        {"schemaVersion":1,"id":"custom.book","name":"Book","state":{"n":1},"root":"stack","elements":{
            "stack":{"type":"Stack","gap":8,"children":["amount","add"]},
            "amount":{"type":"Text","text":"${state.n}","style":"hero"},
            "add":{"type":"Button","text":"Read","onClick":{"type":"state.increment","key":"n","value":1}}}}
        """;
    private static readonly WidgetPreviewBundle Draft=new(Original,null,null);

    [Theory]
    [InlineData("reading","reading","solid","teal")]
    [InlineData("focus","display","tinted","indigo")]
    [InlineData("data","numeric","outline","rose")]
    public void PresetAndOrder_KeepStableActionsBindingsAndGeometry(string preset,string type,string material,string accent)
    {
        var editor=new WidgetVisualEdit(Draft);
        Assert.Null(editor.Document["design"]);
        editor.Preset(preset);
        Assert.Equal(accent,editor.Document["design"]!["accent"]!.ToString());
        editor.Design("accent","cyan");
        Assert.Equal("cyan",editor.Document["design"]!["accent"]!.ToString());
        editor.Preset(preset);
        editor.Set("stack","spacing","lg");
        editor.Set("add","horizontalAlignment","stretch");
        editor.Reorder("stack",["add","amount"]);
        var result=editor.Build(null);
        var root=JsonNode.Parse(result.Manifest)!;
        Assert.Equal("lg",root["elements"]!["stack"]!["gap"]!.ToString());
        Assert.Null(root["elements"]!["stack"]!["spacing"]);
        var parsed=CustomWidgetManifestParser.Parse(result.Manifest).Manifest!;
        Assert.Equal(type,parsed.Design.Typography);
        Assert.Equal(material,parsed.Design.Material);
        Assert.Equal(accent,parsed.Design.Accent);
        Assert.Equal("add",parsed.View.Children[0].Id);
        Assert.Equal("n",parsed.View.Children[0].OnClick.Single().Key);
        Assert.Equal("${state.n}",parsed.View.Children[1].Text);
        Assert.Null(editor.Changes()["upsertElements"]!["amount"]);
        Assert.Throws<InvalidOperationException>(()=>editor.Build("## Pinned constraints\n- @lock layout"));
        Assert.Equal(Original,editor.Source.Manifest);
    }

    [Fact]
    public void Editor_DeniesInvalidMovesBehaviorChangesAndDynamicText()
    {
        var edit=new WidgetVisualEdit(Draft);
        Assert.Throws<ArgumentException>(()=>edit.Reorder("stack",["add","add"]));
        Assert.Throws<ArgumentException>(()=>edit.Reorder("stack",["add"]));
        Assert.Throws<ArgumentException>(()=>edit.Set("add","onClick",null));
        Assert.Throws<ArgumentException>(()=>edit.Set("amount","text","0"));
        Assert.Throws<ArgumentException>(()=>edit.Set("amount","fontSize",1));
        Assert.Throws<ArgumentException>(()=>edit.Set("add","text","${state.secret}"));
        Assert.Throws<ArgumentException>(()=>edit.Design("icons","tiny"));
        Assert.Empty(edit.Changes());
        using var doc=JsonDocument.Parse("""{"editor":{"id":"add","properties":{"variant":"accent"}}}""");
        edit.Apply(WidgetPreviewPlan.Parse(doc.RootElement).Editor!);
        Assert.Equal("accent",edit.Changes()["upsertElements"]!["add"]!["variant"]!.ToString());
    }

    [Fact]
    public void Grid_MoveExchangesSlotsWhileLeavingNodeIdentityIntact()
    {
        var grid=new WidgetVisualEdit(new("""
            {"root":"g","elements":{"g":{"type":"Grid","columns":"*,*","children":["a","b"]},
             "a":{"type":"Text","text":"A","column":0},"b":{"type":"Text","text":"B","column":1}}}
            """,null,null));
        grid.Reorder("g",["b","a"]);
        Assert.Equal("0",grid.Node("b")!["column"]!.ToString());
        Assert.Equal("1",grid.Node("a")!["column"]!.ToString());
        Assert.Equal("B",grid.Node("b")!["text"]!.ToString());
    }

    [Fact]
    public void TypographyAndMotion_KeepManualTokenOverridesIndependent()
    {
        var d=new CustomWidgetDesign(Typography:"display",Icons:"prominent",Motion:"expressive");
        Assert.Equal(1,d.TextScale("body"));
        Assert.True(d.TextScale("hero")>1);
        Assert.True(d.IconSize(14)>14);
        Assert.True(d.ChangeMilliseconds>CustomWidgetDesign.Default.ChangeMilliseconds);
        Assert.True((d with { Motion="reduced" }).ReducedMotion);
        Assert.True((d with { Typography="reading" }).TextScale("body")>1);
        Assert.Equal(1,CustomWidgetDesign.Default.TextScale("hero"));
        foreach(var (key,options) in CustomWidgetDesign.Choices)
        {
            using var doc=JsonDocument.Parse(CustomWidgetTemplates.ManifestJsonSchema);
            var values=doc.RootElement.GetProperty("properties").GetProperty("design").GetProperty("properties")
                .GetProperty(key).GetProperty("enum").EnumerateArray().Select(x=>x.GetString()).Order().ToArray();
            Assert.Equal(options.Order(),values);
        }
    }

    private static JsonObject Check(string hash)
    {
        var result=JsonNode.Parse("""{"status":"passed","measured":true,"complete":true,"assertions":2,"issues":[]}""")!.AsObject();
        result["revision"]=hash;
        var views=new JsonArray();
        for(int i=0;i<4;i++) views.Add(result.DeepClone());
        result["visualMatrix"]=views;
        return result;
    }

    [Fact]
    public void Plan_OnlyAdvancesOnCurrentVerifiedRevisionAndRetriesOneStep()
    {
        string[] steps=["Create button id=add","Style controls","Test input"];
        var plan=StudioWorkPlan.Create(steps).Begin(null).Reviewing("one").Record("one",Check("one"),Original);
        Assert.Equal(1,plan.Next);
        var second=plan.Begin("one").Reviewing("two");
        Assert.Equal("paused",second.Record("two",Check("stale"),Original).Active!.Status);
        var failure=Check("two");
        failure["visualMatrix"]![3]!["complete"]=false;
        var failed=second.Record("two",failure,Original);
        Assert.Equal(1,failed.Next);
        Assert.False(failed.CanRepair(false,2));
        var missing=second.Record("two",Check("two"),Original.Replace("\"add\"","\"other\""));
        Assert.Equal("failed",missing.Active!.Status);
        Assert.True(missing.CanRepair(false,3));
        Assert.False(missing.CanRepair(true,3));
        Assert.False(missing.CanRepair(false,0));
        Assert.True(missing.NeedsLocalCheck("manual"));
        var repaired=missing.Begin("two").Reviewing("three").Record("three",Check("three"),Original);
        Assert.Equal(2,repaired.Next);
        Assert.Equal(2,repaired.Items[1].Attempts);
        Assert.Equal(1,repaired.Items[0].Attempts);
        Assert.Equal(2,StudioWorkPlan.Read(repaired.Json().ToJsonString())!.Next);
    }

    [Fact]
    public void Plan_PersistsInDraftAndRevisionAndSurfacesSiblingOrderToMcp()
    {
        var folder=Directory.CreateTempSubdirectory();
        try
        {
            using var prefs=new CustomWidgetStudioPreferencesStore(Path.Combine(folder.FullName,"prefs.json"));
            var store=new CustomWidgetStudioSessionStore(folder.FullName);
            var loc=new LocalizationService(new SettingsService(Path.Combine(folder.FullName,"settings.json")));
            StudioSessionController Open()=>new(loc,prefs:prefs,sessionStore:store);
            var session=Open();
            session.AddRevision(Original,"initial",false);
            var first=session.ActiveRevision!;
            var plan=StudioWorkPlan.Create(["Make counter","Style"],null).Begin(null).Reviewing(first).Record(first,Check(first),Original);
            session.SaveWorkPlan(plan);
            session.SaveWorkPlan(plan.Begin(first));
            session.AddRevision(Original.Replace("Read","Other"),"change",false);
            session.PersistActiveDraftIfDirty();
            var loaded=Open();
            Assert.True(loaded.RestoreDraftState(store.TryLoadCreateDraft()!));
            Assert.Equal("paused",loaded.WorkPlan!.Active!.Status);
            Assert.True(loaded.WorkPlan.NeedsLocalCheck(loaded.ActiveRevision));
            Assert.Equal(1,loaded.WorkPlan.Next);
            loaded.SelectedTargetNode=new CustomWidgetPickedNode("#add","Button","Read");
            using var stream=new MemoryStream();
            using (var writer=new Utf8JsonWriter(stream))
            {
                writer.WriteStartObject();
                loaded.WriteStudioContextTo(writer,false,false);
                writer.WriteEndObject();
            }
            var context=JsonNode.Parse(stream.ToArray())!;
            Assert.Equal("1",context["workPlan"]!["verifiedSteps"]!.ToString());
            Assert.Equal("#stack",context["selectedNode"]!["parent"]!.ToString());
            Assert.Equal("amount",context["selectedNode"]!["siblingOrder"]![0]!.ToString());
            Assert.True(loaded.SelectRevisionIndex(0));
            Assert.Equal(1,loaded.WorkPlan!.Next);
            Assert.False(loaded.WorkPlan.NeedsLocalCheck(loaded.ActiveRevision));
            loaded.ResetState();
            Assert.Null(loaded.WorkPlan);
        }
        finally {folder.Delete(true);}
    }

    [Theory]
    [InlineData(null)]
    [InlineData("custom.book")]
    public void ClearingHistoryKeepsSelectedUnsavedSettingsAndCodeAcrossReopen(string? widgetId)
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            using var prefs = new CustomWidgetStudioPreferencesStore(Path.Combine(folder.FullName,"prefs.json"));
            var store = new CustomWidgetStudioSessionStore(folder.FullName);
            var loc = new LocalizationService(new SettingsService(Path.Combine(folder.FullName, "settings.json")));
            var session = new StudioSessionController(loc, prefs: prefs, sessionStore: store)
            {
                TargetWidgetId = widgetId, StartDraftIdea = "original request",
                BriefMarkdown = "## Pinned constraints\n- @lock style"
            };
            session.AddRevision(Original, "old", false);
            var selected = session.AddRevision(Original.Replace("Read","Other"), "new", false,
                logicJs: "// keep this", hasExplicitLogicJs: true,
                previewSettings: new Dictionary<string,string> { ["mode"] = "compact" });
            session.SaveWorkPlan(StudioWorkPlan.Create(["change layout", "change actions"]));
            session.IsWorkPlanRunning = true;
            Assert.True(session.IsGenerationRunning);
            Assert.False(session.ClearCreationHistory());
            session.IsWorkPlanRunning = false;
            Assert.True(session.ClearCreationHistory());
            var restored = widgetId is null ? store.TryLoadCreateDraft() : store.TryLoadWidgetDraft(widgetId);
            Assert.NotNull(restored);
            Assert.Empty(restored.StartDraftIdea);
            Assert.Empty(restored.BriefMarkdown);
            Assert.Null(restored.WorkPlanJson);
            var current = Assert.Single(restored.Revisions);
            Assert.Equal(selected.ManifestJson, current.ManifestJson);
            Assert.Equal(selected.LogicJs, current.LogicJs);
            Assert.Equal("compact", current.PreviewSettings!["mode"]);
            Assert.False(current.IsCommitted);
            Assert.Null(current.BriefMarkdown);
            Assert.Null(current.WorkPlanJson);
            Assert.True(session.HasUnsavedWork);
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public void Plan_RejectsMalformedCheckpointsAndOverlongLists()
    {
        Assert.Throws<ArgumentException>(()=>StudioWorkPlan.Create(Enumerable.Repeat("step",9)));
        Assert.Null(StudioWorkPlan.Read("""{"steps":[{"title":"test","status":"passed"}]}"""));
        Assert.Null(StudioWorkPlan.Read("{"));
        var pending=StudioWorkPlan.Create(["First","Second"]).Begin(null);
        Assert.Equal("interrupted",StudioWorkPlan.Read(pending.Json().ToJsonString())!.Active!.Reason);
        Assert.False(pending.Pause("cancelled").NeedsLocalCheck(null));
    }
}
