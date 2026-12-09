using DeskBox.Models;
using DeskBox.Services;

namespace DeskBox.Tests;

/// <summary>
/// <see cref="BackupRestoreActions.DeleteTemporaryDownload"/> is reachable
/// over the settings-host IPC pipe with a caller-supplied path. It must only
/// remove a directory the same instance handed to DownloadSnapshotAsync —
/// an unknown path used to be deleted recursively wherever it pointed.
/// </summary>
public sealed class BackupRestoreActionsDownloadGuardTests : IDisposable
{
    private const string SnapshotName = "DeskBox-CloudBackup-20260910T110000Z-abcd1234.zip";

    private readonly string _tempRoot;
    private readonly string _appDataRoot;

    public BackupRestoreActionsDownloadGuardTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "DeskBox.Tests", Guid.NewGuid().ToString("N"));
        _appDataRoot = Directory.CreateDirectory(Path.Combine(_tempRoot, "app-data")).FullName;
    }

    [Fact]
    public async Task DeleteTemporaryDownload_NeverRegisteredDirectory_IsLeftAlone()
    {
        string userFolder = Directory.CreateDirectory(Path.Combine(_tempRoot, "user-folder")).FullName;
        string keepPath = Path.Combine(userFolder, "important.txt");
        await File.WriteAllTextAsync(keepPath, "keep");
        string nested = Directory.CreateDirectory(Path.Combine(userFolder, "nested")).FullName;
        await File.WriteAllTextAsync(Path.Combine(nested, "data.bin"), "payload");
        BackupRestoreActions actions = CreateActions(new StubCloudBackupTransport(), out _);

        actions.DeleteTemporaryDownload(userFolder);
        // The parent of every download folder and the app root itself must
        // be just as untouchable as an unrelated user folder.
        actions.DeleteTemporaryDownload(_tempRoot);
        actions.DeleteTemporaryDownload(_appDataRoot);
        actions.DeleteTemporaryDownload(null);
        actions.DeleteTemporaryDownload(string.Empty);
        actions.DeleteTemporaryDownload("   ");
        actions.DeleteTemporaryDownload("\"not a path\"");
        actions.DeleteTemporaryDownload(Path.Combine(_tempRoot, "missing-download"));

        Assert.True(File.Exists(keepPath));
        Assert.True(File.Exists(Path.Combine(nested, "data.bin")));
        Assert.True(Directory.Exists(_appDataRoot));
    }

    [Fact]
    public async Task DeleteTemporaryDownload_RegisteredDownloadDirectory_IsRemovedOnce()
    {
        var transport = new StubCloudBackupTransport();
        transport.Files[$"DeskBox/backups/{SnapshotName}"] = [1, 2, 3];
        BackupRestoreActions actions = CreateActions(transport, out CloudBackupOptions options);
        string directory = Path.Combine(_tempRoot, "download");

        string downloaded = await actions.DownloadSnapshotAsync(options.Endpoint, SnapshotName, directory);

        Assert.Equal(Path.Combine(directory, SnapshotName), downloaded);
        Assert.True(File.Exists(downloaded));

        actions.DeleteTemporaryDownload(directory);
        Assert.False(Directory.Exists(directory));

        // A repeated request for the same directory is a harmless no-op.
        actions.DeleteTemporaryDownload(directory);
        Assert.False(Directory.Exists(directory));
    }

    [Fact]
    public async Task DeleteTemporaryDownload_AfterStopAsync_IsAHarmlessNoOp()
    {
        var transport = new StubCloudBackupTransport();
        transport.Files[$"DeskBox/backups/{SnapshotName}"] = [1];
        BackupRestoreActions actions = CreateActions(transport, out CloudBackupOptions options);
        string directory = Path.Combine(_tempRoot, "download");
        await actions.DownloadSnapshotAsync(options.Endpoint, SnapshotName, directory);

        // StopAsync drains and removes the pending download directories itself.
        await actions.StopAsync();
        Assert.False(Directory.Exists(directory));

        // The settings host's fire-and-forget cleanup can arrive after the
        // stop; it must neither throw nor touch anything.
        actions.DeleteTemporaryDownload(directory);
        Assert.False(Directory.Exists(directory));
    }

    private BackupRestoreActions CreateActions(
        StubCloudBackupTransport transport,
        out CloudBackupOptions options)
    {
        options = new CloudBackupOptions(
            Provider: "webdav",
            ServerUrl: "https://dav.example.com/",
            RemotePath: "DeskBox/backups",
            Username: "alice",
            Scope: CloudBackupDomain.TodoData,
            RetentionCount: 5,
            IntervalMinutes: 24 * 60,
            LastSuccessUtc: DateTimeOffset.MinValue);
        var backup = new DeskBoxDataBackupService(_appDataRoot);
        var settings = new SettingsService(Path.Combine(_tempRoot, "settings"));
        var credentials = new StubCredentialStore();
        credentials.SetSecretAsync(CloudBackupSettingsPolicy.CredentialKey(options), "s3cret")
            .GetAwaiter().GetResult();
        settings.Settings.CloudBackup.CloudBackupProvider = options.Provider;
        settings.Settings.CloudBackup.CloudBackupServerUrl = options.ServerUrl;
        settings.Settings.CloudBackup.CloudBackupRemotePath = options.RemotePath;
        settings.Settings.CloudBackup.CloudBackupUsername = options.Username;
        var cloud = new CloudBackupService(backup, settings, credentials, (_, _) => transport);
        return new BackupRestoreActions(settings, cloud, backup, () => Task.CompletedTask);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private sealed class StubCredentialStore : ICredentialStore
    {
        private readonly Dictionary<string, string> _secrets = new(StringComparer.Ordinal);

        public Task<string?> GetSecretAsync(string key, CancellationToken cancellationToken = default) =>
            Task.FromResult(_secrets.TryGetValue(key, out string? value) ? value : null);

        public Task SetSecretAsync(string key, string secret, CancellationToken cancellationToken = default)
        {
            _secrets[key] = secret;
            return Task.CompletedTask;
        }

        public Task RemoveSecretAsync(string key, CancellationToken cancellationToken = default)
        {
            _secrets.Remove(key);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<string>> ListKeysAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>(_secrets.Keys.ToList());
    }

    /// <summary>In-memory remote: downloads return the stored bytes.</summary>
    private sealed class StubCloudBackupTransport : ICloudBackupTransport
    {
        internal Dictionary<string, byte[]> Files { get; } = new(StringComparer.Ordinal);

        public Task ProbeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task EnsureDirectoryAsync(string remoteDirectory, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task<IReadOnlyList<CloudBackupRemoteEntry>> ListAsync(
            string remoteDirectory,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<CloudBackupRemoteEntry>>([]);

        public Task UploadAsync(string remoteFilePath, Stream content, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("Uploads are not part of these tests.");

        public async Task DownloadAsync(string remoteFilePath, Stream destination, CancellationToken cancellationToken = default)
        {
            if (!Files.TryGetValue(remoteFilePath, out byte[]? data))
            {
                throw new CloudBackupTransportException("not found", System.Net.HttpStatusCode.NotFound);
            }

            await destination.WriteAsync(data, cancellationToken);
        }

        public Task DeleteAsync(string remoteFilePath, CancellationToken cancellationToken = default)
        {
            Files.Remove(remoteFilePath);
            return Task.CompletedTask;
        }
    }
}
