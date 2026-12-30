using DeskBox.Services;
using DeskBox.Services.Distribution;

namespace DeskBox.Tests;

public sealed class RedirectedMigrationTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("DeskBox785-").FullName;
    private readonly List<string> _links = [];
    private string Direct => Path.Combine(_root, "Local", "DeskBox");
    private string Target => Path.Combine(_root, ".deskbox");
    private string LocalCache => Path.Combine(_root, "Packages", "Store", "LocalCache");
    private string Physical => Path.Combine(_root, "second-volume", "Packages", "Store", "LocalCache");
    private string Cache => Path.Combine(LocalCache, "Local", "DeskBox");
    private string Marker => Path.Combine(Target, ".store-cache-verified.v3.pending");
    private const string Settings = @"data\settings.json";
    private const string DirectJson = """{"schemaVersion":18}""";

    private void Link(string link, string real)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        Directory.CreateDirectory(real);
        Assert.True(TestJunction.TryCreate(link, real));
        _links.Add(link);
    }

    private static void Write(string file, string value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, value);
    }

    private ChannelMigrationOutcomeKind Migrate() => ChannelMigrationService.RunStoreStartupMigration(
        Direct, Target, Direct + "-Recovery", Target + "-recovery", true, "zh-CN",
        (_, _) => false, () => true, p => p, legacyStoreAppDataRoot: Path.Combine(_root, "DeskBox", ".appdata"),
        packageLocalCache: Path.Combine(LocalCache, "Local")).Kind;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EmptyPackageCacheOnAnotherVolumeDoesNotBlockFirstLaunch(bool hasDirect)
    {
        Link(LocalCache, Physical);
        if (hasDirect) Write(Path.Combine(Direct, Settings), DirectJson);
        Assert.Equal(hasDirect ? ChannelMigrationOutcomeKind.MigratedFromDirectToStoreInitial :
            ChannelMigrationOutcomeKind.None, Migrate());
        Assert.False(Directory.Exists(Cache));
        if (hasDirect)
        {
            Assert.Equal(DirectJson, File.ReadAllText(Path.Combine(Target, Settings)));
            Assert.Equal(DirectJson, File.ReadAllText(Path.Combine(Direct, Settings)));
        }
        Assert.Equal(ChannelMigrationOutcomeKind.None, Migrate());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CacheStillWinsAndResumesEitherVerifiedAlias(bool physicalReceipt)
    {
        Link(LocalCache, Physical);
        var path = Path.Combine(Physical, "Local", "DeskBox");
        Write(Marker, physicalReceipt ? path : Cache);
        Write(Path.Combine(Direct, Settings), DirectJson);
        string Escape(string p) => Path.Combine(p, "data", "a.png").Replace("\\", "\\\\");
        string json = "{\"schemaVersion\":17,\"imagePath\":\"" + Escape(Cache) + "\",\"filePath\":\"" + Escape(path) + "\"}";
        Write(Path.Combine(path, Settings), json);
        Write(Path.Combine(path, @"data\a.png"), "image");
        Assert.Equal(ChannelMigrationOutcomeKind.MigratedFromLegacyStoreLocalCache, Migrate());
        Assert.Equal(json.Replace(Escape(Cache), Escape(Target)).Replace(Escape(path), Escape(Target)),
            File.ReadAllText(Path.Combine(Target, Settings)));
        Assert.Equal("image", File.ReadAllText(Path.Combine(Target, @"data\a.png")));
        Assert.Equal(json, File.ReadAllText(Path.Combine(path, Settings)));
        Assert.False(File.Exists(Marker));
        Assert.Equal(ChannelMigrationOutcomeKind.None, Migrate());
    }

    [Fact]
    public void NestedJunctionCannotReplacePackageData()
    {
        Link(LocalCache, Physical);
        Link(Path.Combine(Physical, "Local", "DeskBox"), Path.Combine(_root, "outside"));
        Write(Path.Combine(_root, "outside", Settings), DirectJson);
        Write(Path.Combine(Direct, Settings), DirectJson);
        var ex = Assert.ThrowsAny<IOException>(() => Migrate());
        Assert.True(ex.Data.Contains("StoreRedirect"));
        Assert.False(Directory.Exists(Path.Combine(Target, "data")));
    }

    [Fact]
    public void PruningMustNotTraverseRedirectedUpdateRoot()
    {
        string updates = Path.Combine(_root, "DeskBox", "updates");
        string outside = Path.Combine(_root, "other");
        Link(updates, outside);
        string sentinel = Path.Combine(outside, "1.4.0", "keep.txt");
        Write(sentinel, "stay");
        new AppUpdateService(updateRootPath: updates).PruneStaleInstallerDirectories("1.6.5");
        Assert.True(File.Exists(sentinel));
    }

    [Fact]
    public void UnknownPackageRedirectionDoesNotCreateEmptyProfileOrOverwriteDirect()
    {
        Link(LocalCache, Path.Combine(_root, "unrelated"));
        Write(Path.Combine(Direct, Settings), DirectJson);
        var ex = Assert.ThrowsAny<IOException>(() => Migrate());
        Assert.Equal("LocalCache", ex.Data["StoreEntry"]);
        Assert.False(Directory.Exists(Path.Combine(Target, "data")));
        Assert.Equal(DirectJson, File.ReadAllText(Path.Combine(Direct, Settings)));
        Write(Path.Combine(Target, Settings), """{"schemaVersion":16}""");
        Assert.Equal(ChannelMigrationOutcomeKind.None, Migrate());
    }

    [Fact]
    public void RedirectionCannotClaimAnotherUsersOrPackagesCache()
    {
        const string local = @"C:\Users\test\AppData\Local";
        const string family = "DeskBox_123";
        const string sid = "S-1-5-21-42";
        const string otherVolume = @"D:\WpSystem\S-1-5-21-42\AppData\Local\Packages\DeskBox_123\LocalCache";
        Assert.True(StoreMigrationPaths.IsPackageLocation(otherVolume, local, family, sid));
        Assert.True(StoreMigrationPaths.IsPackageLocation(Path.Combine(local, "Packages", family, "LocalCache"), local, family, sid));
        Assert.False(StoreMigrationPaths.IsPackageLocation(otherVolume, local, family, sid + "2"));
        Assert.False(StoreMigrationPaths.IsPackageLocation(otherVolume, local, family + "2", sid));
        Assert.False(StoreMigrationPaths.IsPackageLocation(otherVolume.Replace("WpSystem", "other"), local, family, sid));
    }

    [Fact]
    public void PendingCacheCannotFallThroughToDirectIfSourceIsMissing()
    {
        Link(LocalCache, Physical);
        Write(Marker, Cache);
        Write(Path.Combine(Direct, Settings), DirectJson);
        var ex = Assert.ThrowsAny<IOException>(() => Migrate());
        Assert.True(ex.Data.Contains("MissingSource"));
        Assert.True(File.Exists(Marker));
        Assert.False(Directory.Exists(Path.Combine(Target, "data")));
    }

    [Fact]
    public void AppAndHelperResolveSameRelocatedProfileAndPinInstaller()
    {
        string real = Path.Combine(_root, "用户 A");
        string profile = Path.Combine(_root, "profile");
        Link(profile, real);
        string local = Path.Combine(profile, "AppData", "Local");
        string root = Directory.CreateDirectory(Path.Combine(real, "AppData", "Local", "DeskBox", "updates")).FullName;
        Assert.Equal(root, UpdatePathPolicy.FromLocalAppData(local), StringComparer.OrdinalIgnoreCase);
        Assert.Equal(root, UpdaterPlatform.UpdatePathPolicy.FromLocalAppData(local), StringComparer.OrdinalIgnoreCase);
        string exe = Path.Combine(root, "1.6.6", "setup.exe");
        Write(exe, "signed fixture");
        using var lease = new UpdatePathPolicy.DirectoryLease(Path.GetDirectoryName(exe)!);
        using var file = File.OpenRead(exe);
        UpdatePathPolicy.ConfirmFile(exe, file);
        UpdaterPlatform.UpdatePathPolicy.ConfirmFile(exe, file);
        string other = exe + ".other";
        File.Copy(exe, other);
        Assert.Throws<ManagedPathException>(() => UpdatePathPolicy.ConfirmFile(other, file));
        Assert.ThrowsAny<IOException>(() => File.WriteAllText(exe, "changed"));
        Assert.ThrowsAny<IOException>(() => Directory.Move(Path.GetDirectoryName(exe)!, root + "-moved"));
    }

    [Theory]
    [InlineData("DeskBox")]
    [InlineData(@"DeskBox\updates")]
    [InlineData(@"DeskBox\updates\1.6.6")]
    [InlineData(@"DeskBox\updates\helper")]
    public void NoManagedRedirectCanBeUsedForSetupOrHelper(string component)
    {
        string local = Path.Combine(_root, "Local");
        string root = Path.Combine(local, "DeskBox", "updates");
        string dest = Path.Combine(_root, "unrelated");
        Link(Path.Combine(local, component), dest);
        string app = Path.Combine(_root, "app");
        Write(Path.Combine(app, "DeskBox.Updater.exe"), "helper");
        if (component.EndsWith("helper"))
            Assert.Throws<ManagedPathException>(() => AppUpdateService.PrepareDetachedUpdaterHelper(app, root));
        else
        {
            string setup = Path.Combine(root, "1.6.6", "setup.exe");
            Assert.Throws<ManagedPathException>(() => UpdatePathPolicy.Installer(root, setup));
            Assert.Throws<UpdaterPlatform.ManagedPathException>(() => UpdaterPlatform.UpdatePathPolicy.Installer(root, setup));
        }
        Assert.Empty(Directory.EnumerateFileSystemEntries(dest));
    }

    [Theory]
    [InlineData(25, "unsafe-path", "Settings.Update.InstallUnsafePathBody")]
    [InlineData(26, "hash-invalid", "Settings.Update.Detail.HashMismatch")]
    [InlineData(27, "publisher-invalid", "Settings.Update.InstallPublisherInvalidBody")]
    [InlineData(28, "version-invalid", "Settings.Update.InstallVersionInvalidBody")]
    public void PreflightAndPostExitReceiptsAgree(int code, string outcome, string key)
    {
        var result = AppUpdateService.PreflightFailure(code);
        Assert.False(result.Success);
        Assert.False(result.ShutdownScheduled);
        Assert.Equal(outcome, result.FailureCode);
        var type = SettingsIpcJsonContext.Default.AppUpdateInstallResult;
        var decoded = SettingsIpcPayload.Decode(SettingsIpcPayload.Encode(result, type), type);
        Assert.Equal(outcome, decoded?.FailureCode);
        Assert.Equal(outcome, Updater.Program.GetIncompleteUpdateOutcome(code));
        Assert.Equal(outcome, App.NormalizeUpdateInstallOutcome(outcome));
        Assert.Equal(key, Views.SettingsWindow.ResolveUpdateInstallResultDialog(outcome).BodyKey);
    }

    [Fact]
    public void StorePreflightDoesNotWriteMarkersOrTouchTheRunningProfile()
    {
        var paths = new DeskBoxDataPathService(null, true, Path.Combine(_root, "Local"), _root,
            deferStoreMigration: true);
        Write(Path.Combine(Direct, Settings), DirectJson);
        ChannelMigrationService.PreflightStoreSwitch(paths, null);
        Assert.False(Directory.Exists(Target));
        Assert.Equal(DirectJson, File.ReadAllText(Path.Combine(Direct, Settings)));
        Link(Target, Path.Combine(_root, "other-profile"));
        Assert.ThrowsAny<IOException>(() => ChannelMigrationService.PreflightStoreSwitch(paths, null));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(_root, "other-profile")));
    }

    [Fact]
    public async Task DownloadRejectsRedirectedVersionBeforeNetworkOrWrites()
    {
        var root = Path.Combine(_root, "updates");
        var external = Path.Combine(_root, "external");
        Link(Path.Combine(root, "1.6.6"), external);
        var arch = AppUpdateService.CurrentInstallerArchitectureSuffix;
        var file = $"DeskBox_Setup_1.6.6_{arch}.exe";
        string partial = Path.Combine(external, file + ".tmp");
        Write(partial, "preserve");
        using var http = new HttpClient(new NoRequests());
        var service = new AppUpdateService(http, updateRootPath: root);
        var result = await service.DownloadUpdateAsync(new Models.AppUpdateManifest
        {
            SchemaVersion = 1, Version = "1.6.6", Size = 32, Sha256 = new string('A', 64),
            DownloadUrl = $"https://deskbox.fun/update/{file}"
        });
        Assert.Equal(Models.AppUpdateDownloadFailureKind.UnsafePath, result.FailureKind);
        Assert.Equal("preserve", File.ReadAllText(partial));
        Assert.False(service.IsDownloadInProgress);
        Assert.Null(service.LastDownloadedInstallerPath);
    }

    [Fact]
    public void OfficialInstallationCanUseLogicalOrPhysicalUserPathOnlyIfTheDirectoryIdMatches()
    {
        string logical = Path.Combine(_root, "Profile");
        string actual = Path.Combine(_root, "Physical");
        Link(logical, actual);
        string app = Directory.CreateDirectory(Path.Combine(actual, "Programs", "DeskBox")).FullName;
        string registered = Path.Combine(logical, "Programs", "DeskBox");
        string KnownFolder(string p) => p.Replace(logical, actual, StringComparison.OrdinalIgnoreCase);
        Assert.True(InstallationIdentity.SameInstallLocation(app, registered, KnownFolder));
        Assert.True(InstallationIdentity.SameInstallLocation(registered, app, KnownFolder));
        string different = Directory.CreateDirectory(Path.Combine(_root, "Another", "DeskBox")).FullName;
        Assert.False(InstallationIdentity.SameInstallLocation(different, registered, _ => app));
        string nested = Path.Combine(actual, "Programs", "link");
        Link(nested, app);
        Assert.False(InstallationIdentity.SameInstallLocation(app, nested, KnownFolder));
    }

    private sealed class NoRequests : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Network request before path validation");
    }

    public void Dispose()
    {
        foreach (string link in Enumerable.Reverse(_links)) Directory.Delete(link);
        Directory.Delete(_root, true);
    }
}
