using DeskBox.Platform;
using System.Security.Principal;

namespace DeskBox.Services.Distribution;

// Lives in a non-virtualized per-user directory. Installation directories
// and package caches are never used as a cross-channel lock or data store.
internal sealed class ChannelRegistry(string directory)
{
    internal static ChannelRegistry Current { get; } = ForUser(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
    internal static ChannelRegistry ForUser(string user) =>
        new(Path.Combine(user, ".deskbox-channels"));
    internal static string UserSid
    {
        get
        {
            using var identity = WindowsIdentity.GetCurrent();
            return identity.User?.Value ?? throw new IOException("No current Windows account.");
        }
    }

    internal string DirectoryPath => directory;
    private string FilePath => Path.Combine(directory, "channels.json");

    internal ChannelPreference Read()
    {
        var value = ProfileDocuments.Read(FilePath, ProfileJson.Default.ChannelPreference) ?? new();
        if (value.Format != 1) throw new ProfileVersionException("channels", value.Format, 1);
        return value;
    }

    private void Update(Func<ChannelPreference, ChannelPreference> change)
    {
        using var write = Lock(directory, "control.lock");
        ProfileDocuments.Write(FilePath, change(Read()), ProfileJson.Default.ChannelPreference);
    }

    internal void Select(AppDistributionChannel? preferred, AppDistributionChannel? reviewOnLaunch = null)
    {
        if (preferred is { } id && !ReleaseChannels.Get(id).MayOwnDesktop)
            throw new NotSupportedException("The platform adapter is not enabled.");
        Update(current => current with
        {
            Preferred = preferred == null ? null : ReleaseChannels.Get(preferred.Value).Name,
            ReviewOnLaunch = reviewOnLaunch == null ? null : ReleaseChannels.Get(reviewOnLaunch.Value).Name
        });
    }

    internal bool ShouldReview(AppDistributionChannel channel) =>
        Read().ReviewOnLaunch == ReleaseChannels.Get(channel).Name;

    internal void FinishReview(AppDistributionChannel channel) =>
        Update(state => state.ReviewOnLaunch == ReleaseChannels.Get(channel).Name
            ? state with { ReviewOnLaunch = null } : state);

    internal static bool CanStartUnattended(ChannelPreference state, AppDistributionChannel requested,
        Func<AppDistributionChannel, bool> installed)
    {
        var owner = ReleaseChannels.Find(state.Preferred ?? state.Active);
        return owner == null || owner.Id == requested || !owner.Available || !installed(owner.Id);
    }

    internal void Acknowledge(AppDistributionChannel channel, string root, string id,
        long revision = 0, string? installation = null, string? build = null)
    {
        var registration = ReleaseChannels.Get(channel);
        if (!registration.MayOwnDesktop) throw new NotSupportedException();
        Update(state => state with
        {
            Active = registration.Name, ActiveProfile = id, ActiveRoot = root,
            ActiveInstallation = installation, LastBuild = build, ActiveRevision = revision,
            DirectRoot = channel == AppDistributionChannel.Direct ? root : state.DirectRoot,
            StoreRoot = channel == AppDistributionChannel.MicrosoftStore ? root : state.StoreRoot,
            SteamRoot = channel == AppDistributionChannel.Steam ? root : state.SteamRoot
        });
    }

    internal static FileStream Lock(string root, string name)
    {
        string full = StoreMigrationPaths.Physical(root);
        ManagedPath.CheckTree(full);
        Directory.CreateDirectory(full);
        var path = Path.Combine(full, name);
        ManagedPath.RejectLink(path);
        return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    internal static string? RootOf(ChannelPreference state, AppDistributionChannel channel) => channel switch
    {
        AppDistributionChannel.Direct => state.DirectRoot,
        AppDistributionChannel.MicrosoftStore => state.StoreRoot,
        AppDistributionChannel.Steam => state.SteamRoot,
        _ => null
    };
}
