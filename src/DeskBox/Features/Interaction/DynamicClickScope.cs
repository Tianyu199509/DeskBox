using DeskBox.Contracts;

namespace DeskBox.Services;

/// <summary>
/// Computes the authorized click set once for title and content. A missing
/// monitor or disappearing active HWND may narrow, never widen the grant.
/// </summary>
internal static class DynamicClickScope
{
    internal static IReadOnlyList<T> Select<T>(IReadOnlyList<T> candidates, IntPtr active,
        string? scope, Func<T, IntPtr> handleOf, Func<IntPtr, IntPtr> monitorOf)
    {
        if (active == IntPtr.Zero) return [];
        int index = -1;
        for (int i = 0; i < candidates.Count; i++)
            if (handleOf(candidates[i]) == active) { index = i; break; }
        if (index < 0) return [];

        List<T> members = [candidates[index]];
        scope = SettingsService.NormalizeDynamicClickRaiseScopeSetting(scope);
        if (scope == DynamicClickRaiseScopes.Single) return members;
        bool all = scope == DynamicClickRaiseScopes.AllDisplays;
        IntPtr screen = all ? IntPtr.Zero : monitorOf(active);
        if (!all && screen == IntPtr.Zero) return members;
        HashSet<IntPtr> seen = [active];
        foreach (var candidate in candidates)
        {
            IntPtr handle = handleOf(candidate);
            if (handle != IntPtr.Zero && seen.Add(handle) && (all || monitorOf(handle) == screen))
                members.Add(candidate);
        }
        return members;
    }
}
