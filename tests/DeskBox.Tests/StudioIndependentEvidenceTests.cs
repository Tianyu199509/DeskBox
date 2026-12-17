using System.Text.Json.Nodes;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.Controls.Studio;

namespace DeskBox.Tests;

public sealed class StudioIndependentEvidenceTests
{
    private static readonly WidgetPreviewBundle Bundle = new("""
        {"schemaVersion":1,"id":"custom.test","name":"Test","root":"view","elements":{"view":{"type":"Text","text":"initial"}}}
        """,null,null);

    private static JsonObject Trace(string origin="model") => new()
    {
        ["authority"]=origin, ["revision"]=Bundle.Revision, ["status"]="passed", ["complete"]=true,
        ["measured"]=true, ["assertions"]=1,
        ["steps"]=JsonNode.Parse("""[{"op":"click","ok":true},{"op":"assert","ok":true,"effectAssertion":true}]""")
    };

    private static WidgetPreviewPlan Proposed()
    {
        var checks=StudioOutcomeChecks.Read("""{"checks":[{"op":"click","id":"choose"},{"op":"assert","state":"value","value":11}]}""");
        return StudioOutcomeChecks.Replay(null,checks,null,false)!;
    }

    [Fact]
    public void ObservedTextStaysJsonQuotedInAotRepairFeedback()
    {
        var report = Trace("host");
        var step = report["steps"]![1]!;
        step["ok"] = false;
        step["observed"] = "first\n\"quoted\"";
        var text = WidgetScriptAcceptance.Feedback(report);
        Assert.Contains(step["observed"]!.ToJsonString(), text);
        Assert.DoesNotContain("first\n", text);
    }

    [Fact]
    public void AModelCanSuggestASequenceButCannotCertifyIt()
    {
        var report=Trace();
        report["effectVerified"]=true;
        Assert.False(WidgetScriptAcceptance.HasOutcome(report));
        var receipt=StudioVerification.Read(Bundle,Proposed(),report);
        Assert.Equal("unverified",receipt.Behavior);
        Assert.Equal("proposal_only",receipt.Reason);
        Assert.Equal(0,receipt.Effects);
        Assert.Equal(2,receipt.Replay.Count);
        report["independentCheck"]=Trace("host");
        var joined=StudioVerification.Read(Bundle,Proposed(),report);
        Assert.True(WidgetScriptAcceptance.HasOutcome(report));
        Assert.Equal(1,joined.Effects);
        Assert.Equal("passed",joined.Behavior);
    }

    [Theory]
    [InlineData("stale")]
    [InlineData("partial")]
    [InlineData("self")]
    [InlineData("late_failure")]
    [InlineData("no_action")]
    [InlineData("unchanged")]
    public void RejectsInsufficientIndependentEvidence(string condition)
    {
        var report=Trace();
        var host=Trace("host");
        switch(condition)
        {
            case "stale": host["revision"]="different";break;
            case "partial": host["complete"]=false;break;
            case "self": host["authority"]="model";break;
            case "late_failure": host["steps"]!.AsArray().Add(JsonNode.Parse("""{"op":"assert","ok":false}"""));break;
            case "no_action": host["steps"]!.AsArray().RemoveAt(0);break;
            case "unchanged": host["steps"]![1]!["effectAssertion"]=false;break;
        }
        report["independentCheck"]=host;
        Assert.False(WidgetScriptAcceptance.HasOutcome(report));
        Assert.Equal("unverified",StudioVerification.Read(Bundle,Proposed(),report).Behavior);
    }

    [Fact]
    public void ErrorsAndUnknownsTakePrecedenceOverProposedResults()
    {
        var report=Trace();
        report["independentCheck"]=Trace("host");
        report["proposedFailure"]="wrong prediction";
        Assert.False(WidgetScriptAcceptance.HasOutcome(report));
        Assert.Equal("expectation_mismatch", StudioVerification.Read(Bundle,Proposed(),report).Reason);
        report.Remove("proposedFailure");
        report["missingCapsuleAction"]=true;
        Assert.False(WidgetScriptAcceptance.HasOutcome(report));
    }

    [Fact]
    public void BudgetIsBoundedAndCannotGrowOnIdenticalRetries()
    {
        var ledger=new StudioRequestBudget();
        var simple=JsonNode.Parse(Bundle.Manifest)!.AsObject();
        ledger.Observe(simple,null,false);
        Assert.Equal(8,ledger.Limit);
        simple["collections"]=new JsonObject { ["items"]=new JsonObject() };
        ledger.Observe(simple,"script",true);
        Assert.InRange(ledger.Limit,9,StudioRequestBudget.Maximum);
        var before=ledger.Limit;
        for(int i=0;i<40;i++) ledger.Observe(simple,"script",true);
        Assert.Equal(before,ledger.Limit);
        for(int i=0;i<40;i++) ledger.Observe(simple,i.ToString(),true,true);
        Assert.Equal(StudioRequestBudget.ComplexityLimit,ledger.Limit);
        for(int i=0;i<40;i++) ledger.Progress("one-observation");
        Assert.Equal(StudioRequestBudget.ComplexityLimit+2,ledger.Limit);
        for(int i=0;i<40;i++) ledger.Progress("distinct/"+i);
        Assert.Equal(StudioRequestBudget.Maximum,ledger.Limit);
        int calls=0;
        Parallel.For(0,70,_=>{if(ledger.TrySpend())Interlocked.Increment(ref calls);});
        Assert.Equal(ledger.Limit,calls);
        Assert.Equal(0,ledger.Remaining);
        var fixedLimit=new StudioRequestBudget(2);
        fixedLimit.Observe(simple,"a",true,true);
        Assert.True(fixedLimit.TrySpend());
        Assert.True(fixedLimit.TrySpend());
        Assert.False(fixedLimit.TrySpend());
    }

    [Fact]
    public void ModelMismatchCannotDisplaceIndependentDiagnosticFixes()
    {
        const string json="""
            {"schemaVersion":1,"id":"custom.sample","name":"Test","settings":[{"type":"number","key":"size","label":"Size","default":5}],
            "root":"go","elements":{"go":{"type":"Button","text":"Open","icon":"unknown-preview-symbol","onClick":{"type":"state.set","key":"x","value":1}}},"state":{"x":0}}
            """;
        var compiler=CustomWidgetCompilerPipeline.Compile(json);
        var facts=StudioAiTurnOrchestrator.BuildGateFacts(compiler,0,false,false);
        Assert.Contains(facts.SoftGroups,g=>g.Code=="UnboundSetting");
        Assert.Contains(facts.SoftGroups,g=>g.Code=="UnknownSemanticIconName");
        var original=StudioCandidateEvaluation.Create(true,facts,StudioEditRegressionReport.Empty);
        var remaining=StudioGateFacts.Empty with {SoftGroups=[new("behavior.proposed_check",1,[],"hypothesis","hypothesis")]};
        var repaired=StudioCandidateEvaluation.Create(true,remaining,StudioEditRegressionReport.Empty);
        Assert.True(repaired.Score.IsBetterThan(original.Score));
        var issues=StudioHealthRepairPlanner.CollectIssues(compiler.HealthReport,compiler.ValidationResult.Diagnostics,true);
        Assert.Single(issues.Where(i=>i.Code=="UnboundSetting"));
        Assert.Single(issues.Where(i=>i.Code=="UnknownSemanticIconName"));
        var paths=new[] {new CustomWidgetValidationDiagnostic("$.elements.one.icon","Unknown",false,"UnknownSemanticIconName"),
            new CustomWidgetValidationDiagnostic("$.elements.two.icon","Unknown",false,"UnknownSemanticIconName")};
        Assert.Equal(2,StudioHealthRepairPlanner.CollectIssues(null,paths,true).Count);
    }

    [Fact]
    public void InverseOperationIsDerivedFromControlsAndChecksTheReturnTrip()
    {
        var parsed=CustomWidgetManifestParser.Parse("""
        {"schemaVersion":1,"name":"Options","id":"custom.options","state":{"x":11},"root":"panel",
         "elements":{"panel":{"type":"Stack","children":["up","down"]},
         "up":{"type":"Button","text":"More","onClick":{"type":"state.increment","key":"x","value":7}},
         "down":{"type":"Button","text":"Less","onClick":{"type":"state.increment","key":"x","value":-7}}}}
        """).Manifest!;
        var steps=WidgetPreviewAcceptance.Reversible(parsed,parsed.State,_=>true);
        Assert.Equal(["click","assert","click","assert"],steps.Select(a=>a.Op));
        Assert.Equal("18",steps[1].Value);
        Assert.Equal("11",steps[3].Value);
        Assert.Empty(WidgetPreviewAcceptance.Reversible(parsed,parsed.State,id=>id!="down"));
    }
    [Theory]
    [InlineData("reminder.notify")]
    [InlineData("toast.show")]
    public void DeliveryCanBeSuppressedOnlyOnFilteredLeafActions(string action)
    {
        var runtime=new WidgetPreviewRuntime();
        runtime.CheckDispatched([new CustomWidgetActionSpec(action)],true);
        Assert.Contains(action,runtime.SuppressedEffects);
        Assert.Null(runtime.Blocked);
        Assert.False(runtime.Check(action));
        var nested=new WidgetPreviewRuntime();
        nested.CheckDispatched([new CustomWidgetActionSpec(action,Then:[new CustomWidgetActionSpec("system.control")])],true);
        Assert.NotNull(nested.Blocked);
    }

    [Fact]
    public void ResolveOnlyEquivalentLocalProjectionSpellings()
    {
        Assert.True(WidgetPreviewRuntime.SameListBinding("${$computed.filtered}","computed.filtered"));
        Assert.False(WidgetPreviewRuntime.SameListBinding("${$computed.filtered}","state.filtered"));
        Assert.False(WidgetPreviewRuntime.SameListBinding("${$computed.filtered}","filtered"));
        Assert.False(WidgetPreviewRuntime.SameListBinding("items","computed.items"));
    }
}
