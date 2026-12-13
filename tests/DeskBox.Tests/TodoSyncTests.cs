using System.Text.Json;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.Services.CustomWidgetCapabilities;
using DeskBox.ViewModels;
using Xunit;

namespace DeskBox.Tests;

public sealed class TodoSyncTests
{
    private static TodoSyncCommand Parse(string op, string json)
    {
        using var doc = JsonDocument.Parse(json);
        return TodoSyncCommand.Parse("todo." + op, doc.RootElement);
    }

    [Fact]
    public async Task Sync_UpsertAndRetry_RetainsIdentityAfterLocalEditAndDeletion()
    {
        string folder = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var store = new TodoWidgetStore(folder, "list");
            var settings = new SettingsService();
            var config = new WidgetConfig { Id = "list", WidgetKind = WidgetKind.Todo };
            using var vm = new TodoWidgetViewModel(store, new LocalizationService(settings), config, settings);
            await vm.InitializeAsync();
            var add = Parse("add", """{"text":"Write report","dueIso":"2026-12-15","priority":"high","externalSource":"a","externalId":"7"}""");
            var replies = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ =>
                TodoCapabilityMutations.RunSerializedAsync(() => add.ApplyAsync(vm), default)));
            Assert.Single(replies.Where(s => s.Contains("\"changed\":true")));
            var row = Assert.Single(vm.Items).Item;
            string id = row.Id;
            row.Notes = "private notes";
            await vm.UpdateItemTextAsync(id, "Local");
            await Parse("add", """{"text":"Synced","externalSource":"a","externalId":"7"}""").ApplyAsync(vm);
            Assert.Equal(id, Assert.Single(vm.Items).Id);
            Assert.Equal("Synced", row.Text);
            Assert.Equal("high", TodoCapabilityMutations.ResolvePriorityString(row));
            Assert.True(row.DueDate.HasValue);
            var update = Parse("update", """{"externalSource":"a","externalId":"7","completed":true}""");
            Assert.Contains("\"changed\":true", await update.ApplyAsync(vm));
            Assert.Contains("\"changed\":false", await update.ApplyAsync(vm));
            Assert.True(row.IsCompleted);
            Assert.Contains("todo.conflict", await (update with { IfUpdatedAt = "stale", Completed = false }).ApplyAsync(vm));
            await vm.InitializeAsync();
            var list = Parse("list", """{"completed":true}""");
            string answer = await list.ApplyAsync(vm);
            Assert.Contains("Synced", answer);
            Assert.DoesNotContain("private notes", answer);
            Assert.DoesNotContain("Synced", await (list with { Completed = false }).ApplyAsync(vm));
            await (add with { ExternalSource = "b" }).ApplyAsync(vm);
            Assert.Equal(2, vm.Items.Count);
            var remove = Parse("remove", """{"externalSource":"a","externalId":"7"}""");
            Assert.Contains("\"changed\":true", await remove.ApplyAsync(vm));
            await vm.InitializeAsync();
            Assert.Contains("\"changed\":false", await remove.ApplyAsync(vm));
            Assert.Contains("todo.deleted", await add.ApplyAsync(vm));
            Assert.Equal("b", Assert.Single(vm.Items).Item.ExternalSource);
            Assert.Contains(id, await Parse("list", """{"includeDeleted":true}""").ApplyAsync(vm));
            Assert.DoesNotContain(id, await Parse("list", "{}").ApplyAsync(vm));
            var data = await store.LoadReadOnlySnapshotAsync();
            Assert.Equal("7", data.Items.Single(x => x.Id == id).ExternalId);
        }
        finally { Directory.Delete(folder, true); }
    }

    [Fact]
    public async Task TodoPipe_AndMcp_RoundTripAcrossIndependentClients()
    {
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var settings = new SettingsService(Path.Combine(root, "settings"));
            await settings.LoadAsync();
            FeatureWidgetSettings.SetEnabled(settings.Settings, WidgetKind.Todo, true);
            string widgetId = Guid.NewGuid().ToString("N");
            settings.Settings.WidgetLayout.Widgets.Add(new WidgetConfig { Id = widgetId, Name = "Test", WidgetKind = WidgetKind.Todo });
            var files = new FileService();
            var manager = new WidgetManager(settings, files, TestOrganizerServices.Create(settings, files),
                new ThemeService(settings), new QuickCaptureService(new QuickCaptureStore(Path.Combine(root, "notes"))),
                () => Path.Combine(root, "desktop"), recycleManagedFolderDeletes: false);
            string pipe = "deskbox-todo-test-" + Guid.NewGuid().ToString("N");
            bool permitted = false;
            await using var server = new DeskBoxAgentBridgeServer(pipe, () => manager,
                commitApprovalProvider: _ => Task.FromResult(permitted));
            server.Start();
            async Task<string> Add()
            {
                string? resp = await DeskBoxAgentBridgeClient.TrySendAsync(w =>
                {
                    w.WriteString("op", "todo.add");
                    w.WriteString("widgetId", widgetId);
                    w.WriteString("externalSource","sample");
                    w.WriteString("externalId","A");
                    w.WriteString("text","Example");
                }, pipe, connectTimeoutMs: 5000);
                return Assert.IsType<string>(resp);
            }

            Assert.Contains("todo.denied", await Add());
            permitted = true;
            Assert.Contains("\"changed\":true", await Add());
            Assert.Contains("\"changed\":false", await Add());
            async Task<string> Invoke(string tool, string args)
            {
                string rpc = "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/call\",\"params\":{\"name\":\"deskbox_todo_" + tool +
                    "\",\"arguments\":{\"widgetId\":\"" + widgetId + "\"," + args + "}}}";
                using var result = JsonDocument.Parse((await DeskBoxAgentCliEntry.HandleMcpRpcMessageAsync(rpc, pipe))!);
                var payload = result.RootElement.GetProperty("result");
                return payload.GetProperty("content")[0].GetProperty("text").GetString()!;
            }

            const string key = "\"externalSource\":\"sample\",\"externalId\":\"A\"";
            Assert.Contains("Example", await Invoke("list", "\"completed\":false"));
            Assert.Contains("Updated", await Invoke("update", key + ",\"text\":\"Updated\",\"completed\":true"));
            Assert.DoesNotContain("Updated", await Invoke("list", "\"completed\":false"));
            Assert.Contains("Updated", await Invoke("list", "\"completed\":true"));
            Assert.Contains("deleted", await Invoke("remove", key));
            Assert.Contains("todo.deleted", await Invoke("add", key + ",\"text\":\"Replay\""));
            Assert.Contains("Unsupported", await Invoke("list", "\"op\":\"todo.remove\""));
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData("update", """{"id":"x","text":" "}""")]
    [InlineData("add", """{"text":"x","externalSource":"a"}""")]
    [InlineData("add", """{"text":"x","dueIso":"no"}""")]
    [InlineData("add", """{"text":"x","priority":"highest"}""")]
    [InlineData("remove", """{"externalId":"x"}""")]
    [InlineData("remove", """{"id":"x","externalSource":"a","externalId":"x"}""")]
    [InlineData("list", """{"includeDeleted":"true"}""")]
    [InlineData("update", """{"id":"x","isDeleted":true}""")]
    [InlineData("list", """{"approved":true}""")]
    public void Sync_FailClosed(string op, string json) => Assert.Throws<ArgumentException>(() => Parse(op, json));

    [Fact]
    public async Task Session_IsConnectionListAndOperationScoped()
    {
        var a = new WidgetConfig { Id = "a" };
        var b = new WidgetConfig { Id = "b" };
        int prompts = 0, writes = 0;
        var session = new DeskBoxAgentBridgeServer.TodoSession();
        var cmd = Parse("add", """{"text":"title","session":true}""");
        Task<string> Send(TodoSyncCommand c, WidgetConfig[] l, bool ok) =>
            DeskBoxAgentBridgeServer.DispatchTodoAsync(c, l, request =>
            {
                ++prompts;
                return Task.FromResult(ok);
            }, (_, _, _) => { ++writes; return Task.FromResult("sent"); }, session, default);
        Assert.Contains("choose_widget", await Send(cmd, [a, b], true));
        Assert.Contains("denied", await Send(cmd, [a], false));
        Assert.Equal("sent", await Send(cmd, [a], true));
        Assert.Equal("sent", await Send(cmd, [a], false));
        Assert.Equal(2, prompts);
        Assert.Contains("denied", await Send(cmd, [b], false));
        Assert.Contains("denied", await Send(cmd with { Session = false }, [a], false));
        Assert.Contains("denied", await Send(cmd with { Op = "todo.remove" }, [a], false));
        Assert.False(new DeskBoxAgentBridgeServer.TodoSession().Allows(a, cmd.Op));
        Assert.Equal(2, writes);
    }
}
