using DeskBox.Contracts;
using DeskBox.Models;
using DeskBox.Platform;

namespace DeskBox.Services;

/// <summary>
/// One-time-per-session advisor that explains why the frosted-glass material
/// looks solid. Windows silently swaps Mica/Acrylic for the controller's
/// fallback color when transparency effects are turned off or battery saver
/// is active; the app cannot tell that happened from the backdrop pipeline,
/// so without this hint the material just "does not work" on those machines.
/// Only material users are warned — Solid has no glass to degrade.
/// </summary>
internal static class MaterialCapabilityAdvisor
{
    private static readonly HashSet<string> s_warnedCauses =
        new(StringComparer.Ordinal);
    private static int _isRunning;
    private static int s_energySaverSubscribed;

    /// <summary>
    /// Checks the system switches that degrade Mica/Acrylic and raises
    /// <paramref name="showWarning"/> once per cause per session. The callback
    /// receives localization keys and is responsible for showing the toast.
    /// Safe to call on every settings change; concurrent and duplicate calls
    /// are collapsed.
    /// </summary>
    public static void WarnIfMaterialDegraded(
        string? materialType,
        string? backgroundMode,
        bool? energySaverActive,
        Func<string, string, bool> showWarning)
    {
        if (!WidgetMaterialKinds.UsesGlassBackground(materialType, backgroundMode))
        {
            return;
        }

        if (Interlocked.Exchange(ref _isRunning, 1) == 1)
        {
            return;
        }

        try
        {
            // Energy saver itself can turn off advanced effects. Show the
            // actionable power hint first and leave the other cause unconsumed.
            if (energySaverActive == true)
            {
                ShowOnceIfDelivered("battery-saver", "Display.Material.BatterySaver", showWarning);
            }
            else if (!WindowsCompatibilityService.AreAdvancedEffectsEnabled)
            {
                ShowOnceIfDelivered("transparency-off", "Display.Material.TransparencyOff", showWarning);
            }
        }
        catch (Exception ex)
        {
            App.LogVerbose($"[Material] Capability advisory failed: {ex.Message}");
        }
        finally
        {
            Interlocked.Exchange(ref _isRunning, 0);
        }
    }

    public static void WarnIfMultiWindowAcrylicLoad(
        string? materialType,
        string? backgroundMode,
        int visibleIndependentWindowCount,
        Action<string, string> showWarning)
    {
        bool supportsMica = WindowsCompatibilityService.SupportsMica;
        if (!CompositorPressurePolicy.ShouldShowMultiWindowAcrylicAdvisory(
                materialType,
                backgroundMode,
                visibleIndependentWindowCount,
                supportsMica))
        {
            return;
        }

        if (!WarnOnce("multi-window-acrylic"))
        {
            return;
        }

        string bodyKey = supportsMica
            ? "Display.Material.MultiWindowAcrylic.Win11Body"
            : "Display.Material.MultiWindowAcrylic.Win10Body";
        App.Log(
            $"[Material] Multi-window Acrylic advisory triggered " +
            $"visibleWindows={visibleIndependentWindowCount} supportsMica={supportsMica}");
        showWarning(
            "Display.Material.MultiWindowAcrylic.Title",
            bodyKey);
    }

    private static bool WarnOnce(string cause)
    {
        lock (s_warnedCauses)
        {
            return s_warnedCauses.Add(cause);
        }
    }

    private static void ShowOnceIfDelivered(string cause, string key, Func<string, string, bool> showWarning)
    {
        lock (s_warnedCauses)
        {
            if (s_warnedCauses.Contains(cause)) return;
        }

        if (showWarning(key + ".Title", key + ".Body"))
        {
            WarnOnce(cause);
            App.Log($"[Material] Material advisory shown: {cause}");
        }
    }

    // Main and settings-host processes each listen to the OS. Subscribers
    // dispatch onto their own UI thread and read the current state there.
    public static event Action? SystemEffectsChanged;

    public static void StartWatchingSystemEffects()
    {
        if (Interlocked.Exchange(ref s_energySaverSubscribed, 1) == 1)
        {
            return;
        }

        // A process-wide static event: the subscription intentionally lives
        // for the whole process lifetime, so it is never unsubscribed.
        try
        {
            Microsoft.Windows.System.Power.PowerManager.EnergySaverStatusChanged += (_, _) => SystemEffectsChanged?.Invoke();
        }
        catch (Exception ex)
        {
            App.Log($"[Material] Energy saver change listener unavailable: {ex.Message}");
        }
        WindowsCompatibilityService.AdvancedEffectsEnabledChanged += () => SystemEffectsChanged?.Invoke();
        WindowsCompatibilityService.HighContrastChanged += () => SystemEffectsChanged?.Invoke();
    }

    internal static bool? ReadEnergySaverActive()
    {
        if (!CustomWidgetNativeMetrics.GetSystemPowerStatus(out var status)) return null;
        return status.SystemStatusFlag switch { 0 => false, 1 => true, _ => null };
    }

    internal static bool ShouldRefreshGlass(bool? previouslyAllowed, bool allowed, bool exitedSaver,
        string? material, string? background) =>
        ((previouslyAllowed is bool previous && previous != allowed) || (allowed && exitedSaver)) &&
        Contracts.WidgetMaterialKinds.UsesGlassBackground(material, background);

    internal static bool ObserveEnergySaverExit(ref bool? lastKnown, bool? current)
    {
        if (!current.HasValue) return false;
        bool turnedOff = lastKnown == true && current == false;
        lastKnown = current;
        return turnedOff;
    }
}
