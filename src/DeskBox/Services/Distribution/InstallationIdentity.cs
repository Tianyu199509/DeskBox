using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using DeskBox.Platform;
using Microsoft.Win32;

namespace DeskBox.Services.Distribution;

internal enum InstallOwner { Direct, WinGet, Scoop, Store, Steam, Independent, Development, Rollback }
internal enum InstallScope { CurrentUser, AllUsers, Platform, Unregistered }

internal sealed record InstallationIdentity(InstallOwner Owner, InstallScope Scope, string Directory,
    string Architecture, string Build, bool Registered)
{
    internal const string InstallKey = @"Software\DeskBox\DirectInstall";
    private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\{5E052824-3456-427E-9759-3BCAE078A1D3}_is1";
    internal bool IsIndependent => Owner is InstallOwner.Independent or InstallOwner.Development or InstallOwner.Rollback;

    internal static bool CanBePreferredDirect(string? owner, string directory) =>
        ParseOwner(owner, directory) is InstallOwner.Direct or InstallOwner.WinGet or InstallOwner.Scoop;
    // A registered manual build can use the normal profile without acquiring
    // automatic update privileges. Absence of this value is the legacy case.
    internal bool ManualUpdatesOnly { get; init; }
    internal string ProfileSummary =>
        $"owner={Owner} scope={Scope} registered={Registered} isolated={IsIndependent} manualUpdates={ManualUpdatesOnly}";
    internal bool CanSelfUpdate => Registered && !ManualUpdatesOnly && Owner == InstallOwner.Direct &&
        Scope is InstallScope.CurrentUser or InstallScope.AllUsers;
    internal string Key => Owner is InstallOwner.Store or InstallOwner.Steam ? Owner.ToString()
        : Owner + "-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            Path.TrimEndingDirectorySeparator(Directory).ToUpperInvariant())))[..20];
    // Null delegates to the existing default/custom-root resolver. Test
    // and rollback directories are stable across upgrades of the same slot.
    internal string? ProfileOverride(string localAppData) => IsIndependent
        ? Path.Combine(localAppData, "DeskBox-Independent", Key) : null;

    internal static InstallationIdentity Resolve(AppDistributionService distribution)
    {
        string directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(AppContext.BaseDirectory));
        string architecture = RuntimeInformation.ProcessArchitecture.ToString();
        string build = System.Reflection.CustomAttributeExtensions
            .GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>(typeof(InstallationIdentity).Assembly)
            ?.InformationalVersion ?? typeof(InstallationIdentity).Assembly.GetName().Version?.ToString() ?? "0.0.0";
        InstallationIdentity Identity(InstallOwner owner, InstallScope scope, bool registered = true) =>
            new(owner, scope, directory, architecture, build, registered);
        if (distribution.IsStorePackageIdentity || distribution.IsMicrosoftStore)
            return Identity(InstallOwner.Store, InstallScope.Platform);
        if (distribution.CurrentChannel == AppDistributionChannel.Steam)
            return Identity(InstallOwner.Steam, InstallScope.Platform);
        if (distribution.CurrentChannel != AppDistributionChannel.Direct)
            return Identity(InstallOwner.Independent, InstallScope.Unregistered, false);

        foreach (var hive in new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser })
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            try
            {
                using var root = RegistryKey.OpenBaseKey(hive, view);
                using var marker = root.OpenSubKey(InstallKey);
                using var uninstall = root.OpenSubKey(UninstallKey);
                string? marked = RegisteredDirectory(marker, directory);
                string? registered = marked ?? RegisteredDirectory(uninstall, directory);
                if (registered == null) continue;
                var scope = hive == RegistryHive.LocalMachine ? InstallScope.AllUsers : InstallScope.CurrentUser;
                // A stale marker for another directory must not override an
                // exact legacy uninstall registration in this hive/view.
                return FromRegistration(registered, scope, architecture, build,
                    marked != null ? marker?.GetValue("InstallOwner") : null,
                    marked != null ? marker?.GetValue("InstallUpdateMode") : null);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
            {
                // No authority is inferred from an inaccessible registration.
            }
        }
#if DEBUG
        return Identity(InstallOwner.Development, InstallScope.Unregistered, false);
#else
        return Identity(InstallOwner.Independent, InstallScope.Unregistered, false);
#endif
    }

    internal static InstallationIdentity FromRegistration(string directory, InstallScope scope,
        string architecture, string build, object? owner, object? updateMode)
    {
        // An unknown or malformed marker is not a legacy installation.
        var parsed = owner is null or string ? ParseOwner(owner as string, directory) : InstallOwner.Independent;
        return new(parsed, scope, directory, architecture, build, true)
        {
            ManualUpdatesOnly = updateMode is not null &&
                !string.Equals(updateMode as string, "Default", StringComparison.OrdinalIgnoreCase)
        };
    }

    internal static InstallOwner ParseOwner(string? owner, string directory)
    {
        if (directory.Contains(@"\steamapps\common\", StringComparison.OrdinalIgnoreCase))
            return InstallOwner.Independent; // directory alone cannot establish a Steam identity
        if (directory.Contains(@"\scoop\apps\", StringComparison.OrdinalIgnoreCase))
            return InstallOwner.Scoop;
        return owner?.Trim().ToLowerInvariant() switch
        {
            null or "" or "direct" => InstallOwner.Direct, // Exact legacy registration already verified.
            "winget" => InstallOwner.WinGet,
            "scoop" => InstallOwner.Scoop,
            "rollback" => InstallOwner.Rollback,
            _ => InstallOwner.Independent
        };
    }

    private static string? RegisteredDirectory(RegistryKey? key, string directory)
    {
        if (key?.GetValue("InstallLocation") is not string path || !Path.IsPathFullyQualified(path) ||
            !File.Exists(Path.Combine(directory, "DeskBox.exe"))) return null;
        var installed = Path.TrimEndingDirectorySeparator(path);
        return SameInstallLocation(directory, installed) ? installed : null;
    }

    // A moved Windows user folder can give the process and Inno different
    // spellings of the same directory. A descendant junction, an executable
    // with an identical name or a different volume cannot confer ownership.
    internal static bool SameInstallLocation(string process, string registered,
        Func<string, string>? physical = null)
    {
        if (ManagedPath.Same(process, registered)) return true;
        try
        {
            physical ??= StoreMigrationPaths.Physical;
            string actual = physical(process);
            if (!ManagedPath.Same(actual, physical(registered))) return false;
            ManagedPath.CheckTree(actual);
            using var first = ManagedPath.OpenDirectory(process, follow: true);
            using var second = ManagedPath.OpenDirectory(registered, follow: true);
            return ManagedPath.Identity(first) == ManagedPath.Identity(second) &&
                ManagedPath.Same(ManagedPath.Final(first), actual) && ManagedPath.Same(ManagedPath.Final(second), actual);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    internal static bool IsHostExecutable =>
        Path.GetFileName(Environment.ProcessPath) is { } name &&
        (name.Equals("DeskBox.exe", StringComparison.OrdinalIgnoreCase) ||
         name.Equals("DeskBox.Settings.exe", StringComparison.OrdinalIgnoreCase));

    internal bool CanLaunchInstaller(string directory) =>
        CanSelfUpdate && SameInstallLocation(Directory, directory) &&
        AuthenticodeTrustVerifier.VerifyFile(Path.Combine(directory, "DeskBox.exe")).IsTrustedOfficialRelease;
}
