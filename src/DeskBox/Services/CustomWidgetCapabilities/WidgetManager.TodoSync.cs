using DeskBox.Models;
using DeskBox.Services.CustomWidgetCapabilities;
using DeskBox.ViewModels;

namespace DeskBox.Services;

public sealed partial class WidgetManager
{
    internal Task<WidgetConfig[]> GetSyncTodoListsAsync() => RunOnUiThreadAsync(() =>
        Task.FromResult(FeatureWidgetSettings.IsEnabled(_settingsService.Settings, WidgetKind.Todo)
            ? _settingsService.Settings.WidgetLayout.Widgets.Where(IsSyncableTodo).ToArray()
            : Array.Empty<WidgetConfig>()));

    private bool IsSyncableTodo(WidgetConfig config) =>
        config.WidgetKind == WidgetKind.Todo && !config.IsDisabled && !IsDeleted(config.Id);

    internal Task<string> SyncTodoAsync(WidgetConfig target, TodoSyncCommand command, CancellationToken token) =>
        TodoCapabilityMutations.RunSerializedAsync(() => RunOnUiThreadAsync(async () =>
        {
            // Approval can outlive a removed list. Never redirect a pending write to a new default.
            bool StillAvailable() => !token.IsCancellationRequested && IsSyncableTodo(target) &&
                FeatureWidgetSettings.IsEnabled(_settingsService.Settings, WidgetKind.Todo) &&
                _settingsService.Settings.WidgetLayout.Widgets.Contains(target);

            if (!StillAvailable()) return DeskBoxAgentBridgeServer.BuildErrorJson("todo.unavailable");
            var (adapter, host) = FindLiveTodoAdapterWithHost(target.Id);
            if (adapter is not null)
            {
                string result = await command.ApplyAsync(adapter.ViewModel);
                if (command.Op != "todo.list" && host?.CurrentContent == adapter)
                    host.RefreshCompactPresentationFromHost();
                return result;
            }

            // A group can keep a list unloaded. Use the same VM operations (including
            // recurrence, reminder cleanup and tombstones) and recheck ownership after I/O.
            string root = CustomWidgetHostSnapshotService.ResolveWidgetsRootForSettings(_settingsService);
            using var headless = new TodoWidgetViewModel(new TodoWidgetStore(root, target.Id),
                _localizationService, target, _settingsService);
            await headless.InitializeAsync();
            if (!StillAvailable()) return DeskBoxAgentBridgeServer.BuildErrorJson("todo.unavailable");
            return await command.ApplyAsync(TryGetLiveTodoViewModel(target.Id) ?? headless);
        }), token);
}
