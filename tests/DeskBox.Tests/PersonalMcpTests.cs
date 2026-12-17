using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.Services.CustomWidgetCapabilities;

namespace DeskBox.Tests;

public sealed class PersonalMcpTests : IAsyncLifetime
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("DeskBox-Personal-MCP-");
    private readonly string _widget = Guid.NewGuid().ToString("N");
    private readonly HashSet<string> _calls = [];
    private readonly List<AgentCommitApprovalRequest> _approvals = [];
    private SettingsService _settings = null!;
    private QuickCaptureService _notes = null!;
    private DeskBoxAgentBridgeServer _server = null!;
    private Process? _process;
    private bool _approve;
    private string? _opened;
    private int _serial;
    private Action? _duringApproval;
    private readonly Dictionary<string, int> _rpcCounts = [];
    private string Pipe => new DeskBoxDataPathService(_root.FullName).AgentBridgePipeName;

    public Task InitializeAsync() => StartAsync();

    private async Task StartAsync()
    {
        _settings = new SettingsService(Path.Combine(_root.FullName, "settings"));
        await _settings.LoadAsync();
        FeatureWidgetSettings.SetEnabled(_settings.Settings, WidgetKind.Todo, true);
        FeatureWidgetSettings.SetEnabled(_settings.Settings, WidgetKind.QuickCapture, true);
        _settings.Settings.WidgetLayout.Widgets.Clear();
        _settings.Settings.WidgetLayout.Widgets.Add(new WidgetConfig { Id = _widget, Name = "Work", WidgetKind = WidgetKind.Todo });
        var files = new FileService();
        _notes = new QuickCaptureService(new QuickCaptureStore(Path.Combine(_root.FullName, "notes")));
        var manager = new WidgetManager(_settings, files, TestOrganizerServices.Create(_settings, files),
            new ThemeService(_settings), _notes, () => Path.Combine(_root.FullName, "desktop"), recycleManagedFolderDeletes: false);
        _server = new DeskBoxAgentBridgeServer(Pipe, () => manager, commitApprovalProvider: request =>
        {
            _approvals.Add(request);
            _duringApproval?.Invoke();
            return Task.FromResult(_approve);
        }, openNote: (id, _) => _opened = id);
        _server.Start();
        if (Environment.GetEnvironmentVariable("DESKBOX_TEST_MCP_EXE") is { Length: > 0 } exe)
        {
            // Only a Debug build honors DESKBOX_DEV_DATA_ROOT. No writes are enabled until
            // a request has reached this exact test host's denial callback.
            Assert.True(Path.IsPathFullyQualified(exe) && File.Exists(exe));
            var info = new ProcessStartInfo(exe, "--mcp")
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8,
                WorkingDirectory = Path.GetDirectoryName(exe)!
            };
            info.Environment["DESKBOX_DEV_DATA_ROOT"] = _root.FullName;
            _process = Process.Start(info)!;
        }
        var init = await Rpc("initialize", new JsonObject { ["protocolVersion"]="2025-03-26" });
        Assert.NotNull(init["serverInfo"]);
        // Verify that this process reached the isolated approval provider before enabling writes.
        _approve = false;
        int count = _approvals.Count;
        await Error("todo.list", new() { ["widgetId"]=_widget }, "denied");
        Assert.Equal(count + 1, _approvals.Count);
    }

    private async Task StopAsync()
    {
        if (_process is not null)
        {
            _process.StandardInput.Close();
            await _process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(0, _process.ExitCode);
            _process.Dispose();
            _process = null;
        }
        await _server.DisposeAsync();
    }

    public async Task DisposeAsync()
    {
        Console.WriteLine($"MCP messages: {_serial}, external process: {_process is not null}, calls: " +
            string.Join(", ", _rpcCounts.Select(pair => $"{pair.Key}={pair.Value}")));
        await StopAsync();
        _root.Delete(recursive: true);
    }

    private async Task<JsonNode> Rpc(string method, JsonObject args)
    {
        var request = new JsonObject { ["jsonrpc"]="2.0", ["id"]=++_serial, ["method"]=method, ["params"]=args };
        string? response;
        if (_process is null)
        {
            using var input = new MemoryStream(Encoding.UTF8.GetBytes(request.ToJsonString()+"\n"));
            using var output = new MemoryStream();
            await DeskBoxAgentCliEntry.RunMcpStdioLoopAsync(input, output, Pipe);
            response = Encoding.UTF8.GetString(output.ToArray());
        }
        else
        {
            await _process.StandardInput.WriteLineAsync(request.ToJsonString());
            await _process.StandardInput.FlushAsync();
            response = await _process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(20));
        }
        var root = JsonNode.Parse(response!)!;
        Assert.Null(root["error"]);
        Assert.Equal(_serial, root["id"]!.GetValue<int>());
        return root["result"]!;
    }

    private async Task<(bool Error, string Body)> Call(string op, JsonObject args)
    {
        _calls.Add(op);
        _rpcCounts[op] = _rpcCounts.GetValueOrDefault(op) + 1;
        var result = await Rpc("tools/call", new JsonObject
        {
            ["name"]="deskbox_" + op.Replace('.', '_'), ["arguments"]=args.DeepClone()
        });
        return (result["isError"]!.GetValue<bool>(), result["content"]![0]!["text"]!.GetValue<string>());
    }

    private async Task<JsonNode> Ok(string op, JsonObject args)
    {
        var (error, body) = await Call(op, args);
        Assert.False(error, $"{op}: {body}");
        return JsonNode.Parse(body)!;
    }

    private async Task Error(string op, JsonObject args, string expected)
    {
        var (error, body) = await Call(op, args);
        Assert.True(error, $"{op} unexpectedly succeeded.");
        Assert.Contains(expected, body, StringComparison.OrdinalIgnoreCase);
    }

    private static JsonObject J(string json) => JsonNode.Parse(json)!.AsObject();
    private static JsonObject Id(string id) => new() { ["id"]=id };
    private static string ItemId(JsonNode result) => result["item"]!["id"]!.ToString();

    [Fact]
    public async Task RealTransport_AllPersonalTools_ApprovalPersistenceAndInteroperation()
    {
        var tools = (await Rpc("tools/list", new()))["tools"]!.AsArray();
        foreach (var tool in PersonalTools.All)
            Assert.Single(tools, t => t!["name"]!.ToString()==tool.Name);
        var create = J("""{"title":"项目","body":"甲\n乙","format":"markdown","pinned":true,"tags":["工作/项目"],"appearance":"mint","externalSource":"client","externalId":"A"}""");
        await Error("note.create",create,"denied");
        await Error("todo.add",new() { ["text"]="denied" },"denied");
        Assert.Empty((await _notes.GetDataAsync()).Items);
        _approve = true;
        var first = await Ok("note.create",create);
        string note = ItemId(first);
        Assert.Equal(note, ItemId(await Ok("note.create",create)));
        var found = await Ok("note.search",new() { ["q"]="乙",["tag"]="工作",["pinned"]=true });
        Assert.Single(found["items"]!.AsArray());
        var initial = (await Ok("note.get",Id(note)))["item"]!;
        Assert.Equal("markdown",initial["format"]!.ToString());
        Assert.Equal("mint",initial["appearance"]!.ToString());
        var edit = Id(note);
        edit["bodyMode"]="append";
        edit["body"]="\n丙";
        edit["ifUpdatedAt"]=initial["updatedAt"]!.ToString();
        await Ok("note.update",edit);
        await Error("note.update",edit,"conflict");
        foreach (var (mode,text,anchor) in new[]{ ("prepend","序\n",""),("insertAfter","一","甲"),("insertBefore","二","乙"),("replaceText","三","丙") })
        {
            var part=Id(note);
            part["bodyMode"]=mode;
            part["body"]=text;
            if(anchor.Length>0) part["anchor"]=anchor;
            await Ok("note.update",part);
        }
        Assert.Equal("序\n甲一\n二乙\n三",(await Ok("note.get",Id(note)))["item"]!["body"]!.ToString());
        await Error("note.update", new() { ["id"]=note, ["bodyMode"]="replaceText",["anchor"]="none",["body"]="x" },"anchor");
        var split=await Ok("note.split",new() { ["id"]=note,["separator"]="\n" });
        Assert.Equal(4,split["ids"]!.AsArray().Count);
        var merged=await Ok("note.merge",new(){ ["ids"]=split["ids"]!.DeepClone(), ["separator"]=" / " });
        Assert.Equal("序 / 甲一 / 二乙 / 三",(await Ok("note.get",Id(merged["ids"]![0]!.ToString())))["item"]!["body"]!.ToString());
        await Ok("note.open",Id(note));
        Assert.Equal(note,_opened);
        await Ok("note.update", new(){ ["id"]=note,["archived"]=true });
        Assert.False((await Ok("note.get",Id(note)))["item"]!["pinned"]!.GetValue<bool>());
        await Ok("note.update", new(){ ["id"]=note,["archived"]=false, ["position"]=1 });
        var link=await Ok("note.create",new(){ ["url"]="https://example.invalid/path" });
        Assert.Equal("link",link["item"]!["type"]!.ToString());

        var add=J("""{"text":"Review","priority":"high","notes":"private detail","steps":[{"text":"read","completed":true},{"text":"reply"}],"reminderMinutes":30,"recurrence":"weekly","weekdays":[1,3,5],"externalSource":"issues","externalId":"42"}""");
        add["dueAt"]=DateTimeOffset.Now.AddDays(2).Date.AddHours(15).ToString("yyyy-MM-dd'T'HH:mmzzz");
        string task=ItemId(await Ok("todo.add",add));
        Assert.Equal(task,ItemId(await Ok("todo.add",add)));
        var list=await Ok("todo.list",new(){ ["priority"]="high",["q"]="Review",["completed"]=false });
        Assert.Single(list["items"]!.AsArray());
        Assert.DoesNotContain("private detail",list.ToJsonString());
        var detail=(await Ok("todo.get",Id(task)))["item"]!;
        Assert.Equal(2,detail["steps"]!.AsArray().Count);
        Assert.Equal("private detail",detail["notes"]!.ToString());
        Assert.Equal(3,detail["weekdays"]!.AsArray().Count);
        Assert.Equal(30,detail["reminderMinutes"]!.GetValue<int>());
        Assert.Contains("T15:00",detail["dueAt"]!.ToString());
        await Ok("todo.update",new(){ ["id"]=task, ["color"]="blue", ["important"]=false, ["position"]=0,
            ["snoozeUntil"]=DateTimeOffset.Now.AddMinutes(15).ToString("O") });
        await Error("todo.update",new(){["id"]=task,["text"]="stale",["ifUpdatedAt"]=detail["updatedAt"]!.ToString()},"conflict");
        await Ok("todo.update",new(){["id"]=task,["completed"]=true});
        var completed=(await Ok("todo.get",Id(task)))["item"]!;
        Assert.NotNull(completed["nextTaskId"]);
        await Ok("todo.update",new(){["id"]=task,["completed"]=false});
        await Ok("todo.update",new(){["id"]=task,["recurrence"]="daily",["intervalDays"]=3});
        await Ok("todo_note.link",new(){["action"]="link",["todoId"]=task,["noteId"]=note});
        var links=await Ok("todo_note.link",new(){["action"]="list",["noteId"]=note});
        Assert.Single(links["links"]!.AsArray());
        await Ok("todo_note.link",new(){["action"]="unlink",["todoId"]=task,["noteId"]=note});
        var fromNote=await Ok("todo_note.link",new(){["action"]="fromNote",["noteId"]=note});
        Assert.Equal(note,fromNote["noteId"]!.ToString());
        var fromTask=await Ok("todo_note.link",new(){["action"]="fromTodo",["todoId"]=task});
        Assert.Contains("private detail",(await Ok("note.get",Id(fromTask["noteId"]!.ToString())))["item"]!["body"]!.ToString());

        var upload=JsonNode.Parse("""[{"fileName":"readme.txt","dataBase64":"aGVsbG8="}]""")!;
        foreach (var (kind,id) in new[]{("todo",task),("note",note)})
        {
            await Ok(kind+".update",new(){["id"]=id,["addAttachments"]=upload.DeepClone()});
            var retry = await Ok(kind+".update",new(){["id"]=id,["addAttachments"]=upload.DeepClone()});
            Assert.False(retry["changed"]!.GetValue<bool>());
            var files=(await Ok(kind+".get",Id(id)))["item"]!["attachments"]!.AsArray();
            string fileId=Assert.Single(files)!["id"]!.ToString();
            var request=new JsonObject{["id"]=id,["kind"]=kind,["attachmentId"]=fileId};
            _approve=false;
            await Error("todo_note.attachment",request,"denied");
            _approve=true;
            Assert.Equal("aGVsbG8=",(await Ok("todo_note.attachment",request))["dataBase64"]!.ToString());
            await Ok(kind+".update",new(){["id"]=id,["removeAttachmentIds"]=new JsonArray(fileId)});
            await Error("todo_note.attachment",request,"unavailable");
        }
        var picture=await Ok("note.create",new(){["imageBase64"]="iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII="});
        Assert.Equal("image",picture["item"]!["type"]!.ToString());
        var image = await Ok("todo_note.attachment",new() { ["kind"]="note",["id"]=ItemId(picture),["attachmentId"]="image" });
        Assert.StartsWith("iVBORw0",image["dataBase64"]!.ToString());
        var batch=J("""{"operations":[{"op":"note.create","arguments":{"title":"batch","body":"text"}},{"op":"todo.add","arguments":{"text":"batch"}},{"op":"todo_note.link","arguments":{"action":"link","noteId":"$0","todoId":"$1"}},{"op":"note.remove","arguments":{"id":"missing"}}]}""");
        _approve=false;
        batch["preview"]=true;
        Assert.True((await Ok("todo_note.batch",batch))["preview"]!.GetValue<bool>());
        batch["preview"]=false;
        await Error("todo_note.batch",batch,"denied");
        Assert.DoesNotContain((await _notes.GetDataAsync()).Items,n=>n.Title=="batch");
        _approve=true;
        int prompts=_approvals.Count;
        var outcome=await Ok("todo_note.batch",batch);
        Assert.Equal(3,outcome["succeeded"]!.GetValue<int>());
        Assert.Equal(1,outcome["failed"]!.GetValue<int>());
        Assert.Equal(prompts+1,_approvals.Count);
        Assert.Equal(4,_approvals.Last().PersonalActions!.Count);
        foreach (var (kind,id) in new[]{("todo",task),("note",note)})
        {
            await Ok(kind+".remove",Id(id));
            await Error(kind+".get",Id(id),"deleted");
            await Ok(kind+".restore",Id(id));
            await Ok(kind+".get",Id(id));
        }
        await StopAsync();
        await StartAsync();
        _approve=true;
        Assert.Equal("序\n甲一\n二乙\n三",(await Ok("note.get",Id(note)))["item"]!["body"]!.ToString());
        var restored=(await Ok("todo.get",Id(task)))["item"]!;
        Assert.Equal(3,restored["intervalDays"]!.GetValue<int>());
        Assert.Equal("blue",restored["color"]!.ToString());
        Assert.Equal(2,restored["steps"]!.AsArray().Count);
        Assert.Single(restored["noteIds"]!.AsArray());
        Assert.Equal(PersonalTools.All.Length,_calls.Count);
        Console.WriteLine($"Verified {_calls.Count} personal tools, {_serial} JSON-RPC messages and restart. External stdio process: {_process is not null}.");
    }

    [Fact]
    public async Task Guardrails_SpoofingPrivacyReadOnlyAndFailedReferences()
    {
        _approve = true;
        int prior = _approvals.Count;
        await Error("todo.add", J("""{"text":"skip","approved":true}"""), "Unsupported");
        await Error("todo.add", J("""{"text":"skip","session":true}"""), "Unsupported");
        await Error("note.search", J("""{"op":"note.remove"}"""), "Unsupported");
        await Error("note.update", J("""{"id":"x","filePath":"C:/private"}"""), "Unsupported");
        await Error("todo_note.batch", J("""{"operations":[{"op":"note.get","arguments":{"id":"x"}}]}"""), "batch");
        await Error("todo_note.batch", J("""{"operations":[{"op":"todo_note.batch","arguments":{}}]}"""), "batch");
        await Error("todo_note.batch", J("""{"operations":[{"op":"todo.add","arguments":{"text":"a"}},{"op":"note.remove","arguments":{"id":"$0"}}]}"""), "reference");
        await Error("todo_note.batch", J("""{"operations":[{"op":"note.remove","arguments":{"id":"$1"}}]}"""), "reference");
        await Error("todo.add", J("""{"text":"skip","dueAt":"2027-08-01T08:00"}"""), "dueAt");
        await Error("todo.add", J("""{"text":"skip","dueIso":"2026-02-29"}"""), "dueIso");
        await Error("todo.add", J("""{"text":"skip","priority":"urgent"}"""), "priority");
        Assert.Equal(prior, _approvals.Count);
        await Error("todo.add", J("""{"text":"x","steps":[{"text":"step","completed":5}]}"""), "completed");
        await Error("todo.add", J("""{"text":"x","recurrence":"weekly"}"""), "due date");
        await Error("note.create", J("""{"url":"file:///C:/private.txt"}"""), "url");
        await Error("note.create", J("""{"imageBase64":"YmFk"}"""), "image");
        await Error("note.create", J("""{"body":"x","addAttachments":[{"fileName":"../private.txt","dataBase64":"YQ=="}]}"""), "fileName");
        await Error("note.create", J("""{"body":"x","addAttachments":[{"fileName":"bad.exe","dataBase64":"YQ=="}]}"""), "fileName");
        await Error("note.create", J("""{"body":"x","addAttachments":[{"fileName":"ok.txt","dataBase64":"?"}]}"""), "base64");
        Assert.Empty((await Ok("todo.list", new()))["items"]!.AsArray());
        Assert.Empty((await Ok("note.search", new()))["items"]!.AsArray());
        var note = ItemId(await Ok("note.create", new() { ["body"]="secret repeated repeated" }));
        var edit = new JsonObject { ["id"]=note, ["bodyMode"]="replaceText", ["anchor"]="repeated", ["body"]="overwrite" };
        await Error("note.update", edit, "ambiguous");
        var owner = new object();
        _notes.TrackEditor(owner, () => note);
        await Error("note.remove", Id(note), "edit_in_progress");
        await Error("note.update", new() { ["id"]=note, ["body"]="lost" }, "edit_in_progress");
        _notes.TrackEditor(owner, () => null);
        var updated = await Ok("note.update", new() { ["id"]=note, ["pinned"]=true });
        Assert.DoesNotContain("secret",updated.ToJsonString());
        var batch = J("""{"operations":[{"op":"note.update","arguments":{"id":"missing","title":"error"}},{"op":"note.remove","arguments":{"id":"$0"}},{"op":"todo.add","arguments":{"text":"keep"}}]}""");
        var result = await Ok("todo_note.batch", batch);
        Assert.Equal(2, result["failed"]!.GetValue<int>());
        Assert.Single((await Ok("todo.list", new()))["items"]!.AsArray());
        Assert.Equal("secret repeated repeated",(await Ok("note.get", Id(note)))["item"]!["body"]!.ToString());

        _settings.Settings.WidgetLayout.Widgets.Add(new WidgetConfig { Id="other", Name="other", WidgetKind=WidgetKind.Todo });
        await Error("todo.add", new() { ["text"]="wrong list" }, "choose_widget");
        Assert.Equal(2,(await Ok("todo.list", new()))["lists"]!.AsArray().Count);
        await Ok("todo.add", new() { ["widgetId"]="other", ["text"]="other list" });
        Assert.Single((await Ok("todo.list", new() { ["widgetId"]=_widget }))["items"]!.AsArray());
        FeatureWidgetSettings.SetEnabled(_settings.Settings, WidgetKind.Todo, false);
        await Error("todo.list", new(), "no_enabled_list");
        FeatureWidgetSettings.SetEnabled(_settings.Settings, WidgetKind.QuickCapture, false);
        await Error("note.get", Id(note), "disabled");
    }

    [Fact]
    public async Task V162_ExistingNativeStores_PatchAndRestart_KeepPrivateFields()
    {
        var todo = new TodoWidgetStore(CustomWidgetHostSnapshotService.ResolveWidgetsRootForSettings(_settings), _widget);
        var notes = new QuickCaptureStore(Path.Combine(_root.FullName, "notes"));
        string outside = Path.Combine(_root.FullName, "private.txt");
        await File.WriteAllTextAsync(outside, "private");
        string file = Path.Combine(notes.AttachmentDirectory, "legacy-note", "archive.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        await File.WriteAllTextAsync(file, "archive");
        var legacy = J("""
            {"version":4,"items":[{"id":"legacy-note","title":"笔记","body":"# 保留原文\n内容","contentFormat":"Markdown",
            "tags":["资料/旧"],"appearancePreset":"MistBlue","popoutWidth":315,"attachments":[
            {"id":"safe","displayName":"archive.txt","storageMode":"managed"},
            {"id":"unsafe","displayName":"private.txt","storageMode":"managed"},
            {"id":"link","displayName":"private.txt","storageMode":"linked"}]}],
            "recentItems":[{"id":"clip","isRecent":true,"body":"private clipboard","sourceKind":"Clipboard"}]}
            """);
        var attachments = legacy["items"]![0]!["attachments"]!;
        attachments[0]!["filePath"]=file;
        attachments[1]!["filePath"]=outside;
        attachments[2]!["filePath"]=outside;
        await File.WriteAllTextAsync(notes.StorePath, legacy.ToJsonString());
        await File.WriteAllTextAsync(todo.StorePath, """
            {"version":4,"items":[{"id":"legacy-task","text":"文档","isImportant":true,"notes":"旧备注",
            "steps":[{"id":"step","text":"检查","isCompleted":true}],"reminderOffsetMinutes":10,
            "dueDate":"2027-05-01T09:15:00+08:00","hasDueTime":true}]}
            """);
        _approve = true;
        await Error("note.get",Id("clip"),"not_found");
        Assert.Empty((await Ok("note.search",new() { ["q"]="private clipboard" }))["items"]!.AsArray());
        var original = await Ok("note.get",Id("legacy-note"));
        Assert.DoesNotContain(_root.Name,original.ToJsonString());
        var request = new JsonObject { ["kind"]="note", ["id"]="legacy-note", ["attachmentId"]="safe" };
        Assert.Equal("YXJjaGl2ZQ==",(await Ok("todo_note.attachment",request))["dataBase64"]!.ToString());
        foreach (string id in new[] { "unsafe","link" })
        {
            request["attachmentId"]=id;
            await Error("todo_note.attachment",request,"unavailable");
        }
        await Ok("note.update",new() { ["id"]="legacy-note",["pinned"]=true });
        await Ok("todo.update",new() { ["id"]="legacy-task",["text"]="整理文档" });
        var deleted = ItemId(await Ok("note.create",new() { ["body"]="temporary" }));
        await Ok("note.remove",Id(deleted));
        await StopAsync();
        await StartAsync();
        _approve=true;
        await Error("note.restore", Id(deleted), "undo_expired");
        var n = (await Ok("note.get",Id("legacy-note")))["item"]!;
        Assert.Equal("markdown",n["format"]!.ToString());
        Assert.Equal("# 保留原文\n内容",n["body"]!.ToString());
        Assert.Equal("资料/旧",n["tags"]![0]!.ToString());
        Assert.Equal("mistBlue",n["appearance"]!.ToString());
        var task = (await Ok("todo.get",Id("legacy-task")))["item"]!;
        Assert.Equal("整理文档",task["text"]!.ToString());
        Assert.Equal("旧备注",task["notes"]!.ToString());
        Assert.True(task["steps"]![0]!["completed"]!.GetValue<bool>());
        Assert.True(task["important"]!.GetValue<bool>());
        Assert.Equal(10,task["reminderMinutes"]!.GetValue<int>());
        var stored = await notes.LoadAsync();
        Assert.Equal(4,stored.Version);
        Assert.Equal(4,(await todo.LoadAsync()).Version);
        Assert.Equal("private clipboard", Assert.Single(stored.RecentItems).Body);
        Assert.Equal(315, stored.Items.Single(i => i.Id=="legacy-note").PopoutWidth);
    }

    [Fact]
    public async Task RevalidateTargetAfterApproval_RepeatUndoAndManagedAttachments()
    {
        _approve = true;
        var widgets = _settings.Settings.WidgetLayout.Widgets;
        var old = Assert.Single(widgets);
        _duringApproval = () =>
        {
            widgets.Clear();
            widgets.Add(new WidgetConfig { Id = old.Id, Name = "replaced", WidgetKind = WidgetKind.Todo });
        };
        await Error("todo.add", new() { ["text"]="wrong target" }, "unavailable");
        _duringApproval = null;
        Assert.Empty((await Ok("todo.list", new()))["items"]!.AsArray());

        var task = ItemId(await Ok("todo.add", new()
        {
            ["text"]="repeat", ["dueIso"]=DateTime.Today.AddDays(1).ToString("yyyy-MM-dd"),
            ["recurrence"]="daily", ["reminderMinutes"]=0
        }));
        await Ok("todo.update", new() { ["id"]=task, ["completed"]=true });
        var next = (await Ok("todo.get",Id(task)))["item"]!["nextTaskId"]!.ToString();
        await Ok("todo.update", new() { ["id"]=task, ["completed"]=false });
        await Error("todo.get",Id(next),"deleted");
        await Ok("todo.update", new() { ["id"]=task, ["dueIso"]="clear" });
        Assert.Equal("none",(await Ok("todo.get",Id(task)))["item"]!["recurrence"]!.ToString());
        var note = ItemId(await Ok("note.create", new()
        {
            ["body"]="preserved", ["imageBase64"]="iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII="
        }));
        await Ok("note.update", new() { ["id"]=note, ["clearImage"]=true });
        Assert.Equal("text",(await Ok("note.get",Id(note)))["item"]!["type"]!.ToString());
        await Error("todo_note.attachment", new() { ["kind"]="note", ["id"]=note, ["attachmentId"]="image" }, "unavailable");
        foreach (var (kind,id) in new[] { ("note",note), ("todo",task) })
        {
            var add = J("""{"addAttachments":[{"fileName":"a.txt","dataBase64":"YQ=="}]}""");
            add["id"]=id;
            await Ok(kind+".update",add);
            var item = (await Ok(kind+".get",Id(id)))["item"]!;
            var fileId = Assert.Single(item["attachments"]!.AsArray())!["id"]!.ToString();
            var deleted = await Ok(kind+".remove",Id(id));
            await Error(kind+".restore",new() { ["id"]=id,["ifUpdatedAt"]=item["updatedAt"]!.ToString() }, "conflict");
            await Ok(kind+".restore",new() { ["id"]=id,["ifUpdatedAt"]=deleted["item"]!["updatedAt"]!.ToString() });
            var content = await Ok("todo_note.attachment",new() { ["kind"]=kind,["id"]=id,["attachmentId"]=fileId });
            Assert.Equal("YQ==",content["dataBase64"]!.ToString());
        }
        _duringApproval = () => FeatureWidgetSettings.SetEnabled(_settings.Settings, WidgetKind.QuickCapture, false);
        await Error("note.remove", Id(note), "disabled");
        _duringApproval = null;
        FeatureWidgetSettings.SetEnabled(_settings.Settings, WidgetKind.QuickCapture, true);
        Assert.Equal("preserved",(await Ok("note.get",Id(note)))["item"]!["body"]!.ToString());
    }
}
