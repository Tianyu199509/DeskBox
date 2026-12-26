using System.Collections.Frozen;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Microsoft.Win32;
using DeskBox.UpdaterPlatform;

[assembly: InternalsVisibleTo("DeskBox.Tests")]

namespace DeskBox.Updater;

internal enum DirectInstallScope
{
    CurrentUser,
    AllUsers
}

internal static class Program
{
    private const int InstallRegistrationMismatchExitCode = 20;
    internal const int PolicyBlockedExitCode = 21;
    internal const int VersionMismatchExitCode = 22;
    internal const int AccessDeniedExitCode = 23;
    internal const int FilesInUseExitCode = 24;
    internal const int UnsafePathExitCode = 25;
    internal const int HashInvalidExitCode = 26;
    internal const int PublisherInvalidExitCode = 27;
    internal const int OfferInvalidExitCode = 28;
    private const int InstallerTimedOutExitCode = 1460;
    private const string UpdateInstallResultArgument = "--update-install-result";
    internal const string BlockedByPolicyOutcome = "blocked-by-policy";
    private const string AwaitParentExitArgument = "--await-parent-exit";

    // Canonical names from the [Languages] sections of installer/DeskBox.iss
    // and DeskBox.arm64.iss (both list English first). The app maps its
    // effective UI culture to one of these; anything else is dropped here so
    // a stale or malformed --installer-lang value can never reach the
    // installer command line.
    internal static readonly FrozenSet<string> KnownInstallerLanguages = new[]
    {
        "english",
        "chinesesimplified",
        "chinesetraditional",
        "japanese",
        "german",
        "brazilianportuguese",
        "hindi",
        "spanish",
        "french",
        "arabic",
        "bengali",
        "russian",
        "korean",
        "turkish",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);
    private const string InstallStateRegistryPath = @"Software\DeskBox\DirectInstall";
    private const string UninstallRegistryPath =
        @"Software\Microsoft\Windows\CurrentVersion\Uninstall\{5E052824-3456-427E-9759-3BCAE078A1D3}_is1";
    private const string WowUninstallRegistryPath =
        @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\{5E052824-3456-427E-9759-3BCAE078A1D3}_is1";
    private static readonly string LogPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DeskBox",
        "DeskBox.Updater.log");

    private static int Main(string[] args)
    {
        if (DeskBox.UpdaterPlatform.CrashRecovery.TryWatch(args, out int watchResult))
            return watchResult;

        UpdateOptions? options = null;
        bool restartOnFailure = false;
        try
        {
            options = UpdateOptions.Parse(args);
            if (options.RestartOnly)
            {
                if (string.IsNullOrWhiteSpace(options.AppPath) || !File.Exists(options.AppPath))
                {
                    Log("App executable not found for restart.");
                    return 2;
                }

                WaitForParentExit(options.ParentProcessId);
                return RestartApp(options.AppPath, parentProcessId: options.ParentProcessId) ? 0 : 3;
            }

            // A successful .ready acknowledges the whole preflight. The old
            // app is still usable on any failure before this point.
            using var ticket = new InstallerTicket();
            if (options.Handoff != null)
            {
                int rejected = ticket.Prepare(options);
                if (rejected != 0) return rejected;
            }
            if (options.Handoff is { } handoff && !ConfirmHandoff(handoff))
            {
                Log("Update handoff abandoned before shutdown.");
                return 2;
            }

            restartOnFailure = true;
            // Restarting while the old instance holds the mutex makes the new process a
            // bare secondary that drops this result argument and exits,
            // leaving the desktop without an app until the next manual start.
            WaitForParentExit(options.ParentProcessId);
            if (IsProcessStillRunning(options.ParentProcessId))
            {
                Log("DeskBox has not exited. Leaving its files untouched.");
                RestartAfterIncompleteUpdate(options, "files-in-use");
                return FilesInUseExitCode;
            }

            if (options.Handoff == null)
            {
                int rejected = ticket.Prepare(options);
                if (rejected != 0)
                {
                    RestartAfterIncompleteUpdate(options, GetIncompleteUpdateOutcome(rejected));
                    return rejected;
                }
            }

            int exitCode = RunInstaller(
                options, ticket,
                out bool elevationRequired,
                out bool installerLogWritten,
                out bool validateAdminCodeSignatures,
                out bool installerHasValidSignature);
            if (exitCode == 0 && !string.IsNullOrWhiteSpace(options.AppPath) && File.Exists(options.AppPath))
            {
                _ = RestartApp(options.AppPath, parentProcessId: options.ParentProcessId);
            }
            else if (exitCode != 0)
            {
                RestartAfterIncompleteUpdate(
                    options,
                    GetIncompleteUpdateOutcome(
                        exitCode,
                        elevationRequired,
                        installerLogWritten,
                        validateAdminCodeSignatures,
                        installerHasValidSignature));
            }

            return exitCode;
        }
        catch (Exception ex)
        {
            Log($"Fatal: {ex}");
            if (restartOnFailure && options is not null)
            {
                RestartAfterIncompleteUpdate(options, "failed");
            }

            return 1;
        }
    }

    internal static bool ConfirmHandoff(string id)
    {
        if (!Guid.TryParseExact(id, "N", out var nonce)) return false;
        string prefix = @"Local\DeskBox.Install." + nonce.ToString("N");
        try
        {
            using var ready = EventWaitHandle.OpenExisting(prefix + ".ready");
            using var proceed = EventWaitHandle.OpenExisting(prefix + ".proceed");
            return ready.Set() && proceed.WaitOne(TimeSpan.FromSeconds(15));
        }
        catch (Exception ex) when (ex is WaitHandleCannotBeOpenedException or UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }

    private static void WaitForParentExit(int parentProcessId)
    {
        if (parentProcessId <= 0)
        {
            return;
        }

        try
        {
            using var parentProcess = Process.GetProcessById(parentProcessId);
            Log($"Waiting for DeskBox process {parentProcessId} to exit.");
            parentProcess.WaitForExit(milliseconds: 90_000);
        }
        catch (ArgumentException)
        {
        }
        catch (Exception ex)
        {
            Log($"Wait parent failed: {ex.Message}");
        }
    }

    private sealed class InstallerTicket : IDisposable
    {
        internal string Installer { get; private set; } = string.Empty;
        internal string Directory { get; private set; } = string.Empty;
        internal FileStream? File;
        private UpdatePathPolicy.DirectoryLease? _lease;

        internal int Prepare(UpdateOptions options)
        {
            try
            {
                if (!TryGetInstallDirectory(options, out string target)) return InstallRegistrationMismatchExitCode;
                Directory = target;
                Installer = UpdatePathPolicy.Installer(UpdatePathPolicy.DefaultRoot, options.InstallerPath);
                _lease = new UpdatePathPolicy.DirectoryLease(Path.GetDirectoryName(Installer)!);
                _ = InstallerLog(Installer);
                if (!VerifyAndLockInstallerBeforeLaunch(Installer, options.ExpectedSha256,
                    AuthenticodeTrustVerifier.VerifyFile, out _, out File, out int rejected)) return rejected;
                UpdatePathPolicy.ConfirmFile(Installer, File!);
                if (!UpdateVersion.TryGetTarget(Installer, Directory, options.TargetVersion, out _))
                    return OfferInvalidExitCode;
                return 0;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                Log($"Update preflight refused: {ex.Message}");
                return ex is UnauthorizedAccessException ? AccessDeniedExitCode : UnsafePathExitCode;
            }
        }

        internal bool StillValid(UpdateOptions options)
        {
            try
            {
                if (!ManagedPath.Same(Installer, UpdatePathPolicy.Installer(UpdatePathPolicy.DefaultRoot, options.InstallerPath)))
                    return false;
                _ = InstallerLog(Installer);
                UpdatePathPolicy.ConfirmFile(Installer, File!);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log($"Installer identity recheck failed: {ex.Message}");
                return false;
            }
        }

        public void Dispose()
        {
            File?.Dispose();
            _lease?.Dispose();
        }
    }

    private static string InstallerLog(string installer)
    {
        string folder = Path.GetDirectoryName(installer)!;
        return UpdatePathPolicy.Child(Path.GetDirectoryName(folder)!, $"installer-{Path.GetFileName(folder)}.log");
    }

    private static int RunInstaller(
        UpdateOptions options, InstallerTicket ticket,
        out bool elevationRequired,
        out bool installerLogWritten,
        out bool validateAdminCodeSignatures,
        out bool installerHasValidSignature)
    {
        elevationRequired = false;
        installerLogWritten = false;
        validateAdminCodeSignatures = false;
        installerHasValidSignature = false;
        string installDirectory = ticket.Directory;
        if (!ticket.StillValid(options)) return UnsafePathExitCode;

        Process? process;
        Version targetVersion;
        DirectInstallScope installerScopeForCheck;
        string? installerLogPath;
        DateTime? previousLogWriteUtc;
        using (ticket)
        {
            installerHasValidSignature = true;
            // Check the signed file while its handle still prevents replacement.
            if (!UpdateVersion.TryGetTarget(ticket.Installer, installDirectory, options.TargetVersion, out targetVersion))
            {
                Log($"Rejected update: setup must match the offered version ({options.TargetVersion ?? "legacy"}) and be newer than DeskBox.exe.");
                return VersionMismatchExitCode;
            }

            DirectInstallScope installScope2 = ResolveInstallScope(installDirectory);
            elevationRequired =
                installScope2 == DirectInstallScope.AllUsers &&
                !DeskBox.UpdaterPlatform.ShellUnelevatedLaunch.IsCurrentProcessElevated();
            validateAdminCodeSignatures = elevationRequired && IsAdminCodeSignatureValidationEnabled();
            string installerLanguage = ResolveInstallerLanguage(options.InstallerLanguage);
            if (!string.IsNullOrWhiteSpace(options.InstallerLanguage) && installerLanguage.Length == 0)
            {
                Log($"Ignoring unrecognized installer language '{options.InstallerLanguage}'.");
            }

            var startInfo = new ProcessStartInfo
            {
                FileName = ticket.Installer,
                UseShellExecute = true,
                WorkingDirectory = Path.GetDirectoryName(ticket.Installer) ?? Environment.CurrentDirectory
            };

            // Inno Setup otherwise falls back to DefaultDirName during a silent
            // install. Always pin an in-app update to the directory containing
            // the currently running DeskBox.exe.
            foreach (string argument in BuildInstallerArguments(
                         installDirectory,
                         options.Silent,
                         installScope2,
                         installerLanguage))
            {
                startInfo.ArgumentList.Add(argument);
            }

            // Inno's own log is the only place a failed silent setup explains
            // itself; keep one per version under the updates root.
            string resolvedLogPath = InstallerLog(ticket.Installer);
            DateTime? previousLogWrite = File.Exists(resolvedLogPath) ? File.GetLastWriteTimeUtc(resolvedLogPath) : null;
            startInfo.ArgumentList.Add($"/LOG={resolvedLogPath}");

            installerScopeForCheck = installScope2;
            installerLogPath = resolvedLogPath;
            previousLogWriteUtc = previousLogWrite;

            Log(
                $"Starting installer: {ticket.Installer}; " +
                $"version: {targetVersion}; silent: {options.Silent}; target directory: {installDirectory}; scope: {installScope2}; " +
                $"language: {(installerLanguage.Length == 0 ? "<installer default>" : installerLanguage)}");
            try
            {
                if (!ticket.StillValid(options)) return UnsafePathExitCode;
                process = Process.Start(startInfo);
            }
            catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                Log("Installer launch was cancelled at the elevation prompt.");
                return 2;
            }
            catch (System.ComponentModel.Win32Exception ex) when (IsPolicyOrSignatureBlockWin32Error(ex.NativeErrorCode))
            {
                Log(
                    $"Installer launch was blocked by Windows code-integrity or signature policy " +
                    $"(Win32 error {ex.NativeErrorCode}: {ex.Message}).");
                return PolicyBlockedExitCode;
            }
            catch (System.ComponentModel.Win32Exception ex)
            {
                Log($"Installer launch failed with Win32 error {ex.NativeErrorCode}: {ex.Message}");
                return GetLaunchFailureExitCode(ex.NativeErrorCode);
            }
        }
        DirectInstallScope installScope = installerScopeForCheck;

        using (process)
        {
            if (process is null)
            {
                Log("Installer process did not start.");
                return 3;
            }

            // A wedged installer (stuck custom setup code, full disk) must not
            // strand the updater forever: the app is already gone, so past the
            // generous ceiling restart with the failure outcome instead.
            const int InstallerTimeoutMilliseconds = 30 * 60 * 1000;
            if (!process.WaitForExit(InstallerTimeoutMilliseconds))
            {
                try
                {
                    process.Kill();
                }
                catch (Exception killException)
                {
                    Log($"Failed to kill the timed-out installer: {killException.Message}");
                }

                Log($"Installer timed out after {InstallerTimeoutMilliseconds / 60_000} minutes.");
                return InstallerTimedOutExitCode;
            }

            installerLogWritten =
                installerLogPath is not null &&
                File.Exists(installerLogPath) &&
                (previousLogWriteUtc is null ||
                 File.GetLastWriteTimeUtc(installerLogPath) > previousLogWriteUtc.Value);
            Log(
                $"Installer exited with code {process.ExitCode} " +
                $"(elevationRequired={elevationRequired}, logWritten={installerLogWritten}, " +
                $"validateAdminCodeSignatures={validateAdminCodeSignatures}, " +
                $"installerHasValidSignature={installerHasValidSignature}).");
            if (process.ExitCode != 0)
            {
                return process.ExitCode;
            }
        }

        int verification = VerifyInstallation(installDirectory, installScope, targetVersion);
        if (verification != 0)
        {
            Log($"Setup reported success but installation verification failed (code {verification}, expected {targetVersion} at {installDirectory}).");
            return verification;
        }

        return 0;
    }

    internal static IReadOnlyList<string> BuildInstallerArguments(
        string installDirectory,
        bool silent,
        DirectInstallScope installScope,
        string installerLanguage = "")
    {
        var arguments = new List<string>
        {
            $"/DIR={installDirectory}",
            installScope == DirectInstallScope.AllUsers
                ? "/ALLUSERS"
                : "/CURRENTUSER"
        };

        if (silent)
        {
            // New installers enforce in-place upgrade invariants. Older Inno
            // installers ignore the marker and still receive the original flags.
            arguments.Add("/DESKBOXUPDATE");
            // Keep Inno's progress window visible while hiding the wizard.
            // Error messages remain enabled so a blocked update is actionable.
            arguments.Add("/SILENT");
            arguments.Add("/SP-");
            arguments.Add("/NORESTART");
            arguments.Add("/FORCECLOSEAPPLICATIONS");
            // /LANG is deliberately silent-only: a matching /LANG suppresses
            // Inno's Select Language dialog even in interactive runs, which
            // would take the language choice away from a user running Setup
            // manually. In a silent run it pins the language to what the app
            // is currently showing and overrides any stale
            // "Inno Setup: Language" value left by an old install.
            if (!string.IsNullOrWhiteSpace(installerLanguage))
            {
                arguments.Add($"/LANG={installerLanguage}");
            }
        }

        return arguments;
    }

    internal static string ResolveInstallerLanguage(string? value) =>
        !string.IsNullOrWhiteSpace(value) && KnownInstallerLanguages.Contains(value)
            ? value.ToLowerInvariant()
            : string.Empty;

    internal static DirectInstallScope ResolveInstallScope(string installDirectory)
    {
        if (RegisteredLocationMatches(Registry.LocalMachine, InstallStateRegistryPath, installDirectory) ||
            RegisteredLocationMatches(Registry.LocalMachine, UninstallRegistryPath, installDirectory) ||
            RegisteredLocationMatches(Registry.LocalMachine, WowUninstallRegistryPath, installDirectory))
        {
            return DirectInstallScope.AllUsers;
        }

        if (RegisteredLocationMatches(Registry.CurrentUser, InstallStateRegistryPath, installDirectory) ||
            RegisteredLocationMatches(Registry.CurrentUser, UninstallRegistryPath, installDirectory) ||
            RegisteredLocationMatches(Registry.CurrentUser, WowUninstallRegistryPath, installDirectory))
        {
            return DirectInstallScope.CurrentUser;
        }

        // Compatibility fallback for older machine-wide builds that predate the
        // explicit InstallScope registration.
        if (IsDirectoryWithinKnownFolder(
                installDirectory,
                Environment.SpecialFolder.ProgramFiles) ||
            IsDirectoryWithinKnownFolder(
                installDirectory,
                Environment.SpecialFolder.ProgramFilesX86))
        {
            return DirectInstallScope.AllUsers;
        }

        return DirectInstallScope.CurrentUser;
    }

    private static int VerifyInstallation(
        string expectedInstallDirectory,
        DirectInstallScope installScope,
        Version targetVersion)
    {
        try
        {
            RegistryKey root = installScope == DirectInstallScope.AllUsers
                ? Registry.LocalMachine
                : Registry.CurrentUser;
            using RegistryKey? key = root.OpenSubKey(InstallStateRegistryPath, writable: false);
            string? registeredPath = key?.GetValue("InstallLocation") as string;
            string? registeredScope = key?.GetValue("InstallScope") as string;
            if (string.IsNullOrWhiteSpace(registeredPath))
            {
                return InstallRegistrationMismatchExitCode;
            }

            string expectedScope = installScope == DirectInstallScope.AllUsers
                ? "all-users"
                : "current-user";
            if (!PathsEqual(registeredPath, expectedInstallDirectory) ||
                !string.Equals(registeredScope?.Trim(), expectedScope, StringComparison.OrdinalIgnoreCase))
                return InstallRegistrationMismatchExitCode;

            return UpdateVersion.MatchesInstallation(expectedInstallDirectory,
                key?.GetValue("InstallVersion") as string, targetVersion) ? 0 : VersionMismatchExitCode;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            Log($"Install registration verification failed: {ex.Message}");
            return InstallRegistrationMismatchExitCode;
        }
    }

    private static bool RegisteredLocationMatches(
        RegistryKey root,
        string registryPath,
        string expectedInstallDirectory)
    {
        try
        {
            using RegistryKey? key = root.OpenSubKey(registryPath, writable: false);
            return key?.GetValue("InstallLocation") is string registeredPath &&
                   PathsEqual(registeredPath, expectedInstallDirectory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            return false;
        }
    }

    private static bool IsDirectoryWithinKnownFolder(
        string directory,
        Environment.SpecialFolder specialFolder)
    {
        string knownFolder = Environment.GetFolderPath(specialFolder);
        if (string.IsNullOrWhiteSpace(knownFolder))
        {
            return false;
        }

        try
        {
            string normalizedDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
            string normalizedKnownFolder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(knownFolder));
            return string.Equals(
                       normalizedDirectory,
                       normalizedKnownFolder,
                       StringComparison.OrdinalIgnoreCase) ||
                   normalizedDirectory.StartsWith(
                       normalizedKnownFolder + Path.DirectorySeparatorChar,
                       StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            return false;
        }
    }

    private static bool PathsEqual(string first, string second) =>
        string.Equals(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(first)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(second)),
            StringComparison.OrdinalIgnoreCase);

    private static bool TryGetInstallDirectory(UpdateOptions options, out string installDirectory)
    {
        installDirectory = string.Empty;
        string candidate = options.InstallDirectory;
        if (string.IsNullOrWhiteSpace(candidate) && !string.IsNullOrWhiteSpace(options.AppPath))
        {
            candidate = Path.GetDirectoryName(options.AppPath) ?? string.Empty;
        }

        if (string.IsNullOrWhiteSpace(candidate))
        {
            return false;
        }

        try
        {
            string normalizedDirectory = Path.GetFullPath(candidate);
            string expectedAppPath = Path.Combine(normalizedDirectory, "DeskBox.exe");
            if (!Directory.Exists(normalizedDirectory) || !File.Exists(expectedAppPath))
            {
                return false;
            }

            if (!string.IsNullOrWhiteSpace(options.AppPath) &&
                !string.Equals(
                    Path.GetFullPath(options.AppPath),
                    expectedAppPath,
                    StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            installDirectory = normalizedDirectory;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private static void RestartAfterIncompleteUpdate(UpdateOptions options, string outcome)
    {
        if (string.IsNullOrWhiteSpace(options.AppPath) || !File.Exists(options.AppPath))
        {
            Log($"Cannot restart DeskBox after incomplete update ({outcome}); app executable is missing.");
            return;
        }

        _ = RestartApp(options.AppPath, outcome);
    }

    private static bool IsAdminCodeSignatureValidationEnabled()
    {
        try
        {
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Policies\System",
                writable: false);
            return key?.GetValue("ValidateAdminCodeSignatures") switch
            {
                int intValue => intValue != 0,
                string stringValue when int.TryParse(
                    stringValue,
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out int parsed) => parsed != 0,
                _ => false
            };
        }
        catch
        {
            return false;
        }
    }

    internal static bool IsPolicyOrSignatureBlockWin32Error(int nativeErrorCode)
    {
        // Normalize HRESULT_FROM_WIN32(x) (0x8007xxxx) if a caller passes HResult.
        int code = (nativeErrorCode & unchecked((int)0xFFFF0000)) == unchecked((int)0x80070000)
            ? nativeErrorCode & 0xFFFF
            : nativeErrorCode;

        return code switch
        {
            577 => true, // ERROR_INVALID_IMAGE_HASH
            786 => true, // ERROR_ACCESS_DISABLED_NO_SAFER_UI_BY_POLICY
            1260 => true, // ERROR_ACCESS_DISABLED_BY_POLICY (AppLocker / SRP)
            4551 => true, // ERROR_SYSTEM_INTEGRITY_POLICY_VIOLATION (Smart App Control / WDAC)
            >= 4556 and <= 4559 => true, // ERROR_SYSTEM_INTEGRITY_REPUTATION_* (SAC reputation / offline)
            >= 4580 and <= 4582 => true, // ERROR_SYSTEM_INTEGRITY_REPUTATION_UNFRIENDLY_FILE / UNATTAINABLE / EXPLICIT_DENY
            8235 => true, // ERROR_DS_REFERRAL (UAC ValidateAdminCodeSignatures unsigned rejection)
            _ => false
        };
    }

    // Inno uses exit code 5 for cancel. Translate Win32 launch errors before
    // they reach the setup exit-code classifier.
    internal static int GetLaunchFailureExitCode(int nativeError) => nativeError switch
    {
        5 or 740 => AccessDeniedExitCode,
        32 or 33 => FilesInUseExitCode,
        _ => 3
    };

    internal static string GetIncompleteUpdateOutcome(
        int exitCode,
        bool elevationRequired = false,
        bool installerLogWritten = true,
        bool validateAdminCodeSignatures = false,
        bool installerHasValidSignature = false)
    {
        if (exitCode is 2 or 5)
        {
            return "cancelled";
        }

        if (exitCode == PolicyBlockedExitCode ||
            (exitCode > InstallRegistrationMismatchExitCode && IsPolicyOrSignatureBlockWin32Error(exitCode)))
        {
            return BlockedByPolicyOutcome;
        }

        // Inno Setup's asInvoker bootstrapper (SetupLdr) elevates the inner
        // Setup.tmp via ShellExecuteEx("runas") when /ALLUSERS is requested
        // from an unelevated updater. Declining UAC makes SetupLdr exit with
        // code 1 before the elevated process ever opens its /LOG file. When
        // ValidateAdminCodeSignatures=1 is active, an unsigned installer is
        // blocked at elevation (Win32 8235 -> exit code 1 with no log) and
        // maps to blocked-by-policy; a signed 1.6.3+ installer satisfies the
        // policy, so exit code 1 without an inner log is genuine UAC cancellation.
        if (exitCode == 1 && elevationRequired && !installerLogWritten)
        {
            return validateAdminCodeSignatures && !installerHasValidSignature
                ? BlockedByPolicyOutcome
                : "cancelled";
        }

        return exitCode switch
        {
            InstallRegistrationMismatchExitCode => "path-mismatch",
            VersionMismatchExitCode or 12 => "verification-failed",
            AccessDeniedExitCode => "access-denied",
            FilesInUseExitCode => "files-in-use",
            UnsafePathExitCode => "unsafe-path",
            HashInvalidExitCode => "hash-invalid",
            PublisherInvalidExitCode => "publisher-invalid",
            OfferInvalidExitCode => "version-invalid",
            _ => "failed"
        };
    }

    private static bool IsProcessStillRunning(int processId)
    {
        if (processId <= 0)
        {
            return false;
        }

        try
        {
            using var process = Process.GetProcessById(processId);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch
        {
            return true;
        }
    }

    private static bool RestartApp(string appPath, string? updateInstallOutcome = null, int parentProcessId = 0)
    {
        int liveParentPid = IsProcessStillRunning(parentProcessId) ? parentProcessId : 0;

        // An elevated updater (it inherits the app's token, and app-update
        // flows on fully elevated desktops run elevated) must not hand that
        // elevation to the restarted app: a post-update DeskBox above the
        // shell loses drag/drop and triggers the elevation notice on every
        // update. But the hand-down is only safe when the shell itself
        // offers a standard-user context — on a fully elevated desktop
        // matching the shell is what keeps tray and drag working. That
        // guard, and the failure fallback to the historical inherited
        // restart, live in ShellUnelevatedLaunch.
        if (DeskBox.UpdaterPlatform.ShellUnelevatedLaunch.ShouldRestartAtShellIntegrity())
        {
            for (int attempt = 1; attempt <= 3; attempt++)
            {
                if (DeskBox.UpdaterPlatform.PackagedUnelevatedRelaunch.TryShellExecuteViaExplorer(
                        appPath,
                        BuildRestartArguments(updateInstallOutcome, liveParentPid),
                        Path.GetDirectoryName(appPath),
                        Log))
                {
                    Log($"Restarting app at shell integrity via Explorer COM: {appPath} (attempt {attempt})");
                    return true;
                }

                if (attempt < 3)
                {
                    Thread.Sleep(TimeSpan.FromSeconds(2));
                }
            }

            Log("Explorer-COM shell-integrity restart attempts failed; falling back to inherited restart.");
            // If the fallback lands elevated under a Medium shell, the
            // app-side launch gate surfaces its one-click fix notice.
        }

        // A direct start can fail transiently (the installer tail still
        // holding a handle, an on-access scanner touching the fresh
        // executable), so retry before falling back to the Start Menu
        // shortcut, which resolves through a different shell path. If
        // everything fails the user must launch manually; the ERROR tag
        // keeps that outcome searchable in the log.
        for (int attempt = 1; attempt <= 3; attempt++)
        {
            if (TryStartApp(appPath, Path.GetDirectoryName(appPath), updateInstallOutcome, liveParentPid))
            {
                Log($"Restarting app: {appPath} (attempt {attempt})");
                return true;
            }

            if (attempt < 3)
            {
                Thread.Sleep(TimeSpan.FromSeconds(2));
            }
        }

        return TryRestartViaStartMenuShortcut(appPath, updateInstallOutcome, liveParentPid);
    }

    private static string? BuildRestartArguments(string? updateInstallOutcome, int liveParentPid = 0)
    {
        List<string> parts = [];
        if (liveParentPid > 0)
        {
            parts.Add($"{AwaitParentExitArgument} {liveParentPid.ToString(CultureInfo.InvariantCulture)}");
        }

        if (!string.IsNullOrWhiteSpace(updateInstallOutcome))
        {
            parts.Add($"{UpdateInstallResultArgument} {updateInstallOutcome.Trim()}");
        }

        return parts.Count == 0 ? null : string.Join(" ", parts);
    }

    private static bool TryStartApp(
        string targetPath,
        string? workingDirectory,
        string? updateInstallOutcome,
        int liveParentPid = 0)
    {
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = targetPath,
                UseShellExecute = true,
                WorkingDirectory = workingDirectory ?? Environment.CurrentDirectory
            };
            if (liveParentPid > 0)
            {
                startInfo.ArgumentList.Add(AwaitParentExitArgument);
                startInfo.ArgumentList.Add(liveParentPid.ToString(CultureInfo.InvariantCulture));
            }

            if (!string.IsNullOrWhiteSpace(updateInstallOutcome))
            {
                startInfo.ArgumentList.Add(UpdateInstallResultArgument);
                startInfo.ArgumentList.Add(updateInstallOutcome);
            }

            Process.Start(startInfo);
            return true;
        }
        catch (Exception ex)
        {
            Log($"Starting '{targetPath}' failed: {ex.Message}");
            return false;
        }
    }

    private static bool TryRestartViaStartMenuShortcut(string appPath, string? updateInstallOutcome, int liveParentPid = 0)
    {
        // {autoprograms} resolves per install scope: the user's Programs
        // folder for current-user installs, the common one for all-users
        // installs (see the [Icons] section in installer/DeskBox.iss). Try
        // both locations; the one Setup wrote is the one that exists.
        string? userPrograms = Environment.GetFolderPath(Environment.SpecialFolder.StartMenu);
        string? commonPrograms = Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu);
        string? appDirectory = Path.GetDirectoryName(appPath);
        foreach (string menuRoot in new[] { userPrograms, commonPrograms })
        {
            if (string.IsNullOrWhiteSpace(menuRoot))
            {
                continue;
            }

            string shortcutPath = Path.Combine(menuRoot, "Programs", "DeskBox.lnk");
            if (!File.Exists(shortcutPath))
            {
                continue;
            }

            if (TryStartApp(shortcutPath, workingDirectory: appDirectory, updateInstallOutcome, liveParentPid))
            {
                Log($"Restarted app via Start Menu shortcut: {shortcutPath}");
                return true;
            }
        }

        Log($"[ERROR] Could not restart DeskBox after update; user launch required. Path: {appPath}");
        return false;
    }

    private static void Log(string message)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
            File.AppendAllText(
                LogPath,
                $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz} {message}{Environment.NewLine}");
        }
        catch
        {
        }
    }

    internal static bool VerifyInstallerIntegrityBeforeLaunch(string installerPath, string expectedSha256) =>
        VerifyInstallerIntegrityBeforeLaunch(
            installerPath,
            expectedSha256,
            static path => DeskBox.UpdaterPlatform.AuthenticodeTrustVerifier.VerifyFile(path),
            out _);

    internal static bool VerifyInstallerIntegrityBeforeLaunch(
        string installerPath,
        string expectedSha256,
        Func<string, DeskBox.UpdaterPlatform.AuthenticodeVerificationResult> signatureVerifier) =>
        VerifyInstallerIntegrityBeforeLaunch(installerPath, expectedSha256, signatureVerifier, out _);

    private static bool VerifyInstallerIntegrityBeforeLaunch(
        string installerPath,
        string expectedSha256,
        Func<string, DeskBox.UpdaterPlatform.AuthenticodeVerificationResult> signatureVerifier,
        out DeskBox.UpdaterPlatform.AuthenticodeVerificationResult verificationResult)
    {
        bool ok = VerifyAndLockInstallerBeforeLaunch(
            installerPath,
            expectedSha256,
            (path, _) => signatureVerifier(path),
            out verificationResult,
            out FileStream? lockedStream);
        lockedStream?.Dispose();
        return ok;
    }

    internal static bool VerifyAndLockInstallerBeforeLaunch(
        string installerPath,
        string expectedSha256,
        Func<string, Microsoft.Win32.SafeHandles.SafeFileHandle?, DeskBox.UpdaterPlatform.AuthenticodeVerificationResult> signatureVerifier,
        out DeskBox.UpdaterPlatform.AuthenticodeVerificationResult verificationResult,
        out FileStream? lockedInstallerStream) =>
        VerifyAndLockInstallerBeforeLaunch(installerPath, expectedSha256, signatureVerifier,
            out verificationResult, out lockedInstallerStream, out _);

    private static bool VerifyAndLockInstallerBeforeLaunch(
        string installerPath,
        string expectedSha256,
        Func<string, Microsoft.Win32.SafeHandles.SafeFileHandle?, DeskBox.UpdaterPlatform.AuthenticodeVerificationResult> signatureVerifier,
        out DeskBox.UpdaterPlatform.AuthenticodeVerificationResult verificationResult,
        out FileStream? lockedInstallerStream, out int failure)
    {
        failure = HashInvalidExitCode;
        verificationResult = default;
        lockedInstallerStream = null;
        FileStream? stream = null;
        try
        {
            if (string.IsNullOrWhiteSpace(expectedSha256))
            {
                Log("Refusing to launch installer without an expected SHA-256 digest.");
                return false;
            }

            string fullPath = Path.GetFullPath(installerPath);
            if (!File.Exists(fullPath))
            {
                Log($"Refusing to launch missing installer '{fullPath}'.");
                return false;
            }

            ManagedPath.CheckTree(fullPath);

            string normalizedExpected = expectedSha256.Trim();
            if (normalizedExpected.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
            {
                normalizedExpected = normalizedExpected["sha256:".Length..].Trim();
            }

            stream = new FileStream(
                fullPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 1024 * 128);

            string actualSha256 = Convert.ToHexString(SHA256.HashData(stream));
            if (!string.Equals(actualSha256, normalizedExpected, StringComparison.OrdinalIgnoreCase))
            {
                Log($"Installer SHA-256 mismatch before launch (expected={normalizedExpected}, actual={actualSha256}).");
                stream.Dispose();
                return false;
            }

            failure = PublisherInvalidExitCode;
            verificationResult = signatureVerifier(fullPath, stream.SafeFileHandle);
            if (!verificationResult.IsTrustedOfficialRelease)
            {
                Log(
                    $"Refusing to launch installer failing official Authenticode verification: " +
                    $"status=0x{verificationResult.WinTrustStatus:X8}, " +
                    $"hasValidSig={verificationResult.HasAnyValidAuthenticodeSignature}, " +
                    $"cn='{verificationResult.SignerCommonName ?? "none"}', " +
                    $"root='{verificationResult.RootThumbprint ?? "none"}', " +
                    $"reason={verificationResult.FailureReason}");
                stream.Dispose();
                return false;
            }

            failure = 0;
            lockedInstallerStream = stream;
            stream = null;
            return true;
        }
        catch (Exception ex)
        {
            failure = ex switch
            {
                ManagedPathException => UnsafePathExitCode,
                IOException when (ex.HResult & 0xffff) is 32 or 33 => FilesInUseExitCode,
                _ => AccessDeniedExitCode
            };
            stream?.Dispose();
            Log($"Installer integrity verification failed: {ex.Message}");
            return false;
        }
    }

    internal sealed class UpdateOptions
    {
        public int ParentProcessId { get; private init; }
        public string InstallerPath { get; private init; } = string.Empty;
        public string ExpectedSha256 { get; private init; } = string.Empty;
        public string AppPath { get; private init; } = string.Empty;
        public string InstallDirectory { get; private init; } = string.Empty;
        public string InstallerLanguage { get; private init; } = string.Empty;
        public string? TargetVersion { get; private init; }
        public string? Handoff { get; private init; }
        public bool Silent { get; private init; }
        public bool RestartOnly { get; private init; }

        public static UpdateOptions Parse(IReadOnlyList<string> args)
        {
            int parentProcessId = 0;
            string installerPath = string.Empty;
            string expectedSha256 = string.Empty;
            string appPath = string.Empty;
            string installDirectory = string.Empty;
            string installerLanguage = string.Empty;
            string? targetVersion = null;
            string? handoff = null;
            bool silent = false;
            bool restartOnly = false;

            for (int index = 0; index < args.Count; index++)
            {
                string arg = args[index];
                if (string.Equals(arg, "--handoff", StringComparison.OrdinalIgnoreCase))
                {
                    handoff = index + 1 < args.Count ? args[++index] : string.Empty;
                    continue;
                }
                if (string.Equals(arg, "--target-version", StringComparison.OrdinalIgnoreCase))
                {
                    targetVersion = index + 1 < args.Count ? args[++index] : string.Empty;
                    continue;
                }

                if (string.Equals(arg, "--silent", StringComparison.OrdinalIgnoreCase))
                {
                    silent = true;
                    continue;
                }

                if (string.Equals(arg, "--restart-only", StringComparison.OrdinalIgnoreCase))
                {
                    restartOnly = true;
                    continue;
                }

                if (index + 1 >= args.Count)
                {
                    continue;
                }

                string value = args[++index];
                if (string.Equals(arg, "--pid", StringComparison.OrdinalIgnoreCase) &&
                    int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedPid))
                {
                    parentProcessId = parsedPid;
                }
                else if (string.Equals(arg, "--installer", StringComparison.OrdinalIgnoreCase))
                {
                    installerPath = value;
                }
                else if (string.Equals(arg, "--sha256", StringComparison.OrdinalIgnoreCase))
                {
                    expectedSha256 = value;
                }
                else if (string.Equals(arg, "--app", StringComparison.OrdinalIgnoreCase))
                {
                    appPath = value;
                }
                else if (string.Equals(arg, "--install-dir", StringComparison.OrdinalIgnoreCase))
                {
                    installDirectory = value;
                }
                else if (string.Equals(arg, "--installer-lang", StringComparison.OrdinalIgnoreCase))
                {
                    installerLanguage = value;
                }
            }

            return new UpdateOptions
            {
                ParentProcessId = parentProcessId,
                InstallerPath = installerPath,
                ExpectedSha256 = expectedSha256,
                AppPath = appPath,
                InstallDirectory = installDirectory,
                InstallerLanguage = installerLanguage,
                TargetVersion = targetVersion,
                Handoff = handoff,
                Silent = silent || targetVersion is not null,
                RestartOnly = restartOnly
            };
        }
    }
}
