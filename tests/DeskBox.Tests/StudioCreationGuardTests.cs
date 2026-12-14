using System.Text.Json.Nodes;
using DeskBox.Services;
using Xunit;

namespace DeskBox.Tests;

public sealed class StudioCreationGuardTests
{
    private static WidgetReferenceProfile Reference(int shift=0, bool blank=false, int width=300)
    {
        var pixels = Enumerable.Repeat((byte)255,64*64*4).ToArray();
        if (!blank)
        {
            for (int row=6;row<51;row++)
            for (int x=4;x<60;x++)
            {
                int i = ((row+shift)*64+x)*4;
                if (row<9 && x<20) pixels[i]=pixels[i+1]=pixels[i+2]=0;
                if (row>=44) { pixels[i]=198; pixels[i+1]=44; pixels[i+2]=128; }
            }
        }
        return new WidgetReferenceProfile(width,240,pixels);
    }

    [Fact]
    public void LocalProfileChoice_SurvivesReloadAndIsNotSurfacedAsAnMcpImage()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var att = new DeskBox.Models.StudioReferenceImageAttachment("demo","image.png","image/png",120,64,8);
            var folder = dir.CreateSubdirectory(DeskBox.Models.StudioReferenceImageAttachment.SubdirectoryName);
            File.WriteAllBytes(Path.Combine(folder.FullName,att.FileName),[1,2,3]);
            var file = Path.Combine(dir.FullName,CustomWidgetStudioSessionStore.DraftFileName);
            var draft = new StudioDraftSnapshot { StartDraftImages=[att], BriefMarkdown=Pin("behavior") };
            File.WriteAllText(file,CustomWidgetStudioSessionStore.SerializeDraftJson(draft));
            Assert.Single(CustomWidgetAgentConnectorService.ReadPersistedDraftReferenceImages(dir.FullName));
            var local = draft with { StartDraftImages=[att with { StructureOnly=true }] };
            File.WriteAllText(file,CustomWidgetStudioSessionStore.SerializeDraftJson(local));
            var loaded = CustomWidgetStudioSessionStore.ParseDraftJson(File.ReadAllText(file));
            Assert.True(loaded!.StartDraftImages.Single().StructureOnly);
            Assert.Contains("behavior",WidgetEditConstraints.Read(loaded.BriefMarkdown));
            Assert.Empty(CustomWidgetAgentConnectorService.ReadPersistedDraftReferenceImages(dir.FullName));
        }
        finally { dir.Delete(recursive:true); }
    }

    [Fact]
    public void ImageProfile_FindsBandsAndAccent_WithoutRevealingPixels()
    {
        var reference = Reference();
        Assert.True(reference.HasSignal);
        Assert.Equal("violet", reference.Accent);
        Assert.Equal(2, reference.Bands.Count);
        Assert.Equal("Button", reference.Bands.Last().Node);
        Assert.Equal(0,reference.Compare(Reference()).Distance);
        Assert.Null(reference.Compare(Reference()).ToJson()["largestDifference"]);
        Assert.True(reference.Compare(Reference(4)).Structure > 0);
        Assert.True(reference.Compare(Reference(width:450)).Aspect > 0);
        Assert.False(Reference(blank:true).HasSignal);
        Assert.DoesNotContain("base64",reference.Describe().ToJsonString(),StringComparison.OrdinalIgnoreCase);
        Assert.Throws<ArgumentException>(()=>new WidgetReferenceProfile(1,2,new byte[8]));
    }

    [Fact]
    public void ReferenceEdit_OnlyAllowsRecognizedAccentAndUnchangedBehavior()
    {
        var bundle = new WidgetPreviewBundle(WidgetCompositionGuide.Example,null,null);
        var changes = JsonNode.Parse("""{"selection":"reference","edit":{"upsertElements":{},"patchRoot":{"design":{"accent":"violet"}}}}""")!.AsObject();
        changes["reviewedRevision"]=bundle.Revision;
        Assert.Contains("violet",WidgetVisualPlanner.ApplyVerified(bundle,changes));
        changes["edit"]!["patchRoot"]!["script"] = "forbidden";
        Assert.Null(WidgetVisualPlanner.ApplyVerified(bundle,changes));
    }

    private static string Pin(string scope) => WidgetEditConstraints.Toggle("## Purpose\nRead",scope,true,true);

    [Fact]
    public void HeadlessLocks_UseThePersistedDraftAndNotAnotherWidget()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var store = new CustomWidgetStudioSessionStore(folder.FullName);
            var revision = new StudioPersistedRevision { ManifestJson=WidgetCompositionGuide.Example,
                ManifestSha256="demo", RevisionId="current" };
            store.SaveWidgetDraft("w1",new StudioDraftSnapshot { Revisions=[revision], BriefMarkdown=Pin("#read") });
            var saved = WidgetEditConstraints.ReadStored("w1",store);
            Assert.Contains("#read",WidgetEditConstraints.Read(saved.Brief));
            Assert.Equal(revision.ManifestJson,saved.Revision!.ManifestJson);
            Assert.Null(WidgetEditConstraints.ReadStored("w2",store).Brief);
        }
        finally { folder.Delete(recursive:true); }
    }

    [Fact]
    public void ExplicitPins_AreReversibleAndSeparateFromCreativeNotes()
    {
        var locked = WidgetEditConstraints.Toggle(Pin("layout"),"#read",true,false);
        Assert.Equal(new[] {"#read","layout"},WidgetEditConstraints.Read(locked));
        var result = WidgetEditConstraints.Toggle(locked,"layout",false,true);
        Assert.Equal(new[] {"#read"},WidgetEditConstraints.Read(result));
        Assert.Contains("Read",result);
        Assert.Empty(WidgetEditConstraints.Read("## Confirmed\n- @lock style\n## Pinned constraints\n- please keep layout"));
    }

    [Theory]
    [InlineData("layout","*,*","2*,*",true)]
    [InlineData("layout","title","body",false)]
    [InlineData("style","title","body",true)]
    [InlineData("style","Reading","New label",false)]
    [InlineData("behavior","state.increment","state.set",true)]
    [InlineData("behavior","title","body",false)]
    [InlineData("#read","metric","hero",true)]
    [InlineData("#read","Reading","New label",true)]
    [InlineData("#read","Practice","New label",false)]
    [InlineData("#cards","Practice","New label",true)]
    [InlineData("#read","[\"read\",\"study\"]","[\"study\",\"read\"]",true)]
    public void Guard_ProtectsOnlyRequestedScope(string scope, string old, string next, bool conflict)
    {
        const string before=WidgetCompositionGuide.Example;
        var after = before.Replace(old,next,StringComparison.Ordinal);
        Assert.NotEqual(before,after);
        var message = WidgetEditConstraints.Check(Pin(scope),before,null,after,null);
        Assert.Equal(conflict,message is not null);
        if (message is not null) Assert.DoesNotContain("New label",message);
    }

    [Fact]
    public void Guard_ComparesScriptWithoutLeakingIt()
    {
        var brief = Pin("behavior");
        Assert.Null(WidgetEditConstraints.Check(brief,"{}","a\nb","{}","a\r\nb"));
        string? reason = WidgetEditConstraints.Check(brief,"{}","secret","{}",null);
        Assert.Contains("logic.js",reason);
        Assert.DoesNotContain("secret",reason);
    }

    [Fact]
    public void Performance_ExpiresSamplesAndSeparatesSimulatedTicks()
    {
        var monitor = new WidgetPerformanceMonitor();
        for(int i=0;i<10;i++)
        {
            monitor.Observe(WidgetPerformanceMonitor.Work.Tick,200,i==0,1000*i);
            monitor.Observe(WidgetPerformanceMonitor.Work.Build,2,false,1000*i);
            monitor.Observe(WidgetPerformanceMonitor.Work.Patch,1,false,1000*i);
        }
        var report = monitor.Snapshot(10,1000,false,at:10000);
        Assert.Equal(10,report["patches"]!.GetValue<int>());
        Assert.Equal(1,report["scriptFailures"]!.GetValue<int>());
        Assert.Equal(2000d,report["scriptMs"]!.GetValue<double>());
        foreach (string kind in new[]{"slow_script","tick_load","rebuild_rate","script_load","timer_clamped","script_failure"})
            Assert.Contains(kind,report["issues"]!.ToJsonString());
        Assert.DoesNotContain("tick_load",monitor.Snapshot(10,1000,true,at:10000).ToJsonString());
        Assert.Empty(monitor.Snapshot(1000,1000,false,at:40000)["issues"]!.AsArray());
    }

    [Fact]
    public void Performance_RequiresSeparatedHostSamplesAndResetsAfterLongGaps()
    {
        var trend = new WidgetPerformanceMonitor.HostTrend();
        const int step = 8*1024*1024;
        Assert.Null(trend.Sample(0,0,step,0,2)["cpuPercent"]);
        Assert.Null(trend.Sample(2000,500,step*2,0,2)["cpuPercent"]);
        var second = trend.Sample(5000,2500,2*step,0,2);
        Assert.Equal(25d,second["cpuPercent"]!.GetValue<double>());
        Assert.DoesNotContain("host_growth",second.ToJsonString());
        var third = trend.Sample(10000,5000,3*step,0,2);
        Assert.Contains("host_growth",third.ToJsonString());
        Assert.Contains("host_cpu",third.ToJsonString());
        Assert.Empty(trend.Sample(150000,6000,step*5,0,2)["issues"]!.AsArray());
    }
}
