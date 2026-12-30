using System.Diagnostics;

namespace DeskBox.Tests;

public sealed partial class FullInstallerUpgradeContractTests
{
    [InnoTheory]
    [InlineData("1.6.6.0", false)]
    [InlineData("1.6.5.0", true)]
    [InlineData("1.6.2.0", true)]
    public async Task ExternalSetup_SilentDowngradeAndUnknownInstallationsAreNeverTakenOver(string currentVersion, bool allowed)
    {
        string target = Directory.CreateDirectory(Path.Combine(_tempRoot, "unregistered")).FullName;
        string fixture = Path.Combine(target, "DeskBox.exe");
        await CompileFixtureAsync(fixture, currentVersion, "x64");
        var script = Path.Combine(_tempRoot, "version.iss");
        var include = TestPaths.FromRepository("installer/DeskBox.Installation.iss");
        string status = Path.Combine(_tempRoot, "status.txt");
        await File.WriteAllTextAsync(script, $$"""
            #define MyAppExeName "DeskBox.exe"
            #define DeskBoxInstallerPeMachineHex "$8664"
            [Setup]
            AppName=DeskBoxChannelProbe
            AppId=DeskBoxChannelProbe-{{Guid.NewGuid():N}}
            AppVersion=1.6.5
            VersionInfoVersion=1.6.5.0
            PrivilegesRequired=lowest
            Uninstallable=no
            CreateUninstallRegKey=no
            UsePreviousAppDir=no
            DefaultDirName={{target}}
            OutputDir={{_tempRoot}}
            OutputBaseFilename=VersionProbe
            #include "{{include}}"
            [Code]
            function InitializeSetup: Boolean;
            var
              Path: string;
            begin
              Result := False;
              Path := '{{target.Replace("'", "''")}}';
              PlannedInstallOwner := 'Direct';
              if ValidOwnerForTarget(Path, True) or ValidOwnerForTarget(Path, False) then Exit;
              SaveStringToFile(AddBackslash(Path) + 'unins000.dat', 'unowned', False);
              if ValidOwnerForTarget(Path, True) or ValidOwnerForTarget(Path, False) then Exit;
              if not ManagedByAnotherInstaller('D:\SteamLibrary\steamapps\common\DeskBox') then Exit;
              if not ManagedByAnotherInstaller('D:\scoop\apps\deskbox\current') then Exit;
              if InspectManualVersion(Path) then
                SaveStringToFile('{{status.Replace("'", "''")}}', 'allowed', False)
              else
                SaveStringToFile('{{status.Replace("'", "''")}}', 'blocked', False);
            end;
            """, new System.Text.UTF8Encoding(true));
        await CompileAsync(FindInnoCompiler()!, ["/Q", script]);
        var start = new ProcessStartInfo(Path.Combine(_tempRoot, "VersionProbe.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden
        };
        start.ArgumentList.Add("/VERYSILENT");
        start.ArgumentList.Add("/SUPPRESSMSGBOXES");
        using var process = Process.Start(start)!;
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(allowed ? "allowed" : "blocked", await File.ReadAllTextAsync(status));
        Assert.Equal(currentVersion, FileVersionInfo.GetVersionInfo(fixture).FileVersion);
    }

    [Fact]
    public void ScopeMigrationOnlyRetiresTheSourceAfterBothProbes()
    {
        var migration = File.ReadAllText(TestPaths.FromRepository("installer/DeskBox.Migration.iss"));
        var preparing = migration[migration.IndexOf("function PrepareToInstall", StringComparison.Ordinal)..
            migration.IndexOf("procedure FinalizePendingPerUserMigration", StringComparison.Ordinal)];
        Assert.DoesNotContain("MigrateOutOldPerUserInstallation", preparing);
        Assert.DoesNotContain("RunningUnregisteredProcessPaths", preparing);
        Assert.True(migration.IndexOf("--verify-installed-payload", StringComparison.Ordinal) <
            migration.IndexOf("MigrateOutOldPerUserInstallation", StringComparison.Ordinal));
        var installation = File.ReadAllText(TestPaths.FromRepository("installer/DeskBox.Installation.iss"));
        string retire = installation[installation.IndexOf("function MigrateOutOldPerUserInstallation", StringComparison.Ordinal)..
            installation.IndexOf("procedure RestoreMigratedStartupFromState", StringComparison.Ordinal)];
        Assert.True(retire.IndexOf("if ResultCode <> 0 then", StringComparison.Ordinal) >= 0);
        Assert.True(retire.IndexOf("if (not UninstallVerified)", StringComparison.Ordinal) >= 0);
        Assert.True(retire.IndexOf("if (not UninstallVerified)", StringComparison.Ordinal) <
            retire.IndexOf("ClearOwnerCheckedCurrentUserRegistry", StringComparison.Ordinal));
        foreach (var name in new[] { "DeskBox.iss", "DeskBox.arm64.iss" })
        {
            var installer = File.ReadAllText(TestPaths.FromRepository("installer/" + name));
            Assert.Contains("ValueName: \"InstallOwner\"", installer);
            Assert.True(installer.IndexOf("VerifyInstalledThumbnailProxy;", StringComparison.Ordinal) <
                installer.IndexOf("FinalizePendingPerUserMigration;", StringComparison.Ordinal));
        }
    }
}
