using DeskBox.Models;

namespace DeskBox.Services;

public sealed partial class WidgetManager
{
    internal event Action? StartupWidgetReady;

    private readonly HashSet<WidgetConfig> _pendingStartupShells = new(ReferenceEqualityComparer.Instance);

    private async Task RestoreOneStartupWidgetAsync(WidgetConfig config, bool keepPreparedForAnimation)
    {
        bool allowEarlyShell = StartupWidgetRestoreRunner.CanShowPendingShell(config,
            keepPreparedForAnimation, WidgetGroupSettings.FindByMember(_settingsService.Settings, config.Id) is not null);
        if (allowEarlyShell) _pendingStartupShells.Add(config);
        try
        {
            var window = await CreateRegisteredWidgetFromConfigAsync(
                config, keepPreparedForAnimation: keepPreparedForAnimation);
            if (!keepPreparedForAnimation && !App.IsShuttingDown && !IsDeleted(config.Id) &&
                window is not DeskBox.Views.ContentWidgetWindow { IsClosing: true })
                StartupWidgetReady?.Invoke();
        }
        finally
        {
            if (allowEarlyShell) _pendingStartupShells.Remove(config);
        }
    }
}
