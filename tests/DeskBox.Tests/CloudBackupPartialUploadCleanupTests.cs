using System.Net;
using System.Text;
using DeskBox.Contracts;
using DeskBox.Services;
using Xunit;

namespace DeskBox.Tests;

/// <summary>
/// Cleanup of a failed cloud-backup PUT (deep review R15, extended): a PUT that
/// does not run to a server answer — caller cancellation, but also a transport
/// timeout, a dropped connection or a non-2xx answer — can leave a half-written
/// file on the server whose timestamped name still sorts as the NEWEST snapshot,
/// so the restore picker would offer it first. Every failed PUT must take the
/// same best-effort delete of exactly the path it was writing; older snapshots
/// stay untouched and the run is still reported as a failure.
/// </summary>
public sealed class CloudBackupPartialUploadCleanupTests : IDisposable
{
    private const string OlderSnapshot =
        "DeskBox/backups/DeskBox-CloudBackup-20000101T000000Z-olderdev.zip";

    private readonly string _tempRoot;
    private readonly string _appDataRoot;

    public CloudBackupPartialUploadCleanupTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "DeskBox.Tests", Guid.NewGuid().ToString("N"));
        _appDataRoot = Directory.CreateDirectory(Path.Combine(_tempRoot, "app-data")).FullName;
    }

    [Theory]
    [InlineData("timeout", false)]
    [InlineData("timeout", true)]
    [InlineData("network", false)]
    [InlineData("network", true)]
    [InlineData("server-error", false)]
    [InlineData("server-error", true)]
    public async Task FailedPut_RemovesItsPartialRemoteFile_AndStaysAFailure(
        string failure, bool scheduled)
    {
        SeedTodoData();
        var transport = new FailingUploadTransport(failure);
        transport.Files[OlderSnapshot] = [0x50, 0x4B, 0x05, 0x06];
        (CloudBackupService service, SettingsService settings) = await CreateServiceAsync(transport);
        service.UpdateOptions(ConfiguredOptions());
        var events = new List<CloudBackupRunCompletedInfo>();
        service.BackupRunCompleted += events.Add;

        if (scheduled)
        {
            CloudBackupRunResult result = await service.RunScheduledIfDueAsync();
            Assert.True(result.Failed);
            Assert.False(result.Uploaded);
        }
        else
        {
            // The upload error is the one that surfaces — never swapped for
            // or hidden behind a cleanup problem.
            Exception thrown = await CaptureExceptionAsync(() => service.RunBackupNowAsync());
            Assert.Same(transport.UploadFailure, thrown);
        }

        string uploadedPath = Assert.Single(transport.UploadedPaths);
        Assert.StartsWith(
            "DeskBox/backups/" + CloudBackupService.SnapshotFilePrefix,
            uploadedPath,
            StringComparison.Ordinal);
        Assert.Equal(new[] { uploadedPath }, transport.DeletedPaths);

        // The half-written file is gone; the pre-existing snapshot survives.
        Assert.False(transport.Files.ContainsKey(uploadedPath));
        Assert.True(transport.Files.ContainsKey(OlderSnapshot));

        Assert.True(settings.Settings.CloudBackup.CloudBackupLastFailureUtcTicks > 0);
        Assert.Equal(0, settings.Settings.CloudBackup.CloudBackupLastSuccessUtcTicks);
        CloudBackupRunCompletedInfo completed = Assert.Single(events);
        Assert.False(completed.Uploaded);
        Assert.Equal(scheduled, completed.WasScheduled);
    }

    [Fact]
    public async Task FailedPut_WhenCleanupAlsoFails_StillReportsTheUploadError()
    {
        SeedTodoData();
        var transport = new FailingUploadTransport("timeout") { FailCleanup = true };
        (CloudBackupService service, SettingsService settings) = await CreateServiceAsync(transport);
        service.UpdateOptions(ConfiguredOptions());

        Exception thrown = await CaptureExceptionAsync(() => service.RunBackupNowAsync());

        Assert.Same(transport.UploadFailure, thrown);
        Assert.Equal(transport.UploadedPaths.ToArray(), transport.DeletedPaths.ToArray());
        Assert.True(settings.Settings.CloudBackup.CloudBackupLastFailureUtcTicks > 0);
        Assert.Equal(0, settings.Settings.CloudBackup.CloudBackupLastSuccessUtcTicks);
    }

    [Fact]
    public async Task CallerCancellation_DuringPut_StillRemovesPartialRemoteFile_WithoutStampingAnything()
    {
        SeedTodoData();
        using var cancellation = new CancellationTokenSource();
        var transport = new FailingUploadTransport("canceled", duringUpload: cancellation.Cancel);
        (CloudBackupService service, SettingsService settings) = await CreateServiceAsync(transport);
        service.UpdateOptions(ConfiguredOptions());
        var events = new List<CloudBackupRunCompletedInfo>();
        service.BackupRunCompleted += events.Add;

        // The cleanup runs with CancellationToken.None, so it still happens
        // although the caller's token is already cancelled.
        Exception thrown = await CaptureExceptionAsync(
            () => service.RunBackupNowAsync(cancellation.Token));
        Assert.IsAssignableFrom<OperationCanceledException>(thrown);

        Assert.Equal(transport.UploadedPaths.ToArray(), transport.DeletedPaths.ToArray());
        Assert.False(transport.Files.ContainsKey(Assert.Single(transport.UploadedPaths)));
        Assert.Empty(events);
        Assert.Equal(0, settings.Settings.CloudBackup.CloudBackupLastFailureUtcTicks);
        Assert.Equal(0, settings.Settings.CloudBackup.CloudBackupLastSuccessUtcTicks);
    }

    /// <summary>
    /// End to end through the real WebDAV transport: its own transfer timeout
    /// is reported as a status-less CloudBackupTransportException (HttpClient
    /// raises TaskCanceledException when its timeout elapses and the caller's
    /// token is untouched), which the old OperationCanceledException filter
    /// never matched — so nothing deleted the partial file.
    /// </summary>
    [Fact]
    public async Task WebDavTransportTimeout_DeleteTargetsExactlyThePathThatWasBeingPut()
    {
        SeedTodoData();
        const string secret = "s3cret-App-Token-9f2a";
        var handler = new StalledPutHandler();
        var backup = new DeskBoxDataBackupService(_appDataRoot);
        var settings = new SettingsService(Path.Combine(_tempRoot, "settings"));
        var credentials = new InMemoryCredentialStore();
        await credentials.SetSecretAsync(CloudBackupSettingsPolicy.CredentialKey(ConfiguredOptions()), secret);
        var service = new CloudBackupService(
            backup, settings, credentials,
            (options, password) => new WebDavBackupTransport(
                new WebDavBackupTransport.Options(new Uri(options.ServerUrl), options.Username, password),
                handler));
        service.UpdateOptions(ConfiguredOptions());

        CloudBackupTransportException thrown =
            await Assert.ThrowsAsync<CloudBackupTransportException>(() => service.RunBackupNowAsync());

        Assert.Null(thrown.StatusCode);
        Assert.Contains("timed out", thrown.Message, StringComparison.Ordinal);
        string putUri = Assert.Single(handler.Requests.Where(r => r.Method == "PUT")).Uri;
        string deleteUri = Assert.Single(handler.Requests.Where(r => r.Method == "DELETE")).Uri;
        Assert.Equal(putUri, deleteUri);
        Assert.DoesNotContain("s3cret", putUri, StringComparison.Ordinal);
        // The failure (and the cleanup text that reaches the log) never carry the secret.
        Assert.DoesNotContain(secret, thrown.ToString(), StringComparison.Ordinal);
        Assert.True(settings.Settings.CloudBackup.CloudBackupLastFailureUtcTicks > 0);
        Assert.Equal(0, settings.Settings.CloudBackup.CloudBackupLastSuccessUtcTicks);
    }

    // ── Fixture ─────────────────────────────────────────────────────────

    /// <summary>Returns the exception the operation threw, or fails the
    /// test when it did not throw.</summary>
    private static async Task<Exception> CaptureExceptionAsync(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (Exception ex)
        {
            return ex;
        }

        throw new InvalidOperationException("The operation was expected to fail.");
    }

    private static CloudBackupOptions ConfiguredOptions() =>
        new(
            Provider: CloudBackupSettingsPolicy.ProviderWebDav,
            ServerUrl: "https://dav.example.com/",
            RemotePath: "DeskBox/backups",
            Username: "alice",
            Scope: CloudBackupDomain.TodoData,
            RetentionCount: CloudBackupSettingsPolicy.DefaultRetentionCount,
            IntervalMinutes: CloudBackupSettingsPolicy.DefaultIntervalMinutes,
            LastSuccessUtc: DateTimeOffset.MinValue);

    private async Task<(CloudBackupService Service, SettingsService Settings)> CreateServiceAsync(
        ICloudBackupTransport transport)
    {
        var backup = new DeskBoxDataBackupService(_appDataRoot);
        var settings = new SettingsService(Path.Combine(_tempRoot, "settings"));
        var credentials = new InMemoryCredentialStore();
        await credentials.SetSecretAsync(
            CloudBackupSettingsPolicy.CredentialKey(ConfiguredOptions()),
            "s3cret");
        var service = new CloudBackupService(backup, settings, credentials,
            (_, _) => transport);
        return (service, settings);
    }

    private void SeedTodoData()
    {
        string widgetDir = Directory.CreateDirectory(
            Path.Combine(_appDataRoot, "data", "widgets", "todo-widget")).FullName;
        File.WriteAllText(Path.Combine(widgetDir, "todo.json"),
            """[{"id":"t1","text":"ship it"}]""");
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

    /// <summary>
    /// In-memory remote standing in for a server that streams a PUT straight
    /// to its target path: the PUT stores a stub, then fails the way a
    /// timeout / a reset connection / a 5xx / a cancellation would.
    /// </summary>
    private sealed class FailingUploadTransport : ICloudBackupTransport
    {
        private readonly string _failure;
        private readonly Action? _duringUpload;
        private Exception? _uploadFailure;

        internal FailingUploadTransport(string failure, Action? duringUpload = null)
        {
            _failure = failure;
            _duringUpload = duringUpload;
        }

        internal Dictionary<string, byte[]> Files { get; } = new(StringComparer.Ordinal);
        internal List<string> UploadedPaths { get; } = [];
        internal List<string> DeletedPaths { get; } = [];
        internal bool FailCleanup { get; init; }
        internal Exception UploadFailure => _uploadFailure!;

        public Task ProbeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task EnsureDirectoryAsync(
            string remoteDirectory, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<IReadOnlyList<CloudBackupRemoteEntry>> ListAsync(
            string remoteDirectory, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<CloudBackupRemoteEntry>>([]);

        public Task UploadAsync(
            string remoteFilePath, Stream content, CancellationToken cancellationToken = default)
        {
            UploadedPaths.Add(remoteFilePath);
            Files[remoteFilePath] = [0x50, 0x4B];
            _duringUpload?.Invoke();
            if (_failure == "canceled")
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            _uploadFailure = _failure switch
            {
                // RunWithTimeoutAsync's own expiry: no HTTP status attached.
                "timeout" => new CloudBackupTransportException(
                    $"WebDAV upload timed out for '{remoteFilePath}'."),
                "network" => new HttpRequestException("simulated connection reset mid-body"),
                _ => new CloudBackupTransportException(
                    $"WebDAV upload failed for '{remoteFilePath}': HTTP 500.",
                    HttpStatusCode.InternalServerError)
            };
            throw _uploadFailure;
        }

        public Task DownloadAsync(
            string remoteFilePath, Stream destination, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("Not part of this fixture.");

        public Task DeleteAsync(string remoteFilePath, CancellationToken cancellationToken = default)
        {
            DeletedPaths.Add(remoteFilePath);
            if (FailCleanup)
            {
                throw new CloudBackupTransportException(
                    $"WebDAV delete failed for '{remoteFilePath}': access denied (HTTP 403).",
                    HttpStatusCode.Forbidden);
            }

            Files.Remove(remoteFilePath);
            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// Records every request line; the PUT fails the way HttpClient reports
    /// its own timeout, every other request succeeds minimally.
    /// </summary>
    private sealed class StalledPutHandler : HttpMessageHandler
    {
        internal List<(string Method, string Uri)> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((request.Method.Method, request.RequestUri!.AbsoluteUri));
            if (request.Method.Method == "PUT")
            {
                return Task.FromException<HttpResponseMessage>(
                    new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout."));
            }

            if (request.Method.Method == "PROPFIND")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.MultiStatus)
                {
                    Content = new StringContent(
                        "<D:multistatus xmlns:D=\"DAV:\"/>", Encoding.UTF8, "application/xml")
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
        }
    }

    private sealed class InMemoryCredentialStore : ICredentialStore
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
}
