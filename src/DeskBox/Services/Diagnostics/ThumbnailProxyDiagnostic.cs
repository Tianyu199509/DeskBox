using System.Diagnostics;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using DeskBox.Helpers;
using Microsoft.Win32;

namespace DeskBox.Services;

public sealed record ThumbnailProxyDiagnostic(string InstallScope, bool RecoveryPending, int LastFailureCode,
    string? Machine, string? FileVersion, string? Sha256, int? FileReadError)
{
    internal static ThumbnailProxyDiagnostic Capture(string directory)
    {
        string path = Path.Combine(directory, ShellThumbnailProxy.ExecutableName);
        var health = ShellThumbnailProxy.InstalledProxy;
        var snapshot = new ThumbnailProxyDiagnostic(ResolveScope(directory), health.Unavailable,
            health.LastFailure, null, null, null, null);
        try
        {
            using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var pe = new PEReader(file, PEStreamOptions.LeaveOpen);
            string machine = pe.PEHeaders.CoffHeader.Machine.ToString();
            file.Position = 0;
            return snapshot with { Machine = machine, Sha256 = Convert.ToHexString(SHA256.HashData(file)),
                FileVersion = FileVersionInfo.GetVersionInfo(path).FileVersion };
        }
        catch (Exception error)
        {
            return snapshot with { FileReadError = error.HResult };
        }
    }

    private static string ResolveScope(string directory)
    {
        if (AppDistributionService.Current.IsMicrosoftStore) return "Store";
        try
        {
            foreach (var root in new[] { Registry.LocalMachine, Registry.CurrentUser })
            {
                using var key = root.OpenSubKey(@"Software\DeskBox\DirectInstall");
                if (key?.GetValue("InstallLocation") is string location &&
                    string.Equals(Path.TrimEndingDirectorySeparator(location), Path.TrimEndingDirectorySeparator(directory),
                        StringComparison.OrdinalIgnoreCase))
                    return root == Registry.LocalMachine ? "AllUsers" : "CurrentUser";
            }
        }
        catch (Exception) { }
        return "Unregistered";
    }
}
