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
/// Visual order within an already authorized set. A focus change can promote
/// a peer within its tier, but cannot replace an expansion or add a window.
/// </summary>
internal static class IdleWidgetZOrderPolicy
{
    public static IReadOnlyList<IdleWidgetZOrderCandidate> OrderHighestToLowest(
        IEnumerable<IdleWidgetZOrderCandidate> candidates,
        IntPtr preferred = default)
    {
        return candidates
            .Where(candidate => candidate.WindowHandle != IntPtr.Zero)
            .DistinctBy(candidate => candidate.WindowHandle)
            .OrderByDescending(candidate => candidate.HasExpandedLease)
            .ThenByDescending(candidate => candidate.IsExpandedCapsule)
            .ThenByDescending(candidate => candidate.WindowHandle == preferred)
            .ThenBy(candidate => candidate.DisplayKey, StringComparer.Ordinal)
            .ThenByDescending(candidate => candidate.Top)
            .ThenByDescending(candidate => candidate.Left)
            .ThenBy(candidate => candidate.StableKey, StringComparer.Ordinal)
            .ToList();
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
