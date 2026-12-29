using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using DeskBox.Models;
using DeskBox.Platform;
using DeskBox.Services;
using DeskBox.Services.Distribution;

namespace DeskBox.Tests;

public sealed class SettingsRoundTripTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("DeskBox-RoundTrip-").FullName;
    private string Data => Path.Combine(_root, "data");
    private string Primary => Path.Combine(Data, "settings.json");
    private string Extension => Path.Combine(Data, SettingsFileCompatibility.Companion);

    private async Task<SettingsService> SeedAsync()
    {
        var writer = new SettingsService(Data);
        await writer.LoadAsync();
        writer.Settings.SearchPopupAutoHide = false;
        writer.Settings.MusicSpectrumIntensity = "Soft";
        writer.Settings.MusicSourceMode = "Pinned";
        writer.Settings.MusicPinnedSourceAppId = "private-test-player";
        writer.Settings.SearchMaxResults = 50;
        writer.Settings.DesktopAutoOrganizePersonal = false;
        writer.Settings.DesktopAutoOrganizePublicShortcuts = true;
        writer.Settings.DesktopAutoOrganizationEnabled = true;
        writer.Settings.DesktopPublicShortcutsBaselineUtc = DateTimeOffset.UtcNow.AddDays(-2);
        Assert.True(await writer.SaveCheckedAsync());
        return writer;
    }

    private JsonObject Read() => JsonNode.Parse(File.ReadAllText(Primary))!.AsObject();

    // Old SettingsService serializes the complete typed graph via File.Replace
    // and overwrites .bak on every save. Do not rely on a one-save backup.
    private void OldWriter(int limit, bool? personal = null)
    {
        var doc = Read();
        Assert.Equal(22, doc["schemaVersion"]!.GetValue<int>());
        doc.Remove("settingsWriterSchema");
        foreach (var key in doc.Select(x => x.Key).Where(SettingsFileCompatibility.IsExtensionKey).ToArray())
            doc.Remove(key);
        doc["searchMaxResults"] = limit;
        if (personal.HasValue)
        {
            doc["desktopAutoOrganizationEnabled"] = personal.Value;
            doc["desktopAutoOrganizationBaselineUtc"] = personal.Value ? DateTimeOffset.UtcNow : null;
        }
        string temporary = Primary + ".next";
        File.WriteAllText(temporary, doc.ToJsonString());
        File.Replace(temporary, Primary, Primary + ".bak", true);
    }

    [Fact]
    public async Task TwoOldWritesAndTwoRoundTripsPreserveNewOptionsAndSharedEdits()
    {
        var writer = await SeedAsync();
        Assert.True(File.Exists(Extension));
        Assert.DoesNotContain("private-test-player", await File.ReadAllTextAsync(Extension));
        for (int i = 0; i < 2; i++)
        {
            var doc = Read();
            Assert.Equal(24, doc["settingsWriterSchema"]!.GetValue<int>());
            Assert.False(doc["desktopAutoOrganizationEnabled"]!.GetValue<bool>());
            Assert.True(doc["desktopAutoOrganizationMasterEnabled"]!.GetValue<bool>());
            OldWriter(100);
            OldWriter(200);
            Assert.DoesNotContain("musicSpectrumIntensity", await File.ReadAllTextAsync(Primary + ".bak"));
            var returning = new SettingsService(Data);
            await returning.LoadAsync();
            Assert.Equal(24, returning.Settings.SchemaVersion);
            Assert.False(returning.Settings.SearchPopupAutoHide);
            Assert.Equal("Soft", returning.Settings.MusicSpectrumIntensity);
            Assert.Equal("private-test-player", returning.Settings.MusicPinnedSourceAppId);
            Assert.Equal(200, returning.Settings.SearchMaxResults);
            Assert.False(returning.Settings.DesktopAutoOrganizePersonal);
            Assert.True(returning.Settings.DesktopAutoOrganizePublicShortcuts);
            Assert.True(returning.Settings.DesktopAutoOrganizationEnabled);
            Assert.True(returning.Settings.DesktopPublicShortcutsBaselineUtc > writer.Settings.DesktopPublicShortcutsBaselineUtc);
            returning.Settings.SearchMaxResults = 50;
            Assert.True(await returning.SaveCheckedAsync());
        }
    }

    [Fact]
    public async Task AnExplicitLegacyEditNeverEnablesThePublicDesktop()
    {
        await SeedAsync();
        OldWriter(100, personal: true);
        var reader = new SettingsService(Data);
        await reader.LoadAsync();
        Assert.True(reader.Settings.DesktopAutoOrganizationEnabled);
        Assert.True(reader.Settings.DesktopAutoOrganizePersonal);
        Assert.False(reader.Settings.DesktopAutoOrganizePublicShortcuts);
        Assert.False(reader.Settings.SearchPopupAutoHide);
    }

    [Fact]
    public async Task OldQaIsProjectedOnceAndIpcKeepsTheCurrentGraph()
    {
        var writer = await SeedAsync();
        var oldQa = Read();
        oldQa.Remove("settingsWriterSchema");
        oldQa["schemaVersion"] = 24;
        oldQa["musicPinnedSourceAppId"] = "settingsWriterSchema";
        oldQa["musicSpectrumIntensity"] = "Strong";
        File.WriteAllText(Primary, oldQa.ToJsonString());
        var main = new SettingsService(Data);
        await main.LoadAsync();
        Assert.Equal("Strong", main.Settings.MusicSpectrumIntensity);
        Assert.Null(main.Settings.DesktopAutoOrganizationBaselineUtc);
        Assert.Equal(22, Read()["schemaVersion"]!.GetValue<int>());
        var host = new SettingsService(Data);
        host.AdoptExternalSnapshot(main.SerializeCurrentSettings());
        Assert.Equal(24, host.Settings.SchemaVersion);
        Assert.True(await host.TryReloadFromDiskAsync());
        Assert.Equal(24, host.Settings.SchemaVersion);
        OldWriter(200);
        Assert.True(await host.TryReloadFromDiskAsync());
        Assert.Equal(24, host.Settings.SchemaVersion);
        Assert.Equal("Strong", host.Settings.MusicSpectrumIntensity);
        Assert.False(await main.ApplyExternalSnapshotAsync(File.ReadAllText(Primary)));
        Assert.False(main.ApplyExternalAppearancePreview(File.ReadAllText(Primary)));
        Assert.True(await main.ApplyExternalSnapshotAsync(host.SerializeCurrentSettings()));
        Assert.Equal(200, main.Settings.SearchMaxResults);
        Assert.Equal(24, main.Settings.SchemaVersion);
        Assert.Equal(22, Read()["schemaVersion"]!.GetValue<int>());
        var stable = await File.ReadAllBytesAsync(Primary);
        var next = new SettingsService(Data);
        await next.LoadAsync();
        Assert.Equal(stable, await File.ReadAllBytesAsync(Primary));
        Assert.Equal(0, next.SettingsFileWriteCountForTesting);
    }

    [Theory]
    [InlineData("other-profile")]
    [InlineData("different-file")]
    [InlineData("malformed")]
    [InlineData("partial")]
    [InlineData("missing-primary")]
    public async Task LocalExtensionsCannotResurrectSettingsInAnotherProfileOrRecovery(string scenario)
    {
        await SeedAsync();
        OldWriter(100);
        string path = Data;
        if (scenario == "other-profile")
        {
            path = Directory.CreateDirectory(Path.Combine(_root, "copy")).FullName;
            string primary = Path.Combine(path, "settings.json");
            File.Copy(Primary, primary);
            File.SetCreationTimeUtc(primary, File.GetCreationTimeUtc(Primary));
            File.Copy(Extension, Path.Combine(path, SettingsFileCompatibility.Companion));
        }
        if (scenario == "different-file")
            File.SetCreationTimeUtc(Primary, File.GetCreationTimeUtc(Primary).AddDays(-2));
        if (scenario == "malformed") File.WriteAllText(Extension, "invalid");
        if (scenario == "partial")
            File.WriteAllText(Primary, """{"schemaVersion":22,"desktopAutoOrganizationEnabled":false}""");
        if (scenario == "missing-primary")
        {
            File.Delete(Primary);
            File.Delete(Primary + ".bak");
        }
        var active = new SettingsService(path);
        await active.LoadAsync();
        Assert.False(active.Settings.DesktopAutoOrganizePublicShortcuts);
        Assert.NotEqual("private-test-player", active.Settings.MusicPinnedSourceAppId);
        Assert.True(await active.SaveCheckedAsync());
    }

    [Fact]
    public async Task LegacyTurningPersonalOnThenOffCannotReenablePublicOnlyScope()
    {
        await SeedAsync();
        var on = Read();
        Assert.NotNull(on["desktopAutoOrganizationBaselineUtc"]);
        OldWriter(100, personal: true);
        OldWriter(100, personal: false);
        var reader = new SettingsService(Data);
        await reader.LoadAsync();
        Assert.False(reader.Settings.DesktopAutoOrganizationEnabled);
        Assert.False(reader.Settings.DesktopAutoOrganizePublicShortcuts);
        Assert.False(reader.Settings.SearchPopupAutoHide);
    }

    [Fact]
    public async Task LockedLegacyExtensionCannotBeMistakenForDefaultSettings()
    {
        var writer = await SeedAsync();
        OldWriter(200);
        OldWriter(100);
        string before = File.ReadAllText(Primary);
        var reader = new SettingsService(Data);
        using (File.Open(Extension, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            await reader.LoadAsync();
            Assert.True(reader.LoadCommitFailed);
            Assert.False(reader.CanMutateProfile);
            Assert.False(await writer.TryReloadFromDiskAsync());
        }
        Assert.False(await reader.SaveCheckedAsync());
        Assert.Equal(before, File.ReadAllText(Primary));
        await reader.LoadAsync();
        Assert.False(reader.LoadCommitFailed);
        Assert.True(reader.CanMutateProfile);
        Assert.Equal(100, reader.Settings.SearchMaxResults);
        Assert.False(reader.Settings.SearchPopupAutoHide);
        Assert.True(reader.Settings.DesktopAutoOrganizePublicShortcuts);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TransientPrimaryConflictNeverCommitsAnEarlierBackupOrDefaults(bool withBackup)
    {
        await SeedAsync();
        if (!withBackup) File.Delete(Primary + ".bak");
        var before = File.ReadAllBytes(Primary);
        var mirror = File.ReadAllBytes(Extension);
        var reader = new SettingsService(Data);
        using (File.Open(Primary, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            await reader.LoadAsync();
        Assert.True(reader.LoadCommitFailed);
        Assert.False(await reader.SaveCheckedAsync());
        Assert.Equal(before, File.ReadAllBytes(Primary));
        Assert.Equal(mirror, File.ReadAllBytes(Extension));
        await reader.LoadAsync();
        Assert.False(reader.LoadCommitFailed);
        Assert.True(reader.Settings.DesktopAutoOrganizePublicShortcuts);
        Assert.True(await reader.SaveCheckedAsync());
    }

    [Fact]
    public async Task FailedPrimaryPublishRestoresThePriorExtension()
    {
        await SeedAsync();
        var before = File.ReadAllBytes(Extension);
        var different = SettingsCompatibilityFields.Capture(new AppSettings());
        using (var change = await SettingsFileCompatibility.PrepareAsync(Primary, different))
        {
            Assert.True(change.CanProject);
            Assert.False(File.Exists(Extension));
        }
        Assert.Equal(before, File.ReadAllBytes(Extension));
        OldWriter(100);
        var reader = new SettingsService(Data);
        await reader.LoadAsync();
        Assert.True(reader.Settings.DesktopAutoOrganizePublicShortcuts);
    }

    [Fact]
    public async Task InterruptedExtensionRetirementLeavesACompletePrimaryAfterLegacyWrites()
    {
        await SeedAsync();
        OldWriter(100);
        OldWriter(200);
        var next = SettingsCompatibilityFields.Capture(new AppSettings());
        // Snapshot the crash point without letting normal disposal restore
        // the companion. A restart must load solely from the primary.
        using var pending = await SettingsFileCompatibility.PrepareAsync(Primary, next);
        Assert.True(pending.CanProject);
        Assert.False(File.Exists(Extension));
        string recovered = Directory.CreateDirectory(Path.Combine(_root, "interrupted")).FullName;
        File.Copy(Primary, Path.Combine(recovered, "settings.json"));
        var reader = new SettingsService(recovered);
        await reader.LoadAsync();
        Assert.False(reader.LoadCommitFailed);
        Assert.Equal(200, reader.Settings.SearchMaxResults);
        Assert.False(reader.Settings.SearchPopupAutoHide);
        Assert.Equal("private-test-player", reader.Settings.MusicPinnedSourceAppId);
        Assert.True(reader.Settings.DesktopAutoOrganizePublicShortcuts);
        Assert.Null(reader.Settings.DesktopAutoOrganizationBaselineUtc);
    }

    [Fact]
    public async Task LockedExtensionCannotReplayRevokedPublicConsent()
    {
        var writer = await SeedAsync();
        writer.Settings.DesktopAutoOrganizePersonal = true;
        Assert.True(await writer.SaveCheckedAsync());
        using (File.Open(Extension, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            writer.Settings.DesktopAutoOrganizePublicShortcuts = false;
            Assert.True(await writer.SaveCheckedAsync());
            var blocked = Read();
            Assert.Equal(24, blocked["schemaVersion"]!.GetValue<int>());
            Assert.False(blocked["desktopAutoOrganizePublicShortcuts"]!.GetValue<bool>());
        }
        var next = new SettingsService(Data);
        await next.LoadAsync();
        Assert.Equal(22, Read()["schemaVersion"]!.GetValue<int>());
        OldWriter(200);
        var afterOld = new SettingsService(Data);
        await afterOld.LoadAsync();
        Assert.True(afterOld.Settings.DesktopAutoOrganizationEnabled);
        Assert.False(afterOld.Settings.DesktopAutoOrganizePublicShortcuts);
    }

    [Fact]
    public async Task UnknownWriterWithUnparseableNewValuesCannotBeRolledBackToTheBackup()
    {
        await SeedAsync();
        var raw = Read();
        raw["settingsWriterSchema"] = 25;
        raw["searchMaxResults"] = new JsonObject();
        string bytes = raw.ToJsonString();
        File.WriteAllText(Primary, bytes);
        var reader = new SettingsService(Data);
        await reader.LoadAsync();
        Assert.Equal(25, reader.Settings.SchemaVersion);
        Assert.False(await reader.SaveCheckedAsync());
        Assert.Equal(bytes, File.ReadAllText(Primary));
    }

    [Fact]
    public async Task NewerWriterRefusesAllMutationsAndCrossChannelImports()
    {
        var previous = await SeedAsync();
        var doc = Read();
        doc["settingsWriterSchema"] = 99;
        string future = doc.ToJsonString();
        File.WriteAllText(Primary, future);
        Assert.Throws<ProfileVersionException>(() => ProfileCompatibility.RequireSupported(Data));
        Assert.False(await previous.TryReloadFromDiskAsync());
        var reader = new SettingsService(Data);
        await reader.LoadAsync();
        Assert.Equal(99, reader.Settings.SchemaVersion);
        Assert.False(await reader.ApplyExternalSnapshotAsync(previous.SerializeCurrentSettings()));
        Assert.False(reader.ApplyExternalAppearancePreview(previous.SerializeCurrentSettings()));
        Assert.False(await reader.SaveCheckedAsync());
        Assert.Equal(future, File.ReadAllText(Primary));
    }

    [Fact]
    public async Task LegacyHandoffRecoversOnlyVerifiedSourceFieldsBeforeRebasing()
    {
        await SeedAsync();
        OldWriter(100);
        OldWriter(200);
        byte[] original = File.ReadAllBytes(Primary);
        string destination = Path.Combine(_root, "store");
        string staged = Path.Combine(_root, "stage");
        StoreProfileUpgrade.PrepareTransfer(Data, staged, Path.Combine(destination, "data"), null, null);
        Assert.Equal(original, File.ReadAllBytes(Primary));
        var imported = new SettingsService(staged);
        await imported.LoadAsync();
        Assert.Equal(200, imported.Settings.SearchMaxResults);
        Assert.False(imported.Settings.SearchPopupAutoHide);
        Assert.Equal("private-test-player", imported.Settings.MusicPinnedSourceAppId);
        Assert.True(imported.Settings.DesktopAutoOrganizePublicShortcuts);
        Assert.Null(imported.Settings.DesktopAutoOrganizationBaselineUtc);
    }

    [Fact]
    public async Task ReconnectingVerifiedDataFolderAfterLegacyWritesPreservesNewPreferences()
    {
        await SeedAsync();
        OldWriter(100);
        OldWriter(200);
        ProfileDocuments.Save(_root, ProfileFingerprint.Observe(_root) with { OwnerSid = ChannelRegistry.UserSid });
        ProfileTransfer.Reconnect(_root, static (_, _) => { });
        var reader = new SettingsService(Data);
        await reader.LoadAsync();
        Assert.False(reader.LoadCommitFailed);
        Assert.Equal(200, reader.Settings.SearchMaxResults);
        Assert.False(reader.Settings.SearchPopupAutoHide);
        Assert.Equal("private-test-player", reader.Settings.MusicPinnedSourceAppId);
        Assert.True(reader.Settings.DesktopAutoOrganizePublicShortcuts);
        Assert.Null(reader.Settings.DesktopAutoOrganizationBaselineUtc);
    }

    [Fact]
    public async Task LocalBackupOfLegacyRewriteContainsTheOptionsNotTheMachineBoundExtension()
    {
        await SeedAsync();
        OldWriter(100);
        OldWriter(200);
        var bytes = File.ReadAllBytes(Primary);
        var backups = new DeskBoxDataBackupService(_root, _root + "-recovery");
        var file = Assert.IsType<string>(await backups.CreateAutomaticSnapshotNowAsync());
        using var archive = ZipFile.OpenRead(file);
        Assert.Null(archive.GetEntry("data/" + SettingsFileCompatibility.Companion));
        using var stream = archive.GetEntry("data/settings.json")!.Open();
        using var doc = await JsonDocument.ParseAsync(stream);
        Assert.False(doc.RootElement.GetProperty("searchPopupAutoHide").GetBoolean());
        Assert.True(doc.RootElement.GetProperty("desktopAutoOrganizePublicShortcuts").GetBoolean());
        Assert.Equal(200, doc.RootElement.GetProperty("searchMaxResults").GetInt32());
        Assert.Equal(bytes, File.ReadAllBytes(Primary));
    }

    [Theory]
    [InlineData("automatic")]
    [InlineData("AUTOMATIC")]
    [InlineData("Pre-Restore")]
    public async Task CompatibilityFloorDoesNotBypassRestoreConsentOrPolluteProfileComparison(string kind)
    {
        await SeedAsync();
        string digest = ProfileFingerprint.Compute(Data);
        File.WriteAllText(Extension, "old-key");
        Assert.Equal(digest, ProfileFingerprint.Compute(Data));
        var backups = new DeskBoxDataBackupService(_root, _root + "-recovery");
        string path = Assert.IsType<string>(await backups.CreateAutomaticSnapshotNowAsync());
        using (var archive = ZipFile.Open(path, ZipArchiveMode.Update))
        {
            Assert.Null(archive.GetEntry("data/" + SettingsFileCompatibility.Companion));
            var entry = archive.GetEntry("manifest.json")!;
            JsonObject obj;
            using (var stream = entry.Open()) obj = JsonNode.Parse(stream)!.AsObject();
            Assert.True(obj.Remove("localDesktopApproval"));
            obj["kind"] = kind;
            entry.Delete();
            using var writer = new StreamWriter(archive.CreateEntry("manifest.json").Open());
            writer.Write(obj.ToJsonString());
        }
        await backups.PrepareRestoreAsync(path);
        Assert.True(await backups.ConfirmPendingFullRestoreAsync());
        Assert.True((await backups.ApplyPendingRestoreAsync()).Succeeded);
        var reader = new SettingsService(Data);
        await reader.LoadAsync();
        Assert.False(reader.Settings.DesktopAutoOrganizationEnabled);
        Assert.False(reader.Settings.DesktopAutoOrganizePublicShortcuts);
        Assert.False(reader.Settings.SearchPopupAutoHide);
    }

    public void Dispose()
    {
        Directory.Delete(_root, true);
        if (Directory.Exists(_root + "-recovery")) Directory.Delete(_root + "-recovery", true);
    }
}
