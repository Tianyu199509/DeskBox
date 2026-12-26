using System.Reflection;
using DeskBox.Controls.WidgetContents;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.ViewModels;

namespace DeskBox.Tests;

public sealed class CustomWidgetStoreOrderingTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("DeskBox-StoreOrder-");
    private const string Manifest = """
        {
          "schemaVersion": 1, "id": "custom.reader-order", "name": "Reader",
          "settings": [{"key":"size","type":"number","label":"Size","default":"17"}],
          "state": {"fontSize":14}, "root":"body",
          "elements":{"body":{"type":"Text","text":"Hello","fontSize":"${state.fontSize}"}}
        }
        """;

    private async Task<CustomWidgetViewModel> CreateAsync()
    {
        var settings = new SettingsService(Path.Combine(_folder.FullName, "settings"));
        var store = new CustomWidgetDataStore("reader", Path.Combine(_folder.FullName, "widgets"));
        await store.WriteWorkspaceBundleAsync(Manifest, logicJs: null, locales: null);
        var vm = new CustomWidgetViewModel(new WidgetConfig { Id = "reader", Name = "Reader", WidgetKind = WidgetKind.Custom },
            new LocalizationService(settings), store: store, dispatcherQueue: null, settingsService: settings);
        await vm.InitializeAsync();
        return vm;
    }

    private static Task SetSize(CustomWidgetViewModel vm, string value) =>
        vm.ExecuteActionsAsync([new CustomWidgetActionSpec("state.set", Key: "fontSize", Value: value)]);

    private static double RenderedSize(CustomWidgetViewModel vm)
    {
        var profile = CustomWidgetHostAppearanceProfile.FromSettings(new AppSettings());
        var renderer = new CustomWidgetNativeRenderer(vm, appearanceProvider: () => profile);
        Assert.True(renderer.TryResolveExplicitFontSize(vm.Manifest.View, vm.CreateEvaluationContext(), out var result));
        return result;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OlderReadCannotRollBackAnActionQueuedBehindIt(bool setting)
    {
        using var vm = await CreateAsync();
        await SetSize(vm, "15");
        // Queue a disk read of the old value followed by a real action and
        // save. Hold the actual I/O gate to enforce the order without sleeps.
        var gate = Assert.IsType<SemaphoreSlim>(typeof(CustomWidgetDataStore)
            .GetField("_gate", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(vm.Store));
        await gate.WaitAsync();
        Task reload, save;
        try
        {
            reload = vm.ReloadStoreOnlyFromDiskAsync();
            save = setting ? vm.SetSettingValueAsync("size", "21") : SetSize(vm, "16");
            Assert.False(reload.IsCompleted);
            Assert.False(save.IsCompleted);
        }
        finally { gate.Release(); }
        await Task.WhenAll(reload, save).WaitAsync(TimeSpan.FromSeconds(5));
        var disk = await vm.Store.ReloadFromDiskAsync();
        Assert.Equal(setting ? "15" : "16", disk.State["fontSize"]);
        Assert.Equal(setting ? 15d : 16d, RenderedSize(vm));
        Assert.Equal(setting ? "21" : "17", vm.CreateEvaluationContext().Settings["size"]);
        Assert.Equal(disk.Settings["size"], vm.CreateEvaluationContext().Settings["size"]);
    }

    [Fact]
    public async Task WatcherSkipsOwnWritesButAcceptsAnImmediateExternalEdit()
    {
        using var vm = await CreateAsync();
        await SetSize(vm, "15");
        long revision = vm.StateMutationVersion;
        await vm.ReloadStoreOnlyFromDiskAsync(onlyIfChanged: true);
        Assert.Equal(revision, vm.StateMutationVersion);
        var peer = new CustomWidgetDataStore("reader", Path.Combine(_folder.FullName, "widgets"));
        var updated = await peer.LoadAsync();
        updated.State["fontSize"] = "24";
        await peer.SaveAsync(updated);
        await vm.ReloadStoreOnlyFromDiskAsync(onlyIfChanged: true);
        Assert.Equal(24d, RenderedSize(vm));
    }

    [Fact]
    public async Task OtherWriterOnSharedStoreIsNotAnEcho()
    {
        using var vm = await CreateAsync();
        await SetSize(vm, "15");
        var observed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        vm.ViewRebuildRequested += (_, _) =>
        {
            if (vm.State["fontSize"] == "23") observed.TrySetResult();
        };
        var updated = await vm.Store.LoadAsync();
        updated.State["fontSize"] = "23";
        await vm.Store.SaveAsync(updated, origin: new object());
        await observed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(23d, RenderedSize(vm));
    }

    [Fact]
    public async Task SimultaneousReadsApplyTheNewestCommittedValue()
    {
        using var vm = await CreateAsync();
        await SetSize(vm, "15");
        var newest = await vm.Store.LoadAsync();
        newest.State["fontSize"] = "26";
        var gate = Assert.IsType<SemaphoreSlim>(typeof(CustomWidgetDataStore)
            .GetField("_gate", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(vm.Store));
        await gate.WaitAsync();
        Task first, write, last;
        try
        {
            first = vm.ReloadStoreOnlyFromDiskAsync();
            write = vm.Store.SaveAsync(newest, origin: vm);
            last = vm.ReloadStoreOnlyFromDiskAsync();
        }
        finally { gate.Release(); }
        await Task.WhenAll(first, write, last).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(26d, RenderedSize(vm));
    }

    [Fact]
    public async Task SharedStoreReadersHaveIndependentExternalEditCursors()
    {
        using var vm = await CreateAsync();
        await SetSize(vm, "16");
        var settings = new SettingsService(Path.Combine(_folder.FullName, "settings"));
        using var second = new CustomWidgetViewModel(
            new WidgetConfig { Id = "reader", Name = "Reader", WidgetKind = WidgetKind.Custom },
            new LocalizationService(settings), store: vm.Store, dispatcherQueue: null, settingsService: settings);
        await second.InitializeAsync();

        var external = new CustomWidgetDataStore("reader", Path.Combine(_folder.FullName, "widgets"));
        var change = await external.LoadAsync();
        change.State["fontSize"] = "28";
        await external.SaveAsync(change);
        await vm.ReloadStoreOnlyFromDiskAsync(onlyIfChanged: true);
        await second.ReloadStoreOnlyFromDiskAsync(onlyIfChanged: true);
        Assert.Equal(28d, RenderedSize(vm));
        Assert.Equal(28d, RenderedSize(second));
    }

    public void Dispose() => _folder.Delete(recursive: true);
}
