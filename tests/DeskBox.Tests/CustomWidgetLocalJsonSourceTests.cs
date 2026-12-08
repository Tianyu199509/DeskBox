using System.Text.Json;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.ViewModels;
using Xunit;

namespace DeskBox.Tests;

public sealed class CustomWidgetLocalJsonSourceTests
{
    [Theory]
    [InlineData("fileText")]
    [InlineData("command")]
    public async Task LocalJsonRefresh_PreservesLastGoodSnapshotAndRecovers(string type)
    {
        using var fixture = new Fixture(type);
        using var vm = await fixture.OpenAsync(structured: true);

        await File.WriteAllTextAsync(fixture.InputPath, "{");
        Assert.False(await fixture.Refresh(vm));
        Assert.Equal("error", vm.State["sourceStatus.device"]);
        Assert.False(vm.State.ContainsKey("sourceLastSuccessAt.device"));

        const string good = """{"version":1,"devices":[{"key":"a","charge":0},{"key":"b","charge":null},{"key":"c","charge":80}]}""";
        await File.WriteAllTextAsync(fixture.InputPath, good);
        Assert.True(await fixture.Refresh(vm));
        Assert.Equal("ok", vm.State["sourceStatus.device"]);
        Assert.Equal(1, vm.StateJson["revision"].GetInt32());
        var rows = vm.Collections["devices"];
        Assert.Equal(["a", "b"], rows.Select(row => row.Fields["id"]));
        Assert.Equal(["0", ""], rows.Select(row => row.Fields["percent"]));
        string stamp = vm.State["sourceLastSuccessAt.device"];
        Assert.True(DateTimeOffset.TryParse(stamp, out _));
        string rawKey = type == "fileText" ? "fileText.device" : "commandStdout.device";
        int callbacks = vm.Computed["callbacks"].GetInt32();
        Assert.True(callbacks > 0);

        foreach (string? invalid in new string?[] { """{"version":2,"devices":[""", "", "text",
                     """{"version":2}""", """{"version":2,"devices":{}}""", """{"devices":[]}""", null })
        {
            if (invalid is null) File.Delete(fixture.InputPath);
            else await File.WriteAllTextAsync(fixture.InputPath, invalid);
            Assert.False(await fixture.Refresh(vm));
            Assert.Equal("stale", vm.State["sourceStatus.device"]);
            Assert.False(string.IsNullOrWhiteSpace(vm.State["sourceError.device"]));
            Assert.Same(rows, vm.Collections["devices"]);
            Assert.Equal(1, vm.StateJson["revision"].GetInt32());
            Assert.Equal(stamp, vm.State["sourceLastSuccessAt.device"]);
            Assert.Equal(good, vm.State[rawKey]);
            Assert.Equal(callbacks, vm.Computed["callbacks"].GetInt32());
        }

        await File.WriteAllTextAsync(fixture.InputPath, """{"version":2,"devices":[]}""");
        Assert.True(await fixture.Refresh(vm));
        Assert.Empty(vm.Collections["devices"]);
        Assert.Equal("ok", vm.State["sourceStatus.device"]);
        Assert.Equal("", vm.State["sourceError.device"]);
        Assert.Equal(2, vm.StateJson["revision"].GetInt32());
        Assert.Equal(callbacks + 1, vm.Computed["callbacks"].GetInt32());
    }

    [Theory]
    [InlineData("fileText")]
    [InlineData("command")]
    public async Task TextRefresh_PreservesRawAndLineModes(string type)
    {
        using var fixture = new Fixture(type);
        using var vm = await fixture.OpenAsync(structured: false);
        await File.WriteAllTextAsync(fixture.InputPath, "{work in progress\r\nline two");
        Assert.True(await fixture.Refresh(vm));
        Assert.Equal(["{work in progress", "line two"], vm.Collections["devices"].Select(row => row.Fields["text"]));
        Assert.Equal("{work in progress\r\nline two", vm.State["raw"]);

        await File.WriteAllTextAsync(fixture.InputPath, "");
        Assert.True(await fixture.Refresh(vm));
        Assert.Empty(vm.Collections["devices"]);
        Assert.Equal("", vm.State["raw"]);
    }

    [Theory]
    [InlineData("fileText")]
    [InlineData("command")]
    public void RowMapping_RequiresATargetCollection(string type)
    {
        string manifest = $$$"""
            {
              "schemaVersion": 1, "id":"custom.row-map", "name":"Rows",
              "sources":[{"type":"{{{type}}}","path":"snapshot.json","command":"tool.exe","itemsPath":"$.devices"}],
              "root":"main","elements":{"main":{"type":"Text","text":"Rows"}}
            }
            """;
        var parsed = CustomWidgetManifestParser.Parse(manifest);
        Assert.Contains(parsed.Diagnostics, d => d.IsError && d.Path == "$.sources[0].targetCollection");
    }

    [Fact]
    public async Task FileSnapshot_RetriesSharingViolationAndHonorsCancellation()
    {
        using var fixture = new Fixture("fileText");
        await File.WriteAllTextAsync(fixture.InputPath, "[]");
        Task<CustomWidgetFileReadOutcome> pending;
        using (File.Open(fixture.InputPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            pending = CustomWidgetLocalFileEngine.ReadSnapshotSourceAsync(fixture.InputPath, 0, default);
            Assert.False(pending.IsCompleted);
        }
        var result = await pending;
        Assert.True(result.Succeeded, result.ErrorMessage);
        Assert.Equal("[]", result.Content);

        await File.WriteAllTextAsync(fixture.InputPath, "");
        using var cts = new CancellationTokenSource();
        var empty = CustomWidgetLocalFileEngine.ReadSnapshotSourceAsync(fixture.InputPath, 0, cts.Token);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => empty);
    }

    private sealed class Fixture(string type) : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("deskbox-local-json-");
        public string InputPath => Path.Combine(_directory.FullName, "snapshot.json");

        public Task<bool> Refresh(CustomWidgetViewModel vm) => type == "fileText"
            ? vm.RefreshFileTextSourcesNowAsync("device")
            : vm.RefreshCommandSourcesNowAsync("device");

        public async Task<CustomWidgetViewModel> OpenAsync(bool structured)
        {
            const string id = "custom.local-json-test";
            var source = new Dictionary<string, object>
            {
                ["type"] = type, ["id"] = "device", ["targetCollection"] = "devices"
            };
            if (type == "fileText") source["path"] = InputPath;
            else
            {
                source["command"] = Path.Combine(Environment.SystemDirectory, "cmd.exe");
                source["args"] = new[] { "/d", "/c", "type", "snapshot.json" };
                source["workingDirectory"] = _directory.FullName;
            }
            if (structured)
            {
                source["itemsPath"] = "$.devices";
                source["fieldMap"] = new { id = "key", percent = "charge" };
                source["stateMap"] = new { revision = "$.version" };
                source["maxItems"] = 2;
            }
            else source["stateKey"] = "raw";

            string manifest = JsonSerializer.Serialize(new
            {
                schemaVersion = 1, id, name = "Local JSON", root = "root",
                elements = new { root = new { type = "Text", text = "Devices" } },
                script = "logic.js", collections = new { devices = new { maxItems = 10 } },
                sources = new[] { source }
            });
            var store = new CustomWidgetDataStore(id, _directory.FullName);
            await store.WriteWorkspaceBundleAsync(manifest,
                "export function onSourceData(ctx) { ctx.computed.callbacks = Number(ctx.computed.callbacks || 0) + 1; }", locales: null);
            var settings = new SettingsService(Path.Combine(_directory.FullName, "settings"));
            var trust = new CustomWidgetTrustStore(_directory.FullName);
            trust.RegisterWidgetProvenance(id, trustedLocalAuthoring: true);
            trust.SetPermissionOverride(id, CustomWidgetPermissionKind.CommandExecution, enabled: true);
            var vm = new CustomWidgetViewModel(new WidgetConfig { Id = id, Name = "Local JSON", WidgetKind = WidgetKind.Custom },
                new LocalizationService(settings), store, settingsService: settings) { TrustStoreOverride = trust };
            vm.OnWindowVisibilityChanged(false);
            await vm.InitializeAsync();
            return vm;
        }

        public void Dispose() => _directory.Delete(recursive: true);
    }
}
