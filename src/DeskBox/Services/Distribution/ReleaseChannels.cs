namespace DeskBox.Services.Distribution;

// Stable names are also the on-wire names used by pre-v2 owner mappings.
// A reserved channel cannot start a writer until its platform adapter exists.
internal sealed record ReleaseChannel(AppDistributionChannel Id, string Name, AppUpdateDeliveryKind Updates,
    bool Available, bool MayOwnDesktop);

internal static class ReleaseChannels
{
    internal static readonly ReleaseChannel[] All =
    [
        new(AppDistributionChannel.Direct, "Direct", AppUpdateDeliveryKind.DirectInstaller, true, true),
        new(AppDistributionChannel.MicrosoftStore, "Store", AppUpdateDeliveryKind.MicrosoftStore, true, true),
        new(AppDistributionChannel.Steam, "Steam", AppUpdateDeliveryKind.External, false, false)
    ];

    internal static ReleaseChannel Get(AppDistributionChannel id) =>
        All.SingleOrDefault(c => c.Id == id) ?? throw new NotSupportedException("Unknown distribution.");

    internal static ReleaseChannel? Find(string? name) =>
        All.FirstOrDefault(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    internal static string Label(AppDistributionChannel id, string culture) => id switch
    {
        AppDistributionChannel.Direct => LocalizationService.TranslateForCulture(culture, "ChannelCoexistence.ChannelName.Direct"),
        AppDistributionChannel.MicrosoftStore => LocalizationService.TranslateForCulture(culture, "ChannelCoexistence.ChannelName.Store"),
        _ => Get(id).Name
    };

    internal static bool Installed(AppDistributionChannel id) => id switch
    {
        AppDistributionChannel.Direct => ChannelCoexistenceService.ProbeDirectInstallationLocation() is not null,
        AppDistributionChannel.MicrosoftStore => ChannelCoexistenceService.ProbeStorePackageFullName() is not null,
        _ => false
    };

    internal sealed record InstalledEdition(AppDistributionChannel Id, string Name, string? Build);

    internal static string? PackageVersion(string? package)
    {
        if (package == null || !package.StartsWith(AppDistributionService.StorePackageFamilyPrefix,
            StringComparison.OrdinalIgnoreCase)) return null;
        string[] fields = package.Split('_');
        return fields.Length == 5 && Version.TryParse(fields[1], out var version) && version.Build >= 0
            ? version.ToString(version.Revision > 0 ? 4 : 3) : null;
    }

    internal static InstalledEdition[] Choices(AppDistributionChannel current)
    {
        var result = new List<InstalledEdition>();
        foreach (var entry in All.Where(channel => channel.Available && channel.MayOwnDesktop))
        {
            if (entry.Id == current)
                result.Add(new(entry.Id, entry.Name, AppUpdateService.GetCurrentAppVersion()));
            else if (entry.Id == AppDistributionChannel.MicrosoftStore &&
                     ChannelCoexistenceService.ProbeStorePackageFullName() is { } package)
                result.Add(new(entry.Id, entry.Name, PackageVersion(package)));
            else if (entry.Id == AppDistributionChannel.Direct &&
                     ChannelCoexistenceService.ProbeDirectInstallationLocation() is { } folder)
            {
                try
                {
                    var info = System.Diagnostics.FileVersionInfo.GetVersionInfo(Path.Combine(folder, "DeskBox.exe"));
                    string build = $"{info.FileMajorPart}.{info.FileMinorPart}.{info.FileBuildPart}";
                    result.Add(new(entry.Id, entry.Name, info.FilePrivatePart > 0 ? $"{build}.{info.FilePrivatePart}" : build));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
                {
                    // A concurrent uninstall must not disable the current edition's settings.
                }
            }
        }
        return result.ToArray();
    }

    internal static bool Open(AppDistributionChannel channel)
    {
        if (channel == AppDistributionChannel.Direct &&
            ChannelCoexistenceService.ProbeDirectInstallationLocation() is { } dir)
        {
            string exe = Path.Combine(dir, "DeskBox.exe");
            return Platform.AuthenticodeTrustVerifier.VerifyFile(exe).IsTrustedOfficialRelease &&
                Platform.PackagedUnelevatedRelaunch.TryShellExecuteViaExplorer(exe, null, dir);
        }
        if (channel == AppDistributionChannel.MicrosoftStore &&
            ChannelCoexistenceService.ProbeStorePackageFullName() is { } full)
        {
            string publisher = full[(full.LastIndexOf('_') + 1)..];
            if (publisher.Length != 13 || !publisher.All(char.IsAsciiLetterOrDigit)) return false;
            return Platform.PackagedUnelevatedRelaunch.TryShellExecuteViaExplorer(
                @"shell:AppsFolder\" + AppDistributionService.StoreIdentityName + "_" + publisher + "!App", null);
        }
        return false;
    }
}
