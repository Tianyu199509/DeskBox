using DeskBox.Services;
using DeskBox.Services.Distribution;

namespace DeskBox.Tests;

public sealed class InstalledProfileTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("deskbox-profile-contract-").FullName;
    private string Local => Path.Combine(_root, "local");
    private string DirectoryName => Path.Combine(_root, "Programs", "DeskBox");

    private DeskBoxDataPathService Paths(InstallationIdentity install) =>
        new(install.ProfileOverride(Local), false, Local, _root, deferStoreMigration: true,
            useBootstrapStore: !install.IsIndependent, allowRegistrySelfHeal: false);

    [Theory]
    [InlineData(null, null, true, false)]
    [InlineData("", null, true, false)]
    [InlineData("Direct", "Manual", false, false)]
    [InlineData("direct", "Default", true, false)]
    [InlineData("DIRECT", "future update policy", false, false)]
    [InlineData("WinGet", "Default", false, false)]
    [InlineData("Scoop", "Manual", false, false)]
    [InlineData("Independent", "Default", false, true)]
    [InlineData("Rollback", "Default", false, true)]
    [InlineData("Unknown", "Default", false, true)]
    [InlineData(42, null, false, true)]
    public void SigningAndOwnerAreSeparatePolicies(object? owner, object? mode, bool update, bool independent)
    {
        foreach (var scope in new[] { InstallScope.CurrentUser, InstallScope.AllUsers })
        {
            var install = InstallationIdentity.FromRegistration(DirectoryName, scope, "x64", "1", owner, mode);
            Assert.Equal(update, install.CanSelfUpdate);
            Assert.Equal(independent, install.IsIndependent);
            Assert.Equal(independent, Paths(install).IsDevelopmentRoot);
            if (!independent) Assert.Equal(Path.Combine(Local, "DeskBox"), Paths(install).RootPath);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RegisteredUpgradeKeepsLayoutAcrossSignatureScopeArchitectureAndRollback(bool custom)
    {
        string regular = Path.Combine(Local, "DeskBox");
        string root = custom ? Path.Combine(_root, "moved") : regular;
        string data = Directory.CreateDirectory(Path.Combine(root, "data")).FullName;
        if (custom) AppDataRootBootstrapStore.SaveCustomRoot(false, Local, _root, root, regular, false);
        const string layout = """
            {"schemaVersion":3,"layout":{"widgets":[{"id":"192fde50-6cbd-40e6-b662-dffc5e268ceb","name":"kept","widgetKind":"File"}]}}
            """;
        File.WriteAllText(Path.Combine(data, "settings.json"),
            """{"schemaVersion":22,"hasCompletedOnboarding":true,"lastRunVersion":"1.6.2"}""");
        File.WriteAllText(Path.Combine(data, "widget-layout.json"), layout);
        var legacy = InstallationIdentity.FromRegistration(DirectoryName, InstallScope.CurrentUser,
            "x64", "1.6.2", null, null);
        var signed = InstallationIdentity.FromRegistration(Path.Combine(_root, "all-users", "DeskBox"),
            InstallScope.AllUsers, "ARM64", "1.6.5", "Direct", "Default");
        var manual = signed with { ManualUpdatesOnly = true };
        var independent = signed with { Owner = InstallOwner.Independent };
        var rollback = signed with { Owner = InstallOwner.Rollback };
        var testing = Paths(independent);
        var older = Paths(rollback);
        Assert.NotEqual(testing.RootPath, older.RootPath);
        Assert.Null(Paths(signed).IsolatedStorageDefault);
        Assert.Equal(Path.Combine(testing.RootPath, "storage", "DeskBox"), testing.IsolatedStorageDefault);
        Assert.NotEqual(testing.IsolatedStorageDefault, older.IsolatedStorageDefault);
        Assert.NotEqual(testing.RecoveryDirectory, Paths(signed).RecoveryDirectory);
        Assert.NotEqual(testing.InstanceScope, Paths(signed).InstanceScope);
        Assert.NotEqual(testing.RootPath, Paths(independent with { Directory = DirectoryName }).RootPath);
        Assert.Equal(testing.RootPath, Paths(independent with { Build = "next" }).RootPath);
        Directory.CreateDirectory(testing.DataDirectory);
        File.WriteAllText(Path.Combine(testing.DataDirectory, "settings.json"), """{"schemaVersion":999}""");
        Assert.Throws<ProfileVersionException>(() => ProfileCompatibility.RequireSupported(testing.DataDirectory));
        foreach (var install in new[] { legacy, signed, manual, signed })
        {
            var paths = Paths(install);
            Assert.Equal(root, paths.RootPath);
            Assert.Equal(custom, paths.IsCustomUserDataRoot);
            ProfileCompatibility.RequireSupported(paths.DataDirectory);
            var service = new SettingsService(paths.DataDirectory);
            await service.LoadAsync();
            Assert.True(service.Settings.HasCompletedOnboarding);
            Assert.Contains(service.Settings.WidgetLayout.Widgets, w => w.Name == "kept");
        }
        Assert.False(Directory.Exists(older.DataDirectory));
        Assert.Equal("""{"schemaVersion":999}""", File.ReadAllText(Path.Combine(testing.DataDirectory, "settings.json")));
    }

    [Fact]
    public void BadCustomRootAndFutureLayoutDoNotFallBackToAnEmptyProfile()
    {
        string normal = Directory.CreateDirectory(Path.Combine(Local, "DeskBox")).FullName;
        File.WriteAllText(Path.Combine(normal, AppDataRootBootstrapStore.BootstrapFileName), "{");
        var install = InstallationIdentity.FromRegistration(DirectoryName, InstallScope.CurrentUser,
            "x64", "1.6.5", "Direct", "Manual");
        Assert.True(Paths(install).IsConfiguredCustomRootUnavailable);
        Assert.False(Directory.Exists(Path.Combine(normal, "data")));
        var data = Directory.CreateDirectory(Path.Combine(_root, "future", "data")).FullName;
        File.WriteAllText(Path.Combine(data, "settings.json"), """{"schemaVersion":22}""");
        string layout = Path.Combine(data, "widget-layout.json");
        File.WriteAllText(layout, """{"schemaVersion":999}""");
        Assert.Throws<ProfileVersionException>(() => ProfileCompatibility.RequireSupported(data));
        Assert.Equal("""{"schemaVersion":999}""", File.ReadAllText(layout));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
