using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using DeskBox.Platform;
using Windows.ApplicationModel;
using Windows.Storage.Streams;

namespace DeskBox.Helpers;

/// <summary>
/// One recommended "Open with" application, backed by a live Shell
/// association handler. The handler must stay alive until the menu entry is
/// invoked or disposed, matching the Shell lifetime rule for menu hosts.
/// The native pointer is held raw and called through vtable slots — see
/// <see cref="ComVtable"/> for why this is not a ComImport RCW.
/// </summary>
public sealed class OpenWithHandlerEntry : IDisposable
{
    private IntPtr _handler;

    internal OpenWithHandlerEntry(
        IntPtr handler,
        string assocName,
        string displayName,
        string? iconSourcePath,
        int iconSourceIndex)
    {
        _handler = handler;
        AssocName = assocName;
        UiName = displayName;
        IconSourcePath = iconSourcePath;
        IconSourceIndex = iconSourceIndex;
    }

    public string AssocName { get; }

    public string UiName { get; }

    /// <summary>Icon location from IAssocHandler::GetIconLocation; null
    /// when the handler has no icon path (the entry stays text-only).</summary>
    public string? IconSourcePath { get; }

    public int IconSourceIndex { get; }

    /// <summary>
    /// Opens <paramref name="filePath"/> with this application through the
    /// Shell (works for desktop and store applications). Must run on the same STA
    /// that enumerated the handler, in response to a user gesture.
    /// </summary>
    public bool TryInvoke(string filePath)
    {
        if (_handler == IntPtr.Zero || string.IsNullOrWhiteSpace(filePath))
        {
            return false;
        }

        if (IsolatedShellLaunch.InvokeHandler(filePath, AssocName) is bool invoked) return invoked;

        if (!ShellOpenWithInterop.TryCreateDataObjectForPath(
                filePath,
                out IntPtr dataObject))
        {
            return false;
        }

        try
        {
            _ = Win32Helper.AllowSetForegroundWindow(uint.MaxValue);
            int hr = ShellOpenWithInterop.HandlerInvoke(_handler, dataObject);
            if (hr < 0)
            {
                App.Log(
                    $"[OpenWith] invoke failed hr=0x{hr:X8} " +
                    $"handler='{UiName}' file='{filePath}'");
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            App.Log(
                $"[OpenWith] invoke failed handler='{UiName}' " +
                $"file='{filePath}': {ex.Message}");
            return false;
        }
        finally
        {
            ShellOpenWithInterop.ReleaseDataObject(ref dataObject);
        }
    }

    public void Dispose()
    {
        if (_handler != IntPtr.Zero)
        {
            Marshal.Release(_handler);
            _handler = IntPtr.Zero;
        }
    }
}

/// <summary>
/// Enumerates the recommended "Open with" applications for a file and shows
/// the system "choose another app" dialog. Uses only documented Shell
/// association APIs (SHAssocEnumHandlers); the full classic Shell menu with
/// third-party handlers still belongs to <see cref="ShellContextMenuProxy"/>.
/// </summary>
public readonly record struct CachedOpenWithAppDescriptor(
    string AssocName,
    string UiName,
    string? IconSourcePath,
    int IconSourceIndex);

public static class ShellOpenWithHelper
{
    private const int MaxEntries = 12;
    private const int MaxCachedExtensions = 64;
    private const long ExtensionCacheTtlMs = 60_000;

    private readonly record struct CachedExtensionEntry(
        long ExpiresAtTick64,
        IReadOnlyList<CachedOpenWithAppDescriptor> Descriptors);

    private static readonly Lock s_descriptorCacheLock = new();
    private static readonly Dictionary<string, CachedExtensionEntry> s_descriptorCache =
        new(StringComparer.OrdinalIgnoreCase);
    private static string s_cachedCultureName = string.Empty;

    public static void InvalidateCache()
    {
        lock (s_descriptorCacheLock)
        {
            s_descriptorCache.Clear();
            s_cachedCultureName = string.Empty;
        }
    }

    public static IReadOnlyList<CachedOpenWithAppDescriptor> GetRecommendedAppDescriptors(
        string filePath)
    {
        string? extension = Path.GetExtension(filePath);
        if (string.IsNullOrEmpty(extension))
        {
            return [];
        }

        string activeCulture = CultureInfo.CurrentUICulture.Name;
        long now = Environment.TickCount64;
        lock (s_descriptorCacheLock)
        {
            if (!string.Equals(s_cachedCultureName, activeCulture, StringComparison.Ordinal))
            {
                s_descriptorCache.Clear();
                s_cachedCultureName = activeCulture;
            }
            else if (s_descriptorCache.TryGetValue(extension, out CachedExtensionEntry cached) &&
                     now < cached.ExpiresAtTick64)
            {
                return cached.Descriptors;
            }
        }

        IReadOnlyList<OpenWithHandlerEntry> liveEntries = GetRecommendedApps(filePath);
        CachedOpenWithAppDescriptor[] descriptors;
        try
        {
            if (liveEntries.Count == 0)
            {
                descriptors = [];
            }
            else
            {
                descriptors = new CachedOpenWithAppDescriptor[liveEntries.Count];
                for (int i = 0; i < liveEntries.Count; i++)
                {
                    OpenWithHandlerEntry entry = liveEntries[i];
                    descriptors[i] = new CachedOpenWithAppDescriptor(
                        entry.AssocName,
                        entry.UiName,
                        entry.IconSourcePath,
                        entry.IconSourceIndex);
                }
            }
        }
        finally
        {
            foreach (OpenWithHandlerEntry entry in liveEntries)
            {
                entry.Dispose();
            }
        }

        lock (s_descriptorCacheLock)
        {
            if (!string.Equals(s_cachedCultureName, activeCulture, StringComparison.Ordinal))
            {
                s_descriptorCache.Clear();
                s_cachedCultureName = activeCulture;
            }
            else if (s_descriptorCache.Count >= MaxCachedExtensions)
            {
                s_descriptorCache.Clear();
            }

            s_descriptorCache[extension] = new CachedExtensionEntry(
                now + ExtensionCacheTtlMs,
                descriptors);
        }

        return descriptors;
    }

    public static bool TryInvokeRecommendedApp(string filePath, string uiName) =>
        TryInvokeRecommendedApp(filePath, string.Empty, uiName);

    public static bool TryInvokeRecommendedApp(string filePath, string assocName, string uiName)
    {
        if (string.IsNullOrWhiteSpace(filePath) ||
            (string.IsNullOrWhiteSpace(assocName) && string.IsNullOrWhiteSpace(uiName)))
        {
            return false;
        }

        IReadOnlyList<OpenWithHandlerEntry> liveEntries = GetRecommendedApps(filePath);
        try
        {
            if (!string.IsNullOrWhiteSpace(assocName))
            {
                foreach (OpenWithHandlerEntry entry in liveEntries)
                {
                    if (string.Equals(entry.AssocName, assocName, StringComparison.OrdinalIgnoreCase))
                    {
                        return entry.TryInvoke(filePath);
                    }
                }
            }

            foreach (OpenWithHandlerEntry entry in liveEntries)
            {
                if (string.Equals(entry.UiName, uiName, StringComparison.CurrentCulture))
                {
                    return entry.TryInvoke(filePath);
                }
            }

            return false;
        }
        finally
        {
            foreach (OpenWithHandlerEntry entry in liveEntries)
            {
                entry.Dispose();
            }
        }
    }

    public static async Task<byte[]?> ResolveDescriptorIconPngBytesAsync(
        CachedOpenWithAppDescriptor descriptor,
        int targetPixelSize)
    {
        targetPixelSize = Math.Clamp(targetPixelSize, 16, 64);
        string? resolvedPath = ShellOpenWithInterop.TryResolveIndirectResourceString(descriptor.IconSourcePath);
        if (!string.IsNullOrWhiteSpace(resolvedPath))
        {
            try
            {
                if ((resolvedPath.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ||
                     resolvedPath.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) ||
                     resolvedPath.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase) ||
                     resolvedPath.EndsWith(".bmp", StringComparison.OrdinalIgnoreCase)) &&
                    File.Exists(resolvedPath))
                {
                    long len = new FileInfo(resolvedPath).Length;
                    if (len > 0 && len <= 2 * 1024 * 1024)
                    {
                        return await File.ReadAllBytesAsync(resolvedPath).ConfigureAwait(false);
                    }
                }
            }
            catch
            {
            }

            try
            {
                var extracted = IconHelper.GetIndexedIconPngBytes(
                    resolvedPath, descriptor.IconSourceIndex, targetPixelSize);
                if (extracted is { Length: > 0 }) return extracted;
            }
            catch { /* The registered icon may point to an obsolete app version. */ }
        }

        if (!string.IsNullOrWhiteSpace(descriptor.AssocName) &&
            descriptor.AssocName.Contains('!', StringComparison.Ordinal))
        {
            try
            {
                AppInfo? appInfo = AppInfo.GetFromAppUserModelId(descriptor.AssocName);
                AppDisplayInfo? displayInfo = appInfo?.DisplayInfo;
                if (displayInfo is not null)
                {
                    RandomAccessStreamReference logoRef = displayInfo.GetLogo(
                        new Windows.Foundation.Size(targetPixelSize, targetPixelSize));
                    using IRandomAccessStreamWithContentType stream = await logoRef.OpenReadAsync();
                    if (stream.Size > 0 && stream.Size <= 2 * 1024 * 1024)
                    {
                        byte[] buffer = new byte[(int)stream.Size];
                        var result = await stream.ReadAsync(buffer.AsBuffer(), (uint)buffer.Length, InputStreamOptions.None);
                        if (result.Length > 0) return result.ToArray();
                    }
                }
            }
            catch
            {
            }
        }

        // For Win32 handlers GetName can return the full executable path
        // even when GetIconLocation fails. Never resolve a bare name via PATH.
        string? executable = descriptor.AssocName?.Trim().Trim('"');
        if (!string.IsNullOrEmpty(executable) && Path.IsPathFullyQualified(executable) &&
            executable.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
            !executable.StartsWith(@"\\", StringComparison.Ordinal) &&
            (descriptor.IconSourceIndex != 0 || !string.Equals(executable, resolvedPath, StringComparison.OrdinalIgnoreCase)))
        {
            try { return IconHelper.GetIndexedIconPngBytes(executable, 0, targetPixelSize); }
            catch { /* Keep the app placeholder. */ }
        }

        return null;
    }

    public static IReadOnlyList<OpenWithHandlerEntry> GetRecommendedApps(
        string filePath)
    {
        string? extension = Path.GetExtension(filePath);
        if (string.IsNullOrEmpty(extension))
        {
            return [];
        }

        if (!ShellOpenWithInterop.TryEnumHandlers(extension, out IntPtr enumHandlers))
        {
            return [];
        }

        var entries = new List<OpenWithHandlerEntry>();
        try
        {
            var seen = new HashSet<string>(StringComparer.CurrentCulture);
            var buffer = new IntPtr[1];
            while (entries.Count < MaxEntries)
            {
                int nextHr = ShellOpenWithInterop.HandlersNext(
                    enumHandlers,
                    buffer,
                    out uint fetched);
                if (nextHr < 0 || fetched == 0 || buffer[0] == IntPtr.Zero)
                {
                    break;
                }

                IntPtr handlerPtr = buffer[0];
                OpenWithHandlerEntry? entry =
                    TryCreateEntry(handlerPtr, seen);
                if (entry is null)
                {
                    // Nameless or duplicate handlers drop their reference
                    // here; kept entries own theirs until Dispose.
                    Marshal.Release(handlerPtr);
                }
                else
                {
                    entries.Add(entry);
                }
            }

            return entries;
        }
        catch (Exception ex)
        {
            foreach (OpenWithHandlerEntry leaked in entries)
            {
                leaked.Dispose();
            }
            entries.Clear();
            App.Log(
                $"[OpenWith] enumeration failed ext='{extension}': " +
                ex.Message);
            return [];
        }
        finally
        {
            Marshal.Release(enumHandlers);
        }
    }

    private static OpenWithHandlerEntry? TryCreateEntry(
        IntPtr handlerPtr,
        HashSet<string> seen)
    {
        if (ShellOpenWithInterop.HandlerGetUIName(
                handlerPtr,
                out IntPtr namePtr) < 0)
        {
            return null;
        }

        string? displayName = PtrToStringOrNull(namePtr);
        if (displayName is null)
        {
            return null;
        }

        string assocName = string.Empty;
        if (ShellOpenWithInterop.HandlerGetName(
                handlerPtr,
                out IntPtr assocPtr) >= 0)
        {
            assocName = PtrToStringOrNull(assocPtr) ?? string.Empty;
        }

        string? iconPath = null;
        int iconIndex = 0;
        if (ShellOpenWithInterop.HandlerGetIconLocation(
                handlerPtr,
                out IntPtr iconPtr,
                out iconIndex) >= 0)
        {
            // An executable path or app user model ID can also provide the icon.
            iconPath = PtrToStringOrNull(iconPtr);
        }

        string dedupKey = string.IsNullOrEmpty(assocName)
            ? displayName
            : $"{assocName}\u001F{displayName}";
        if (!seen.Add(dedupKey))
        {
            return null;
        }

        return new OpenWithHandlerEntry(
            handlerPtr,
            assocName,
            displayName,
            iconPath,
            iconIndex);
    }

    /// <summary>
    /// Whether the type can meaningfully be opened with another app:
    /// executables (the Open With dialog refuses them outright) and
    /// shortcuts (.lnk/.url — Explorer opens the target instead) are
    /// hidden, matching Explorer. Extension-less files DO offer Open With
    /// natively (picking a handler is the point), so only these families
    /// are filtered.
    /// </summary>
    public static bool SupportsOpenWith(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return false;
        }

        string extension = Path.GetExtension(filePath);
        return !ElevatedFileLauncher.ExecutableExtensions.Contains(extension) &&
            !ShortcutHelper.IsShortcutPath(filePath);
    }

    /// <summary>
    /// Shows the system Open With dialog for the file via the documented
    /// <c>openas</c> verb.
    /// </summary>
    public static bool ShowChooseAppDialog(
        IntPtr ownerWindow,
        string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return false;
        }

        try
        {
            return IsolatedShellLaunch.ChooseApp(ownerWindow, filePath) ??
                ShellOpenWithInterop.TryShowOpenAsDialog(ownerWindow, filePath);
        }
        catch (Exception ex)
        {
            App.Log(
                $"[OpenWith] choose-app dialog failed file='{filePath}': " +
                ex.Message);
            return false;
        }
    }

    private static string? PtrToStringOrNull(IntPtr pointer)
    {
        if (pointer == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            string? value = Marshal.PtrToStringUni(pointer);
            return string.IsNullOrWhiteSpace(value) ? null : value;
        }
        finally
        {
            ShellOpenWithInterop.CoTaskMemFree(pointer);
        }
    }
}
