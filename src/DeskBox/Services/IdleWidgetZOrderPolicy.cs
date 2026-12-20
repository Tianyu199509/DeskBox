namespace DeskBox.Services;

internal readonly record struct IdleWidgetZOrderCandidate(
    IntPtr WindowHandle,
    string DisplayKey,
    double Top,
    double Left,
    string StableKey,
    bool HasExpandedLease = false,
    bool IsExpandedCapsule = false);

/// <summary>
/// Defines the deterministic peer order used for batch widget group
/// transactions and expanded-capsule cohesion restoration.
/// </summary>
internal static class IdleWidgetZOrderPolicy
{
    public static IReadOnlyList<IdleWidgetZOrderCandidate> OrderHighestToLowest(
        IEnumerable<IdleWidgetZOrderCandidate> candidates)
    {
        return candidates
            .Where(candidate => candidate.WindowHandle != IntPtr.Zero)
            .GroupBy(candidate => candidate.WindowHandle)
            .Select(group => group.First())
            .OrderBy(candidate => candidate.DisplayKey, StringComparer.Ordinal)
            .ThenByDescending(candidate => candidate.HasExpandedLease)
            .ThenByDescending(candidate => candidate.IsExpandedCapsule)
            .ThenByDescending(candidate => candidate.Top)
            .ThenByDescending(candidate => candidate.Left)
            .ThenBy(candidate => candidate.StableKey, StringComparer.Ordinal)
            .ToList();
    }

    // Stable promotion applies only to the caller's verified peer set.
    internal static void PreferPeer(List<IntPtr> handles, IntPtr preferred)
    {
        if (preferred == IntPtr.Zero || handles.IndexOf(preferred) <= 0) return;
        handles.Remove(preferred);
        handles.Insert(0, preferred);
    }

    /// <summary>
    /// Reports whether the HWND z-order already matches the requested peer
    /// order: no requested peer may sit above the requested highest handle,
    /// and walking down from it must encounter the requested peers in order.
    /// </summary>
    public static bool MatchesRequestedOrder(
        IReadOnlyList<IntPtr> requestedHighestToLowest,
        IReadOnlyList<IntPtr> peersObservedAboveHighest,
        IReadOnlyList<IntPtr> peersObservedFromHighestDown)
    {
        return peersObservedAboveHighest.Count == 0 &&
               peersObservedFromHighestDown.SequenceEqual(requestedHighestToLowest);
    }
}
