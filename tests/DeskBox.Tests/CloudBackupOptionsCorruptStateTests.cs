using DeskBox.Models;
using DeskBox.Services;
using Xunit;

namespace DeskBox.Tests;

/// <summary>
/// settings.json is a file and the cloud-backup slice can also arrive from an
/// external settings-host snapshot, so the persisted last-success stamp cannot
/// be assumed to be a constructible DateTimeOffset. An out-of-range value used
/// to make every options resolution throw — including the scheduled runtime's
/// refresh on each settings save. It must read as "never succeeded" instead.
/// </summary>
public sealed class CloudBackupOptionsCorruptStateTests : IDisposable
{
    // Attribute arguments must be constants: 3155378975999999999 is
    // DateTime(-Offset).MaxValue.Ticks.
    private const long MaxDateTimeTicks = 3155378975999999999L;

    private readonly string _tempRoot;
    private readonly string _appDataRoot;

    public CloudBackupOptionsCorruptStateTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "DeskBox.Tests", Guid.NewGuid().ToString("N"));
        _appDataRoot = Directory.CreateDirectory(Path.Combine(_tempRoot, "app-data")).FullName;
    }

    [Theory]
    [InlineData(long.MaxValue)]
    [InlineData(MaxDateTimeTicks + 1)]
    [InlineData(-1)]
    [InlineData(0)]
    public void GetOptions_StampOutsideTheDateTimeOffsetRange_ReadsAsNeverSucceeded(long ticks)
    {
        Assert.True(DateTimeOffset.MaxValue.Ticks == MaxDateTimeTicks);
        var settings = new AppSettings();
        settings.CloudBackup.CloudBackupTodoDataEnabled = true;
        settings.CloudBackup.CloudBackupLastSuccessUtcTicks = ticks;

        CloudBackupOptions options = CloudBackupSettingsPolicy.GetOptions(settings);

        Assert.Equal(DateTimeOffset.MinValue, options.LastSuccessUtc);
        // The rest of the slice still resolves normally.
        Assert.Equal(CloudBackupDomain.TodoData, options.Scope);
    }

    [Fact]
    public void GetOptions_InRangeStamp_IsPreservedExactly()
    {
        long[] inRange =
        [
            DateTimeOffset.MaxValue.Ticks,
            new DateTimeOffset(2026, 11, 30, 12, 10, 5, TimeSpan.Zero).Ticks,
            1
        ];

        foreach (long ticks in inRange)
        {
            var settings = new AppSettings();
            settings.CloudBackup.CloudBackupLastSuccessUtcTicks = ticks;

            CloudBackupOptions options = CloudBackupSettingsPolicy.GetOptions(settings);

            Assert.Equal(ticks, options.LastSuccessUtc.UtcTicks);
            Assert.Equal(TimeSpan.Zero, options.LastSuccessUtc.Offset);
        }
    }

    [Fact]
    public void RuntimeOptionsRefresh_WithCorruptStamp_DoesNotThrow_AndLeavesBackupDue()
    {
        var backup = new DeskBoxDataBackupService(_appDataRoot);
        var settings = new SettingsService(Path.Combine(_tempRoot, "settings"));
        settings.Settings.CloudBackup.CloudBackupProvider = CloudBackupSettingsPolicy.ProviderWebDav;
        settings.Settings.CloudBackup.CloudBackupServerUrl = "https://dav.example.com/";
        settings.Settings.CloudBackup.CloudBackupTodoDataEnabled = true;
        settings.Settings.CloudBackup.CloudBackupLastSuccessUtcTicks = long.MaxValue;
        var service = new CloudBackupService(
            backup, settings, new EmptyCredentialStore(),
            (_, _) => throw new NotSupportedException("No transport is created by a refresh."));
        var backend = new BackupBackend(settings, backup, service);

        bool changed = backend.RefreshOptions();

        Assert.True(changed);
        Assert.True(backend.CloudScheduleEnabled);
        Assert.Equal(DateTimeOffset.MinValue, service.Options.LastSuccessUtc);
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

    private sealed class EmptyCredentialStore : ICredentialStore
    {
        public Task<string?> GetSecretAsync(string key, CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>(null);

        public Task SetSecretAsync(string key, string secret, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task RemoveSecretAsync(string key, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task<IReadOnlyList<string>> ListKeysAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>([]);
    }
}
