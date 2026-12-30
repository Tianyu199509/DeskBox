using DeskBox.Helpers;
using DeskBox.Platform;
using System.Runtime.InteropServices;

namespace DeskBox.Services;

/// <summary>
/// Centralizes desktop widget Z-order operations so future layer modes can be
/// implemented without duplicating Win32 calls across each widget window type.
/// </summary>
public static partial class WidgetLayerService
{
    internal const int StartupDesktopReadyRequiredStableSamples = 5;
    internal const int StartupDesktopReadyMaxProbeAttempts = 48;
    internal static readonly TimeSpan StartupDesktopReadyProbeInterval =
        TimeSpan.FromMilliseconds(250);

    private static readonly object s_desktopLayerLock = new();
    private static readonly Dictionary<IntPtr, DesktopLayerAttachment> s_desktopLayerAttachments = [];
    private static IntPtr s_cachedDesktopIconView;
    private static bool s_startupDesktopLayerAttachmentDeferred;
    private static long s_lastAnyWidgetMouseActivateTick;

    internal static void BeginStartupDesktopLayerAttachmentDeferral()
    {
        Volatile.Write(ref s_startupDesktopLayerAttachmentDeferred, true);
        InvalidateDesktopIconViewCache();
        App.Log("[Startup] Explorer desktop-layer attachment deferred without delaying widget restore");
    }

    internal static void EndStartupDesktopLayerAttachmentDeferral()
    {
        Volatile.Write(ref s_startupDesktopLayerAttachmentDeferred, false);
    }

    /// <summary>
    /// Waits until Explorer's existing desktop icon host has remained stable long
    /// enough for login-time icon restoration to finish. This is intentionally
    /// used only for startup launches; normal launches should remain immediate.
    /// </summary>
    internal static async Task<bool> WaitForDesktopIconViewReadyAsync(
        CancellationToken cancellationToken = default)
    {
        var stabilityTracker = new DesktopIconViewStabilityTracker(
            StartupDesktopReadyRequiredStableSamples);

        for (int attempt = 1; attempt <= StartupDesktopReadyMaxProbeAttempts; attempt++)
        {
            IntPtr desktopIconView = FindDesktopIconView();
            if (stabilityTracker.Observe(desktopIconView))
            {
                App.Log(
                    $"[Startup] Explorer desktop layer stable after {attempt} probes " +
                    $"hwnd=0x{desktopIconView.ToInt64():X}");
                return true;
            }

            if (attempt < StartupDesktopReadyMaxProbeAttempts)
            {
                await Task.Delay(StartupDesktopReadyProbeInterval, cancellationToken);
            }
        }

        double maximumWaitMilliseconds =
            StartupDesktopReadyProbeInterval.TotalMilliseconds *
            (StartupDesktopReadyMaxProbeAttempts - 1);
        App.Log(
            $"[Startup] Explorer desktop layer was not stable within " +
            $"{maximumWaitMilliseconds:0}ms; restoring widgets with the safe fallback layer");
        return false;
    }

    internal static bool IsPeerDeskBoxWindow(IntPtr candidateRootHwnd, IntPtr selfHwnd) =>
        candidateRootHwnd != IntPtr.Zero &&
        candidateRootHwnd != selfHwnd &&
        App.Current?.IsDeskBoxWindow(candidateRootHwnd) == true;

    public static bool MoveToDesktopBottom(IntPtr windowHandle, bool showWindow = true) =>
        RestoreDesktopPosition([windowHandle], showWindow, "single-bottom") == DesktopPlacement.Positioned;

    internal static DesktopPlacement RestoreDesktopPosition(
        IReadOnlyList<IntPtr> handles, bool showWindow, string reason)
    {
        if (handles.Count == 0) return DesktopPlacement.Unchanged;
        foreach (var handle in handles)
        {
            if (!Win32Helper.IsWindowInCurrentProcess(handle)) return DesktopPlacement.Failed;
            ApplyDesktopPinnedActivationStyle(handle);
        }

        bool attach = ShouldAttachRestingWindowToDesktop();
        bool startup = Volatile.Read(ref s_startupDesktopLayerAttachmentDeferred);
        IntPtr view = startup ? IntPtr.Zero : FindDesktopIconView();
        if (view != IntPtr.Zero)
        {
            // Both Dynamic variants rest below ALL ordinary applications.
            // Only the keep-on-Win+D preference decides owner attachment.
            return PlaceDesktopMembers(handles, view, showWindow, reason, attach);
        }

        return RestoreWithoutDesktopView(handles, showWindow, reason, attach, startup);
    }

    internal static IntPtr ClearTopMostPreservingForeground(
        IntPtr windowHandle, out RelativeLayerRestoreDisposition disposition, out DesktopPlacement placement)
    {
        var foreground = Win32Helper.GetForegroundWindow();
        _ = RestoreGroupCore([windowHandle], "single-deactivation", foreground, out disposition, out placement);
        return foreground;
    }

    internal static bool RestoreGroupPreservingForeground(
        IReadOnlyList<IntPtr> windowHandles, string reason) =>
        RestoreGroupPreservingForeground(windowHandles, reason, out _);

    internal static bool RestoreGroupPreservingForeground(
        IReadOnlyList<IntPtr> windowHandles,
        string reason,
        out RelativeLayerRestoreDisposition disposition) =>
        RestoreGroupCore(windowHandles, reason, Win32Helper.GetForegroundWindow(), out disposition, out _);

    private static bool RestoreGroupCore(IReadOnlyList<IntPtr> windowHandles, string reason,
        IntPtr foreground, out RelativeLayerRestoreDisposition disposition, out DesktopPlacement placement)
    {
        placement = DesktopPlacement.Deferred;
        var handles = windowHandles.Where(Win32Helper.IsWindowInCurrentProcess).Distinct().ToList();
        IntPtr root = GetForegroundRoot(foreground);
        bool hasForeground = root != IntPtr.Zero && Win32Helper.IsWindow(root);
        disposition = UsesDesktopPinnedMode() ? RelativeLayerRestoreDisposition.DesktopBottom :
            RelativeLayerRestorePolicy.Decide(
                hasForeground, hasForeground && IsForegroundShellOrSystemOverlay(root),
                handles.Contains(root), hasForeground && IsDeskBoxWidgetBandSessionWindow(root));
        if (disposition == RelativeLayerRestoreDisposition.Deferred) return false;
        if (disposition == RelativeLayerRestoreDisposition.PreservePeerOrder)
        {
            foreach (var handle in handles)
            {
                DetachFromDesktopIconLayerIfNeeded(handle);
                if (Win32Helper.IsWindowTopMost(handle)) Win32Helper.ClearWindowTopMost(handle);
            }
            return ApplyPeerOrderHighestToLowest(handles);
        }

        DesktopPlacement result = RestoreDesktopPosition(handles, false, reason);
        placement = result;
        if (!result.Settled()) disposition = RelativeLayerRestoreDisposition.Deferred;
        return result.Settled();
    }

    public static void ClearTopMost(IntPtr windowHandle) =>
        MoveToDesktopBottom(windowHandle, showWindow: false);

    public static void HoldTemporaryTopMost(
        IntPtr windowHandle,
        bool showWindow = true)
    {
        if (!Win32Helper.IsWindowInCurrentProcess(windowHandle)) return;
        if (UsesDesktopPinnedMode())
        {
            MoveToDesktopBottom(windowHandle, showWindow);
            return;
        }

        ApplyDesktopPinnedActivationStyle(windowHandle);
        DetachFromDesktopIconLayerIfNeeded(windowHandle);
        RaiseWindowToNormalBandFront(windowHandle, showWindow);
    }

    /// <summary>
    /// Raises one dynamically layered widget to the top of the normal band in
    /// a single transaction. The historical implementation pulsed
    /// HWND_TOPMOST followed by HWND_NOTOPMOST: every pulse visited the
    /// topmost band and contested its tail with resident topmost floaters
    /// (IME candidate windows, magnifiers), which both sides read as
    /// flicker (#375). HWND_TOP on a non-topmost window already places it
    /// above every normal application window with the same end state.
    /// </summary>
    private static void RaiseWindowToNormalBandFront(
        IntPtr windowHandle,
        bool showWindow)
    {
        uint flags = Win32Helper.NonActivatingZOrderFlags;
        if (showWindow)
        {
            flags |= Win32Helper.SWP_SHOWWINDOW;
        }

        _ = Win32Helper.SetWindowPos(
            windowHandle,
            Win32Helper.HWND_TOP,
            0,
            0,
            0,
            0,
            flags);
    }

    /// <summary>
    /// Keeps a transient overlay group in the topmost band without activating
    /// any member. Callers must clear the state when the exit animation ends.
    /// The input order is visually highest to lowest.
    /// </summary>
    public static void HoldGroupTopMostWithoutActivation(
        IReadOnlyList<IntPtr> windowHandles)
    {
        var handles = windowHandles.Where(IsVisiblePeer).Distinct().ToList();
        if (handles.Count == 0) return;
        foreach (var handle in handles)
        {
            ApplyDesktopPinnedActivationStyle(handle);
            DetachFromDesktopIconLayerIfNeeded(handle);
        }
        if (Committed()) return;

        // A normal-band HWND immediately behind the last topmost HWND can
        // occupy the requested slot without acquiring WS_EX_TOPMOST. Request
        // the band explicitly for every peer, lowest first, in one transaction.
        const uint flags = Win32Helper.SWP_NOMOVE | Win32Helper.SWP_NOSIZE |
            Win32Helper.SWP_NOACTIVATE | Win32Helper.SWP_NOOWNERZORDER;
        IntPtr batch = Win32Helper.BeginDeferWindowPos(handles.Count);
        for (int i = handles.Count - 1; i >= 0 && batch != IntPtr.Zero; --i)
            batch = Win32Helper.DeferWindowPos(batch, handles[i], Win32Helper.HWND_TOPMOST,
                0, 0, 0, 0, flags);
        if (batch != IntPtr.Zero && Win32Helper.EndDeferWindowPos(batch) && Committed()) return;

        // A dialog or hide may have started during the commit. Never replay
        // the show operation or touch another process's replacement HWND.
        if (!handles.All(IsVisiblePeer)) return;
        for (int i = handles.Count - 1; i >= 0; --i)
        {
            if (!IsVisiblePeer(handles[i])) return;
            _ = Win32Helper.SetWindowPos(handles[i], Win32Helper.HWND_TOPMOST, 0, 0, 0, 0, flags);
        }
        if (!Committed()) App.LogVerbose($"[ZOrder] Overlay order not committed count={handles.Count}");

        bool Committed() => handles.All(Win32Helper.IsWindowTopMost) &&
            (handles.Count == 1 || IsPeerOrderAlreadyApplied(handles));
    }

    internal static bool IsVisiblePeer(IntPtr h) => Win32Helper.IsWindowInCurrentProcess(h) &&
        Win32Helper.IsWindowVisible(h) && MonitorAndBackdropInterop.IsIconic(h) == 0 &&
        !Win32Helper.IsWindowCloaked(h);

    public static void BringToFront(IntPtr windowHandle)
    {
        if (!Win32Helper.IsWindowInCurrentProcess(windowHandle)) return;
        if (UsesDesktopPinnedMode())
        {
            MoveToDesktopBottom(windowHandle);
            return;
        }

        ApplyDesktopPinnedActivationStyle(windowHandle);
        DetachFromDesktopIconLayerIfNeeded(windowHandle);
        Win32Helper.BringWindowToFront(windowHandle);
    }

    /// <summary>
    /// Holds a DeskBox-owned auxiliary window (search popup, settings, desktop
    /// organization) in the topmost band above a raised quick-reveal widget
    /// group. The caller owns the release; see <see cref="ReleaseRaisedBandWindow"/>.
    /// </summary>
    internal static void HoldWindowAboveRaisedWidgets(IntPtr windowHandle)
    {
        if (IsManagedBandGuest(windowHandle, out _))
            Win32Helper.SetWindowTopMost(windowHandle);
    }

    internal static void YieldWindowForPrompt(IntPtr windowHandle)
    {
        if (IsManagedBandGuest(windowHandle, out _) && Win32Helper.IsWindowTopMost(windowHandle))
            Win32Helper.ClearWindowTopMost(windowHandle);
    }

    /// <summary>
    /// Returns a raised-band guest to the normal Z-order band. When the session
    /// ended because the user activated a foreign application, the guest is
    /// placed directly below that window in a single transaction so it never
    /// covers the app the user just switched to; otherwise it lands at the top
    /// of the normal band as the still-active surface.
    /// </summary>
    internal static void ReleaseRaisedBandWindow(
        IntPtr windowHandle,
        RaisedBandReleasePlacement placement,
        IntPtr foreignForegroundRoot)
    {
        if (!IsManagedBandGuest(windowHandle, out _) || !Win32Helper.IsWindowTopMost(windowHandle)) return;
        // A topmost predecessor can keep the guest in that band. An explicit
        // descent already puts it below every topmost foreground window.
        if (placement == RaisedBandReleasePlacement.BelowForeignForeground &&
            foreignForegroundRoot != windowHandle && Win32Helper.IsWindow(foreignForegroundRoot) &&
            !Win32Helper.IsWindowTopMost(foreignForegroundRoot))
        {
            if (Win32Helper.SetWindowPos(windowHandle, foreignForegroundRoot, 0, 0, 0, 0,
                    Win32Helper.NonActivatingZOrderFlags) && !Win32Helper.IsWindowTopMost(windowHandle)) return;
        }

        YieldWindowForPrompt(windowHandle);
    }

    // Keep the public entry points for existing callers. Expanding or
    // sorting siblings never grants permission to cross another application.
    public static void BringAbovePeerWidgets(IntPtr windowHandle) =>
        TryBringAbovePeerWidgetsAtDesktopLayer(windowHandle);

    public static bool TryBringAbovePeerWidgetsAtDesktopLayer(IntPtr windowHandle) =>
        RaiseWithinCurrentPeerBand(windowHandle);

    public static bool EnsurePeerOrderHighestToLowest(IReadOnlyList<IntPtr> windowHandles)
    {
        var handles = windowHandles.Where(Win32Helper.IsWindowInCurrentProcess).Distinct().ToList();
        return handles.Count > 0 && OrderWithinPeerBands(handles, onlyFirstBand: true);
    }

    private static bool IsPeerOrderAlreadyApplied(IReadOnlyList<IntPtr> handles)
    {
        var peers = new HashSet<IntPtr>(handles);
        // A peer above the requested first member is necessarily missing
        // below it. Stop as soon as every distinct peer has been observed.
        var orderFromHighest = new List<IntPtr>(handles.Count);
        foreach (var cursor in WalkBeddingOrder(handles[0]))
        {
            if (!peers.Remove(cursor)) continue;
            orderFromHighest.Add(cursor);
            if (peers.Count == 0) break;
        }
        return IdleWidgetZOrderPolicy.MatchesRequestedOrder(handles, [], orderFromHighest);
    }

    public static bool IsHighestPeer(
        IntPtr windowHandle,
        IReadOnlyCollection<IntPtr> peerWindowHandles)
    {
        if (windowHandle == IntPtr.Zero || !Win32Helper.IsWindow(windowHandle))
        {
            return false;
        }

        HashSet<IntPtr> peers = peerWindowHandles
            .Where(handle => handle != IntPtr.Zero && handle != windowHandle)
            .ToHashSet();
        foreach (var current in WalkBeddingOrder(
            Win32Helper.GetWindow(windowHandle, Win32Helper.GW_HWNDPREV), upwards: true))
        {
            if (peers.Contains(current)) return false;
        }

        return true;
    }

    public static bool TryBringAbovePeerWidgetsBehindForeground(IntPtr windowHandle) =>
        RaiseWithinCurrentPeerBand(windowHandle);

    internal static IntPtr GetForegroundRoot(IntPtr foreground)
    {
        if (foreground == IntPtr.Zero)
        {
            return IntPtr.Zero;
        }

        // DeskBox widgets with KeepWidgetsVisibleOnShowDesktop attach their
        // GWLP_HWNDPARENT to Explorer's SHELLDLL_DefView. A raw GA_ROOTOWNER
        // walk crosses that boundary and resolves an active DeskBox widget or
        // owned popup to Progman/WorkerW, misclassifying DeskBox foregrounds
        // as desktop shell windows. Stop at the highest DeskBox window before
        // crossing into Explorer's desktop host.
        if (App.Current?.IsDeskBoxWindow(foreground) == true)
        {
            IntPtr highestDeskBox = foreground;
            IntPtr current = foreground;
            for (int depth = 0; depth < 32 && current != IntPtr.Zero; depth++)
            {
                IntPtr owner = Win32Helper.GetWindow(current, Win32Helper.GW_OWNER);
                IntPtr next = owner != IntPtr.Zero
                    ? owner
                    : Win32Helper.GetParent(current);
                if (next == IntPtr.Zero ||
                    next == current ||
                    IsDesktopShellWindow(next) ||
                    App.Current?.IsDeskBoxWindow(next) != true)
                {
                    break;
                }

                highestDeskBox = next;
                current = next;
            }

            return highestDeskBox;
        }

        IntPtr foregroundRoot = Win32Helper.GetAncestor(
            foreground,
            Win32Helper.GA_ROOTOWNER);
        return foregroundRoot == IntPtr.Zero
            ? foreground
            : foregroundRoot;
    }

    public static void BringGroupTemporarilyToFront(
        IReadOnlyList<IntPtr> windowHandles,
        IntPtr activeWindowHandle)
    {
        if (UsesDesktopPinnedMode())
        {
            return;
        }

        var handles = windowHandles.Where(IsVisiblePeer).Distinct().ToList();
        if (!handles.Contains(activeWindowHandle))
        {
            return;
        }

        foreach (IntPtr handle in handles)
        {
            DetachFromDesktopIconLayerIfNeeded(handle);
        }

        // The whole group takes the top of the normal band in one atomic
        // relative ordering. The historical implementation pulsed every
        // window through HWND_TOPMOST and back (2N+2 transactions), which
        // visited the topmost band on every raise and contested its tail
        // with resident topmost floaters — IME candidate bars especially —
        // producing continuous flicker for both sides (#375). Keyboard focus
        // and visual precedence are independent: the focused tab can sit
        // behind an expanded sibling. Never show a window during ordering.
        IntPtr activeHandle = activeWindowHandle;
        ApplyWindowOrderHighestToLowest(
            handles,
            Win32Helper.HWND_TOP,
            "group-raise-normal-band");
        // #553: the trailing activation is redundant on every hot path — the
        // title click or tray activation already moved the foreground onto a
        // raised window by the time this runs — and this synchronous kernel
        // call deadlocked the UI thread when the input queue was still
        // draining after a long shell operation (drag/import). Skip it once
        // the raised band already owns the foreground; the skipped call was
        // only trying to establish exactly that state.
        IntPtr foregroundAtRaise = Win32Helper.GetForegroundWindow();
        if (foregroundAtRaise != IntPtr.Zero &&
            (handles.Contains(foregroundAtRaise) ||
                handles.Contains(GetForegroundRoot(foregroundAtRaise))))
        {
            return;
        }

        if (!IsVisiblePeer(activeHandle)) return;
        Win32Helper.SetForegroundWindow(activeHandle);
        if (handles.Count > 1 && Win32Helper.GetForegroundWindow() == activeHandle &&
            handles.All(IsVisiblePeer))
        {
            // When DeskBox entered BringGroupTemporarilyToFront as a background
            // process, the pre-activation HWND_TOP batch was clamped below the
            // prior foreground window while SetForegroundWindow lifted only
            // activeHandle above it. Re-applying the peer order now lifts the
            // rest of the band immediately instead of leaving it split for 220ms.
            ApplyWindowOrderHighestToLowest(
                handles,
                Win32Helper.HWND_TOP,
                "group-raise-post-activate");
        }
    }

    /// <summary>
    /// Applies a deterministic peer order without activating, moving, or
    /// resizing any widget. The first handle is the visually highest peer.
    /// The current highest DeskBox peer supplies the global Z-order boundary,
    /// so normal desktop widgets do not jump above unrelated applications.
    /// </summary>
    public static bool ApplyPeerOrderHighestToLowest(
        IReadOnlyList<IntPtr> windowHandles)
    {
        List<IntPtr> handles = windowHandles
            .Where(handle => handle != IntPtr.Zero && Win32Helper.IsWindow(handle))
            .Distinct()
            .ToList();
        if (handles.Count < 2)
        {
            return true;
        }

        // Avoid redundant SetWindowPos transactions when the relative peer
        // order is already applied.
        if (IsPeerOrderAlreadyApplied(handles))
        {
            App.LogVerbose(
                $"[ZOrder] Peer order unchanged count={handles.Count} " +
                $"highest=0x{handles[0].ToInt64():X}");
            return true;
        }

        return OrderWithinPeerBands(handles);
    }

    /// <summary>
    /// Reasserts the raised band after one of its windows takes activation.
    /// A tray raise lifts the group while DeskBox may still be a background
    /// process, and Windows pins such windows below the foreground
    /// application — only the activating widget crosses that line. When the
    /// walk below the active widget still finds a foreign window before the
    /// remaining peers, the band is split and only the full group lift
    /// (which now runs from the foreground process) can repair it; an intact
    /// band keeps the repaint-free peer reorder.
    /// </summary>
    public static bool ApplyRaisedGroupReassertOrder(
        IReadOnlyList<IntPtr> orderedHandles,
        IntPtr activeWindowHandle)
    {
        if (UsesDesktopPinnedMode())
        {
            return false;
        }

        if (!UsesQuickRevealMode() && RaisedGroupReassertPolicy.Resolve(
                IsForeignWindowAboveRaisedPeers(orderedHandles)) ==
            RaisedGroupReassertPolicy.ReassertAction.LiftGroupAboveForeignWindows)
        {
            App.LogVerbose(
                "[ZOrder] Raised band split by foreign window; lifting group " +
                $"active=0x{activeWindowHandle.ToInt64():X} count={orderedHandles.Count}");
            BringGroupTemporarilyToFront(orderedHandles, activeWindowHandle);
            return true;
        }

        return ApplyPeerOrderHighestToLowest(orderedHandles);
    }

    /// <summary>
    /// Reports whether any window that DeskBox does not own sits between the
    /// active raised widget and its remaining peers — the raised band's
    /// integrity check. Invisible, cloaked, and minimized windows never split
    /// the band, and neither do DeskBox's own auxiliary surfaces.
    /// </summary>
    internal static bool IsForeignWindowAboveRaisedPeers(
        IReadOnlyList<IntPtr> orderedHandles,
        bool exemptShellDesktopWindows = false)
    {
        if (orderedHandles.Count < 2) return false;
        const int WS_MINIMIZE = 0x20000000;
        // Activation can already have moved the clicked HWND above the
        // requested first peer. A gap only counts *between two live peers*.
        var remaining = orderedHandles.ToHashSet();
        bool started = false, gap = false, split = false;
        Win32Helper.EnumWindows((current, _) =>
        {
            if (remaining.Remove(current))
            {
                if (IsVisiblePeer(current))
                {
                    started = true;
                    split = gap;
                }
            }
            else if (started && !gap)
            {
                var kind = ClassifyWindowForBedding(current, WS_MINIMIZE);
                gap = kind == DesktopLayerBeddingWindowKind.ForeignAppWindow ||
                    (!exemptShellDesktopWindows && kind == DesktopLayerBeddingWindowKind.ShellDesktopWindow);
            }
            return !split && remaining.Count > 0;
        }, IntPtr.Zero);
        return split;
    }

    private static bool ApplyWindowOrderHighestToLowest(
        IReadOnlyList<IntPtr> handles,
        IntPtr boundary,
        string reason,
        bool showWindow = false)
    {
        if (handles.Count == 0)
        {
            return true;
        }
        if (!handles.All(Win32Helper.IsWindowInCurrentProcess)) return false;

        lock (s_desktopLayerLock)
        {
            IntPtr insertAfter = boundary;
            uint flags =
                Win32Helper.SWP_NOMOVE |
                Win32Helper.SWP_NOSIZE |
                Win32Helper.SWP_NOACTIVATE |
                Win32Helper.SWP_NOOWNERZORDER;
            if (showWindow) flags |= Win32Helper.SWP_SHOWWINDOW;

            IntPtr deferred = Win32Helper.BeginDeferWindowPos(handles.Count);
            if (deferred != IntPtr.Zero)
            {
                foreach (IntPtr handle in handles)
                {
                    deferred = Win32Helper.DeferWindowPos(
                        deferred,
                        handle,
                        insertAfter,
                        0,
                        0,
                        0,
                        0,
                        flags);
                    if (deferred == IntPtr.Zero)
                    {
                        break;
                    }

                    insertAfter = handle;
                }

                if (deferred != IntPtr.Zero && Win32Helper.EndDeferWindowPos(deferred))
                {
                    App.LogVerbose(
                        $"[ZOrder] Window order applied reason={reason} " +
                        $"count={handles.Count} boundary=0x{boundary.ToInt64():X} " +
                        $"highest=0x{handles[0].ToInt64():X}");
                    return true;
                }
            }

            insertAfter = boundary;
            bool succeeded = true;
            foreach (IntPtr handle in handles)
            {
                if (!Win32Helper.IsWindowInCurrentProcess(handle)) return false;
                succeeded &= Win32Helper.SetWindowPos(
                    handle,
                    insertAfter,
                    0,
                    0,
                    0,
                    0,
                    flags);
                insertAfter = handle;
            }

            App.LogVerbose(
                $"[ZOrder] Window order fallback reason={reason} " +
                $"count={handles.Count} boundary=0x{boundary.ToInt64():X} " +
                $"highest=0x{handles[0].ToInt64():X} succeeded={succeeded}");
            return succeeded;
        }
    }

    public static void ReleaseWindow(IntPtr windowHandle)
    {
        DetachFromDesktopIconLayerIfNeeded(windowHandle);
        // A dynamic interaction can have a Win+D lift without an owner.
        ClearShowDesktopLift(windowHandle);
    }

    public static void InvalidateDesktopIconViewCache()
    {
        lock (s_desktopLayerLock)
        {
            s_cachedDesktopIconView = IntPtr.Zero;
        }
    }

    public static bool UsesDesktopPinnedMode()
    {
        var settings = TryGetCurrentSettings();
        string mode = SettingsService.NormalizeWidgetLayerModeSetting(settings?.WidgetLayerMode);
        return string.Equals(mode, SettingsService.WidgetLayerModeDesktopPinned, StringComparison.Ordinal);
    }

    public static bool UsesQuickRevealMode()
    {
        var settings = TryGetCurrentSettings();
        string mode = SettingsService.NormalizeWidgetLayerModeSetting(settings?.WidgetLayerMode);
        return string.Equals(mode, SettingsService.WidgetLayerModeQuickReveal, StringComparison.Ordinal);
    }

    /// <summary>
    /// Determines whether a pointer press must leave the current foreground
    /// application active. Desktop-pinned widgets behave like desktop content:
    /// an exposed part can still receive the mouse message, but it must not
    /// activate and jump above another application. Suppression applies both
    /// when a foreign application owns the foreground and when the widget is
    /// geometrically covered by a foreign window — activating a DefView-owned
    /// HWND promotes the whole owner band above such windows even while the
    /// desktop shell owns the foreground (#574). Dynamic mode keeps the
    /// existing interactive raise behavior.
    /// </summary>
    public static bool ShouldSuppressPointerActivation(IntPtr windowHandle)
    {
        bool pinned = UsesDesktopPinnedMode();
        if (!pinned) return false;
        IntPtr foregroundRoot = GetForegroundRoot(Win32Helper.GetForegroundWindow());
        bool hasForeground =
            foregroundRoot != IntPtr.Zero &&
            Win32Helper.IsWindow(foregroundRoot);
        bool foregroundIsWidget =
            foregroundRoot == windowHandle ||
            App.Current?.WidgetManager?.IsWidgetWindow(foregroundRoot) == true ||
            DeskBox.Controls.WidgetContents.FileSurfaceContent.IsActiveStackPopoverWindow(foregroundRoot) ||
            DeskBox.Views.WidgetEditorPopoverWindow.IsActivePopoverWindow(foregroundRoot);

        return WidgetLayerPointerActivationPolicy.ShouldSuppress(
            pinned,
            hasForeground,
            hasForeground && IsDesktopShellWindow(foregroundRoot),
            foregroundIsWidget,
            IsWindowCoveredByForeignWindow(windowHandle));
    }

    /// <summary>
    /// Keeps the activating mouse message when a user clicks a widget that was
    /// shown by Quick Reveal. Only one window in the revealed group can be the
    /// foreground window, so every other widget must explicitly opt out of the
    /// default activate-and-eat behavior for its first click.
    /// </summary>
    public static bool ShouldPreserveQuickRevealActivatingClick()
    {
        return WidgetLayerPointerActivationPolicy.ShouldPreserveActivatingClick(
            UsesQuickRevealMode(),
            App.Current?.WidgetManager?.WidgetsRaisedFromTray == true);
    }

    /// <summary>
    /// Allows a desktop-pinned widget to become active only when the current
    /// foreground belongs to the desktop shell or another widget. The
    /// WS_EX_NOACTIVATE resting style makes this decision before the routed
    /// pointer event, so clicking an exposed blank area cannot raise the whole
    /// HWND above a foreign application.
    /// </summary>
    public static bool TryAllowDesktopPinnedPointerActivation(IntPtr windowHandle)
    {
        if (!UsesDesktopPinnedMode())
        {
            SetWindowNoActivate(windowHandle, enabled: false);
            return true;
        }

        if (ShouldSuppressPointerActivation(windowHandle))
        {
            SetWindowNoActivate(windowHandle, enabled: true);
            return false;
        }

        SetWindowNoActivate(windowHandle, enabled: false);
        return true;
    }

    /// <summary>
    /// Temporarily removes the desktop-pinned no-activate style for an explicit
    /// keyboard-input interaction. The caller must restore the resting desktop
    /// layer immediately after activating the window.
    /// </summary>
    public static void PrepareForDesktopPinnedKeyboardInput(IntPtr windowHandle)
    {
        SetWindowNoActivate(windowHandle, enabled: false);
    }

    public static bool IsWindowNoActivate(IntPtr windowHandle)
    {
        return windowHandle != IntPtr.Zero &&
            (Win32Helper.GetWindowLong(windowHandle, Win32Helper.GWL_EXSTYLE) &
                Win32Helper.WS_EX_NOACTIVATE) != 0;
    }

    internal static void ApplyDesktopPinnedRestingActivationStyle(IntPtr windowHandle)
    {
        SetWindowNoActivate(windowHandle, UsesDesktopPinnedMode());
    }

    private static void ApplyDesktopPinnedActivationStyle(IntPtr windowHandle)
    {
        SetWindowNoActivate(windowHandle, UsesDesktopPinnedMode());
    }

    private static void SetWindowNoActivate(IntPtr windowHandle, bool enabled)
    {
        if (!Win32Helper.IsWindowInCurrentProcess(windowHandle))
        {
            return;
        }

        int extendedStyle = Win32Helper.GetWindowLong(
            windowHandle,
            Win32Helper.GWL_EXSTYLE);
        int updatedStyle = enabled
            ? extendedStyle | Win32Helper.WS_EX_NOACTIVATE
            : extendedStyle & ~Win32Helper.WS_EX_NOACTIVATE;
        if (updatedStyle == extendedStyle)
        {
            return;
        }

        _ = Win32Helper.SetWindowLong(
            windowHandle,
            Win32Helper.GWL_EXSTYLE,
            updatedStyle);
        _ = Win32Helper.SetWindowPos(
            windowHandle,
            IntPtr.Zero,
            0,
            0,
            0,
            0,
            Win32Helper.SWP_NOMOVE |
                Win32Helper.SWP_NOSIZE |
                Win32Helper.SWP_NOZORDER |
                Win32Helper.SWP_NOACTIVATE |
                Win32Helper.SWP_FRAMECHANGED);
        App.LogVerbose(
            $"[WidgetLayer] no-activate style hwnd=0x{windowHandle.ToInt64():X} " +
            $"enabled={enabled}");
    }

    private static bool ShouldAttachRestingWindowToDesktop() =>
        RelativeLayerRestorePolicy.KeepsWidgetsOnDesktop(TryGetCurrentSettings()?.WidgetShell);

    internal static bool IsWindowOwnedByDesktopIconLayer(IntPtr windowHandle)
    {
        if (windowHandle == IntPtr.Zero || !Win32Helper.IsWindow(windowHandle))
        {
            return false;
        }

        IntPtr owner = Win32Helper.GetWindowLongPtr(windowHandle, Win32Helper.GWLP_HWNDPARENT);
        return owner != IntPtr.Zero && IsVerifiedDesktopIconView(owner);
    }

    // Ownership and placement are separate. The caller can restore a whole
    // group atomically without first pushing individual HWNDs past Explorer.
    private static bool TryAttachToDesktopIconView(
        IntPtr windowHandle, IntPtr desktopIconView, bool preserveTopMost)
    {
        if (!Win32Helper.IsWindowInCurrentProcess(windowHandle)) return false;
        lock (s_desktopLayerLock)
        {
            IntPtr owner = Win32Helper.GetWindowLongPtr(windowHandle, Win32Helper.GWLP_HWNDPARENT);
            Win32Helper.GetWindowThreadProcessId(desktopIconView, out uint viewProcess);
            if (viewProcess == 0) return false;

            s_desktopLayerAttachments.TryGetValue(windowHandle, out var attachment);
            if (owner == desktopIconView && attachment is not null &&
                attachment.DesktopView == owner && attachment.ViewProcess == viewProcess)
            {
                if (!preserveTopMost && Win32Helper.IsWindowTopMost(windowHandle))
                    Win32Helper.ClearWindowTopMost(windowHandle);
                return true;
            }

            // Never adopt a foreign non-desktop owner as an "original"
            // that we might later restore, or save DefView as its own
            // predecessor. Transfer an original owner only along a live edge.
            IntPtr original = IntPtr.Zero;
            if (attachment?.Matches(owner) == true) original = attachment.OriginalOwner;
            else if (owner != IntPtr.Zero && owner != desktopIconView)
            {
                if (Win32Helper.IsWindowInCurrentProcess(owner)) original = owner;
                else if (!IsVerifiedDesktopIconView(owner)) return false;
            }

            int setError = 0;
            if (owner != desktopIconView)
            {
                Win32Helper.SetLastError(0);
                _ = Win32Helper.SetWindowLongPtr(
                    windowHandle,
                    Win32Helper.GWLP_HWNDPARENT,
                    desktopIconView);
                setError = Marshal.GetLastPInvokeError();
            }

            IntPtr actualOwner = Win32Helper.GetWindowLongPtr(windowHandle, Win32Helper.GWLP_HWNDPARENT);
            if (actualOwner != desktopIconView)
            {
                App.Log($"[WidgetLayer] DesktopPinned owner attach failed hwnd=0x{windowHandle.ToInt64():X} defView=0x{desktopIconView.ToInt64():X} actual=0x{actualOwner.ToInt64():X} error={setError}");
                s_cachedDesktopIconView = IntPtr.Zero;
                return false;
            }

            s_desktopLayerAttachments[windowHandle] = new DesktopLayerAttachment(original, desktopIconView, viewProcess);
            if (!preserveTopMost && Win32Helper.IsWindowTopMost(windowHandle))
            {
                Win32Helper.ClearWindowTopMost(windowHandle);
            }
            return true;
        }
    }

    /// <summary>
    /// The unattached fallback only checks for foreign windows. When a
    /// DefView exists, IsRestingDesktopOrder must also find its exact root.
    /// </summary>
    private static bool IsBeddedWithoutDesktopHost(IntPtr windowHandle)
    {
        if (windowHandle == IntPtr.Zero || !Win32Helper.IsWindow(windowHandle))
        {
            return false;
        }

        const int WS_MINIMIZE = 0x20000000;
        var observations = new List<DesktopLayerBeddingWindowKind>();
        foreach (IntPtr current in WalkBeddingOrder(Win32Helper.GetWindow(windowHandle, Win32Helper.GW_HWNDNEXT)))
        {
            DesktopLayerBeddingWindowKind kind = ClassifyWindowForBedding(current, WS_MINIMIZE);
            if (kind == DesktopLayerBeddingWindowKind.ForeignAppWindow)
            {
                if (IsPassiveDesktopSurface(current))
                    kind = DesktopLayerBeddingWindowKind.ShellDesktopWindow;
                else if (WidgetManager.IsTaskbarWindow(current) || Win32Helper.IsWindowTopMost(current))
                    kind = DesktopLayerBeddingWindowKind.IgnoredWindow;
            }
            if (kind == DesktopLayerBeddingWindowKind.ShellDesktopWindow &&
                Win32Helper.IsWindowTopMost(current))
            {
                // During Win+D / Aero Peek, Explorer temporarily promotes the
                // DefView WorkerW to WS_EX_TOPMOST while Progman stays at the
                // bottom of the normal band; only a non-topmost shell window
                // marks the true normal-band desktop floor.
                kind = DesktopLayerBeddingWindowKind.IgnoredWindow;
            }

            observations.Add(kind);
            if (kind is DesktopLayerBeddingWindowKind.ShellDesktopWindow or
                DesktopLayerBeddingWindowKind.ForeignAppWindow)
            {
                break;
            }
        }

        return DesktopLayerBeddingPolicy.IsBeddedAtDesktopLayer(observations);
    }

    /// <summary>
    /// Resolves the first foreign window found below a desktop-pinned widget,
    /// or <see cref="IntPtr.Zero"/> when the widget is safely bedded. The
    /// returned handle identifies the leak witness for conservative
    /// confirmations across repeated observations.
    /// </summary>
    internal static IntPtr FindForeignWindowBelow(IntPtr windowHandle)
    {
        if (windowHandle == IntPtr.Zero || !Win32Helper.IsWindow(windowHandle))
        {
            return IntPtr.Zero;
        }

        const int WS_MINIMIZE = 0x20000000;
        foreach (IntPtr current in WalkBeddingOrder(Win32Helper.GetWindow(windowHandle, Win32Helper.GW_HWNDNEXT)))
        {
            DesktopLayerBeddingWindowKind kind = ClassifyWindowForBedding(current, WS_MINIMIZE);
            if (kind == DesktopLayerBeddingWindowKind.ShellDesktopWindow &&
                !Win32Helper.IsWindowTopMost(current))
            {
                return IntPtr.Zero;
            }

            if (kind == DesktopLayerBeddingWindowKind.ForeignAppWindow &&
                !Win32Helper.IsWindowTopMost(current) && !WidgetManager.IsTaskbarWindow(current))
            {
                // A replacement desktop is not a leak witness. Do not let
                // the watchdog fight the conservative unattached placement.
                if (IsPassiveDesktopSurface(current) && !IsWindowOwnedByDesktopIconLayer(windowHandle))
                    return IntPtr.Zero;
                return current;
            }
        }

        return IntPtr.Zero;
    }

    /// <summary>
    /// Reports whether a visible foreign application window both sits above
    /// the widget in Z order and geometrically overlaps it. Activating a
    /// DefView-owned HWND promotes the whole owner band above every such
    /// window (#454/#574), so pointer clicks on an overlapped pinned widget
    /// must not activate even when the desktop shell owns the foreground; a
    /// fully exposed widget may still activate so keyboard flows (rename,
    /// text entry, file shortcuts) keep working. Promotion over a
    /// non-overlapping window is visually invisible, so only intersecting
    /// windows count. The taskbar is neutral: an auto-hide taskbar overlaps
    /// widgets without an activation being able to disturb it.
    /// </summary>
    public static bool IsWindowCoveredByForeignWindow(IntPtr windowHandle)
    {
        if (windowHandle == IntPtr.Zero || !Win32Helper.IsWindow(windowHandle))
        {
            return false;
        }

        if (!Win32Helper.GetWindowRect(windowHandle, out Win32Helper.RECT widgetRect))
        {
            return false;
        }

        const int wsMinimizeStyle = 0x20000000;
        foreach (var current in WalkBeddingOrder(
            Win32Helper.GetWindow(windowHandle, Win32Helper.GW_HWNDPREV), upwards: true))
        {
            if (ClassifyWindowForBedding(current, wsMinimizeStyle) ==
                    DesktopLayerBeddingWindowKind.ForeignAppWindow &&
                !WidgetManager.IsTaskbarWindow(current) &&
                Win32Helper.GetWindowRect(current, out Win32Helper.RECT coverRect) &&
                RectsIntersect(widgetRect, coverRect))
            {
                return true;
            }
        }

        return false;
    }

    private static bool RectsIntersect(Win32Helper.RECT first, Win32Helper.RECT second)
    {
        return first.Left < second.Right &&
            second.Left < first.Right &&
            first.Top < second.Bottom &&
            second.Top < first.Bottom;
    }

    // The walk terminates at Progman after a handful of windows in a healthy
    // session; the cap only guards against a pathological cycle.
    private const int MaxBeddingWalkWindows = 256;

    /// <summary>
    /// DeskBox surfaces are classified by process, not by the registered
    /// window set: every widget, owned flyout, and auxiliary surface of this
    /// application lives in the current process, and none of them may ever
    /// witness a desktop-band leak. This also keeps the module-boundary
    /// budget of this file free of new App-level global accesses.
    /// </summary>
    private static DesktopLayerBeddingWindowKind ClassifyWindowForBedding(
        IntPtr windowHandle,
        int wsMinimizeStyle)
    {
        if (!Win32Helper.IsWindowVisible(windowHandle) ||
            Win32Helper.IsWindowCloaked(windowHandle) ||
            (Win32Helper.GetWindowLong(windowHandle, Win32Helper.GWL_STYLE) & wsMinimizeStyle) != 0)
        {
            return DesktopLayerBeddingWindowKind.IgnoredWindow;
        }

        if (BelongsToCurrentProcess(windowHandle))
        {
            return DesktopLayerBeddingWindowKind.DeskBoxWindow;
        }

        if (IsDesktopShellWindow(windowHandle))
        {
            return DesktopLayerBeddingWindowKind.ShellDesktopWindow;
        }

        if (Win32Helper.GetWindowRect(windowHandle, out Win32Helper.RECT bounds))
        {
            int width = bounds.Right - bounds.Left;
            int height = bounds.Bottom - bounds.Top;
            int exStyle = Win32Helper.GetWindowLong(windowHandle, Win32Helper.GWL_EXSTYLE);
            if (BeddingLeakConfirmationPolicy.IsVisuallyInsignificantWindow(
                    width,
                    height,
                    exStyle,
                    Win32Helper.WS_EX_TRANSPARENT,
                    Win32Helper.WS_EX_LAYERED))
            {
                return DesktopLayerBeddingWindowKind.IgnoredWindow;
            }
        }

        return DesktopLayerBeddingWindowKind.ForeignAppWindow;
    }

    private static bool BelongsToCurrentProcess(IntPtr windowHandle)
    {
        _ = Win32Helper.GetWindowThreadProcessId(windowHandle, out uint processId);
        return processId == (uint)Environment.ProcessId;
    }

    internal static void DetachFromDesktopIconLayerIfNeeded(IntPtr windowHandle)
    {
        lock (s_desktopLayerLock)
        {
            if (!s_desktopLayerAttachments.Remove(windowHandle, out var attachment) ||
                !Win32Helper.IsWindowInCurrentProcess(windowHandle)) return;

            // A replaced owner is a new relationship. Never undo it on the
            // strength of an obsolete desktop attachment record.
            IntPtr owner = Win32Helper.GetWindowLongPtr(windowHandle, Win32Helper.GWLP_HWNDPARENT);
            if (!attachment.Matches(owner))
            {
                if (owner == IntPtr.Zero) ClearShowDesktopLift(windowHandle);
                else s_showDesktopLiftedWindows.Remove(windowHandle);
                return;
            }

            s_showDesktopLiftedWindows.Remove(windowHandle);
            IntPtr original = Win32Helper.IsWindowInCurrentProcess(attachment.OriginalOwner)
                ? attachment.OriginalOwner : IntPtr.Zero;
            _ = Win32Helper.SetWindowLongPtr(windowHandle, Win32Helper.GWLP_HWNDPARENT, original);
            if (Win32Helper.IsWindowTopMost(windowHandle)) Win32Helper.ClearWindowTopMost(windowHandle);
            App.LogVerbose($"[WidgetLayer] DesktopPinned owner detached hwnd=0x{windowHandle.ToInt64():X}");
        }
    }

    internal static IntPtr FindDesktopIconView()
    {
        if (s_cachedDesktopIconView != IntPtr.Zero &&
            Win32Helper.IsWindow(s_cachedDesktopIconView) &&
            IsVerifiedDesktopIconView(s_cachedDesktopIconView))
        {
            return s_cachedDesktopIconView;
        }

        s_cachedDesktopIconView = IntPtr.Zero;

        // Without a registered shell no candidate can pass verification.
        // Startup and deferred placement can probe once per widget.
        if (Win32Helper.GetShellWindow() == IntPtr.Zero) return IntPtr.Zero;

        // Only use a SHELLDLL_DefView that Explorer has already created.
        // Verify the parent is a real Progman/WorkerW desktop host (not a #32770
        // file dialog or Explorer folder window) and never force WorkerW creation
        // here: doing so during login can race Explorer's icon-layout restoration.
        IntPtr existingDefView = IntPtr.Zero;
        Win32Helper.EnumWindows((hWnd, _) =>
        {
            if (!DesktopBlankHitTest.IsVerifiedDesktopShellWindow(hWnd, allowDefView: false))
            {
                return true;
            }

            IntPtr defView = FindDesktopIconViewChild(hWnd);
            if (defView != IntPtr.Zero && IsVerifiedDesktopIconView(defView))
            {
                existingDefView = defView;
                return false; // stop enumeration
            }

            return true;
        }, IntPtr.Zero);

        if (existingDefView != IntPtr.Zero)
        {
            s_cachedDesktopIconView = existingDefView;
            return s_cachedDesktopIconView;
        }

        // Placement stays unattached until the shell supplies its own view.
        return IntPtr.Zero;
    }

    internal static bool IsVerifiedDesktopIconView(IntPtr defViewHandle)
    {
        if (defViewHandle == IntPtr.Zero)
        {
            return false;
        }

        // A desktop replacement can use both Progman and SHELLDLL_DefView.
        // With no registered shell, a class-name match must never be enough
        // to make that process an owner of our windows.
        IntPtr shell = Win32Helper.GetShellWindow();
        if (shell == IntPtr.Zero) return false;
        Win32Helper.GetWindowThreadProcessId(shell, out uint shellProcess);
        Win32Helper.GetWindowThreadProcessId(defViewHandle, out uint viewProcess);
        if (shellProcess == 0 || viewProcess != shellProcess ||
            !string.Equals(GetWindowClassNameString(defViewHandle), "SHELLDLL_DefView", StringComparison.Ordinal))
            return false;
        IntPtr parent = Win32Helper.GetChildParent(defViewHandle);
        return parent != IntPtr.Zero &&
               DesktopBlankHitTest.IsVerifiedDesktopShellWindow(parent, allowDefView: false);
    }

    private static bool IsDeskBoxWidgetBandSessionWindow(IntPtr windowHandle)
    {
        if (windowHandle == IntPtr.Zero ||
            App.Current is not { } app ||
            !app.IsDeskBoxWindow(windowHandle))
        {
            return false;
        }

        Win32Helper.GetWindowThreadProcessId(windowHandle, out uint processId);
        if (app.BelongsToSettingsHostProcess(processId) ||
            app.BelongsToStudioHostProcess(processId))
        {
            return false;
        }

        IntPtr visibleSettings = app.GetVisibleSettingsWindowHandle();
        if (visibleSettings != IntPtr.Zero && windowHandle == visibleSettings)
        {
            return false;
        }

        IntPtr studioHost = app.GetStudioHostWindowHandle();
        if (studioHost != IntPtr.Zero && windowHandle == studioHost)
        {
            return false;
        }

        return true;
    }

    private static IntPtr FindDesktopIconViewChild(IntPtr windowHandle)
    {
        IntPtr direct = Win32Helper.FindWindowEx(windowHandle, IntPtr.Zero, "SHELLDLL_DefView", null);
        if (direct != IntPtr.Zero)
        {
            return direct;
        }

        // Win11 24H2+ / wallpaper-engine tolerance: probe 1-level child WorkerW under Progman.
        IntPtr childWorker = Win32Helper.FindWindowEx(windowHandle, IntPtr.Zero, "WorkerW", null);
        while (childWorker != IntPtr.Zero)
        {
            IntPtr nested = Win32Helper.FindWindowEx(childWorker, IntPtr.Zero, "SHELLDLL_DefView", null);
            if (nested != IntPtr.Zero)
            {
                return nested;
            }

            childWorker = Win32Helper.FindWindowEx(windowHandle, childWorker, "WorkerW", null);
        }

        return IntPtr.Zero;
    }

    private static bool IsDesktopShellWindow(IntPtr windowHandle)
    {
        return DesktopBlankHitTest.IsVerifiedDesktopShellWindow(
            windowHandle,
            allowDefView: true);
    }

    private static Models.AppSettings? TryGetCurrentSettings() =>
        App.Current?.SettingsService?.Settings;

    internal static string GetNormalizedDynamicClickRaiseScope() =>
        SettingsService.NormalizeDynamicClickRaiseScopeSetting(
            TryGetCurrentSettings()?.WidgetShell.DynamicClickRaiseScope);

    public static bool UsesDynamicGroupClickRaiseMode()
    {
        if (UsesDesktopPinnedMode() || UsesQuickRevealMode())
        {
            return false;
        }

        return RelativeLayerRestorePolicy.UsesPeerClickRaise(
            GetNormalizedDynamicClickRaiseScope());
    }

    public static bool UsesDynamicAllDisplaysClickRaiseMode()
    {
        if (UsesDesktopPinnedMode() || UsesQuickRevealMode())
        {
            return false;
        }

        return !RelativeLayerRestorePolicy.ShouldScopeRaiseToMonitor(
            GetNormalizedDynamicClickRaiseScope());
    }

    private static bool IsForegroundShellOrSystemOverlay(IntPtr windowHandle)
    {
        if (windowHandle == IntPtr.Zero)
        {
            return false;
        }

        if (IsDesktopShellWindow(windowHandle) ||
            WidgetManager.IsTaskbarWindow(windowHandle))
        {
            return true;
        }

        return RelativeLayerRestorePolicy.IsShellOrSystemOverlayWindowClass(
            GetWindowClassNameString(windowHandle),
            Win32Helper.IsWindowTopMost(windowHandle));
    }

    private static string GetWindowClassNameString(IntPtr windowHandle)
    {
        if (windowHandle == IntPtr.Zero)
        {
            return string.Empty;
        }

        Span<char> buffer = stackalloc char[256];
        int length = Win32Helper.GetClassName(windowHandle, buffer);
        return length > 0 ? new string(buffer[..length]) : string.Empty;
    }

    private static IntPtr FindEnclosingTaskbarRoot(IntPtr windowHandle)
    {
        IntPtr current = windowHandle;
        for (int depth = 0; depth < 16 && current != IntPtr.Zero; depth++)
        {
            string className = GetWindowClassNameString(current);
            if (string.Equals(className, "Shell_TrayWnd", StringComparison.Ordinal) ||
                string.Equals(className, "Shell_SecondaryTrayWnd", StringComparison.Ordinal))
            {
                return current;
            }

            current = Win32Helper.GetChildParent(current);
        }

        IntPtr root = windowHandle != IntPtr.Zero
            ? Win32Helper.GetAncestor(windowHandle, Win32Helper.GA_ROOT)
            : IntPtr.Zero;
        if (root != IntPtr.Zero)
        {
            string rootClass = GetWindowClassNameString(root);
            if (string.Equals(rootClass, "Shell_TrayWnd", StringComparison.Ordinal) ||
                string.Equals(rootClass, "Shell_SecondaryTrayWnd", StringComparison.Ordinal))
            {
                return root;
            }
        }

        return IntPtr.Zero;
    }

    private static bool IsRecentTaskbarShowDesktopCandidate(
        Win32Helper.POINT cursorPt,
        bool hasCursorPt,
        bool isAnyMouseButtonDown)
    {
        if (!hasCursorPt)
        {
            return false;
        }

        bool hasRecentInput = isAnyMouseButtonDown ||
            (Win32Helper.TryGetLastInputTickCount(out uint lastInputTick) &&
             unchecked((uint)Environment.TickCount - lastInputTick) <= 500);
        if (!hasRecentInput)
        {
            return false;
        }

        IntPtr hitWindow = Win32Helper.WindowFromPoint(cursorPt);
        IntPtr taskbarRoot = FindEnclosingTaskbarRoot(hitWindow);
        if (taskbarRoot == IntPtr.Zero ||
            !Win32Helper.GetWindowRect(taskbarRoot, out Win32Helper.RECT taskbarRect))
        {
            return false;
        }

        const int wsExLayoutRtl = 0x00400000;
        bool isRtl =
            (Win32Helper.GetWindowLong(taskbarRoot, Win32Helper.GWL_EXSTYLE) & wsExLayoutRtl) != 0;
        return RelativeLayerRestorePolicy.IsTaskbarShowDesktopCornerHit(
            GetWindowClassNameString(hitWindow),
            taskbarRect,
            cursorPt,
            isRtl);
    }

    internal static void RecordWidgetMouseActivate()
    {
        Volatile.Write(ref s_lastAnyWidgetMouseActivateTick, Environment.TickCount64);
    }

    public static void DetachSingleDynamicWidgetForInteraction(IntPtr windowHandle)
    {
        if (windowHandle == IntPtr.Zero || UsesDesktopPinnedMode())
        {
            return;
        }

        DetachFromDesktopIconLayerIfNeeded(windowHandle);
    }

    public static bool BringGroupToNormalBandWithoutActivation(
        IReadOnlyList<IntPtr> windowHandles,
        string reason)
    {
        if (UsesDesktopPinnedMode())
        {
            return false;
        }

        List<IntPtr> handles = windowHandles.Distinct().ToList();
        if (handles.Count == 0 || !handles.All(Win32Helper.IsWindowInCurrentProcess))
        {
            return false;
        }

        foreach (IntPtr handle in handles)
        {
            DetachFromDesktopIconLayerIfNeeded(handle);
        }

        return ApplyWindowOrderHighestToLowest(
            handles,
            Win32Helper.HWND_TOP,
            reason);
    }

    private static bool RestoreWithoutHost(IReadOnlyList<IntPtr> handles, string reason, bool showWindow)
    {
        foreach (IntPtr handle in handles)
        {
            DetachFromDesktopIconLayerIfNeeded(handle);
            if (Win32Helper.IsWindowTopMost(handle)) Win32Helper.ClearWindowTopMost(handle);
            if (showWindow && !Win32Helper.IsWindowVisible(handle))
            {
                if (!Win32Helper.SetWindowPos(handle, IntPtr.Zero, 0, 0, 0, 0,
                        Win32Helper.SWP_NOMOVE | Win32Helper.SWP_NOSIZE | Win32Helper.SWP_NOZORDER |
                        Win32Helper.SWP_NOACTIVATE | Win32Helper.SWP_SHOWWINDOW))
                    return false;
            }
        }

        bool alreadyBedded = handles.All(static handle =>
            !Win32Helper.IsWindowTopMost(handle) &&
            IsBeddedWithoutDesktopHost(handle));
        if (alreadyBedded &&
            (handles.Count < 2 || IsPeerOrderAlreadyApplied(handles)))
        {
            return true;
        }

        IntPtr lowestForeign = FindLowestForeignWindowAnchor(handles[0]);
        return LowerDetachedMembers(handles, lowestForeign, reason);
    }

    private static IntPtr FindLowestForeignWindowAnchor(IntPtr seedWindow)
    {
        if (seedWindow == IntPtr.Zero)
        {
            return IntPtr.Zero;
        }

        return SelectDetachedAnchor(Win32Helper.GetWindow(seedWindow, Win32Helper.GW_HWNDFIRST),
            Win32Helper.GetForegroundWindow(), static current =>
        {
            const int wsMinimizeStyle = 0x20000000;
            if (!Win32Helper.IsWindowTopMost(current))
            {
                var kind = ClassifyWindowForBedding(current, wsMinimizeStyle);
                if (kind != DesktopLayerBeddingWindowKind.ForeignAppWindow) return kind;
                if (IsPassiveDesktopSurface(current)) return DesktopLayerBeddingWindowKind.ShellDesktopWindow;
                if (!WidgetManager.IsTaskbarWindow(current)) return kind;
            }
            return DesktopLayerBeddingWindowKind.IgnoredWindow;
        });
    }

    internal readonly record struct UnsolicitedZOrderSuppressionDecision(
        bool Suppress,
        bool MayBeDynamicDesktopClick);

    internal static bool IsDesktopHostTopMost(IntPtr windowHandle = default)
    {
        IntPtr view = ResolveDesktopIconView(windowHandle);
        return view != IntPtr.Zero && (Win32Helper.IsWindowTopMost(view) ||
            Win32Helper.IsWindowTopMost(Win32Helper.GetChildParent(view)) ||
            Win32Helper.IsWindowTopMost(Win32Helper.GetAncestor(view, Win32Helper.GA_ROOT)));
    }

    private static IntPtr ResolveDesktopIconView(IntPtr windowHandle)
    {
        if (windowHandle != IntPtr.Zero)
        {
            IntPtr owner = Win32Helper.GetWindowLongPtr(windowHandle, Win32Helper.GWLP_HWNDPARENT);
            if (IsVerifiedDesktopIconView(owner)) return owner;
        }
        return FindDesktopIconView();
    }

    internal static UnsolicitedZOrderSuppressionDecision EvaluateUnsolicitedZOrderSuppression(
        uint flags,
        bool isAuthorizedZOrderChangeInProgress,
        bool isAtDesktopLayer,
        bool hasExpandedLease,
        bool isDesktopPinnedMode,
        bool isQuickRevealMode,
        bool isBoundsInteracting,
        bool isRaisedFromTray,
        bool isWindowValidAndVisible,
        bool isOwnedByDesktopShell,
        bool isTopMostTransitionOrState,
        bool isWindowsKeyDown,
        bool isSelfRecentlyClicked,
        bool isAnyWidgetRecentlyActivated,
        bool isAnyMouseButtonDown,
        bool isLeftMouseButtonDown,
        bool isPointerOverVerifiedDesktop,
        bool isTaskbarShowDesktopCandidate = false)
    {
        if ((flags & Win32Helper.SWP_NOZORDER) != 0 ||
            isAuthorizedZOrderChangeInProgress ||
            !isAtDesktopLayer ||
            (hasExpandedLease && !isDesktopPinnedMode) ||
            isBoundsInteracting ||
            isRaisedFromTray ||
            isQuickRevealMode ||
            !isWindowValidAndVisible ||
            !isOwnedByDesktopShell ||
            isTopMostTransitionOrState ||
            isWindowsKeyDown ||
            isTaskbarShowDesktopCandidate)
        {
            return new UnsolicitedZOrderSuppressionDecision(false, false);
        }

        if (!isDesktopPinnedMode && isSelfRecentlyClicked)
        {
            return new UnsolicitedZOrderSuppressionDecision(false, false);
        }

        if (isAnyWidgetRecentlyActivated)
        {
            return new UnsolicitedZOrderSuppressionDecision(true, false);
        }

        if (isAnyMouseButtonDown && isPointerOverVerifiedDesktop)
        {
            bool mayBeDynamicDesktopClick = !isDesktopPinnedMode && isLeftMouseButtonDown;
            return new UnsolicitedZOrderSuppressionDecision(true, mayBeDynamicDesktopClick);
        }

        return new UnsolicitedZOrderSuppressionDecision(true, false);
    }

    internal static bool ShouldSuppressUnsolicitedZOrderChange(
        IntPtr windowHandle,
        IntPtr insertAfter,
        uint flags,
        bool isAtDesktopLayer,
        bool hasExpandedLease,
        bool isBoundsInteracting,
        bool isRaisedFromTray,
        long lastDirectMouseActivateTick,
        out bool mayBeDynamicDesktopClick,
        IntPtr windowPosition)
    {
        mayBeDynamicDesktopClick = false;
        bool isDesktopPinnedMode = UsesDesktopPinnedMode();
        bool isQuickRevealMode = UsesQuickRevealMode();
        if ((flags & Win32Helper.SWP_NOZORDER) != 0 ||
            Win32Helper.IsAuthorizedZOrderChangeInProgress ||
            !isAtDesktopLayer ||
            (hasExpandedLease && !isDesktopPinnedMode) ||
            isBoundsInteracting ||
            isRaisedFromTray ||
            isQuickRevealMode ||
            windowHandle == IntPtr.Zero ||
            !Win32Helper.IsWindowVisible(windowHandle))
        {
            return false;
        }

        IntPtr owner = Win32Helper.GetWindowLongPtr(windowHandle, Win32Helper.GWLP_HWNDPARENT);
        bool isOwnedByDesktopShell = owner != IntPtr.Zero && IsVerifiedDesktopIconView(owner);
        if (!isOwnedByDesktopShell)
        {
            return false;
        }

        bool isTopMostInsertAfter =
            insertAfter == Win32Helper.HWND_TOPMOST ||
            insertAfter == Win32Helper.HWND_NOTOPMOST ||
            (insertAfter != IntPtr.Zero &&
             insertAfter != Win32Helper.HWND_BOTTOM &&
             Win32Helper.IsWindow(insertAfter) &&
             Win32Helper.IsWindowTopMost(insertAfter));
        bool isTopMostTransitionOrState =
            isTopMostInsertAfter ||
            IsDesktopHostTopMost(windowHandle) ||
            Win32Helper.IsWindowTopMost(windowHandle);
        bool isWindowsKeyDown =
            Win32Helper.IsKeyPressed(Windows.System.VirtualKey.LeftWindows) ||
            Win32Helper.IsKeyPressed(Windows.System.VirtualKey.RightWindows);

        long nowTick = Environment.TickCount64;
        bool isSelfRecentlyClicked =
            lastDirectMouseActivateTick > 0 &&
            nowTick - lastDirectMouseActivateTick <= 350;
        long lastAnyWidgetActivate = Volatile.Read(ref s_lastAnyWidgetMouseActivateTick);
        bool isAnyWidgetRecentlyActivated =
            lastAnyWidgetActivate > 0 &&
            nowTick - lastAnyWidgetActivate <= 350;

        bool isAnyMouseButtonDown = Win32Helper.IsAnyMouseButtonDown();
        bool isLeftMouseButtonDown = isAnyMouseButtonDown && Win32Helper.IsLeftMouseButtonDown();
        bool hasCursorPt = Win32Helper.GetCursorPos(out Win32Helper.POINT cursorPt);
        bool isPointerOverVerifiedDesktop =
            isAnyMouseButtonDown &&
            hasCursorPt &&
            DesktopBlankHitTest.IsVerifiedDesktopShellWindow(
                Win32Helper.WindowFromPoint(cursorPt),
                allowDefView: true);
        bool isTaskbarShowDesktopCandidate = IsRecentTaskbarShowDesktopCandidate(
            cursorPt,
            hasCursorPt,
            isAnyMouseButtonDown);

        UnsolicitedZOrderSuppressionDecision decision = EvaluateUnsolicitedZOrderSuppression(
            flags,
            isAuthorizedZOrderChangeInProgress: false,
            isAtDesktopLayer,
            hasExpandedLease,
            isDesktopPinnedMode,
            isQuickRevealMode,
            isBoundsInteracting,
            isRaisedFromTray,
            isWindowValidAndVisible: true,
            isOwnedByDesktopShell,
            isTopMostTransitionOrState,
            isWindowsKeyDown,
            isSelfRecentlyClicked,
            isAnyWidgetRecentlyActivated,
            isAnyMouseButtonDown,
            isLeftMouseButtonDown,
            isPointerOverVerifiedDesktop,
            isTaskbarShowDesktopCandidate);
        mayBeDynamicDesktopClick = decision.MayBeDynamicDesktopClick;
        if (!decision.Suppress) return false;
        return !isDesktopPinnedMode ||
            !TryAllowPinnedActivation(windowPosition, windowHandle, owner, IsExpandedPeer);
    }

    internal static bool IsWindowOrOwnedByWidget(
        IntPtr candidateWindow,
        IntPtr widgetWindowHandle)
    {
        if (candidateWindow == IntPtr.Zero || widgetWindowHandle == IntPtr.Zero)
        {
            return false;
        }

        IntPtr current = candidateWindow;
        for (int depth = 0; depth < 32 && current != IntPtr.Zero; depth++)
        {
            if (current == widgetWindowHandle)
            {
                return true;
            }

            if (IsDesktopShellWindow(current))
            {
                return false;
            }

            IntPtr owner = Win32Helper.GetWindow(current, Win32Helper.GW_OWNER);
            IntPtr next = owner != IntPtr.Zero
                ? owner
                : Win32Helper.GetParent(current);
            if (next == current)
            {
                break;
            }

            current = next;
        }

        return false;
    }

    private sealed record DesktopLayerAttachment(IntPtr OriginalOwner, IntPtr DesktopView, uint ViewProcess)
    {
        internal bool Matches(IntPtr owner) => owner == DesktopView &&
            Win32Helper.GetWindowThreadProcessId(owner, out uint process) != 0 && process == ViewProcess;
    }
}

internal sealed class DesktopIconViewStabilityTracker
{
    private readonly int _requiredStableSamples;
    private IntPtr _candidate;
    private int _stableSampleCount;

    public DesktopIconViewStabilityTracker(int requiredStableSamples)
    {
        _requiredStableSamples = Math.Max(1, requiredStableSamples);
    }

    public bool Observe(IntPtr desktopIconView)
    {
        if (desktopIconView == IntPtr.Zero)
        {
            _candidate = IntPtr.Zero;
            _stableSampleCount = 0;
            return false;
        }

        if (desktopIconView != _candidate)
        {
            _candidate = desktopIconView;
            _stableSampleCount = 1;
        }
        else
        {
            _stableSampleCount++;
        }

        return _stableSampleCount >= _requiredStableSamples;
    }
}

internal static class WidgetLayerPointerActivationPolicy
{
    public static bool ShouldSuppress(
        bool usesDesktopPinnedMode,
        bool hasForegroundWindow,
        bool foregroundIsDesktopShell,
        bool foregroundIsWidget,
        bool coveredByForeignWindow)
    {
        return usesDesktopPinnedMode &&
            (coveredByForeignWindow ||
                (hasForegroundWindow &&
                    !foregroundIsDesktopShell &&
                    !foregroundIsWidget));
    }

    public static bool ShouldPreserveActivatingClick(
        bool usesQuickRevealMode,
        bool widgetsRaisedFromTray)
    {
        return usesQuickRevealMode && widgetsRaisedFromTray;
    }
}
