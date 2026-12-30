namespace DeskBox.Services;

/// <summary>
/// Process-wide registry of in-flight DeskBox file drags. The XAML payload
/// token (<see cref="DeskBoxDragData.InternalFileDragTokenProperty"/>) is not
/// readable through the OLE <c>IDataObject</c> our native drop target sees,
/// so the native side identifies a DeskBox-originated drag by comparing the
/// dropped <c>CF_HDROP</c> paths against the paths an active DeskBox drag
/// registered at DragStarting time.
/// </summary>
internal static class ActiveDeskBoxDragRegistry
{
    private static readonly object Gate = new();
    private static readonly List<Entry> Active = [];

    // A modal OLE drag cannot outlast this window, but a lost DropCompleted
    // would otherwise strand an entry forever and permanently classify the
    // file as self-dragged on every later drop.
    private static readonly TimeSpan EntryLifetime = TimeSpan.FromMinutes(10);

    private sealed class Entry(
        string sessionId,
        string widgetId,
        HashSet<string> paths,
        Dictionary<string, string>? aliases,
        bool fromStackPopover,
        DateTime registeredAtUtc,
        string? sourceStackKey = null,
        string? stackReorderKey = null)
    {
        public string SessionId { get; } = sessionId;
        public string WidgetId { get; } = widgetId;
        public HashSet<string> Paths { get; } = paths;
        public Dictionary<string, string>? Aliases { get; } = aliases;
        public bool FromStackPopover { get; } = fromStackPopover;
        public DateTime RegisteredAtUtc { get; } = registeredAtUtc;
        public string? SourceStackKey { get; } = sourceStackKey;
        public string? StackReorderKey { get; } = stackReorderKey;
        public string? ClaimedByTargetWidgetId { get; set; }
        public TaskCompletionSource? Released { get; set; }
    }

    internal readonly record struct MatchedDragEntry(
        string SessionId,
        string WidgetId,
        bool FromStackPopover,
        string? SourceStackKey,
        string? StackReorderKey)
    {
        // A partial match still identifies the gesture for suppression and
        // hover. It cannot grant the full selection's transfer rights.
        public bool IncompleteSelection { get; init; }
    }

    internal static void Begin(
        string sessionId,
        string widgetId,
        IReadOnlyCollection<string> paths,
        bool fromStackPopover,
        DateTime? utcNow = null,
        IReadOnlyCollection<string>? physicalPaths = null,
        string? sourceStackKey = null,
        string? stackReorderKey = null)
    {
        var normalized = paths
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(path => Path.GetFullPath(path))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, string>? aliases = null;
        if (physicalPaths is not null && physicalPaths.Count == paths.Count)
        {
            // Shell source resolution returns one physical path per logical
            // path in the original order. Neither is an extra selection.
            foreach ((string logical, string physical) in paths.Zip(physicalPaths))
            {
                if (string.IsNullOrWhiteSpace(logical) || string.IsNullOrWhiteSpace(physical))
                    continue;

                try
                {
                    string full = Path.GetFullPath(physical);
                    if (!normalized.Contains(full))
                        (aliases ??= new(StringComparer.OrdinalIgnoreCase)).TryAdd(full, Path.GetFullPath(logical));
                }
                catch
                {
                }
            }
        }

        if (normalized.Count == 0)
        {
            return;
        }

        DateTime now = utcNow ?? DateTime.UtcNow;
        lock (Gate)
        {
            // An OLE drag is modal to the pointer: when a new drag begins,
            // no earlier registration can still be in flight. Any entry
            // still present belongs to a drag whose DropCompleted was lost
            // and would otherwise misclassify this same file set as
            // self-dragged for up to EntryLifetime on its next drop.
            foreach (Entry previous in Active) previous.Released?.TrySetResult();
            Active.Clear();
            Active.Add(new Entry(
                sessionId,
                widgetId,
                normalized,
                aliases,
                fromStackPopover,
                now,
                sourceStackKey,
                stackReorderKey));
        }
    }

    private static int s_activePointerDragCount;

    internal static bool HasActivePointerDragSession =>
        Volatile.Read(ref s_activePointerDragCount) > 0;

    internal static void BeginPointerDragSession() =>
        Interlocked.Increment(ref s_activePointerDragCount);

    internal static void EndPointerDragSession()
    {
        int current = Volatile.Read(ref s_activePointerDragCount);
        while (current > 0)
        {
            int observed = Interlocked.CompareExchange(
                ref s_activePointerDragCount,
                current - 1,
                current);
            if (observed == current)
            {
                return;
            }

            current = observed;
        }
    }

    /// <summary>
    /// Synchronously marks an in-flight DeskBox drag session as claimed by a
    /// DeskBox <c>IDropTarget</c> (main widget surface or stack popover) while
    /// the drag is still active, so the source completion frame
    /// does not treat the drop as an external Explorer/third-party transfer.
    /// </summary>
    internal static void MarkClaimedByDeskBoxDropTarget(
        string? sessionId,
        string? targetWidgetId)
    {
        if (string.IsNullOrWhiteSpace(sessionId) ||
            string.IsNullOrWhiteSpace(targetWidgetId))
        {
            return;
        }

        lock (Gate)
        {
            foreach (Entry entry in Active)
            {
                if (string.Equals(entry.SessionId, sessionId, StringComparison.Ordinal))
                {
                    entry.ClaimedByTargetWidgetId = targetWidgetId;
                    return;
                }
            }
        }
    }

    internal static void End(string sessionId) =>
        End(sessionId, out _);

    internal static void End(string sessionId, out string? claimedByTargetWidgetId)
    {
        claimedByTargetWidgetId = null;
        lock (Gate)
        {
            for (int i = Active.Count - 1; i >= 0; i--)
            {
                if (Active[i].SessionId == sessionId)
                {
                    claimedByTargetWidgetId ??= Active[i].ClaimedByTargetWidgetId;
                    Active[i].Released?.TrySetResult();
                    Active.RemoveAt(i);
                }
            }
        }
    }

    private static void RetireExpired(DateTime now)
    {
        for (int i = Active.Count - 1; i >= 0; --i)
        {
            if (now - Active[i].RegisteredAtUtc <= EntryLifetime) continue;
            Active[i].Released?.TrySetResult();
            Active.RemoveAt(i);
        }
    }

    // A visual handoff only. It neither claims the drop nor signals that
    // the underlying transfer succeeded. Capture the exact registration
    // under the same lock used for matching, including physical aliases.
    internal static Task? GetSourceRelease(IReadOnlyCollection<string> paths)
    {
        lock (Gate)
        {
            if (!TryMatchDetailed(paths, out var match) || match.IncompleteSelection) return null;
            Entry source = Active.Single(entry => entry.SessionId == match.SessionId);
            return (source.Released ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        }
    }

    internal static bool HasActiveDrag
    {
        get
        {
            DateTime now = DateTime.UtcNow;
            lock (Gate)
            {
                RetireExpired(now);
                return Active.Count > 0;
            }
        }
    }

    /// <summary>
    /// True when every dropped path belongs to one in-flight DeskBox drag —
    /// i.e. the payload is DeskBox's own file drag and not an Explorer or
    /// third-party drop that happens to share a path.
    /// </summary>
    internal static bool TryMatch(
        IReadOnlyCollection<string> paths,
        out string widgetId,
        out bool fromStackPopover,
        DateTime? utcNow = null) =>
        TryMatch(paths, out _, out widgetId, out fromStackPopover, utcNow);

    internal static bool TryMatch(
        IReadOnlyCollection<string> paths,
        out string sessionId,
        out string widgetId,
        out bool fromStackPopover,
        DateTime? utcNow = null)
    {
        if (TryMatchDetailed(paths, out MatchedDragEntry matched, utcNow))
        {
            sessionId = matched.SessionId;
            widgetId = matched.WidgetId;
            fromStackPopover = matched.FromStackPopover;
            return true;
        }

        sessionId = string.Empty;
        widgetId = string.Empty;
        fromStackPopover = false;
        return false;
    }

    internal static bool IsActiveCollapsedStackDrag(
        IReadOnlyCollection<string>? paths,
        DateTime? utcNow = null) =>
        paths is { Count: > 0 } &&
        TryMatchDetailed(paths, out MatchedDragEntry matched, utcNow) &&
        !string.IsNullOrWhiteSpace(matched.StackReorderKey);

    internal static bool IsLiveSession(string id)
    {
        lock (Gate)
        {
            var now = DateTime.UtcNow;
            return Active.Any(entry => entry.SessionId == id && now - entry.RegisteredAtUtc <= EntryLifetime);
        }
    }

    internal static bool HasActiveDragForWidget(
        string? widgetId,
        DateTime? utcNow = null)
    {
        if (string.IsNullOrWhiteSpace(widgetId))
        {
            return false;
        }

        DateTime now = utcNow ?? DateTime.UtcNow;
        lock (Gate)
        {
            RetireExpired(now);
            return Active.Any(entry =>
                string.Equals(entry.WidgetId, widgetId, StringComparison.Ordinal));
        }
    }

    internal static bool TryMatchDetailed(
        IReadOnlyCollection<string> paths,
        out MatchedDragEntry matched,
        DateTime? utcNow = null)
    {
        matched = default;
        if (paths.Count == 0)
        {
            return false;
        }

        DateTime now = utcNow ?? DateTime.UtcNow;
        lock (Gate)
        {
            RetireExpired(now);

            foreach (Entry entry in Active)
            {
                bool allMatch = true;
                HashSet<string>? matchedPaths = paths.Count == entry.Paths.Count && paths.Count > 1
                    ? new(StringComparer.OrdinalIgnoreCase) : null;
                foreach (string path in paths)
                {
                    string full;
                    try
                    {
                        full = Path.GetFullPath(path);
                    }
                    catch
                    {
                        allMatch = false;
                        break;
                    }

                    if (entry.Aliases?.TryGetValue(full, out var logical) == true)
                        full = logical;
                    if (!entry.Paths.Contains(full))
                    {
                        allMatch = false;
                        break;
                    }
                    matchedPaths?.Add(full);
                }

                if (allMatch)
                {
                    matched = new MatchedDragEntry(
                        entry.SessionId,
                        entry.WidgetId,
                        entry.FromStackPopover,
                        entry.SourceStackKey,
                        entry.StackReorderKey)
                    {
                        IncompleteSelection = paths.Count != entry.Paths.Count ||
                            (matchedPaths is not null && matchedPaths.Count != entry.Paths.Count)
                    };
                    return true;
                }
            }
        }

        return false;
    }
}
