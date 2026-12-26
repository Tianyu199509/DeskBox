using DeskBox.Models;
using DeskBox.Services;

namespace DeskBox.Tests;

public sealed class UpdateStorageCompatibilityTests
{
    [Theory]
    [InlineData(5, AppUpdateDownloadFailureKind.AccessDenied, "access-denied")]
    [InlineData(32, AppUpdateDownloadFailureKind.FilesInUse, "files-in-use")]
    [InlineData(33, AppUpdateDownloadFailureKind.FilesInUse, "files-in-use")]
    [InlineData(39, AppUpdateDownloadFailureKind.DiskFull, "disk-full")]
    [InlineData(112, AppUpdateDownloadFailureKind.DiskFull, "disk-full")]
    [InlineData(1295, AppUpdateDownloadFailureKind.DiskFull, "disk-full")]
    [InlineData(1117, AppUpdateDownloadFailureKind.FileSystem, "storage-failed")]
    public void StorageErrorsSurviveBothChannelsOfTheInstallerHandoff(int error, AppUpdateDownloadFailureKind kind, string outcome)
    {
        var ex = new IOException("fixture", unchecked((int)0x80070000) | error);
        var failure = AppUpdateService.DownloadStorageFailure(ex);
        var json = SettingsIpcJsonContext.Default.AppUpdateDownloadResult;
        Assert.Equal(kind, SettingsIpcPayload.Decode(SettingsIpcPayload.Encode(failure, json), json)?.FailureKind);
        int exitCode = Updater.Program.StorageExitCode(ex);
        Assert.Equal(outcome, AppUpdateService.PreflightFailure(exitCode).FailureCode);
        Assert.Equal(outcome, Updater.Program.GetIncompleteUpdateOutcome(exitCode));
        Assert.Equal(outcome, App.NormalizeUpdateInstallOutcome(outcome));
        Assert.NotEqual("Settings.Update.InstallFailedBody", Views.SettingsWindow.ResolveUpdateInstallResultDialog(outcome).BodyKey);
    }

    [Fact]
    public void LegacyWireValuesAndWrappedPathErrorsRemainDistinct()
    {
        Assert.Equal(5, (int)AppUpdateDownloadFailureKind.FileSystem);
        Assert.Equal(6, (int)AppUpdateDownloadFailureKind.Cancelled);
        Assert.Equal(8, (int)AppUpdateDownloadFailureKind.UnsafePath);
        Assert.Equal(AppUpdateDownloadFailureKind.FileSystem,
            AppUpdateService.DownloadStorageFailure(new IOException()).FailureKind);
        Assert.Equal(AppUpdateDownloadFailureKind.AccessDenied,
            AppUpdateService.DownloadStorageFailure(new UnauthorizedAccessException()).FailureKind);
        Assert.Equal(AppUpdateDownloadFailureKind.FilesInUse,
            AppUpdateService.DownloadStorageFailure(new ManagedPathException("fixture",
                new System.ComponentModel.Win32Exception(32))).FailureKind);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EachSetupGetsItsOwnWritableLogWithoutDestroyingPreviouslyCollectedEvidence(bool conflictIsDirectory)
    {
        var root = Directory.CreateTempSubdirectory("DB785-log");
        try
        {
            string setup = Path.Combine(root.CreateSubdirectory("1.6.6").FullName, "setup.exe");
            string legacy = Path.Combine(root.FullName, "installer-1.6.6.log");
            if (conflictIsDirectory) Directory.CreateDirectory(legacy);
            else File.WriteAllText(legacy, "old");
            string first, second;
            using (var reservation = new Updater.InstallerLogReservation(setup))
            {
                first = reservation.LogPath;
                Assert.NotEqual(legacy, first);
                Assert.True(File.Exists(first));
                Assert.False(Updater.InstallerLogReservation.HasOutput(first));
                Assert.ThrowsAny<IOException>(() => File.WriteAllText(first, "other"));
                reservation.Validate();
                using var other = new Updater.InstallerLogReservation(setup);
                second = other.LogPath;
                Assert.NotEqual(first, second);
            }
            File.WriteAllText(first, "inno");
            Assert.True(Updater.InstallerLogReservation.HasOutput(first));
            Assert.False(Updater.InstallerLogReservation.HasOutput(second));
            var service = new AppUpdateService(updateRootPath: root.FullName);
            service.PruneStaleInstallerDirectories("1.6.5");
            Assert.True(File.Exists(first));
            service.PruneStaleInstallerDirectories("1.6.6");
            Assert.True(File.Exists(first));
            if (conflictIsDirectory) Assert.True(Directory.Exists(legacy));
            else Assert.Equal("old", File.ReadAllText(legacy));
            service.PruneStaleInstallerDirectories("1.6.7");
            Assert.False(File.Exists(first));
        }
        finally { root.Delete(true); }
    }
}
