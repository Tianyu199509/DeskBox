using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using DeskBox.Platform;

namespace DeskBox.Services.Distribution;

// These local control files live outside data/. They are not portable,
// do not travel in backups, and never supply arbitrary paths to delete.
internal sealed record ProfileRevision
{
    public int Format { get; init; } = 1;
    [JsonRequired] public string ProfileId { get; init; } = Guid.NewGuid().ToString("N");
    public long Revision { get; init; }
    public string Digest { get; init; } = "";
    public string? SourceId { get; init; }
    public string? SourceChannel { get; init; }
    public long SourceRevision { get; init; }
    public string? SourceDigest { get; init; }
    public string? ImportedDigest { get; init; }
    public string? DeclinedDigest { get; init; }
    public string? WaitingFor { get; init; }
    public string? IndependentOf { get; init; }
    public string? Build { get; init; }
    public string? OwnerSid { get; init; }
    public string? CommittedTransfer { get; init; }
}

internal sealed record ProfileTransferReceipt(string Token, bool HadTarget,
    ProfileRevision Proposed, string? BackupDirectory,
    string? OriginalDirectoryId = null, string? CandidateDirectoryId = null);

internal sealed record ChannelPreference
{
    public int Format { get; init; } = 1;
    public string? Preferred { get; init; }
    public string? ReviewOnLaunch { get; init; }
    public string? Active { get; init; }
    public string? ActiveProfile { get; init; }
    public string? ActiveInstallation { get; init; }
    public string? LastBuild { get; init; }
    public long ActiveRevision { get; init; }
    public string? ActiveRoot { get; init; }
    public string? DirectRoot { get; init; }
    public string? StoreRoot { get; init; }
    public string? SteamRoot { get; init; }
}

[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(ProfileRevision))]
[JsonSerializable(typeof(ProfileTransferReceipt))]
[JsonSerializable(typeof(ChannelPreference))]
internal sealed partial class ProfileJson : JsonSerializerContext { }

internal static class ProfileDocuments
{
    internal const string StampName = ".profile-state.v1.json";
    internal const string PendingName = ".profile-transfer.v1.json";

    internal static T? Read<T>(string file, JsonTypeInfo<T> type) where T : class
    {
        ManagedPath.CheckTree(StoreMigrationPaths.Physical(file));
        if (ManagedPath.Attributes(file) == null) return null;
        try
        {
            using var stream = File.OpenRead(file);
            if (stream.Length > 1024 * 1024) throw new InvalidDataException("Profile control document too large.");
            return JsonSerializer.Deserialize(stream, type) ?? throw new InvalidDataException("Empty profile control document.");
        }
        catch (JsonException ex) { throw new InvalidDataException("Invalid profile control document.", ex); }
    }

    internal static void Write<T>(string path, T document, JsonTypeInfo<T> type) where T : class
    {
        ManagedPath.CheckTree(StoreMigrationPaths.Physical(path));
        ManagedPath.RejectLink(path + ".bak");
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(document, type);
        Task.Run(() => ResilientJsonStore.SaveAsync(path, bytes)).GetAwaiter().GetResult();
    }

    internal static ProfileRevision? Stamp(string root)
    {
        var stamp = Read(Path.Combine(root, StampName), ProfileJson.Default.ProfileRevision);
        if (stamp is null) return null;
        if (stamp.Format != 1) throw new ProfileVersionException("profile", stamp.Format, 1);
        if (!Guid.TryParseExact(stamp.ProfileId, "N", out _) || stamp.Revision < 0)
            throw new InvalidDataException("Invalid profile revision.");
        return stamp;
    }

    internal static void Save(string root, ProfileRevision state)
    {
        Directory.CreateDirectory(root);
        Write(Path.Combine(root, StampName), state, ProfileJson.Default.ProfileRevision);
    }
}
