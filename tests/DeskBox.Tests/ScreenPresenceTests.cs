using DeskBox.Contracts;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.Services.Display;
using System.Text.Json;
using Windows.Graphics;

namespace DeskBox.Tests;

public class ScreenPresenceTests
{
    [Fact]
    public void LocatorRemainsReachableOnOneDisplayAndOwnsItsTemporaryRaise()
    {
        string section = File.ReadAllText(TestPaths.FromRepository(
            "src/DeskBox/Views/SettingsSections/DisplaySettingsSection.xaml.cs"));
        Assert.Contains("WidgetListPanel.Visibility = _selectedScreen is not null", section);
        string entry = File.ReadAllText(TestPaths.FromRepository(
            "src/DeskBox/Views/SettingsWindow.HotkeyAndAppearance.cs"));
        Assert.DoesNotContain("card.IsClickEnabled = !single", entry);
        string locate = File.ReadAllText(TestPaths.FromRepository(
            "src/DeskBox/Services/Display/WidgetManager.DisplayPresence.cs"));
        Assert.Contains("WidgetTemporaryRaiseLeasePolicy.Forget(_temporaryRaiseLease, window.WindowHandle)", locate);
    }

    private static WidgetConfig Widget(string id, string display="external") => new()
    {
        Id=id, Name="private-"+id, WidgetKind=WidgetKind.File, ScreenBindingMode=WidgetScreenBindingMode.Pinned,
        BoundScreenId=display, BoundScreenLabel=display, PositionMonitorStableId=display, PositionMonitorDeviceName=display,
        PositionAnchor=WidgetPositionAnchors.LeftTop, PositionMarginX=12,PositionMarginY=20, Width=280,Height=410,
        X=display=="internal" ? 12 : -1482, Y=25, BoundsCoordinateVersion=WidgetConfig.CurrentBoundsCoordinateVersion,
        IsVisible=true
    };

    private static WidgetTopologyMonitorProfile Screen(string name, int left=0, double scale=1) => new()
    {
        StableId=name,DeviceName=name,MonitorWidth=1500,MonitorHeight=960,MonitorX=left,WorkAreaX=left,
        WorkAreaWidth=1500,WorkAreaHeight=910,DpiScale=scale,IsPrimary=name=="internal"
    };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void UnplugAndTemporaryRevealDoNotChangeTheOriginalLayout(bool adaptive)
    {
        var a=Widget("main","internal");
        var b=Widget("group");
        var s=new AppSettings{Widgets=[a,b],AdaptiveDisplayLayout=adaptive};
        var svc=new WidgetTopologyLayoutService();
        var two=WidgetTopologyLayoutService.CreateSnapshotForTest(Screen("external",-1500,1.5), Screen("internal"));
        var one=WidgetTopologyLayoutService.CreateSnapshotForTest(Screen("internal"));
        svc.Activate(s,two);
        ScreenPresence.Set(s,b,true);
        svc.CaptureSurface(s,b,two,0,true);
        var saved=s.WidgetTopologyLayouts[two.Key].Surfaces[b.Id];
        double margin=saved.PositionMarginX;
        for(int i=0;i<10;i++)
        {
            svc.Activate(s,one);
            Assert.True(ScreenPresence.Hidden(s,b));
            Assert.False(LayoutParticipation.Occupies(s,b));
            Assert.Equal(1,ScreenPresence.Count(s));
            Assert.False(b.IsDisabled);
            Assert.True(b.IsVisible);
            Assert.Equal("external",b.BoundScreenId);
            Assert.Equal(12,a.X,4);
            if(i%2==0)
            {
                ScreenPresence.Set(s,b,true,temporary:true);
                svc.Recalibrate(s,one);
                Assert.Equal(0,ScreenPresence.Count(s));
                Assert.True(LayoutParticipation.Occupies(s,b));
                Assert.Equal("external",b.BoundScreenId);
                Assert.True(b.X>=0);
            }
            svc.Activate(s,two);
            Assert.False(ScreenPresence.Hidden(s,b));
            Assert.Empty(ScreenPresence.TemporaryIds(s));
            Assert.Equal(-1482,b.X,3);
            Assert.Equal(margin,s.WidgetTopologyLayouts[two.Key].Surfaces[b.Id].PositionMarginX);
            Assert.Equal(280,b.Width,4);
            Assert.Equal(410,b.Height,4);
        }
    }

    [Fact]
    public void AGroupIsOneHiddenItemAndAClosedMemberCannotReappear()
    {
        var a=Widget("a"); var b=Widget("b");
        var g=new WidgetGroupConfig{Id="group",SurfaceId="group",ActiveMemberId=a.Id,MemberIds=[a.Id,b.Id],
            BoundScreenId="external",ScreenBindingMode=WidgetScreenBindingMode.Pinned,IsVisible=true};
        var s=new AppSettings{Widgets=[a,b],WidgetGroups=[g]};
        ScreenPresence.Observe(s,["internal","external"]);
        ScreenPresence.Set(s,b,true);
        Assert.True(g.OnlyOnBoundScreen && a.OnlyOnBoundScreen && b.OnlyOnBoundScreen);
        ScreenPresence.Observe(s,["internal"]);
        Assert.Equal(1,ScreenPresence.Count(s));
        Assert.Null(LayoutParticipation.Member(s,g));
        var rect=new RectInt32(0,0,1500,910);
        var screens=new[]{new WidgetScreenInfo(1,"internal","internal",rect,rect,true,1)};
        Assert.Empty(WidgetPlacementPreviewResolver.ResolveSurfaces(s,screens,n=>n.ToString(),x=>x));
        Assert.Single(WidgetPlacementPreviewResolver.ResolveSurfaces(s,screens,n=>n.ToString(),x=>x,true));
        ScreenPresence.Set(s,b,true,true);
        Assert.Equal(2,ScreenPresence.TemporaryIds(s).Length);
        ScreenPresence.Set(s,a,true);
        g.IsVisible=false;
        Assert.Equal(0,ScreenPresence.Count(s));
        ScreenPresence.Observe(s,["external"]);
        Assert.False(g.IsVisible);
        Assert.Empty(ScreenPresence.TemporaryIds(s));
        ScreenPresence.Set(s,b,false);
        Assert.False(a.OnlyOnBoundScreen || b.OnlyOnBoundScreen || g.OnlyOnBoundScreen);
    }

    [Fact]
    public void OldDataAndTemporarySessionRemainSeparateAcrossRestart()
    {
        var w=Widget("one");
        var s=new AppSettings{Widgets=[w]};
        var ctx=SettingsJsonContext.Default.AppSettings;
        Assert.DoesNotContain("onlyOnBoundScreen",JsonSerializer.Serialize(s,ctx),StringComparison.OrdinalIgnoreCase);
        ScreenPresence.Observe(s,["internal"]);
        Assert.False(ScreenPresence.Hidden(s,w));
        ScreenPresence.Set(s,w,true,true);
        string json=JsonSerializer.Serialize(s,ctx);
        var reloaded=JsonSerializer.Deserialize(json,ctx)!;
        var b=Assert.Single(reloaded.Widgets);
        Assert.True(ScreenPresence.Hidden(reloaded,b));
        Assert.Empty(ScreenPresence.TemporaryIds(reloaded));
        ScreenPresence.Observe(reloaded,["EXTERNAL"]);
        Assert.False(ScreenPresence.Hidden(reloaded,b));
        Assert.Throws<InvalidOperationException>(()=>ScreenPresence.Set(reloaded,b,true,true));
        ScreenPresence.Observe(reloaded,["other-of-same-size"]);
        Assert.True(ScreenPresence.Hidden(reloaded,b));
        Assert.False(ScreenPresence.CanMerge(reloaded,b,Widget("public")));
        b.IsDisabled=true;
        Assert.Equal(0,ScreenPresence.Count(reloaded));
        b.IsDisabled=false;
        b.ScreenBindingMode=WidgetScreenBindingMode.FollowPrimary;
        ScreenPresence.Set(reloaded,b,false);
        Assert.Throws<InvalidOperationException>(()=>ScreenPresence.Set(reloaded,b,true));
    }

    [Theory]
    [InlineData(WidgetKind.Custom)]
    [InlineData(WidgetKind.Weather)]
    [InlineData(WidgetKind.Music)]
    public void FeatureAvailabilityPrecedesScreenRules(WidgetKind kind)
    {
        var w=Widget("item");w.WidgetKind=kind;
        var s=new AppSettings{Widgets=[w]};
        FeatureWidgetSettings.SetEnabled(s,kind,true);
        ScreenPresence.Observe(s,["internal"]);
        ScreenPresence.Set(s,w,true);
        Assert.Equal(1,ScreenPresence.Count(s));
        FeatureWidgetSettings.SetEnabled(s,kind,false);
        Assert.Equal(0,ScreenPresence.Count(s));
        ScreenPresence.Observe(s,["external"]);
        Assert.False(LayoutParticipation.Available(s,w));
        if(kind==WidgetKind.Custom)
        {
            w.Metadata["custom.parkedByUser"]="true";
            FeatureWidgetSettings.SetEnabled(s,kind,true);
            Assert.False(LayoutParticipation.Available(s,w));
        }
    }

    [Fact]
    public void DisplayCommandsRoundTripThroughGeneratedIpcMetadata()
    {
        foreach(var op in Enum.GetValues<DisplayRuleAction>())
        {
            var cmd = new DisplayRuleChange(op,"widget","external","internal");
            var type=SettingsIpcJsonContext.Default.DisplayRuleChange;
            Assert.Equal(cmd,SettingsIpcPayload.Decode(SettingsIpcPayload.Encode(cmd,type),type));
        }
        var result = new DisplayRuleState(["a"],["b"],"{}",15);
        var response=SettingsIpcJsonContext.Default.DisplayRuleState;
        var data=SettingsIpcPayload.Decode(SettingsIpcPayload.Encode(result,response),response)!;
        Assert.Equal(result.Hidden,data.Hidden);
        Assert.Equal(result.Temporary,data.Temporary);
        Assert.Equal(15,data.Undo);
    }

    [Fact]
    public async Task RecoveryIsOnlyInTheTrayWhenHiddenAndCarriesNoPrivateTitle()
    {
        var dir=Path.Combine(Path.GetTempPath(),"display-rule-tray-"+Guid.NewGuid().ToString("N"));
        var localization = new LocalizationService(new SettingsService(dir));
        bool invoked=false;
        Task Idle() => Task.CompletedTask;
        var normal=App.BuildTrayMenuEntriesCore(localization,true,false,null,Idle,_=>Idle(),Idle,Idle,Idle,Idle,Idle,Idle);
        var hidden=App.BuildTrayMenuEntriesCore(localization,true,false,null,Idle,_=>Idle(),Idle,Idle,Idle,Idle,Idle,Idle,
            hiddenDisplays:3,onDisplayRecovery:()=>{invoked=true;return Idle();});
        var row=Assert.Single(hidden.Where(r=>!normal.Any(n=>n.CommandId==r.CommandId)));
        Assert.Equal(localization.Format("DisplayScope.Find",3),row.Text);
        Assert.DoesNotContain("private-",row.Text);
        await row.Action!();
        Assert.True(invoked);
    }

    [Fact]
    public void AmbiguousDevicesAndSameResolutionDoNotRevealRestrictedWidgets()
    {
        var w=Widget("one");
        var s=new AppSettings{Widgets=[w]};
        ScreenPresence.Set(s,w,true);
        ScreenPresence.Observe(s,["external","EXTERNAL","internal"]);
        Assert.True(ScreenPresence.Hidden(s,w));
        ScreenPresence.Observe(s,["internal"]);
        ScreenPresence.Set(s,w,true,true);
        w.BoundScreenId="a-different-device";
        Assert.True(ScreenPresence.Hidden(s,w));
        ScreenPresence.Observe(s,["internal"]);
        Assert.Empty(ScreenPresence.TemporaryIds(s));
    }

    [Fact]
    public void ColdStartWithoutHomeAndSameKeyRecalibrationPreserveOriginalReference()
    {
        var w=Widget("one"); var s=new AppSettings{Widgets=[w],AdaptiveDisplayLayout=true};
        var svc=new WidgetTopologyLayoutService();
        var home=WidgetTopologyLayoutService.CreateSnapshotForTest(Screen("external",-1500),Screen("internal"));
        var laptop=WidgetTopologyLayoutService.CreateSnapshotForTest(Screen("internal"));
        svc.Activate(s,home);
        ScreenPresence.Set(s,w,true);
        svc.CaptureSurface(s,w,home,10,true);
        var ctx=SettingsJsonContext.Default.AppSettings;
        s=JsonSerializer.Deserialize(JsonSerializer.Serialize(s,ctx),ctx)!;
        svc=new WidgetTopologyLayoutService();
        w=s.Widgets[0];
        svc.Activate(s,laptop);
        Assert.True(ScreenPresence.Hidden(s,w));
        Assert.False(LayoutParticipation.Available(s,w));
        Assert.Equal(1, ScreenPresence.Count(s));
        ScreenPresence.Set(s,w,true,true);
        svc.Recalibrate(s,laptop);
        Assert.True(LayoutParticipation.Available(s,w));
        ScreenPresence.Set(s,w,true);
        svc.Recalibrate(s,laptop);
        Assert.False(LayoutParticipation.Available(s,w));
        svc.Activate(s,home);
        Assert.Equal(-1488,w.X,5);
        Assert.Equal(410,s.WidgetTopologyLayouts[home.Key].Surfaces[w.Id].ManualHeightDips);
        Assert.True(w.OnlyOnBoundScreen);
    }

    [Fact]
    public void ProtectedWidgetsCannotMergeIntoAnUnrestrictedOrDifferentHomeGroup()
    {
        var w=Widget("one");var other=Widget("two");var s=new AppSettings{Widgets=[w,other]};
        ScreenPresence.Set(s,w,true);
        Assert.False(ScreenPresence.CanMerge(s,w,other));
        ScreenPresence.Set(s,other,true);
        Assert.True(ScreenPresence.CanMerge(s,w,other));
        other.BoundScreenId="internal";
        Assert.False(ScreenPresence.CanMerge(s,w,other));
    }

    [Fact]
    public void PassiveHintsAvoidStartupWakeAndPresentationAndExplicitRequestsAreCoalesced()
    {
        const string watcher = "display-area-watcher";
        Assert.True(DisplayHintPolicy.FirstDisconnect(watcher,2,true,false));
        foreach (var reason in new[]{"startup", "lifecycle-resume", "unlock", "startup-drift"})
            Assert.False(DisplayHintPolicy.FirstDisconnect(watcher+","+reason,2,true,false));
        Assert.False(DisplayHintPolicy.FirstDisconnect(watcher,2,true,true));
        Assert.False(DisplayHintPolicy.FirstDisconnect(watcher,2,false,false));
        Assert.False(DisplayHintPolicy.FirstDisconnect(watcher,0,true,false));
        Assert.False(DisplayHintPolicy.CanShow(true,0,20000));
        Assert.False(DisplayHintPolicy.CanShow(false,20000,24999));
        Assert.True(DisplayHintPolicy.CanShow(false,20000,25000));
        Assert.False(DisplayHintPolicy.ExplicitReveal(0,true,false));
        Assert.True(DisplayHintPolicy.ExplicitReveal(2,false,false));
        Assert.False(DisplayHintPolicy.ExplicitReveal(2,false,true));
        Assert.True(DisplayHintPolicy.ExplicitReveal(2,true,true));
    }

    [Fact]
    public void OnlyBorrowedUnrestrictedPanelCanBecomeACapsuleWhenNoNormalSlotFits()
    {
        var main=Widget("local","internal");
        main.Width=1500; main.Height=835; main.X=main.PositionMarginX=0;main.Y=main.PositionMarginY=0;
        main.IsSizeLocked=true;
        var visitor=Widget("visitor");
        visitor.IsSizeLocked=true;
        var restricted=Widget("offline");
        restricted.OnlyOnBoundScreen=true;
        var s=new AppSettings { Widgets=[main,visitor,restricted],AdaptiveDisplayLayout=true };
        var service=new WidgetTopologyLayoutService();
        var normal=WidgetTopologyLayoutService.CreateSnapshotForTest(Screen("internal"),Screen("external",-1500));
        var compact=WidgetTopologyLayoutService.CreateSnapshotForTest(Screen("internal"));
        service.Activate(s,normal);
        service.Activate(s,compact);
        Assert.Equal("visitor", Assert.Single(service.CrowdedVisitors));
        Assert.True(ScreenPresence.Hidden(s,restricted));
        Assert.Equal(835,main.Height);
        Assert.Equal(0,main.Y);
        service.Activate(s,normal);
        Assert.Empty(service.CrowdedVisitors);
        Assert.False(ScreenPresence.Hidden(s,restricted));
    }

    [Fact]
    public void RestrictedHomeIsNotReplacedByModelOnly()
    {
        var old=@"\\?\DISPLAY#AAA0001#first#{a}";
        var other=@"\\?\DISPLAY#AAA0001#second#{b}";
        var map=new MonitorIdentityMap([Screen(other)], [new WidgetTopologyLayoutProfile{Monitors=[Screen(old)]}]);
        map.Observe(old,null);
        Assert.True(map.HasReplacement(old));
        var home=map.ResolveHome(old,WidgetScreenBindingMode.Pinned,"origin",true);
        Assert.Equal(old,home.Id);
        Assert.Equal(WidgetScreenBindingMode.Pinned,home.Mode);
    }
}
