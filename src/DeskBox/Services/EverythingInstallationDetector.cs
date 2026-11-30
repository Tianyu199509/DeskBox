using System.Diagnostics;
using System.Runtime.InteropServices;
using DeskBox.Models;
using DeskBox.Platform;
using Microsoft.Win32;

namespace DeskBox.Services;

internal sealed record EverythingInstallationSnapshot(
    string? ExecutablePath,
    string? Version,
    bool IsRunning,
    bool HasElevatedProcess,
    bool HasUnelevatedProcess,
    bool IsCurrentProcessElevated,
    bool ConfiguredToRunAsAdministrator,
    bool ServiceInstalled,
    bool UsesManualPath,
    string DetectedProvider = SearchSettingsSlice.FileIndexProviderEverything);

/// <summary>
/// Finds installed, portable, and already-running Everything or Lertaro copies without IPC.
/// </summary>
internal static class EverythingInstallationDetector
{
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint TokenQuery = 0x0008;
    private const int TokenElevationInformationClass = 20;
    private const string LertaroEmulatedIpcVersion = "1.4.1.1300";
    private const string LertaroInnoSetupUninstallKey =
        @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{D37D0B75-B5E3-40D9-92EE-429C7D4D7F2A}_is1";

    internal static EverythingInstallationSnapshot Detect(
        string? configuredPath,
        string providerMode = SearchSettingsSlice.FileIndexProviderAuto,
        string? liveIpcOwnerPath = null)
    {
        string normalizedMode = SearchSettingsSlice.NormalizeFileIndexProvider(providerMode);
        bool currentElevated = TryGetProcessElevation(Environment.ProcessId, out bool elevatedCurrent) &&
                               elevatedCurrent;

        if (string.Equals(normalizedMode, SearchSettingsSlice.FileIndexProviderEverything, StringComparison.Ordinal))
        {
            return DetectEverything(configuredPath, liveIpcOwnerPath, currentElevated);
        }

        if (string.Equals(normalizedMode, SearchSettingsSlice.FileIndexProviderLertaro, StringComparison.Ordinal))
        {
            return DetectLertaro(configuredPath, liveIpcOwnerPath, currentElevated);
        }

        EverythingInstallationSnapshot everything = DetectEverything(configuredPath, liveIpcOwnerPath, currentElevated);
        EverythingInstallationSnapshot lertaro = DetectLertaro(configuredPath, liveIpcOwnerPath, currentElevated);
        return SelectAutoSnapshot(everything, lertaro, liveIpcOwnerPath);
    }

    internal static EverythingInstallationSnapshot SelectAutoSnapshot(
        EverythingInstallationSnapshot everything,
        EverythingInstallationSnapshot lertaro,
        string? liveIpcOwnerPath = null)
    {
        if (everything.UsesManualPath)
        {
            return everything;
        }

        if (lertaro.UsesManualPath)
        {
            return lertaro;
        }

        string? liveOwnerProvider = TryClassifyExecutableProvider(liveIpcOwnerPath);
        if (string.Equals(liveOwnerProvider, SearchSettingsSlice.FileIndexProviderLertaro, StringComparison.Ordinal))
        {
            return lertaro;
        }

        if (string.Equals(liveOwnerProvider, SearchSettingsSlice.FileIndexProviderEverything, StringComparison.Ordinal))
        {
            return everything;
        }

        if (everything.IsRunning)
        {
            return everything;
        }

        if (lertaro.IsRunning)
        {
            return lertaro;
        }

        if (!string.IsNullOrWhiteSpace(everything.ExecutablePath))
        {
            return everything;
        }

        if (!string.IsNullOrWhiteSpace(lertaro.ExecutablePath))
        {
            return lertaro;
        }

        return everything;
    }

    internal static string? TryClassifyExecutableProvider(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        string fileName;
        try
        {
            fileName = Path.GetFileName(path.Trim().Trim('"'));
        }
        catch
        {
            return null;
        }

        if (fileName.Equals("Everything.exe", StringComparison.OrdinalIgnoreCase) ||
            fileName.Equals("Everything64.exe", StringComparison.OrdinalIgnoreCase))
        {
            return SearchSettingsSlice.FileIndexProviderEverything;
        }

        if (fileName.Equals("Lertaro.App.exe", StringComparison.OrdinalIgnoreCase) ||
            fileName.Equals("Lertaro.exe", StringComparison.OrdinalIgnoreCase))
        {
            return SearchSettingsSlice.FileIndexProviderLertaro;
        }

        return null;
    }

    internal static string ClassifyIpcServerProvider(string? ownerExecutablePath, string? reportedVersion)
    {
        if (TryClassifyExecutableProvider(ownerExecutablePath) is { } directProvider)
        {
            return directProvider;
        }

        if (!string.IsNullOrWhiteSpace(ownerExecutablePath))
        {
            try
            {
                string fileName = Path.GetFileName(ownerExecutablePath.Trim().Trim('"'));
                if (fileName.StartsWith("Lertaro", StringComparison.OrdinalIgnoreCase))
                {
                    return SearchSettingsSlice.FileIndexProviderLertaro;
                }
            }
            catch
            {
            }
        }

        if (string.Equals(reportedVersion, LertaroEmulatedIpcVersion, StringComparison.Ordinal))
        {
            return SearchSettingsSlice.FileIndexProviderLertaro;
        }

        return SearchSettingsSlice.FileIndexProviderEverything;
    }

    internal static bool IsValidExecutablePath(
        string? path,
        string providerMode = SearchSettingsSlice.FileIndexProviderAuto)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return false;
        }

        if (TryClassifyExecutableProvider(path) is not { } executableProvider)
        {
            return false;
        }

        string normalizedMode = SearchSettingsSlice.NormalizeFileIndexProvider(providerMode);
        return string.Equals(normalizedMode, SearchSettingsSlice.FileIndexProviderAuto, StringComparison.Ordinal) ||
               string.Equals(normalizedMode, executableProvider, StringComparison.Ordinal);
    }

    private static EverythingInstallationSnapshot DetectEverything(
        string? configuredPath,
        string? liveIpcOwnerPath,
        bool currentElevated)
    {
        var candidates = new List<(string Path, bool Manual)>();
        if (string.Equals(
                TryClassifyExecutableProvider(configuredPath),
                SearchSettingsSlice.FileIndexProviderEverything,
                StringComparison.Ordinal))
        {
            AddCandidate(candidates, configuredPath, manual: true);
        }

        if (string.Equals(
                TryClassifyExecutableProvider(liveIpcOwnerPath),
                SearchSettingsSlice.FileIndexProviderEverything,
                StringComparison.Ordinal))
        {
            AddCandidate(candidates, liveIpcOwnerPath, manual: false);
        }

        bool configuredRunAsAdministrator = false;
        bool serviceInstalled = false;
        foreach (RegistryHive hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
        {
            foreach (RegistryView view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            {
                ReadEverythingRegistryCandidates(
                    hive,
                    view,
                    candidates,
                    ref configuredRunAsAdministrator,
                    ref serviceInstalled);
            }
        }

        AddCandidate(
            candidates,
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                "Everything",
                "Everything.exe"),
            manual: false);
        AddCandidate(
            candidates,
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                "Everything 1.5a",
                "Everything64.exe"),
            manual: false);
        AddCandidate(
            candidates,
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                "Everything 1.5a",
                "Everything.exe"),
            manual: false);
        AddCandidate(
            candidates,
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                "Everything",
                "Everything.exe"),
            manual: false);
        AddCandidate(
            candidates,
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                "Everything 1.5a",
                "Everything.exe"),
            manual: false);
        AddCandidate(
            candidates,
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Everything",
                "Everything.exe"),
            manual: false);

        (bool isRunning, bool hasElevatedProcess, bool hasUnelevatedProcess) =
            ScanRunningProcesses(["Everything", "Everything64"], candidates);

        return BuildProviderSnapshot(
            candidates,
            SearchSettingsSlice.FileIndexProviderEverything,
            isRunning,
            hasElevatedProcess,
            hasUnelevatedProcess,
            currentElevated,
            configuredRunAsAdministrator,
            serviceInstalled);
    }

    private static EverythingInstallationSnapshot DetectLertaro(
        string? configuredPath,
        string? liveIpcOwnerPath,
        bool currentElevated)
    {
        var candidates = new List<(string Path, bool Manual)>();
        if (string.Equals(
                TryClassifyExecutableProvider(configuredPath),
                SearchSettingsSlice.FileIndexProviderLertaro,
                StringComparison.Ordinal))
        {
            AddCandidate(candidates, configuredPath, manual: true);
        }

        if (string.Equals(
                TryClassifyExecutableProvider(liveIpcOwnerPath),
                SearchSettingsSlice.FileIndexProviderLertaro,
                StringComparison.Ordinal))
        {
            AddCandidate(candidates, liveIpcOwnerPath, manual: false);
        }

        foreach (RegistryHive hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
        {
            foreach (RegistryView view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            {
                ReadLertaroRegistryCandidates(hive, view, candidates);
            }
        }

        AddCandidate(
            candidates,
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                "Lertaro",
                "Lertaro.App.exe"),
            manual: false);
        AddCandidate(
            candidates,
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Programs",
                "Lertaro",
                "Lertaro.App.exe"),
            manual: false);
        AddCandidate(
            candidates,
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Lertaro",
                "Lertaro.App.exe"),
            manual: false);

        (bool isRunning, bool hasElevatedProcess, bool hasUnelevatedProcess) =
            ScanRunningProcesses(["Lertaro.App", "Lertaro"], candidates);

        return BuildProviderSnapshot(
            candidates,
            SearchSettingsSlice.FileIndexProviderLertaro,
            isRunning,
            hasElevatedProcess,
            hasUnelevatedProcess,
            currentElevated,
            configuredToRunAsAdministrator: false,
            serviceInstalled: false);
    }

    private static (bool IsRunning, bool HasElevated, bool HasUnelevated) ScanRunningProcesses(
        ReadOnlySpan<string> processNames,
        List<(string Path, bool Manual)> candidates)
    {
        bool hasElevatedProcess = false;
        bool hasUnelevatedProcess = false;
        bool isRunning = false;

        foreach (string processName in processNames)
        {
            foreach (Process process in Process.GetProcessesByName(processName))
            {
                using (process)
                {
                    try
                    {
                        if (process.SessionId == 0)
                        {
                            // Everything's Windows service (-svc) runs in Session 0
                            // without an interactive IPC window; do not treat a
                            // service-only host as a running desktop client (FB#1369).
                            continue;
                        }

                        if (process.HasExited)
                        {
                            continue;
                        }

                        isRunning = true;
                        string? processPath = TryGetProcessPath(process);
                        AddCandidate(candidates, processPath, manual: false);
                        if (TryGetProcessElevation(process.Id, out bool elevated))
                        {
                            hasElevatedProcess |= elevated;
                            hasUnelevatedProcess |= !elevated;
                        }
                    }
                    catch
                    {
                        // A protected/elevated provider process still counts as running.
                        isRunning = true;
                    }
                }
            }
        }

        return (isRunning, hasElevatedProcess, hasUnelevatedProcess);
    }

    private static EverythingInstallationSnapshot BuildProviderSnapshot(
        List<(string Path, bool Manual)> candidates,
        string providerId,
        bool isRunning,
        bool hasElevatedProcess,
        bool hasUnelevatedProcess,
        bool currentElevated,
        bool configuredToRunAsAdministrator,
        bool serviceInstalled)
    {
        (string Path, bool Manual)? selected = null;
        foreach ((string path, bool manual) in candidates)
        {
            if (File.Exists(path) &&
                string.Equals(TryClassifyExecutableProvider(path), providerId, StringComparison.Ordinal))
            {
                selected = (path, manual);
                break;
            }
        }

        string? executablePath = selected?.Path;
        string? version = null;
        if (!string.IsNullOrWhiteSpace(executablePath))
        {
            try
            {
                version = FileVersionInfo.GetVersionInfo(executablePath).FileVersion;
            }
            catch
            {
                // Version is helpful but not required for a valid executable path.
            }
        }

        return new EverythingInstallationSnapshot(
            executablePath,
            version,
            isRunning,
            hasElevatedProcess,
            hasUnelevatedProcess,
            currentElevated,
            configuredToRunAsAdministrator,
            serviceInstalled,
            selected?.Manual == true,
            providerId);
    }

    private static void ReadEverythingRegistryCandidates(
        RegistryHive hive,
        RegistryView view,
        List<(string Path, bool Manual)> candidates,
        ref bool configuredRunAsAdministrator,
        ref bool serviceInstalled)
    {
        try
        {
            using RegistryKey baseKey = RegistryKey.OpenBaseKey(hive, view);
            foreach (string uninstallSubKey in new[]
                     {
                         @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Everything",
                         @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Everything 1.5a"
                     })
            {
                using RegistryKey? uninstall = baseKey.OpenSubKey(uninstallSubKey);
                AddCandidate(
                    candidates,
                    ParseDisplayIcon(uninstall?.GetValue("DisplayIcon") as string),
                    manual: false);
                if (uninstall?.GetValue("InstallLocation") is string installLocation)
                {
                    AddCandidate(
                        candidates,
                        Path.Combine(installLocation, "Everything.exe"),
                        manual: false);
                    AddCandidate(
                        candidates,
                        Path.Combine(installLocation, "Everything64.exe"),
                        manual: false);
                }
            }

            foreach (string productSubKey in new[]
                     {
                         @"SOFTWARE\voidtools\Everything",
                         @"SOFTWARE\voidtools\Everything 1.5a"
                     })
            {
                using RegistryKey? product = baseKey.OpenSubKey(productSubKey);
                if (product?.GetValue("InstallLocation") is string productLocation)
                {
                    AddCandidate(
                        candidates,
                        Path.Combine(productLocation, "Everything.exe"),
                        manual: false);
                    AddCandidate(
                        candidates,
                        Path.Combine(productLocation, "Everything64.exe"),
                        manual: false);
                }

                configuredRunAsAdministrator |= ReadRegistryBoolean(product, "InstallRunAsAdmin");
                serviceInstalled |= ReadRegistryBoolean(product, "InstallService");
            }
        }
        catch
        {
            // Missing or inaccessible registry views are normal for portable copies.
        }
    }

    private static void ReadLertaroRegistryCandidates(
        RegistryHive hive,
        RegistryView view,
        List<(string Path, bool Manual)> candidates)
    {
        try
        {
            using RegistryKey baseKey = RegistryKey.OpenBaseKey(hive, view);
            foreach (string subKeyPath in new[]
                     {
                         LertaroInnoSetupUninstallKey,
                         @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Lertaro"
                     })
            {
                using RegistryKey? uninstall = baseKey.OpenSubKey(subKeyPath);
                if (uninstall is null)
                {
                    continue;
                }

                AddCandidate(
                    candidates,
                    ParseDisplayIcon(uninstall.GetValue("DisplayIcon") as string),
                    manual: false);
                if (uninstall.GetValue("InstallLocation") is string installLocation &&
                    !string.IsNullOrWhiteSpace(installLocation))
                {
                    AddCandidate(
                        candidates,
                        Path.Combine(installLocation, "Lertaro.App.exe"),
                        manual: false);
                    AddCandidate(
                        candidates,
                        Path.Combine(installLocation, "Lertaro.exe"),
                        manual: false);
                }
            }
        }
        catch
        {
            // Missing or inaccessible registry views are normal for portable copies.
        }
    }

    private static bool ReadRegistryBoolean(RegistryKey? key, string name)
    {
        object? value = key?.GetValue(name);
        return value switch
        {
            int number => number != 0,
            long number => number != 0,
            string text => text.Trim() is "1" or "true" or "True" or "TRUE",
            _ => false
        };
    }

    private static string? ParseDisplayIcon(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        string trimmed = value.Trim();
        int comma = trimmed.LastIndexOf(',');
        if (comma > 0 && int.TryParse(trimmed[(comma + 1)..], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out _))
        {
            trimmed = trimmed[..comma];
        }

        return trimmed.Trim().Trim('"');
    }

    private static void AddCandidate(
        List<(string Path, bool Manual)> candidates,
        string? path,
        bool manual)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        string normalized;
        try
        {
            normalized = Path.GetFullPath(
                Environment.ExpandEnvironmentVariables(path.Trim().Trim('"')));
        }
        catch
        {
            return;
        }

        if (candidates.Any(candidate =>
                string.Equals(candidate.Path, normalized, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        candidates.Add((normalized, manual));
    }

    private static string? TryGetProcessPath(Process process)
    {
        string? fromImageQuery = EverythingNativeMethods.TryQueryProcessImagePath(unchecked((uint)process.Id));
        if (!string.IsNullOrWhiteSpace(fromImageQuery))
        {
            return fromImageQuery;
        }

        try
        {
            return process.MainModule?.FileName;
        }
        catch
        {
            return null;
        }
    }

    private static bool TryGetProcessElevation(int processId, out bool elevated)
    {
        elevated = false;
        nint processHandle = Kernel32NativeMethods.OpenProcess(
            ProcessQueryLimitedInformation,
            false,
            processId);
        if (processHandle == 0)
        {
            return false;
        }

        try
        {
            if (!AdvApi32NativeMethods.OpenProcessToken(
                    processHandle,
                    TokenQuery,
                    out nint tokenHandle))
            {
                return false;
            }

            try
            {
                if (!AdvApi32NativeMethods.GetTokenInformation(
                        tokenHandle,
                        TokenElevationInformationClass,
                        out AdvApi32NativeMethods.TokenElevation elevation,
                        Marshal.SizeOf<AdvApi32NativeMethods.TokenElevation>(),
                        out _))
                {
                    return false;
                }

                elevated = elevation.TokenIsElevated != 0;
                return true;
            }
            finally
            {
                _ = Kernel32NativeMethods.CloseHandle(tokenHandle);
            }
        }
        finally
        {
            _ = Kernel32NativeMethods.CloseHandle(processHandle);
        }
    }
}
