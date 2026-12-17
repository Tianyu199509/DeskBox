using System.Net;
using System.Net.Sockets;

namespace DeskBox.Services;

/// <summary>Only actionable, localized messages cross from model transports into UI and widget state.</summary>
internal static class AiServiceFeedback
{
    private static readonly string[] HelpKeys =
    [
        "Local", "Network", "Address", "Auth", "Balance", "Access", "Model", "Busy",
        "Response", "Timeout", "Missing", "NoModels", "Changed", "NewKey"
    ];

    internal static string Text(string reason, string? culture = null) =>
        string.IsNullOrWhiteSpace(culture)
            ? Localized.T("CustomWidget.AiHelp." + reason)
            : LocalizationService.TranslateForCulture(culture, "CustomWidget.AiHelp." + reason);

    internal static bool IsGuidance(string message, string? culture = null) =>
        HelpKeys.Any(key => string.Equals(message, Text(key, culture), StringComparison.Ordinal)) ||
        AiProviderCatalog.SupportedProviders.Any(preset => !preset.RequiresApiKey &&
            message == LocalProvider(preset, culture));

    private static string LocalProvider(CustomWidgetAiProviderPreset preset, string? culture = null) =>
        string.IsNullOrWhiteSpace(culture)
            ? Localized.Format("CustomWidget.AiHelp.LocalProvider", preset.DisplayName)
            : LocalizationService.FormatForCulture(culture, "CustomWidget.AiHelp.LocalProvider", preset.DisplayName);

    internal static string FromTransport(Exception ex, ResolvedAiInvocation route)
    {
        string message = FromException(ex, route.Endpoint);
        return !route.Preset.RequiresApiKey && message == Text("Local") ? LocalProvider(route.Preset) : message;
    }

    internal static bool IsLocal(string? endpoint) =>
        Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) && uri.IsLoopback;

    internal static string FromException(Exception ex, string? endpoint = null, string? culture = null)
    {
        if (ex is HttpRequestException { StatusCode: { } status })
            return FromResponse(status, null, culture);
        if (ex is OperationCanceledException or TimeoutException ||
            ex.GetBaseException() is SocketException { SocketErrorCode: SocketError.TimedOut })
            return Text("Timeout", culture);
        if (ex is UriFormatException or ArgumentException)
            return Text("Address", culture);
        if (ex is HttpRequestException or IOException or SocketException)
            return Text(IsLocal(endpoint) ? "Local" : "Network", culture);
        return Text("Response", culture);
    }

    internal static string FromResponse(HttpStatusCode status, string? detail, string? culture = null)
    {
        return Text(ResponseReason(status,detail),culture);
    }

    internal static bool IsServiceFailure(HttpStatusCode status,string? detail) =>
        (int)status>=400 || ResponseReason(status,detail)!="Response";

    private static string ResponseReason(HttpStatusCode status,string? detail)
    {
        // Some compatible services carry a provider error inside a successful HTTP/SSE envelope.
        bool Has(string token) => detail?.Contains(token, StringComparison.OrdinalIgnoreCase) == true;
        return (int)status switch
        {
            401 => "Auth",
            402 => "Balance",
            403 => "Access",
            408 or 504 => "Timeout",
            _ when Has("insufficient_quota") || Has("insufficient balance") || Has("余额不足") => "Balance",
            _ when Has("invalid_api_key") || Has("invalid api key") || Has("unauthorized") => "Auth",
            _ when Has("model_not_found") || Has("no such model") || (Has("model") && Has("not found")) => "Model",
            _ when Has("rate_limit") || Has("rate limit") => "Busy",
            404 or 400 or 422 => "Model",
            429 or >= 500 => "Busy",
            _ => "Response"
        };
    }
}
