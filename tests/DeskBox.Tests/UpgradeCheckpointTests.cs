using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DeskBox.Platform;
using DeskBox.Services;
using DeskBox.Services.Backup;
using DeskBox.Services.Distribution;

namespace DeskBox.Tests;

public sealed class UpgradeCheckpointTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("DeskBox-Upgrade-").FullName;
    private string Home => Path.Combine(_root, "profile");
    private string Data => Path.Combine(Home, "data");
    private string Recovery => Path.Combine(_root, "recovery");
    private DeskBoxDataBackupService Service => new(Home, Recovery);
    private const string Settings = """{"schemaVersion":23,"desktopAutoOrganizationMasterEnabled":true,"desktopAutoOrganizationEnabled":false,"desktopAutoOrganizePersonal":false,"desktopAutoOrganizePublicShortcuts":true}""";
    private const string Layout = """{"schemaVersion":3,"layout":{"widgets":[{"id":"from-old","widgetKind":"Clipboard"}]}}""";
    private const string Payload = "quick-capture/attachments/drawing.tmp";
    private string Put(string name, string value)
    {
        string path = Path.GetFullPath(Path.Combine(Data, name));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, value, new UTF8Encoding(false));
        return path;
    }

    private string Seed()
    {
        Put("settings.json", Settings);
        Put("widget-layout.json", Layout);
        Put("widgets/a/todo.json", """{"version":4,"items":[]}""");
        return Put(Payload, "first");
    }

    private async Task<string> SeedLegacyRewriteAsync()
    {
        var current = new SettingsService(Data);
        await current.LoadAsync();
        current.Settings.SearchPopupAutoHide = false;
        current.Settings.MusicSpectrumIntensity = "Soft";
        current.Settings.DesktopAutoOrganizationEnabled = true;
        current.Settings.DesktopAutoOrganizePersonal = false;
        current.Settings.DesktopAutoOrganizePublicShortcuts = true;
        Assert.True(await current.SaveCheckedAsync());
        string path = Path.Combine(Data, "settings.json");
        foreach (int limit in new[] { 100, 200 })
        {
            var doc = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
            doc.Remove(SettingsFileCompatibility.WriterKey);
            foreach (string key in doc.Select(p => p.Key).Where(SettingsFileCompatibility.IsExtensionKey).ToArray())
                doc.Remove(key);
            doc["searchMaxResults"] = limit;
            doc["unknownField"] = "settingsWriterSchema";
            File.WriteAllText(path + ".next", doc.ToJsonString());
            File.Replace(path + ".next", path, path + ".bak", true);
        }
        return path;
    }

    [Fact]
    public async Task UpgradeAfterLegacyRewrite_ArchivesCompleteSettingsAndVerifiesTheOriginalInputs()
    {
        string path = await SeedLegacyRewriteAsync();
        string extension = Path.Combine(Data, SettingsFileCompatibility.Companion);
        byte[] before = File.ReadAllBytes(path);
        byte[] proof = File.ReadAllBytes(extension);
        var service = Service;
        string checkpoint = Assert.IsType<string>(await service.CreateUpgradeCheckpointAsync());
        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.Equal(proof, File.ReadAllBytes(extension));
        using (var zip = ZipFile.OpenRead(checkpoint))
        {
            Assert.Null(zip.GetEntry("data/" + SettingsFileCompatibility.Companion));
            using var header = zip.GetEntry("manifest.json")!.Open();
            using var manifest = JsonDocument.Parse(header);
            var entry = zip.GetEntry("data/settings.json")!;
            using var payload = entry.Open();
            using var buffer = new MemoryStream();
            await payload.CopyToAsync(buffer);
            byte[] saved = buffer.ToArray();
            var row = Assert.Single(manifest.RootElement.GetProperty("files").EnumerateArray(),
                item => item.GetProperty("path").GetString() == "settings.json");
            Assert.Equal(saved.LongLength, row.GetProperty("length").GetInt64());
            Assert.Equal(Convert.ToHexString(SHA256.HashData(saved)), row.GetProperty("sha256").GetString());
            using var settings = JsonDocument.Parse(saved);
            Assert.Equal(24, settings.RootElement.GetProperty("settingsWriterSchema").GetInt32());
            Assert.Equal("settingsWriterSchema", settings.RootElement.GetProperty("unknownField").GetString());
            Assert.False(settings.RootElement.GetProperty("desktopAutoOrganizationEnabled").GetBoolean());
            Assert.True(settings.RootElement.GetProperty("desktopAutoOrganizePublicShortcuts").GetBoolean());
        }
        await service.PrepareRestoreAsync(checkpoint);
        Assert.True(await service.ConfirmPendingFullRestoreAsync());
        Assert.True((await service.ApplyPendingRestoreAsync()).Succeeded);
        var restored = new SettingsService(Data);
        await restored.LoadAsync();
        Assert.Equal(200, restored.Settings.SearchMaxResults);
        Assert.False(restored.Settings.SearchPopupAutoHide);
        Assert.Equal("Soft", restored.Settings.MusicSpectrumIntensity);
        Assert.True(restored.Settings.DesktopAutoOrganizePublicShortcuts);
        Assert.False(restored.Settings.DesktopAutoOrganizePersonal);
    }

    [Theory]
    [InlineData("settings.json", "planned")]
    [InlineData(SettingsFileCompatibility.Companion, "verified")]
    public async Task UpgradeWithProjectedSettings_RejectsChangesToEitherSource(string name, string point)
    {
        await SeedLegacyRewriteAsync();
        string path = Path.Combine(Data, name);
        var service = Service;
        await Assert.ThrowsAnyAsync<IOException>(() => service.CreateUpgradeCheckpointAsync(progress: phase =>
        {
            if (phase != point) return;
            var stamp = File.GetLastWriteTimeUtc(path);
            byte[] bytes = File.ReadAllBytes(path);
            bytes[^1] ^= 1;
            File.WriteAllBytes(path, bytes);
            File.SetLastWriteTimeUtc(path, stamp);
        }));
        Assert.Empty(Directory.GetFiles(service.PreRestoreBackupDirectory));
        Assert.False(Directory.Exists(Recovery));
    }

    [Fact]
    public async Task UpgradeUsesV2FormatPreservesAuthorityAndRestoresWithTheNormalReader()
    {
        string attachment = Seed();
        byte[] random = new byte[192 * 1024];
        new Random(1621).NextBytes(random);
        File.WriteAllBytes(attachment, random);
        Put("quick-capture/attachments/config.json.bak", "not a settings sidecar");
        Put("widgets/a/attachments/todo.json", "user data");
        Put("quick-capture/attachments/empty", "");
        Put("quick-capture/attachments/照片.png", new string('z', random.Length));
        Put("quick-capture/thumbnails/preview.png", "generated");
        Put("desktop-public-review.json", "{}");
        Put("desktop-organization-suppressions.json", "{}");
        Put("cache/image", "cached");
        Put("extra.json", "{}");
        Put("device.id", "host");
        var service = Service;
        List<string> phases = [];
        string? archive = await service.CreateUpgradeCheckpointAsync(progress: phase =>
        {
            phases.Add(phase);
            Assert.False(Directory.Exists(service.BackupSnapshotStagingDirectory));
            Assert.Empty(Directory.GetFiles(service.PreRestoreBackupDirectory, "*.zip"));
        });
        Assert.NotNull(archive);
        Assert.Equal(new[] { "planned", "written", "verified" }, phases);
        using (var zip = ZipFile.OpenRead(archive))
        {
            using var manifestStream = zip.GetEntry("manifest.json")!.Open();
            using var manifest = JsonDocument.Parse(manifestStream);
            var root = manifest.RootElement;
            Assert.Equal(2, root.GetProperty("schemaVersion").GetInt32());
            Assert.Equal("pre-restore", root.GetProperty("kind").GetString());
            Assert.False(string.IsNullOrEmpty(root.GetProperty("localDesktopApproval").GetString()));
            var files = root.GetProperty("files").EnumerateArray().ToArray();
            Assert.Equal(zip.Entries.Count - 1, files.Length);
            foreach (var f in files)
            {
                string name = f.GetProperty("path").GetString()!;
                Assert.DoesNotContain('\\', name);
                using var input = zip.GetEntry("data/" + name)!.Open();
                var digest = Convert.ToHexString(SHA256.HashData(input));
                Assert.Equal(f.GetProperty("sha256").GetString(), digest);
                Assert.Equal(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(Data, name)))), digest);
            }
            Assert.Equal(random.Length, zip.GetEntry("data/" + Payload)!.CompressedLength);
            Assert.True(zip.GetEntry("data/quick-capture/attachments/照片.png")!.CompressedLength < 4096);
            Assert.NotNull(zip.GetEntry("data/extra.json"));
            foreach (string key in new[] { "cache/image", "device.id", "quick-capture/thumbnails/preview.png",
                         "desktop-public-review.json", "desktop-organization-suppressions.json" })
                Assert.Null(zip.GetEntry("data/" + key));
        }
        Put("settings.json", """{"schemaVersion":24}""");
        Put(Payload, "after");
        var prepared = await service.PrepareRestoreAsync(archive);
        Assert.True(prepared.HasIntegrityManifest);
        Assert.True(await service.ConfirmPendingFullRestoreAsync());
        Assert.True((await service.ApplyPendingRestoreAsync()).Succeeded);
        Assert.Equal(random, File.ReadAllBytes(attachment));
        Assert.Equal("user data", File.ReadAllText(Path.Combine(Data, "widgets/a/attachments/todo.json")));
        Assert.Equal("not a settings sidecar", File.ReadAllText(Path.Combine(Data, "quick-capture/attachments/config.json.bak")));
        using var saved = JsonDocument.Parse(File.ReadAllText(Path.Combine(Data, "settings.json")));
        Assert.True(saved.RootElement.GetProperty("desktopAutoOrganizePublicShortcuts").GetBoolean());
    }

    [Theory]
    [InlineData("overwrite")]
    [InlineData("replace")]
    [InlineData("new")]
    [InlineData("missing")]
    [InlineData("settings")]
    [InlineData("sidecar")]
    public async Task RefusesChangesBeforePublishWithoutPruningOrSeedingCache(string change)
    {
        string file = Seed();
        var service = Service;
        Directory.CreateDirectory(service.PreRestoreBackupDirectory);
        for (int i = 0; i < 6; i++)
            File.WriteAllText(Path.Combine(service.PreRestoreBackupDirectory, $"DeskBox-PreRestore-{i}.zip"), "prior");
        var receipts = new UpgradeFileDigests();
        await Assert.ThrowsAnyAsync<IOException>(() => service.CreateUpgradeCheckpointAsync(receipts, progress: stage =>
        {
            if (stage != "verified") return;
            DateTime original = File.GetLastWriteTimeUtc(file);
            switch (change)
            {
                case "overwrite": File.WriteAllText(file, "other"); File.SetLastWriteTimeUtc(file, original); break;
                case "replace":
                    File.Move(file, Path.Combine(_root, "original"));
                    File.WriteAllText(file, "first");
                    File.SetLastWriteTimeUtc(file, original);
                    break;
                case "new": Put("quick-capture/attachments/new.bin", "new"); break;
                case "missing": File.Move(file, Path.Combine(_root, "moved")); break;
                case "settings": Put("settings.json", """{"schemaVersion":9000}"""); break;
                case "sidecar": Put("orphan.json.bak", "only copy"); break;
            }
        }));
        Assert.Equal(0, receipts.Count);
        Assert.Equal(6, Directory.GetFiles(service.PreRestoreBackupDirectory).Length);
        Assert.All(Directory.GetFiles(service.PreRestoreBackupDirectory), p => Assert.Equal("prior", File.ReadAllText(p)));
        Assert.False(Directory.Exists(Recovery));
        Assert.Null(ProfileDocuments.Stamp(Home));
    }

    [Theory]
    [InlineData("planned")]
    [InlineData("written")]
    [InlineData("verified")]
    public async Task CancellationRemovesOnlyThePrivateCandidateAndUnlocksTheProfile(string point)
    {
        var original = Seed();
        var service = Service;
        using var stop = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.CreateUpgradeCheckpointAsync(
            cancellationToken: stop.Token, progress: step => { if (point == step) stop.Cancel(); }));
        Assert.Equal("first", File.ReadAllText(original));
        Assert.Empty(Directory.GetFiles(service.PreRestoreBackupDirectory));
        Assert.NotNull(await service.CreateUpgradeCheckpointAsync());
        Assert.Single(Directory.GetFiles(service.PreRestoreBackupDirectory));
    }

    [Fact]
    public void LockedAttachmentPreventsUpgradeAndRetryKeepsTheExactOriginal()
    {
        string file = Seed();
        var registry = new ChannelRegistry(Path.Combine(_root, "controller"));
        using (File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        using (var session = new ProfileSession(registry, Home, AppDistributionChannel.Direct, "candidate"))
        {
            Assert.ThrowsAny<IOException>(() => session.Prepare(Recovery));
            Assert.False(session.Ready);
            Assert.Null(session.SafetySnapshot);
            Assert.Null(ProfileDocuments.Stamp(Home));
            Assert.Equal(Settings, File.ReadAllText(Path.Combine(Data, "settings.json")));
        }
        using var retry = new ProfileSession(registry, Home, AppDistributionChannel.Direct, "candidate");
        retry.Prepare(Recovery);
        using var checkpoint = ZipFile.OpenRead(retry.SafetySnapshot!);
        using var reader = new StreamReader(checkpoint.GetEntry("data/" + Payload)!.Open());
        Assert.Equal("first", reader.ReadToEnd());
    }

    [Fact]
    public async Task CacheCannotHideLaterEditsEvenWithRestoredTimestampsAndMatchingSizes()
    {
        string file = Seed();
        var cache = new UpgradeFileDigests();
        await Service.CreateUpgradeCheckpointAsync(cache);
        string original = ProfileFingerprint.Compute(Data);
        Assert.Equal(original, ProfileFingerprint.Compute(Data, cache));
        Assert.Equal(cache.Count, cache.Reused);
        DateTime stamp = File.GetLastWriteTimeUtc(file);
        File.WriteAllText(file, "other");
        File.SetLastWriteTimeUtc(file, stamp);
        Assert.Equal(ProfileFingerprint.Compute(Data), ProfileFingerprint.Compute(Data, cache));
        Assert.NotEqual(original, ProfileFingerprint.Compute(Data, cache));
        File.Move(file, Path.Combine(_root, "saved"));
        File.WriteAllText(file, "third");
        File.SetLastWriteTimeUtc(file, stamp);
        Assert.Equal(ProfileFingerprint.Compute(Data), ProfileFingerprint.Compute(Data, cache));
        Assert.Equal(cache.Count, cache.Reused);
        var weak = new UpgradeFileDigests();
        var id = FileService.TryCaptureSourceIdentity(file)!.Value;
        byte[] bogus = SHA256.HashData("bogus"u8);
        weak.Remember(Payload, new UpgradeFileVersion(id, 123, 0), bogus);
        weak.Remember(Payload, new UpgradeFileVersion(id with { FileId = default(FileService.FileId128) }, 123, 1), bogus);
        weak.Remember(Payload, new UpgradeFileVersion(id with { VolumeSerialNumber = 0 }, 123, 1), bogus);
        weak.Remember(Payload, new UpgradeFileVersion(id, 123, 1), []);
        Assert.Equal(0, weak.Count);
    }

    [Fact]
    public void WithoutAJournalTheInitialDigestStillCatchesBackdatedEdits()
    {
        string file = Seed();
        DateTime time = File.GetLastWriteTimeUtc(file);
        var item = new UpgradeCheckpointSource.Item(Payload, file, 5);
        item.Capture(default, useJournal: false);
        File.WriteAllText(file, "other");
        File.SetLastWriteTimeUtc(file, time);
        using var current = UpgradeCheckpointFileOps.OpenSource(file);
        Assert.ThrowsAny<IOException>(() => item.Seal(current, SHA256.HashData(current)));
    }

    [Theory]
    [InlineData(4)]
    [InlineData(6)]
    public void StreamingHashRejectsBothTruncationAndExcessBytes(int expected)
    {
        using var source = new MemoryStream("first"u8.ToArray());
        var rejected = Record.Exception(() => UpgradeCheckpointIo.Hash(source, expected,
            new byte[UpgradeCheckpointIo.BufferSize], default));
        Assert.True(rejected is InvalidDataException or EndOfStreamException);
    }

    [Fact]
    public async Task CorruptPrimaryPreservesSidecarsAndUnknownPayloadsBeforeRecovery()
    {
        string sample = Seed();
        Put("settings.json", "{");
        Put("settings.json.bak", Settings);
        string? raw = await Service.CreateUpgradeCheckpointAsync();
        Assert.True(Directory.Exists(raw));
        Assert.Equal("{", File.ReadAllText(Path.Combine(raw!, "settings.json")));
        Assert.Equal(Settings, File.ReadAllText(Path.Combine(raw!, "settings.json.bak")));
        Assert.Equal("first", File.ReadAllText(sample));
        Assert.Equal("first", File.ReadAllText(Path.Combine(raw!, Payload)));
    }

    [Theory]
    [InlineData("cache")]
    [InlineData("quick-capture/attachments")]
    [InlineData("widgets/b")]
    public async Task ALinkDoesNotExposeAnotherDirectoryEvenWhenNormallyExcluded(string name)
    {
        Put("settings.json", Settings);
        string folder = Path.Combine(Data, name);
        Directory.CreateDirectory(Path.GetDirectoryName(folder)!);
        var outside = Directory.CreateDirectory(Path.Combine(_root, "outside")).FullName;
        File.WriteAllText(Path.Combine(outside, "keep.txt"), "safe");
        Assert.True(TestJunction.TryCreate(folder, outside));
        try
        {
            await Assert.ThrowsAnyAsync<IOException>(() => Service.CreateUpgradeCheckpointAsync());
            Assert.Equal("safe", File.ReadAllText(Path.Combine(outside, "keep.txt")));
            Assert.False(Directory.Exists(Service.PreRestoreBackupDirectory));
        }
        finally { Directory.Delete(folder); }
    }

    [Theory]
    [InlineData("settings.json")]
    [InlineData(Payload)]
    public async Task RejectsBackdatedEditBetweenValidationAndTheFirstRead(string name)
    {
        Seed();
        var service = Service;
        string path = Path.Combine(Data, name);
        var oldTime = File.GetLastWriteTimeUtc(path);
        string replacement = name == Payload ? "other" : Settings.Replace(":23", ":99");
        await Assert.ThrowsAnyAsync<IOException>(() => service.CreateUpgradeCheckpointAsync(progress: phase =>
        {
            if (phase != "planned") return;
            Put(name, replacement);
            File.SetLastWriteTimeUtc(path, oldTime);
        }));
        Assert.Equal(replacement, File.ReadAllText(path));
        Assert.Empty(Directory.GetFiles(service.PreRestoreBackupDirectory));
        Assert.False(Directory.Exists(Recovery));
        Assert.Null(ProfileDocuments.Stamp(Home));
    }

    [Theory]
    [InlineData("payload")]
    [InlineData("header")]
    [InlineData("missing")]
    [InlineData("name")]
    [InlineData("duplicate")]
    public void ReadbackDoesNotTrustAWellFormedZipWithChangedData(string damage)
    {
        var path = Put(Payload, "first");
        var inventory = new UpgradeCheckpointSource(Data, _ => true, default);
        using (var original = UpgradeCheckpointFileOps.OpenSource(path))
            Assert.Single(inventory.Files).Seal(original, SHA256.HashData(original));
        using var archive = new MemoryStream();
        using (var zip = new ZipArchive(archive, ZipArchiveMode.Create, leaveOpen: true))
        {
            void Add(string name, string content)
            {
                using var entry = zip.CreateEntry(name).Open();
                entry.Write(Encoding.UTF8.GetBytes(content));
            }
            if (damage != "missing")
                Add("data/" + (damage == "name" ? "another" : Payload), damage == "payload" ? "other" : "first");
            if (damage == "duplicate") Add("data/" + Payload, "first");
            Add("manifest.json", damage == "header" ? "[]" : "{}");
        }
        Assert.Throws<InvalidDataException>(() => UpgradeCheckpointIo.Verify(archive, inventory, "{}"u8,
            new byte[UpgradeCheckpointIo.BufferSize], default));
    }

    [Fact]
    public async Task AnOccupiedNameCannotBeReplacedEvenAfterSuccessfulVerification()
    {
        Seed();
        var inputs = new UpgradeCheckpointSource(Data, _ => true, default);
        var cache = new UpgradeFileDigests();
        string existing = Path.Combine(_root, "reserved.zip");
        await Assert.ThrowsAnyAsync<IOException>(() => UpgradeCheckpointWriter.WriteAsync(inputs, existing,
            _ => true, stream => stream.WriteAsync("{}"u8.ToArray()).AsTask(), 1024, cache, default, phase =>
            {
                if (phase == "written")
                {
                    var candidate = Assert.Single(Directory.GetFiles(_root, ".upgrade-*.tmp"));
                    var denied = Record.Exception(() => File.WriteAllText(candidate, "collision"));
                    Assert.True(denied is UnauthorizedAccessException ||
                        denied is IOException io && (io.HResult & 0xffff) is 32 or 33);
                }
                if (phase == "verified") File.WriteAllText(existing, "prior");
            }));
        Assert.Equal(0, cache.Count);
        Assert.Equal(existing, Assert.Single(Directory.GetFiles(_root)));
        Assert.Equal("prior", File.ReadAllText(existing));
    }

    [Fact]
    public async Task OversizeEscapedManifestPreservesTheWholeTreeWithoutStartingAZip()
    {
        Seed();
        string prefix = "quick-capture/attachments/" + new string('照', 200);
        const int count = 820;
        for (int i = 0; i < count; i++) Put(prefix + i + ".dat", i.ToString());
        var service = Service;
        var cache = new UpgradeFileDigests();
        var raw = await service.CreateUpgradeCheckpointAsync(cache, progress:
            phase => Assert.Fail($"Should preflight an oversize manifest before {phase}"));
        Assert.NotNull(raw);
        Assert.StartsWith("before-repair-", Path.GetFileName(raw));
        Assert.False(Directory.Exists(service.PreRestoreBackupDirectory));
        Assert.Equal(0, cache.Count);
        Assert.Equal(count + 4, Directory.EnumerateFiles(raw, "*", SearchOption.AllDirectories).Count());
        for (int i = 0; i < count; i++)
            Assert.Equal(i.ToString(), File.ReadAllText(Path.Combine(raw, prefix + i + ".dat")));
    }

    [Fact]
    public async Task APartialRawCopyCannotBeAdvertisedAsRecovery()
    {
        Seed();
        var orphan = Put("only.json.bak", "recovery");
        using (File.Open(orphan, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            await Assert.ThrowsAnyAsync<IOException>(() => Service.CreateUpgradeCheckpointAsync());
        Assert.Empty(Directory.GetDirectories(Recovery, "before-repair-*"));
        Assert.Null(ProfileDocuments.Stamp(Home));
        string? saved = await Service.CreateUpgradeCheckpointAsync();
        Assert.Equal(saved, Assert.Single(Directory.GetDirectories(Recovery, "before-repair-*")));
        Assert.Equal("recovery", File.ReadAllText(Path.Combine(saved!, "only.json.bak")));
    }

    [Fact]
    public async Task CorruptGlanceDocumentKeepsTheOnlyUsableSidecar()
    {
        Seed();
        Put("glance/glance.json", "{");
        Put("glance/glance.json.bak", "{}");
        string? raw = await Service.CreateUpgradeCheckpointAsync();
        Assert.True(Directory.Exists(raw));
        Assert.Equal("{}", File.ReadAllText(Path.Combine(raw!, "glance/glance.json.bak")));
        Assert.Equal("{", File.ReadAllText(Path.Combine(Data, "glance/glance.json")));
    }

    [Fact]
    public async Task ANewerSplitStoreIsRejectedEvenWhenAnotherDocumentWouldTriggerRawRecovery()
    {
        Seed();
        Put("settings.json.bak", "{}");
        Put("widgets/other/todo.json", """{"version":9000}""");
        Put("only.json.bak", "recovery");
        await Assert.ThrowsAsync<ProfileVersionException>(() => Service.CreateUpgradeCheckpointAsync());
        Assert.False(Directory.Exists(Recovery));
        Assert.False(Directory.Exists(Service.PreRestoreBackupDirectory));
        Assert.Null(ProfileDocuments.Stamp(Home));
    }

    [Fact]
    public async Task StartupWaitsForWorkspaceDocsAndFingerprintsTheirCompletedContents()
    {
        Seed();
        var registry = new ChannelRegistry(Path.Combine(_root, "control"));
        using var session = new ProfileSession(registry, Home, AppDistributionChannel.Direct, "new");
        session.Prepare(Recovery);
        var settings = new SettingsService(Data);
        await settings.LoadAsync();
        string doc = Put("custom-widgets/API_REFERENCE.md", "partial");
        var publishing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task completion;
        using (var writer = new FileStream(doc, FileMode.Append, FileAccess.Write, FileShare.Read))
        {
            // Match the share mode of the in-place writer in the Win10 failure.
            var busy = Assert.ThrowsAny<IOException>(() => ProfileFingerprint.Compute(Data));
            Assert.Equal(32, busy.HResult & 0xffff);
            completion = App.CompleteStartupProfileAsync(session, settings, ChannelMigrationOutcome.None, publishing.Task);
            Assert.False(completion.IsCompleted);
            Assert.False(session.Ready);
            Assert.Null(ProfileDocuments.Stamp(Home));
            writer.Write(" and final"u8);
        }
        publishing.SetResult();
        await completion.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.True(session.Ready);
        var stamp = ProfileDocuments.Stamp(Home)!;
        Assert.Equal(ProfileFingerprint.Compute(Data), stamp.Digest);
        File.AppendAllText(doc, " changed");
        Assert.NotEqual(stamp.Digest, ProfileFingerprint.Compute(Data));
    }

    [Fact]
    public async Task StartupStillRejectsAUserAttachmentLockedAfterTheDocsFinish()
    {
        string file = Seed();
        var registry = new ChannelRegistry(Path.Combine(_root, "control"));
        using var session = new ProfileSession(registry, Home, AppDistributionChannel.Direct, "new");
        session.Prepare(Recovery);
        var settings = new SettingsService(Data);
        await settings.LoadAsync();
        using var locked = File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        await Assert.ThrowsAnyAsync<IOException>(() =>
            App.CompleteStartupProfileAsync(session, settings, ChannelMigrationOutcome.None, Task.CompletedTask));
        Assert.False(session.Ready);
        Assert.Null(ProfileDocuments.Stamp(Home));
        Assert.True(File.Exists(session.SafetySnapshot));
    }

    [Fact]
    public async Task FailedGuideReplacementKeepsOldBytesAndDoesNotPublishTheNewStamp()
    {
        string root = Path.Combine(Data, "custom-widgets");
        string agents = Put("custom-widgets/AGENTS.md", "previous agent guide");
        string claude = Put("custom-widgets/CLAUDE.md", "previous companion");
        using (File.Open(claude, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            // Replacing an open target can report ERROR_ACCESS_DENIED or
            // ERROR_SHARING_VIOLATION depending on the file system.
            var blocked = await Record.ExceptionAsync(() => CustomWidgetTemplates.EnsureAiAgentWorkspaceDocsAsync(root));
            Assert.True(blocked is UnauthorizedAccessException or IOException);
            Assert.Contains(blocked.HResult & 0xffff, new[] { 5, 32 });
            Assert.Equal("previous companion", File.ReadAllText(claude));
            Assert.Equal("previous agent guide", File.ReadAllText(agents));
            Assert.Empty(Directory.EnumerateFiles(root, "*.tmp"));
        }
        await CustomWidgetTemplates.EnsureAiAgentWorkspaceDocsAsync(root);
        Assert.Contains("deskbox-docs-stamp:", File.ReadAllText(agents));
        Assert.Equal(File.ReadAllBytes(agents), File.ReadAllBytes(claude));
        Assert.True(File.ReadAllBytes(Path.Combine(root, "API_REFERENCE.md")).AsSpan().StartsWith(Encoding.UTF8.Preamble));
        Assert.False(File.ReadAllBytes(Path.Combine(root, "SKILL.md")).AsSpan().StartsWith(Encoding.UTF8.Preamble));
        Assert.Empty(Directory.EnumerateFiles(root, "*.tmp"));
    }

    [Fact]
    public async Task CompletedSessionFingerprintsTheFinalStateAndDoesNotBackUpAgainOnRestart()
    {
        string payload = Seed();
        var registry = new ChannelRegistry(Path.Combine(_root, "control"));
        using (var session = new ProfileSession(registry, Home, AppDistributionChannel.Direct, "new"))
        {
            session.Prepare(Recovery);
            var settings = new SettingsService(Data);
            await settings.LoadAsync();
            DateTime time = File.GetLastWriteTimeUtc(payload);
            Put(Payload, "after");
            File.SetLastWriteTimeUtc(payload, time);
            session.Complete(settings, ChannelMigrationOutcome.None);
            Assert.True(session.Ready);
            Assert.Equal(ProfileFingerprint.Compute(Data), ProfileDocuments.Stamp(Home)!.Digest);
            using var archive = ZipFile.OpenRead(session.SafetySnapshot!);
            using var reader = new StreamReader(archive.GetEntry("data/" + Payload)!.Open());
            Assert.Equal("first", reader.ReadToEnd());
        }
        using var excluded = File.Open(payload, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        using var next = new ProfileSession(registry, Home, AppDistributionChannel.Direct, "new");
        next.Prepare(Recovery);
        Assert.Null(next.SafetySnapshot);
        Assert.Single(Directory.GetFiles(Service.PreRestoreBackupDirectory));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
