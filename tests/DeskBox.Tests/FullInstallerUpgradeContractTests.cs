using System.Diagnostics;

namespace DeskBox.Tests;

public sealed partial class FullInstallerUpgradeContractTests : IDisposable
{
    private static readonly Lazy<InnoCleanupProbe?> s_innoProbe = new(CreateInnoCleanupProbe);

    private readonly string _tempRoot = Path.Combine(
        Path.GetTempPath(),
        "DeskBox.FullInstallerUpgrade.Tests",
        Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task ManifestCleanup_RemovesOnlyFilesOwnedByThePreviousPayload()
    {
        string installRoot = CreateInstallRoot("manifest-upgrade");
        string currentManifest = Path.Combine(_tempRoot, "current-manifest.txt");
        string previousManifest = Path.Combine(installRoot, "DeskBox.InstallManifest.txt");
        string outsideFile = WriteFile(Path.Combine(_tempRoot, "outside.txt"));
        string keepFile = WriteFile(Path.Combine(installRoot, "keep.dll"));
        string staleFile = WriteFile(Path.Combine(installRoot, "stale.dll"));
        string userFile = WriteFile(Path.Combine(installRoot, "user-note.txt"));

        File.WriteAllLines(
            currentManifest,
            ["DeskBox.exe", "DeskBox.InstallManifest.txt", "KEEP.dll"]);
        File.WriteAllLines(
            previousManifest,
            [
                "DeskBox.exe",
                "DeskBox.InstallManifest.txt",
                "keep.dll",
                "stale.dll",
                "../outside.txt"
            ]);

        CleanupResult result = await RunCleanupAsync(
            installRoot,
            currentManifest,
            previousManifest);

        Assert.True(result.ExitCode == 0, result.ToString());
        Assert.True(File.Exists(keepFile));
        Assert.False(File.Exists(staleFile));
        Assert.True(File.Exists(userFile));
        Assert.True(File.Exists(outsideFile));
        Assert.Contains(
            "using the previous manifest",
            result.StandardOutput,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task LegacyCleanup_UsesExactAllowlistAndPreservesCurrentOrUnknownFiles()
    {
        string installRoot = CreateInstallRoot("legacy-upgrade");
        string currentManifest = Path.Combine(_tempRoot, "legacy-current-manifest.txt");
        string currentRuntimeFile = WriteFile(Path.Combine(installRoot, "Microsoft.UI.Input.dll"));
        string staleDotNetRuntimeFile = WriteFile(Path.Combine(installRoot, "coreclr.dll"));
        string staleLegacyDependencyFile = WriteFile(Path.Combine(installRoot, "Microsoft.WinUI.dll"));
        string unknownMicrosoftFile = WriteFile(Path.Combine(installRoot, "Microsoft.PersonalPlugin.dll"));
        string userFile = WriteFile(Path.Combine(installRoot, "user-note.txt"));

        File.WriteAllLines(
            currentManifest,
            [
                "DeskBox.exe",
                "DeskBox.InstallManifest.txt",
                "Microsoft.UI.Input.dll"
            ]);

        CleanupResult result = await RunCleanupAsync(
            installRoot,
            currentManifest,
            Path.Combine(installRoot, "missing-previous-manifest.txt"));

        Assert.True(result.ExitCode == 0, result.ToString());
        Assert.True(File.Exists(currentRuntimeFile));
        Assert.False(File.Exists(staleDotNetRuntimeFile));
        Assert.False(File.Exists(staleLegacyDependencyFile));
        Assert.True(File.Exists(unknownMicrosoftFile));
        Assert.True(File.Exists(userFile));
        Assert.Contains(
            "exact compatibility manifest",
            result.StandardOutput,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task InvalidCurrentManifest_FailsBeforeDeletingLegacyFiles()
    {
        string installRoot = CreateInstallRoot("invalid-current");
        string currentManifest = Path.Combine(_tempRoot, "invalid-current-manifest.txt");
        string staleRuntimeFile = WriteFile(Path.Combine(installRoot, "coreclr.dll"));

        File.WriteAllLines(currentManifest, ["DeskBox.exe"]);

        CleanupResult result = await RunCleanupAsync(
            installRoot,
            currentManifest,
            Path.Combine(installRoot, "missing-previous-manifest.txt"));

        Assert.NotEqual(0, result.ExitCode);
        Assert.True(File.Exists(staleRuntimeFile));
        Assert.Contains(
            "DeskBox.InstallManifest.txt",
            result.StandardError,
            StringComparison.Ordinal);
    }

    [InnoTheory]
    [InlineData("success", "RESULT=")]
    [InlineData("failure", "RESULT=Thumbnail proxy self-test failed (7)")]
    [InlineData("hang", "RESULT=Thumbnail proxy self-test timed out")]
    public async Task PostInstallProxyCheckReportsOutcomeAndReapsHungChild(string mode, string expected)
    {
        var harness = s_innoProbe.Value ?? throw new InvalidOperationException("The proxy check requires ISCC.");
        Directory.CreateDirectory(_tempRoot);
        string fixture = Path.Combine(_tempRoot, "fixture.exe");
        string source = Path.Combine(_tempRoot, "fixture.cs");
        await File.WriteAllTextAsync(source, """
            using System;
            using System.IO;
            using System.Diagnostics;
            using System.Threading;
            class Fixture {
                static int Main(string[] args) {
                    if (args.Length != 1 || args[0] != "--self-test" || !Console.IsOutputRedirected) return 9;
                    File.WriteAllText("pid.txt", Process.GetCurrentProcess().Id.ToString());
                    string mode = File.ReadAllText("mode.txt");
                    if (mode == "hang") Thread.Sleep(30000);
                    Console.Write("BM");
                    return mode == "failure" ? 7 : 0;
                }
            }
            """);
        var compiler = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            "Microsoft.NET", "Framework", "v4.0.30319", "csc.exe")) { UseShellExecute = false, CreateNoWindow = true };
        compiler.ArgumentList.Add("/nologo");
        compiler.ArgumentList.Add("/out:" + fixture);
        compiler.ArgumentList.Add(source);
        using (var build = Process.Start(compiler)!)
        {
            await build.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Equal(0, build.ExitCode);
        }
        await File.WriteAllTextAsync(Path.Combine(_tempRoot, "mode.txt"), mode);
        Assert.Equal(expected, await RunProbeAsync(harness.ExePath, "/PROBECHECK=" + fixture));
        int pid = int.Parse(await File.ReadAllTextAsync(Path.Combine(_tempRoot, "pid.txt")));
        try { using var child = Process.GetProcessById(pid); Assert.True(child.HasExited); }
        catch (ArgumentException) { /* process already reaped */ }
    }

    [InnoFact]
    public async Task FailedUpgradeRetainsStartupUntilVerifiedRepairInTheSameDirectory()
    {
        var harness = s_innoProbe.Value!;
        string target = CreateInstallRoot("repair");
        Assert.Equal("OK", await RunProbeAsync(harness.ExePath, "/REPAIRCHECK=" + target));
    }

    private async Task<string> RunProbeAsync(string harnessPath, string argument)
    {
        string status = Path.Combine(_tempRoot, "status.txt");
        var start = new ProcessStartInfo(harnessPath) { UseShellExecute = false, CreateNoWindow = true };
        foreach (string arg in new[] { "/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART", "/STATUSFILE=" + status, argument })
            start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(12)); }
        finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        return await File.ReadAllTextAsync(status);
    }

    private string CreateInstallRoot(string name)
    {
        string installRoot = Directory.CreateDirectory(Path.Combine(_tempRoot, name)).FullName;
        WriteFile(Path.Combine(installRoot, "DeskBox.exe"));
        return installRoot;
    }

    private static string WriteFile(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "test");
        return path;
    }

    private async Task<CleanupResult> RunCleanupAsync(
        string installRoot,
        string currentManifest,
        string previousManifest)
    {
        string legacyManifest = TestPaths.FromRepository("installer/DeskBox.LegacyBundledRuntimeFiles.txt");
        if (s_innoProbe.Value is { } probe)
        {
            string logPath = Path.Combine(_tempRoot, $"cleanup-probe-{Guid.NewGuid():N}.log");
            string statusPath = Path.Combine(_tempRoot, $"cleanup-status-{Guid.NewGuid():N}.txt");
            var probePsi = new ProcessStartInfo
            {
                FileName = probe.ExePath,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            probePsi.ArgumentList.Add("/VERYSILENT");
            probePsi.ArgumentList.Add("/SUPPRESSMSGBOXES");
            probePsi.ArgumentList.Add($"/LOG={logPath}");
            probePsi.ArgumentList.Add($"/INSTALLROOT={installRoot}");
            probePsi.ArgumentList.Add($"/CURRENTMANIFEST={currentManifest}");
            probePsi.ArgumentList.Add($"/LEGACYMANIFEST={legacyManifest}");
            probePsi.ArgumentList.Add($"/PREVIOUSMANIFEST={previousManifest}");
            probePsi.ArgumentList.Add($"/STATUSFILE={statusPath}");

            using Process probeProcess = Process.Start(probePsi)
                ?? throw new InvalidOperationException("Unable to start Inno cleanup probe.");
            await probeProcess.WaitForExitAsync();

            string logText = File.Exists(logPath) ? await File.ReadAllTextAsync(logPath) : string.Empty;
            string statusText = File.Exists(statusPath) ? (await File.ReadAllTextAsync(statusPath)).Trim() : string.Empty;
            bool succeeded = string.Equals(statusText, "OK", StringComparison.Ordinal);
            return new CleanupResult(
                succeeded ? 0 : 1,
                succeeded ? logText : string.Empty,
                succeeded ? string.Empty : (string.IsNullOrEmpty(statusText) ? logText : statusText));
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (string argument in new[]
                 {
                     "-NoLogo",
                     "-NoProfile",
                     "-NonInteractive",
                     "-ExecutionPolicy",
                     "Bypass",
                     "-File",
                     TestPaths.FromRepository("scripts/cleanup-deskbox-install.ps1"),
                     "-InstallRoot",
                     installRoot,
                     "-CurrentManifestPath",
                     currentManifest,
                     "-LegacyManifestPath",
                     legacyManifest,
                     "-PreviousManifestPath",
                     previousManifest
                 })
        {
            startInfo.ArgumentList.Add(argument);
        }

        using Process process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Unable to start Windows PowerShell.");
        Task<string> standardOutput = process.StandardOutput.ReadToEndAsync();
        Task<string> standardError = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();

        return new CleanupResult(
            process.ExitCode,
            await standardOutput,
            await standardError);
    }

    private static string? FindInnoCompiler()
    {
        string[] candidates =
        [
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Inno Setup 6", "ISCC.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Inno Setup 6", "ISCC.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Inno Setup 6", "ISCC.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Inno Setup 7", "ISCC.exe")
        ];

        return candidates.FirstOrDefault(File.Exists);
    }

    private sealed class InnoFactAttribute : FactAttribute
    {
        public InnoFactAttribute()
        {
            if (FindInnoCompiler() is null) Skip = "The Inno Setup compiler is required to run this fixture.";
        }
    }

    private sealed class InnoTheoryAttribute : TheoryAttribute
    {
        public InnoTheoryAttribute()
        {
            if (FindInnoCompiler() is null) Skip = "The Inno Setup compiler is required to run this fixture.";
        }
    }

    private static InnoCleanupProbe? CreateInnoCleanupProbe()
    {
        var isccPath = FindInnoCompiler();
        if (isccPath is null)
        {
            return null;
        }

        string probeRoot = Path.Combine(
            Path.GetTempPath(),
            "DeskBox.InnoCleanupProbe." + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(probeRoot);

        string installationScript = TestPaths.FromRepository("installer/DeskBox.Installation.iss");
        string migrationScript = TestPaths.FromRepository("installer/DeskBox.Migration.iss");
        string probeIssPath = Path.Combine(probeRoot, "CleanupProbe.iss");
        string payload = Directory.CreateDirectory(Path.Combine(probeRoot, "payload")).FullName;
        File.WriteAllText(Path.Combine(payload, "DeskBox.exe"), "MZ");

        File.WriteAllText(
            probeIssPath,
            $$"""
            #define MyAppExeName "DeskBox.exe"
            #define DeskBoxInstallerPeMachineHex "$8664"
            #define DeskBoxBundledRuntime 1
            #define MyAppReleaseDir "{{payload}}"

            [Setup]
            AppName=DeskBoxCleanupProbe
            AppVersion=1.6.0
            DefaultDirName={autopf}\DeskBoxCleanupProbe
            PrivilegesRequired=lowest
            CreateUninstallRegKey=no
            UpdateUninstallLogAppName=no
            UsePreviousAppDir=no
            DirExistsWarning=no
            DisableWelcomePage=yes
            OutputDir={{probeRoot}}
            OutputBaseFilename=DeskBoxCleanupProbe
            SetupLogging=yes

            [CustomMessages]
            MultipleInstallationsTitle=Multiple
            MultipleInstallationsBody=%1
            MultipleInstallationsFooter=Footer
            UpgradeDirectoryMismatch=%1 vs %2
            PerUserUpgradeScopeMismatch=%1
            PerUserMigrateTitle=Migrate
            PerUserMigratePrompt=%1
            PerUserMigrateToAllUsersButton=Yes
            PerUserKeepInPlaceButton=No
            PerUserMigrateConfirmBody=%1
            PerUserMigrateElevationCancelled=Cancelled
            PerUserMigrateCleanupFailed=%1
            ArchitectureMismatchBody=%1
            ProxyRepairHint=Repair using the same installation mode and directory.

            #include "{{installationScript}}"
            #include "{{migrationScript}}"

            [Code]
            function PrepareDeskBoxDependencies(var NeedsRestart: Boolean): string;
            begin
              Result := '';
              NeedsRestart := False;
            end;

            function ReadCmdArg(Prefix: string): string;
            var
              I: Integer;
              Arg: string;
            begin
              Result := '';
              for I := 1 to ParamCount do
              begin
                Arg := ParamStr(I);
                if CompareText(Copy(Arg, 1, Length(Prefix)), Prefix) = 0 then
                begin
                  Result := Copy(Arg, Length(Prefix) + 1, MaxInt);
                  Exit;
                end;
              end;
            end;

            // This fixture uses only its own temporary HKCU keys, never Windows startup.
            function ProbeStartupRepair(Target: string): string;
            var
              RootKey, StateKey, RunKey, Value: string;
            begin
              RootKey := 'Software\DeskBox.Tests\Repair-{{Guid.NewGuid():N}}';
              StateKey := RootKey + '\State';
              RunKey := RootKey + '\Startup';
              try
                Result := 'startup approval detection failed';
                if StartupApprovalDisabled(StateKey, 'Probe') then Exit;
                if not RegWriteBinaryValue(HKEY_CURRENT_USER, StateKey, 'Probe', #3#0#0#0) or
                   not StartupApprovalDisabled(StateKey, 'Probe') then Exit;
                if not RegWriteBinaryValue(HKEY_CURRENT_USER, StateKey, 'Probe', #2#0#0#0) or
                   StartupApprovalDisabled(StateKey, 'Probe') then Exit;
                Result := 'could not seed migration intent';
                if not RegWriteStringValue(HKEY_CURRENT_USER, StateKey, 'PendingStartupRepairDir', Target) then Exit;
                PendingPerUserMigrationAutoStart := False;
                InstalledProxyCheckFailed := True;
                RestoreMigratedStartupFromState(Target, StateKey, RunKey, True);
                Result := 'failed check restored startup';
                if RegValueExists(HKEY_CURRENT_USER, RunKey, 'DeskBox') then Exit;

                InstalledProxyCheckFailed := False;
                PendingPerUserMigrationOptOut := True;
                RestoreMigratedStartupFromState(Target, StateKey, RunKey, True);
                Result := 'migration bypassed disabled startup';
                if RegValueExists(HKEY_CURRENT_USER, RunKey, 'DeskBox') then Exit;
                PendingPerUserMigrationOptOut := False;
                Result := 'migration replaced another installation';
                if not RegWriteStringValue(HKEY_CURRENT_USER, RunKey, 'DeskBox', 'other.exe') then Exit;
                RestoreMigratedStartupFromState(Target, StateKey, RunKey, True);
                if not RegQueryStringValue(HKEY_CURRENT_USER, RunKey, 'DeskBox', Value) or (Value <> 'other.exe') then Exit;
                RegDeleteValue(HKEY_CURRENT_USER, RunKey, 'DeskBox');
                RestoreMigratedStartupFromState(Target, StateKey, RunKey, False);
                RestoreMigratedStartupFromState(ExtractFileDir(Target), StateKey, RunKey, True);
                Result := 'another scope or directory consumed the repair intent';
                if not RegValueExists(HKEY_CURRENT_USER, StateKey, 'PendingStartupRepairDir') or
                   RegValueExists(HKEY_CURRENT_USER, RunKey, 'DeskBox') then Exit;

                RestoreMigratedStartupFromState(Target, StateKey, RunKey, True);
                Result := 'verified repair did not restore the startup command';
                if not RegQueryStringValue(HKEY_CURRENT_USER, RunKey, 'DeskBox', Value) or
                   (Value <> '"' + AddBackslash(Target) + 'DeskBox.exe" --startup') then Exit;
                Result := 'verified repair left a stale migration intent';
                if RegValueExists(HKEY_CURRENT_USER, StateKey, 'PendingStartupRepairDir') then Exit;
                Result := 'OK';
              finally
                RegDeleteKeyIncludingSubkeys(HKEY_CURRENT_USER, RootKey);
              end;
            end;

            // Override InitializeSetup via a second [Code] probe hook is not allowed when
            // DeskBox.Migration.iss already defines InitializeSetup, so we abort in
            // InitializeWizard before any install step can run and execute the cleanup
            // probe inside DeinitializeSetup against the isolated test directory.
            procedure InitializeWizard;
            begin
              Abort;
            end;

            procedure DeinitializeSetup;
            var
              StatusFile: string;
            begin
              StatusFile := ReadCmdArg('/STATUSFILE=');
              if StatusFile = '' then
                Exit;

              try
                if ReadCmdArg('/REPAIRCHECK=') <> '' then
                begin
                  SaveStringToFile(StatusFile, ProbeStartupRepair(ReadCmdArg('/REPAIRCHECK=')), False);
                  Exit;
                end;
                if ReadCmdArg('/PROBECHECK=') <> '' then
                begin
                  SaveStringToFile(StatusFile, 'RESULT=' + RunDeskBoxProxySelfTest(ReadCmdArg('/PROBECHECK='), 1500), False);
                  Exit;
                end;
                RunDeskBoxInstallCleanup(
                  ReadCmdArg('/INSTALLROOT='),
                  ReadCmdArg('/CURRENTMANIFEST='),
                  ReadCmdArg('/LEGACYMANIFEST='),
                  ReadCmdArg('/PREVIOUSMANIFEST='));
                SaveStringToFile(StatusFile, 'OK', False);
              except
                SaveStringToFile(StatusFile, GetExceptionMessage, False);
              end;
            end;
            """,
            new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

        var psi = new ProcessStartInfo
        {
            FileName = isccPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        psi.ArgumentList.Add("/Qp");
        psi.ArgumentList.Add(probeIssPath);

        using Process compile = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to start ISCC.exe for cleanup probe.");
        string stdout = compile.StandardOutput.ReadToEnd();
        string stderr = compile.StandardError.ReadToEnd();
        if (!compile.WaitForExit(30000) || compile.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"ISCC failed compiling CleanupProbe.iss (exit {compile.ExitCode}):{Environment.NewLine}{stdout}{Environment.NewLine}{stderr}");
        }

        return new InnoCleanupProbe(Path.Combine(probeRoot, "DeskBoxCleanupProbe.exe"));
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    private sealed record InnoCleanupProbe(string ExePath);

    private sealed record CleanupResult(
        int ExitCode,
        string StandardOutput,
        string StandardError)
    {
        public override string ToString() =>
            $"ExitCode={ExitCode}{Environment.NewLine}" +
            $"stdout:{Environment.NewLine}{StandardOutput}{Environment.NewLine}" +
            $"stderr:{Environment.NewLine}{StandardError}";
    }
}
