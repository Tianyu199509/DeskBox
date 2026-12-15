using System.Diagnostics;
using DeskBox.Updater;
using UpdateHelper = DeskBox.Updater.Program;

namespace DeskBox.Tests;

public sealed partial class FullInstallerUpgradeContractTests
{
    [InnoTheory]
    [InlineData("marked", true)]
    [InlineData("1.6.2", true)]
    [InlineData("1.3.7", true)]
    [InlineData("1.3.6", true)]
    [InlineData("1.3.5", true)]
    [InlineData("1.2.2", true)]
    [InlineData("manual", false)]
    [InlineData("unattended", false)]
    [InlineData("downgrade", false)]
    [InlineData("same-version", false)]
    [InlineData("wrong-machine", false)]
    [InlineData("different-directory", false)]
    [InlineData("multiple", false)]
    [InlineData("missing-scope", false)]
    [InlineData("missing-dir", false)]
    [InlineData("migrate", false)]
    public async Task AutomaticSetupRunsWithoutWizardAndOnlyUpgradesInPlace(string scenario, bool succeeds)
    {
        // Real PE files and real Inno command-line handling, but no retail
        // installation, discovery, process shutdown, registry writes or shortcuts.
        string target = Directory.CreateDirectory(Path.Combine(_tempRoot, "My DeskBox")).FullName;
        string cache = Directory.CreateDirectory(Path.Combine(_tempRoot, "updates", "1.6.4")).FullName;
        string current = Path.Combine(target, "DeskBox.exe");
        string next = Path.Combine(_tempRoot, "New.exe");
        string version = scenario switch
        {
            "downgrade" => "1.6.5.0",
            "same-version" => "1.6.4.0",
            _ => "1.6.2.0"
        };
        await CompileFixtureAsync(current, version, scenario == "wrong-machine" ? "x86" : "x64");
        await CompileFixtureAsync(next, "1.6.4.0", "x64");
        string script = Path.Combine(_tempRoot, "Automatic.iss");
        string include = TestPaths.FromRepository("installer/DeskBox.Installation.iss");
        await File.WriteAllTextAsync(script, $$"""
            #define MyAppExeName "DeskBox.exe"
            #define DeskBoxInstallerPeMachineHex "$8664"
            [Setup]
            AppName=DeskBoxUpdateTest
            AppId=DeskBoxUpdateTest-{{Guid.NewGuid():N}}
            AppVersion=1.6.4
            VersionInfoVersion=1.6.4.0
            PrivilegesRequired=lowest
            Uninstallable=no
            CreateUninstallRegKey=no
            UsePreviousAppDir=no
            DefaultDirName={code:GetDefaultInstallDir}
            DisableDirPage=no
            DisableReadyPage=no
            OutputDir={{cache}}
            OutputBaseFilename=Setup
            [Files]
            Source: "{{next}}"; DestDir: "{app}"; DestName: "DeskBox.exe"; Flags: ignoreversion
            #include "{{include}}"
            [Code]
            function InitializeSetup: Boolean;
            var
              Requested: string;
            begin
              Result := False;
              if not IsDeskBoxUpdateRun then
              begin
                Log('Regular setup entry');
                Exit;
              end;
              SetArrayLength(RunningUnregisteredProcessPaths, 1);
              ExistingInstallCount := {{(scenario == "multiple" ? 2 : 1)}};
              ExistingInstallPath := '{{target.Replace("'", "''")}}';
              TryReadExplicitDirectory(Requested);
              if not PrepareAutomaticUpdate(Requested) then Exit;
              Result := DirectInstallUpgrade and (not InstallDesktopShortcut) and WizardSilent and
                (GetArrayLength(RunningUnregisteredProcessPaths) = 0);
            end;
            """, new System.Text.UTF8Encoding(true));
        await CompileAsync(FindInnoCompiler()!, ["/Q", script]);

        string setup = Path.Combine(cache, "Setup.exe");
        Assert.Equal(scenario is not ("downgrade" or "same-version"),
            UpdateVersion.TryGetTarget(setup, target, "1.6.4", out Version expected));
        Assert.False(UpdateVersion.TryGetTarget(setup, target, "1.6.7", out _));
        Assert.False(UpdateVersion.TryGetTarget(setup, target, "", out _));
        List<string> args = scenario switch
        {
            "manual" => [],
            "unattended" => ["/SILENT", "/NORESTART"],
            "1.2.2" => ["/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART", "/CLOSEAPPLICATIONS"],
            "1.3.5" => ["/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART", "/FORCECLOSEAPPLICATIONS"],
            "1.3.6" => ["/DIR=" + target, "/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART", "/FORCECLOSEAPPLICATIONS"],
            "1.3.7" => ["/DIR=" + target, "/SILENT", "/SP-", "/NORESTART", "/FORCECLOSEAPPLICATIONS"],
            "1.6.2" => ["/DIR=" + target, "/CURRENTUSER", "/SILENT", "/SP-", "/NORESTART",
                "/FORCECLOSEAPPLICATIONS", "/LANG=english"],
            _ => [.. UpdateHelper.BuildInstallerArguments(
                scenario == "different-directory" ? Path.Combine(_tempRoot, "Other") : target,
                true, DirectInstallScope.CurrentUser, "english")]
        };
        if (scenario == "missing-scope") args.Remove("/CURRENTUSER");
        if (scenario == "missing-dir") args.Remove("/DIR=" + target);
        if (scenario == "migrate") args.Add("/MIGRATEPERUSER");
        string log = Path.Combine(_tempRoot, "setup.log");
        var start = new ProcessStartInfo(setup) { UseShellExecute = true, WindowStyle = ProcessWindowStyle.Hidden };
        foreach (string arg in args) start.ArgumentList.Add(arg);
        start.ArgumentList.Add("/LOG=" + log);
        using var process = Process.Start(start)!;
        try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20)); }
        finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        string trace = File.Exists(log) ? await File.ReadAllTextAsync(log) : "Missing setup log";
        Assert.True(succeeds ? process.ExitCode == 0 : process.ExitCode != 0, trace);
        Assert.Contains(scenario is "manual" or "unattended"
            ? "Regular setup entry"
            : succeeds ? "DeskBox automatic update locked" : "DeskBox update rejected", trace);
        Assert.Equal(succeeds ? "1.6.4.0" : version, FileVersionInfo.GetVersionInfo(current).FileVersion);
        Assert.False(Directory.Exists(Path.Combine(_tempRoot, "Other")));
        if (succeeds)
        {
            Assert.True(UpdateVersion.MatchesInstallation(target, "1.6.4", expected));
            Assert.False(UpdateVersion.MatchesInstallation(target, "1.6.2", expected));
            Assert.False(UpdateVersion.TryGetTarget(setup, target, null, out _));
        }
    }

    private static async Task CompileFixtureAsync(string path, string version, string platform)
    {
        string source = path + ".cs";
        await File.WriteAllTextAsync(source,
            $"[assembly: System.Reflection.AssemblyFileVersion(\"{version}\")] class Fixture {{ static void Main() {{ }} }}");
        string compiler = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            "Microsoft.NET", "Framework", "v4.0.30319", "csc.exe");
        await CompileAsync(compiler, ["/nologo", "/platform:" + platform, "/out:" + path, source]);
    }

    private static async Task CompileAsync(string compiler, string[] args)
    {
        var start = new ProcessStartInfo(compiler)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardError = true, RedirectStandardOutput = true
        };
        foreach (string arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(process.ExitCode == 0, (await output) + (await error));
    }
}
