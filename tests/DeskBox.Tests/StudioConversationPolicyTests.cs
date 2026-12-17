using System.Text.Json.Nodes;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.Services.Studio;

namespace DeskBox.Tests;

public sealed class StudioConversationPolicyTests
{
    [Theory]
    [InlineData("你可以做什么", StudioTurnIntent.Answer)]
    [InlineData("你可以做什么？", StudioTurnIntent.Answer)]
    [InlineData("你还能做哪些", StudioTurnIntent.Answer)]
    [InlineData("先不改，只聊聊你可以做什么", StudioTurnIntent.Answer)]
    [InlineData("如果改成周视图会怎么样？", StudioTurnIntent.Answer)]
    [InlineData("有没有什么有想象力的格子", StudioTurnIntent.Propose)]
    [InlineData("有没有什么有想象力的格子？", StudioTurnIntent.Propose)]
    [InlineData("先不做，能不能给我几种不同的设计", StudioTurnIntent.Propose)]
    [InlineData("What if we add a date picker?", StudioTurnIntent.Answer)]
    [InlineData("Do not generate anything yet. How would it work?", StudioTurnIntent.Answer)]
    [InlineData("帮我做一个有想象力的格子", StudioTurnIntent.Edit)]
    [InlineData("就按第二个做", StudioTurnIntent.Edit)]
    [InlineData("把当前按钮换成圆形", StudioTurnIntent.Edit)]
    [InlineData("帮我把这个问题修好", StudioTurnIntent.Edit)]
    [InlineData("Plan first, then wait for me.", StudioTurnIntent.Propose)]
    [InlineData("Build a new tiny meter", StudioTurnIntent.Edit)]
    public void UnderstandPurposeWithOrWithoutWorkspace(string text, StudioTurnIntent expected)
    {
        foreach (bool existing in new[] {true,false})
            Assert.Equal(expected, StudioProcessTracePlanner.ResolveTurnIntent(text,existing,
                targetNodePath:existing ? "#selected":null,hasReferenceImages:true));
    }

    [Theory]
    [InlineData("说说优缺点")]
    [InlineData("还不错")]
    [InlineData("第二个呢")]
    [InlineData("我喜欢第一个")]
    [InlineData("好")]
    [InlineData("继续")]
    [InlineData("I prefer the first idea")]
    [InlineData("这张图可以做出来吗")]
    public void ContextIsNotPermission(string message)
    {
        var route = StudioProcessTracePlanner.ResolveTurnIntent(message,true,followingDiscussion:true,followingProposal:true);
        Assert.NotEqual(StudioTurnIntent.Edit,route);
    }

    [Fact]
    public void RoutingFailureAndFabricatedEvidenceAreReadOnly()
    {
        const string user = "Montre-moi les options";
        Assert.Equal(StudioTurnIntent.Answer, StudioConversation.Read("{}",user));
        Assert.Equal(StudioTurnIntent.Answer, StudioConversation.Read("no json",user));
        Assert.Equal(StudioTurnIntent.Answer, StudioConversation.Read("""{"intent":"edit","evidence":"create this"}""",user));
        Assert.Equal(StudioTurnIntent.Answer, StudioConversation.Read("""{"intent":"answer","intent":"edit","evidence":"options"}""",user));
        Assert.Equal(StudioTurnIntent.Propose, StudioConversation.Read("""{"intent":"propose"}""",user));
        Assert.Equal(StudioTurnIntent.Edit, StudioConversation.Read("""{"intent":"edit","evidence":"Crée"}""","Crée ce calendrier"));
        var history = new[] {new StudioChatMessage { Id="1", Role="assistant", Kind="proposal", Text="ideas",
            ClarifyQuestions=[new("style","direction",[new("A self-contained brief","Option A")])] }};
        Assert.True(StudioConversation.Discussing(history));
        Assert.Contains("A self-contained brief", StudioConversation.Context(history));
    }

    private const string Heading = """
        {"schemaVersion":1,"id":"custom.journey","name":"旅程","root":"body",
        "elements":{"body":{"type":"Stack","children":["strip","data"]},
        "strip":{"type":"Grid","columns":"*,Auto","children":["title","plus"]},
        "title":{"type":"Text","style":"bodyStrong","text":"🌱 旅程"},
        "plus":{"type":"Button","text":"+","onClick":{"type":"state.increment","key":"n","value":1}},
        "data":{"type":"Text","text":"${state.n}","style":"title"}},"state":{"n":0}}
        """;

    [Fact]
    public void RemoveOnlyTitleKeepAdjacentActionRealContentAndOldLayout()
    {
        string clean = StudioTitlePolicy.Normalize(Heading,null,null,InnerTitlePreference.Default,out bool blocked);
        Assert.False(blocked);
        var graph=JsonNode.Parse(clean)!["elements"]!;
        Assert.Null(graph["title"]);
        Assert.Equal("Auto", graph["strip"]!["columns"]!.ToString());
        Assert.Equal("plus",graph["strip"]!["children"]![0]!.ToString());
        Assert.NotNull(graph["plus"]!["onClick"]);
        Assert.Equal("${state.n}",graph["data"]!["text"]!.ToString());
        Assert.NotNull(CustomWidgetManifestParser.Parse(clean).Manifest);
        Assert.Equal(clean, StudioTitlePolicy.Normalize(clean,null,null,InnerTitlePreference.Default,out _));
        Assert.Equal(Heading,StudioTitlePolicy.Normalize(Heading,Heading,null,InnerTitlePreference.Default,out _));
        Assert.Equal(Heading,StudioTitlePolicy.Normalize(Heading,null,null,InnerTitlePreference.Allow,out _));
        Assert.Equal(clean,StudioTitlePolicy.Normalize(Heading,Heading,null,InnerTitlePreference.Remove,out _));
    }

    [Fact]
    public void LocalizedTitleAndUnsafeDeletion()
    {
        var catalog=CustomWidgetLocaleCatalog.ParseCatalogJson("""{"en-US":{"name":"Journey","caption":"Journey"}}""");
        string input=Heading.Replace("🌱 旅程","${$i18n.caption}").Replace("旅程","${$i18n.name}");
        string clean=StudioTitlePolicy.Normalize(input,null,catalog,InnerTitlePreference.Default,out bool blocked);
        Assert.False(blocked);
        Assert.Null(JsonNode.Parse(clean)!["elements"]!["title"]);
        string action=Heading.Replace("\"style\":\"bodyStrong\"","\"style\":\"bodyStrong\",\"onClick\":{\"type\":\"state.increment\"}");
        Assert.Equal(action,StudioTitlePolicy.Normalize(action,null,null,InnerTitlePreference.Default,out blocked));
        Assert.True(blocked);
    }

    [Theory]
    [InlineData("把原生标题改成海岸",0)]
    [InlineData("取名叫明天的风",0)]
    [InlineData("不要在内容区添加标题",2)]
    [InlineData("在内容区顶部加一个大标题",1)]
    [InlineData("请保留里面的标题",1)]
    [InlineData("Add a heading inside the widget",1)]
    [InlineData("Make a widget titled Waves",0)]
    public void TitleConsent(string text,int preference) =>
        Assert.Equal(preference,(int)StudioTitlePolicy.Preference(text));

    [Fact]
    public void OnlyAnAcceptedUserEditCanCarryTitleConsent()
    {
        StudioChatMessage user = new() { Id = "u", Role = "user", Kind = "prompt", Text = "内容区顶部显示标题" };
        StudioChatMessage edit = new() { Id = "a", Role = "assistant", Kind = "edit", Text = "done" };
        Assert.Equal(InnerTitlePreference.Allow,StudioTitlePolicy.ForTurn("换颜色",[user,edit],Heading));
        Assert.Equal(InnerTitlePreference.Remove,StudioTitlePolicy.ForTurn("取消内部标题",[user,edit],Heading));
        Assert.Equal(InnerTitlePreference.Default,StudioTitlePolicy.ForTurn("换颜色",[user,edit with {Kind="answer"}],Heading));
        Assert.Equal(InnerTitlePreference.Default,StudioTitlePolicy.ForTurn("另做一个",[user,edit],null));
        Assert.Equal(InnerTitlePreference.Default,StudioTitlePolicy.ForTurn("换颜色",[user with {IsSuperseded=true},edit],Heading));
        Assert.Equal(InnerTitlePreference.Default,StudioTitlePolicy.ForTurn("换颜色",[edit with {Text=user.Text}],Heading));
    }

    [Fact]
    public void AFailedAssertionSurvivesAWeakerModelTest()
    {
        var prior=StudioOutcomeChecks.Read("""{"checks":[{"op":"click","id":"do"},{"op":"assert","computed":"total","value":3}]}""");
        var weaker=StudioOutcomeChecks.Read("""{"checks":[{"op":"click","id":"do"},{"op":"assert","state":"level","value":2}]}""");
        var plan=StudioOutcomeChecks.Replay(null,prior,null,false)!;
        var replace=StudioOutcomeChecks.Replay(null,weaker,null,false)!;
        var budget=new StudioRequestBudget();
        var failure=JsonNode.Parse("""{"failure":"computed_mismatch","steps":[{"op":"click","ok":true},{"op":"assert","ok":false}]}""")!.AsObject();
        var pass=JsonNode.Parse("""{"complete":true,"measured":true,"status":"passed"}""")!.AsObject();
        budget.Trials.Observe(plan,failure,budget);
        budget.Trials.Observe(replace,pass,budget);
        Assert.Same(prior,budget.Trials.ForReview(replace,null,null,false)!.Steps);
        budget.Trials.Observe(plan,pass,budget);
        Assert.False(budget.Trials.HasPending);
        Assert.Equal(10,budget.Limit);
        budget.Trials.Invalid();
        Assert.False(budget.Trials.UseHostTrial);
        budget.Trials.Invalid();
        Assert.True(budget.Trials.UseHostTrial);
    }

    [Fact]
    public void ComparePaintNotIdentityAndFlagOverlappingTargets()
    {
        var a=new CustomWidgetCanvasElementSpec("circle","one",Radius:"10",Cx:"20",Cy:"35",Fill:"#ff0000");
        var b=a with { Id="two" };
        static int Hash(CustomWidgetCanvasElementSpec p) => StudioCanvasObservation.Fingerprint([p],s=>s);
        Assert.Equal(Hash(a),Hash(b));
        Assert.NotEqual(Hash(a),Hash(b with { Cx="25" }));
        Assert.NotEqual(Hash(a),Hash(b with { Fill="#00ff00" }));
        Assert.Equal(1,StudioCanvasObservation.CoincidentTargets([a,b]));
        Assert.Equal(0,StudioCanvasObservation.CoincidentTargets([a,b with {Cy="5"}]));
    }
}
