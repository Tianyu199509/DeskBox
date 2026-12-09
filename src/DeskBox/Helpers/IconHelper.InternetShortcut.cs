namespace DeskBox.Helpers;

public static partial class IconHelper
{
    internal static (bool UseShellProxyFirst, string? FallbackPath)
        ResolveInternetShortcutLoadDecisionForTests(
            string normalizedSourcePath,
            bool hideShortcutArrowOverlay)
    {
        InternetShortcutLoadDecision decision = EvaluateInternetShortcutLoadDecision(
            normalizedSourcePath,
            hideShortcutArrowOverlay);
        return (decision.UseShellProxyFirst, decision.FallbackSource?.Path);
    }

    private static bool ContainsNonAscii(string value)
    {
        foreach (char ch in value)
        {
            if (ch > '\u007F')
            {
                return true;
            }
        }

        return false;
    }
}
