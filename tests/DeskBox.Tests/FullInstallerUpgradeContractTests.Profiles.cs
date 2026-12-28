using System.Diagnostics;
using System.Text;

namespace DeskBox.Tests;

public sealed partial class FullInstallerUpgradeContractTests
{
    // Run the same Pascal code as Setup. Only registry path constants are
    // redirected to a disposable HKCU key. Never install an app or run its UI.
    [InnoTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task ProfileOwnership_IsIndependentOfSigningAndProtectsExistingProfiles(bool signed, bool isolated)
    {
        string target = Directory.CreateDirectory(Path.Combine(_tempRoot, "Legacy App")).FullName;
        await CompileFixtureAsync(Path.Combine(target, "DeskBox.exe"), "1.6.2.0", "x64");
        string scripts = Path.Combine(_tempRoot, "includes");
        Directory.CreateDirectory(scripts);
        string key = @"Software\DeskBoxProfileProbe\" + Guid.NewGuid().ToString("N");
        foreach (string file in new[] { "DeskBox.Installation.iss", "DeskBox.InstallProfiles.iss",
                     "DeskBox.ProxySelfTest.iss", "DeskBox.Update.iss" })
        {
            var contents = File.ReadAllText(TestPaths.FromRepository("installer/" + file));
            if (file == "DeskBox.Installation.iss")
            {
                contents = contents.Replace(@"Software\DeskBox\DirectInstall", key + @"\marker")
                    .Replace(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\{5E052824-3456-427E-9759-3BCAE078A1D3}_is1", key + @"\uninstall")
                    .Replace(@"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\{5E052824-3456-427E-9759-3BCAE078A1D3}_is1", key + @"\wow");
                Assert.Contains($"DeskBoxInstallStateKey = '{key}\\marker';", contents);
                Assert.Contains($"DeskBoxUninstallKey = '{key}\\uninstall';", contents);
            }
            await File.WriteAllTextAsync(Path.Combine(scripts, file), contents, new UTF8Encoding(true));
        }

        string script = Path.Combine(_tempRoot, "profiles.iss");
        string status = Path.Combine(_tempRoot, "result.txt");
        string mode = signed ? "Default" : "Manual";
        string requested = isolated ? "Independent" : "Direct";
        await File.WriteAllTextAsync(script, $$"""
            #define MyAppExeName "DeskBox.exe"
            #define DeskBoxInstallerPeMachineHex "$8664"
            {{(signed ? "#define DeskBoxUseSignTool 1" : "")}}
            {{(isolated ? "#define DeskBoxIsolatedProfile 1" : "")}}
            [Setup]
            AppName=DeskBoxProfileProbe
            AppId=DeskBoxProfileProbe-{{Guid.NewGuid():N}}
            AppVersion=1.6.5
            VersionInfoVersion=1.6.5.0
            PrivilegesRequired=lowest
            CreateUninstallRegKey=no
            Uninstallable=no
            UsePreviousAppDir=no
            DefaultDirName={{target}}
            OutputDir={{_tempRoot}}
            OutputBaseFilename=ProfileProbe
            #include "{{scripts}}\DeskBox.Installation.iss"
            [Code]
            function Check: string;
            var
              Path, Before: string;
              MS, LS: Cardinal;
            begin
              Path := '{{target.Replace("'", "''")}}';
              Result := 'invalid';
              if not SelectRequestedOwner then Exit;
              if HasInstallerCmdArg('/COMMANDONLY') then
              begin
                Result := PlannedInstallOwner;
                Exit;
              end;
              Result := 'key guard';
              if DeskBoxInstallStateKey <> '{{key}}\marker' then Exit;
              if DeskBoxUninstallKey <> '{{key}}\uninstall' then Exit;
              Result := 'unregistered';
              if ValidOwnerForTarget(Path, False) then Exit;
              Result := 'package';
              if (PlannedInstallOwner <> '{{requested}}') or
                 (DeskBoxInstallUpdateMode('') <> '{{mode}}') then Exit;
              Result := 'legacy';
              if not RegWriteStringValue(HKEY_CURRENT_USER, DeskBoxUninstallKey, 'InstallLocation', Path + '\') then Exit;
              if ValidOwnerForTarget(Path, False) <> (PlannedInstallOwner = 'Direct') then Exit;
              if ValidOwnerForTarget(Path, True) <> ((PlannedInstallOwner = 'Direct') and ('{{mode}}' = 'Default')) then Exit;
              if not InspectManualVersion(Path) then Exit;
              Result := 'stale marker';
              RegWriteStringValue(HKEY_CURRENT_USER, DeskBoxInstallStateKey, 'InstallLocation', Path + '-elsewhere');
              RegWriteStringValue(HKEY_CURRENT_USER, DeskBoxInstallStateKey, 'InstallOwner', 'Independent');
              if ReadDeskBoxOwner(Path) <> '' then Exit;
              RegWriteStringValue(HKEY_CURRENT_USER, DeskBoxInstallStateKey, 'InstallLocation', Path);
              Before := InstallProfileState(Path);
              Result := 'no silent switch';
              PlannedInstallOwner := 'Direct';
              if ConfirmIndependentUpgrade(Path) or ValidOwnerForTarget(Path, True) or ValidOwnerForTarget(Path, False) then Exit;
              if not MayUseRegisteredProfile('Independent', 'Direct', False, True) then Exit;
              if not MayUseRegisteredProfile('Independent', 'Independent', False, False) then Exit;
              if MayUseRegisteredProfile('Direct', 'Independent', False, True) then Exit;
              Result := 'manual and managed';
              RegWriteStringValue(HKEY_CURRENT_USER, DeskBoxInstallStateKey, 'InstallOwner', 'Direct');
              if (InstallProfileState(Path) = Before) or not ValidOwnerForTarget(Path, False) then Exit;
              if MayUseRegisteredProfile('WinGet', 'Direct', False, True) then Exit;
              if MayUseRegisteredProfile('Scoop', 'Direct', False, True) then Exit;
              if not MayUseRegisteredProfile('WinGet', 'WinGet', False, False) then Exit;
              if not MayUseRegisteredProfile('Scoop', 'Scoop', False, False) then Exit;
              if MayUseRegisteredProfile('Future', 'Direct', False, False) then Exit;
              if MayUseRegisteredProfile('Direct', 'WinGet', True, False) then Exit;
              Result := 'rollback';
              RegWriteStringValue(HKEY_CURRENT_USER, DeskBoxInstallStateKey, 'InstallOwner', 'Rollback');
              if InspectManualVersion(Path) or ValidOwnerForTarget(Path, True) then Exit;
              RegWriteStringValue(HKEY_CURRENT_USER, DeskBoxInstallStateKey, 'RollbackFloor', '0001000600060000');
              if InspectManualVersion(Path) then Exit;
              RegWriteStringValue(HKEY_CURRENT_USER, DeskBoxInstallStateKey, 'RollbackFloor', '0001000600050000');
              if not InspectManualVersion(Path) or (BaseInstallOwner(Path) <> 'DIRECT') then Exit;
              RegWriteStringValue(HKEY_CURRENT_USER, DeskBoxInstallStateKey, 'RollbackFrom', 'Independent');
              if not ConfirmIndependentUpgrade(Path) or (PlannedInstallOwner <> 'Independent') then Exit;
              MS := $00010006;
              LS := $00070001;
              if not ApplyRollbackFloor('0001000600050000', MS, LS) or (LS <> $00070001) then Exit;
              if ApplyRollbackFloor('00010006notvalid', MS, LS) then Exit;
              if ApplyRollbackFloor('0000000000000000', MS, LS) then Exit;
              if not ApplyRollbackFloor('00010006ffff0001', MS, LS) or (LS <> $FFFF0001) then Exit;
              Result := 'ok';
            end;

            function InitializeSetup: Boolean;
            var
              Report: string;
            begin
              Result := False;
              try
                Report := Check;
                SaveStringToFile('{{status.Replace("'", "''")}}', Report, False);
              finally
                RegDeleteKeyIncludingSubkeys(HKEY_CURRENT_USER, '{{key}}');
              end;
            end;
            """, new UTF8Encoding(true));

        await CompileAsync(FindInnoCompiler()!, ["/Q", script]);
        async Task Probe(string expected, params string[] args)
        {
            if (File.Exists(status)) File.Delete(status);
            var start = new ProcessStartInfo(Path.Combine(_tempRoot, "ProfileProbe.exe"))
            {
                UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden
            };
            start.ArgumentList.Add("/VERYSILENT");
            start.ArgumentList.Add("/SUPPRESSMSGBOXES");
            foreach (var arg in args) start.ArgumentList.Add(arg);
            using var process = Process.Start(start)!;
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal(expected, await File.ReadAllTextAsync(status));
        }
        await Probe("ok");
        await Probe("Independent", "/COMMANDONLY", "/DESKBOXOWNER=INDEPENDENT");
        await Probe("invalid", "/COMMANDONLY", "/DESKBOXOWNER=INDEPENDENT", "/DESKBOXOWNER=DIRECT");
        await Probe("invalid", "/COMMANDONLY", "/DESKBOXOWNER=UNKNOWN");
        await Probe("invalid", "/COMMANDONLY", "/DESKBOXOWNER=INDEPENDENT", "/MIGRATEPERUSER");
        await Probe(isolated ? "invalid" : "WinGet", "/COMMANDONLY", "/DESKBOXOWNER=WINGET");
    }
}
