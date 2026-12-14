namespace DeskBox.Services;

/// <summary>
/// Pure decision helpers for the standalone Widget Workshop window. Kept free
/// of UI types so routing and responsive geometry rules stay unit-testable.
/// </summary>
public static class CustomWidgetWorkshopFlow
{
    /// <summary>
    /// Picks the provider for one-click generation, or <c>null</c> when no provider is configured.
    /// </summary>
    public static string? ResolveDirectProvider(
        IReadOnlyList<CustomWidgetAiProviderPreset> configuredProviders,
        string? preferredProviderId)
    {
        if (configuredProviders.Count == 0)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(preferredProviderId))
        {
            foreach (CustomWidgetAiProviderPreset provider in configuredProviders)
            {
                if (string.Equals(provider.Id, preferredProviderId.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    return provider.Id;
                }
            }
        }

        return configuredProviders[0].Id;
    }

    /// <summary>One-line summary of a refinement request for the change list.</summary>
    public static string SummarizePrompt(string? prompt, int maxLength = 40)
    {
        if (string.IsNullOrWhiteSpace(prompt))
        {
            return string.Empty;
        }

        string compact = prompt.Trim()
            .Replace("\r\n", " ", StringComparison.Ordinal)
            .Replace('\r', ' ')
            .Replace('\n', ' ');
        while (compact.Contains("  ", StringComparison.Ordinal))
        {
            compact = compact.Replace("  ", " ", StringComparison.Ordinal);
        }

        return compact.Length > maxLength
            ? compact[..maxLength] + "…"
            : compact;
    }

    public static int ResolveGalleryColumnCount(double availableWidth) =>
        availableWidth >= 800 ? 3 : 2;

    /// <summary>
    /// Reserve a readable conversation column and center the live widget on the remaining stage.
    /// </summary>
    public static double ResolvePreviewStageWidth(double availableWidth, double widgetWidth = 320)
    {
        double natural=Math.Clamp(widgetWidth,240,640)+40;
        if (!double.IsFinite(availableWidth) || availableWidth<=0) return Math.Clamp(natural,304,480);
        double room=Math.Clamp(availableWidth-424,300,840);
        return Math.Min(room,Math.Max(natural,Math.Round(availableWidth*0.53)));
    }
}
