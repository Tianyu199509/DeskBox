using DeskBox.Models;
using DeskBox.Platform;

namespace DeskBox.Services;

public sealed partial class GlobalHotkeyService
{
    private const string CaptureKey = "Content.QuickAddKey";
    private readonly Dictionary<WidgetKind, GlobalHotkeyGesture> _captureKeys = [];
    internal Func<WidgetKind,Task>? CaptureRequested { get; set; }

    private static int RegistrationId(WidgetKind kind) => kind == WidgetKind.Todo ? 0x4B31 : 0x4B32;

    internal static bool IsValidCaptureGesture(GlobalHotkeyGesture gesture) =>
        (gesture.Modifiers & (HotkeyModifierKeys.Control | HotkeyModifierKeys.Alt)) != 0 &&
        gesture.Modifiers is not (HotkeyModifierKeys.Control or HotkeyModifierKeys.Alt) &&
        (gesture.VirtualKey is >= 0x30 and <= 0x39 or >= 0x41 and <= 0x5A or >= 0x70 and <= 0x7A) &&
        (gesture.Modifiers & ~(HotkeyModifierKeys.Control | HotkeyModifierKeys.Alt | HotkeyModifierKeys.Shift)) == 0 &&
        IsValidGesture(gesture) && !IsRiskyGesture(gesture) && !IsWellKnownWindowsShortcut(gesture);

    internal static GlobalHotkeyGesture? ReadCaptureKey(WidgetConfig widget)
    {
        if (widget.WidgetKind is not (WidgetKind.Todo or WidgetKind.QuickCapture) ||
            !widget.Metadata.TryGetValue(CaptureKey, out string? encoded) || string.IsNullOrEmpty(encoded)) return null;
        var pair = encoded.Split('/');
        if (pair.Length != 2 || !int.TryParse(pair[0], out int mods) || !int.TryParse(pair[1], out int key)) return null;
        var chord = new GlobalHotkeyGesture((HotkeyModifierKeys)mods,key);
        return IsValidCaptureGesture(chord) ? chord : null;
    }

    private WidgetConfig? CaptureConfig(WidgetKind kind) =>
        _settingsService.Settings.WidgetLayout.Widgets.FirstOrDefault(c => c.WidgetKind == kind && !c.IsDisabled);

    internal string CaptureKeyLabel(WidgetKind kind) =>
        CaptureConfig(kind) is { } widget && ReadCaptureKey(widget) is { } key
            ? FormatGesture(key,_localizationService) : "";

    internal bool SetCaptureKey(WidgetKind kind, GlobalHotkeyGesture? gesture)
    {
        if (kind is not (WidgetKind.Todo or WidgetKind.QuickCapture) ||
            CaptureConfig(kind) is not { } config || !_isSubclassInstalled || _suspendedForRecording ||
            _windowHandle == IntPtr.Zero) return false;
        if (gesture.HasValue && !IsValidCaptureGesture(gesture.Value)) return false;
        if (_captureKeys.TryGetValue(kind, out var old) && old == gesture) return true;
        if (gesture.HasValue && _captureKeys.Any(kv => kv.Key != kind && kv.Value == gesture)) return false;
        // Reserve the new chord before dropping the previous working registration.
        const int probe = 0x4B33;
        if (gesture is { } candidate)
        {
            if (!Register(_windowHandle,probe,candidate,out _)) return false;
            Win32Helper.UnregisterHotKey(_windowHandle,probe);
        }
        RemoveCaptureKey(kind);
        if (gesture is { } next)
        {
            if (!Register(_windowHandle,RegistrationId(kind),next,out _))
            {
                if (old != default && Register(_windowHandle,RegistrationId(kind),old,out _)) _captureKeys[kind] = old;
                return false;
            }
            _captureKeys[kind] = next;
            config.Metadata[CaptureKey] = FormattableString.Invariant($"{(int)next.Modifiers}/{next.VirtualKey}");
        }
        else config.Metadata.Remove(CaptureKey);
        _settingsService.SaveDebounced();
        return true;
    }

    private void RemoveCaptureKey(WidgetKind kind)
    {
        if (_captureKeys.Remove(kind) && _windowHandle != IntPtr.Zero)
            Win32Helper.UnregisterHotKey(_windowHandle,RegistrationId(kind));
    }

    private void ReleaseCaptureKeys()
    {
        RemoveCaptureKey(WidgetKind.Todo);
        RemoveCaptureKey(WidgetKind.QuickCapture);
    }

    internal void RestoreCaptureKeys()
    {
        if (!_initialAttachCompleted || !_isSubclassInstalled || _suspendedForRecording || _windowHandle == IntPtr.Zero) return;
        foreach (var kind in new[] { WidgetKind.Todo, WidgetKind.QuickCapture })
        {
            var desired = FeatureWidgetSettings.IsEnabled(_settingsService.Settings,kind) &&
                CaptureConfig(kind) is { } config ? ReadCaptureKey(config) : null;
            if (_captureKeys.TryGetValue(kind,out var old) && old == desired) continue;
            RemoveCaptureKey(kind);
            if (desired is { } chord && Register(_windowHandle,RegistrationId(kind),chord,out _))
                _captureKeys[kind] = chord;
        }
    }

    private bool DispatchCaptureKey(UIntPtr id)
    {
        WidgetKind kind;
        if (id == (UIntPtr)RegistrationId(WidgetKind.Todo)) kind = WidgetKind.Todo;
        else if (id == (UIntPtr)RegistrationId(WidgetKind.QuickCapture)) kind = WidgetKind.QuickCapture;
        else return false;
        if (!_suspendedForRecording && _captureKeys.ContainsKey(kind))
            _dispatcherQueue?.TryEnqueue(async () =>
            {
                try
                {
                    if (_captureKeys.ContainsKey(kind) && FeatureWidgetSettings.IsEnabled(_settingsService.Settings,kind)
                        && CaptureRequested is { } invoke) await invoke(kind);
                }
                catch (Exception e) { App.Log($"[CaptureShortcut] {kind} failed hr=0x{e.HResult:X8}"); }
            });
        return true;
    }
}
