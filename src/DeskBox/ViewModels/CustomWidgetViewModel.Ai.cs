using DeskBox.Contracts;
using DeskBox.Models;
using DeskBox.Services;

namespace DeskBox.ViewModels;

public sealed partial class CustomWidgetViewModel
{
    private CustomWidgetManifest? _aiCapabilityManifest;
    private bool _usesAiService;

    internal bool UsesAiService
    {
        get
        {
            if (!ReferenceEquals(_aiCapabilityManifest, Manifest))
            {
                _aiCapabilityManifest = Manifest;
                _usesAiService = Manifest.UsesAiService();
            }
            return _usesAiService;
        }
    }

    internal void ClearStaleAiFailure()
    {
        if (_isDisposed || !_state.TryGetValue("aiStatus", out var status) || status != "error") return;
        SyncFlatStateValue("aiError", string.Empty);
        SyncFlatStateValue("aiStatus", "idle");
        _aiAndLocalExecutor?.ResetAiBackoff();
    }

    internal void ReportAiFailure(string message)
    {
        _aiCapabilityManifest = Manifest;
        _usesAiService = true;
        SyncFlatStateValue("aiStatus", "error");
        SyncFlatStateValue("aiError", message);
        // Retain the feedback contract for nonvisual consumers and collapsed widgets.
        FeedbackRequested?.Invoke(this, new WidgetFeedbackRequestedEventArgs(
            new WidgetFeedbackRequest(message, WidgetFeedbackSeverity.Warning)) { PresentedInline = true });
    }

    // A connection check never resubmits the user's text or replays the action chain.
    internal async Task RecheckAiServiceAsync()
    {
        if (_isDisposed || PreviewRuntime is not null || !_state.TryGetValue("aiError", out var previous) ||
            string.IsNullOrWhiteSpace(previous)) return;
        using var runtime = AcquireAiRuntime();
        var service = runtime.Service;
        string? provider = service.ResolveActiveProviderId(_preferredAiProviderResolver());
        if (provider is null) return;
        long generation = service.CredentialStore.Generation;
        var check = await service.TestConnectionAsync(provider);
        if (_isDisposed || generation != service.CredentialStore.Generation ||
            service.ResolveActiveProviderId(_preferredAiProviderResolver()) != provider ||
            !_state.TryGetValue("aiError", out var current) || current != previous ||
            !_state.TryGetValue("aiStatus", out var status) || status != "error") return;

        SyncFlatStateValue("aiError", check.Success ? "" : check.ErrorMessage);
        if (check.Success)
        {
            ActionExecutor.ResetAiBackoff();
            SyncFlatStateValue("aiStatus", "idle");
            RaiseFeedback(AiServiceFeedback.Text("Connected", ActiveCultureName), WidgetFeedbackSeverity.Info);
        }
        NotifyViewRebuildRequested();
    }

    public async Task<(bool Success, string Message)> SaveAndTestAiCredentialAsync(AiProviderCredentialEntry entry)
    {
        var (ok, msg, _) = await CustomWidgetAiMonitorSource.Shared.TestAndSaveCredentialAsync(entry);
        if (ok && entry.Enabled && !_isDisposed)
        {
            _state[CustomWidgetAiMonitorEngine.KeySelectedProvider] = entry.ProviderId;
            await PersistStoreAsync();
        }
        return (ok, msg);
    }

    public async Task RemoveAiCredentialAsync(string providerId)
    {
        await CustomWidgetAiMonitorSource.Shared.RemoveCredentialAsync(providerId);
    }
}
