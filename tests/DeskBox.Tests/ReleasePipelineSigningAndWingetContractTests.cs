using System.Diagnostics;

namespace DeskBox.Tests;

public sealed class ReleasePipelineSigningAndWingetContractTests : IDisposable
{
    private readonly string _testRoot = Path.Combine(
        Path.GetTempPath(),
        "deskbox-signing-winget-tests",
        Guid.NewGuid().ToString("N"));

    [Fact]
    public void SignableFileSingleSourceOfTruth_IsUsedAcrossRetailRepackageAndDistributionScripts()
    {
        string retailPublish = File.ReadAllText(TestPaths.FromRepository("scripts/publish-aot-retail.ps1"));
        string repackage = File.ReadAllText(TestPaths.FromRepository("scripts/Repackage-SignedDirectInstaller.ps1"));
        string distribution = File.ReadAllText(TestPaths.FromRepository("scripts/build-stage-7c1-distribution.ps1"));
        string signHelper = File.ReadAllText(TestPaths.FromRepository("scripts/Sign-DeskBoxFiles.ps1"));

        Assert.Contains("Get-DeskBoxSignableFiles.ps1", retailPublish, StringComparison.Ordinal);
        Assert.Contains("-VerifySigned", retailPublish, StringComparison.Ordinal);
        Assert.DoesNotContain("$firstPartyPePaths = @(", retailPublish, StringComparison.Ordinal);

        Assert.Contains("Get-DeskBoxSignableFiles.ps1", repackage, StringComparison.Ordinal);
        Assert.Contains("-VerifySigned", repackage, StringComparison.Ordinal);
        Assert.Contains("-TimestampUrls", repackage, StringComparison.Ordinal);
        Assert.DoesNotContain("$firstPartyPeFiles = @(", repackage, StringComparison.Ordinal);

        Assert.Contains("Get-DeskBoxSignableFiles.ps1", distribution, StringComparison.Ordinal);
        Assert.Contains("-VerifySigned", distribution, StringComparison.Ordinal);
        Assert.Contains("-TimestampUrls", distribution, StringComparison.Ordinal);
        Assert.DoesNotContain("when signing goes live it MUST be regenerated", distribution, StringComparison.Ordinal);

        Assert.Contains(".msix", signHelper, StringComparison.Ordinal);
        Assert.Contains("Assert-AppxPublisherMatchesCertificate", signHelper, StringComparison.Ordinal);
    }

    [Fact]
    public void GetDeskBoxSignableFiles_ResolvesCoreAnd163PayloadsAndBlocksUnsignedOrUnlistedFiles()
    {
        string publishDir = Path.Combine(_testRoot, "publish");
        Directory.CreateDirectory(publishDir);

        string[] coreFiles =
        [
            "DeskBox.exe",
            "DeskBox.Updater.exe",
            "DeskBox.ThumbnailProxy.exe",
            "deskbox_native.dll",
            "deskbox_qjs.dll"
        ];
        foreach (string file in coreFiles)
        {
            File.WriteAllBytes(Path.Combine(publishDir, file), [0x4D, 0x5A]);
        }

        ProcessResult coreResult = RunPowerShellScript(
            "scripts/Get-DeskBoxSignableFiles.ps1",
            "-PublishDirectory", publishDir,
            "-DisableRepositoryFeatureProbes");
        Assert.Equal(0, coreResult.ExitCode);
        string[] resolvedLines = coreResult.StandardOutput
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(5, resolvedLines.Length);

        // Reverse scan gate blocks unsigned first-party files before ISCC runs.
        ProcessResult unsignedGate = RunPowerShellScript(
            "scripts/Get-DeskBoxSignableFiles.ps1",
            "-PublishDirectory", publishDir,
            "-DisableRepositoryFeatureProbes",
            "-VerifySigned");
        Assert.NotEqual(0, unsignedGate.ExitCode);
        Assert.Contains("Reverse Authenticode scan failed", unsignedGate.CombinedOutput, StringComparison.Ordinal);

        // RequireAll163Payloads blocks when 1.6.3 companion payloads are missing.
        ProcessResult missing163 = RunPowerShellScript(
            "scripts/Get-DeskBoxSignableFiles.ps1",
            "-PublishDirectory", publishDir,
            "-DisableRepositoryFeatureProbes",
            "-RequireAll163Payloads");
        Assert.NotEqual(0, missing163.ExitCode);
        Assert.Contains("DeskBox.UIAccess.exe", missing163.CombinedOutput, StringComparison.Ordinal);
        Assert.Contains("deskbox_shell_ext.dll", missing163.CombinedOutput, StringComparison.Ordinal);
        Assert.Contains("DeskBox.Shell.msix", missing163.CombinedOutput, StringComparison.Ordinal);

        // Once 1.6.3 payloads are present, all 8 first-party artifacts are returned.
        foreach (string extra in new[] { "DeskBox.UIAccess.exe", "deskbox_shell_ext.dll", "DeskBox.Shell.msix" })
        {
            File.WriteAllBytes(Path.Combine(publishDir, extra), [0x4D, 0x5A]);
        }

        ProcessResult full163 = RunPowerShellScript(
            "scripts/Get-DeskBoxSignableFiles.ps1",
            "-PublishDirectory", publishDir,
            "-DisableRepositoryFeatureProbes",
            "-RequireAll163Payloads");
        Assert.Equal(0, full163.ExitCode);
        Assert.Equal(
            8,
            full163.StandardOutput.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Length);

        // An unlisted non-Microsoft .dll is immediately caught and rejected.
        File.WriteAllBytes(Path.Combine(publishDir, "unlisted_helper.dll"), [0x4D, 0x5A]);
        ProcessResult unlisted = RunPowerShellScript(
            "scripts/Get-DeskBoxSignableFiles.ps1",
            "-PublishDirectory", publishDir,
            "-DisableRepositoryFeatureProbes");
        Assert.NotEqual(0, unlisted.ExitCode);
        Assert.Contains("unlisted_helper.dll", unlisted.CombinedOutput, StringComparison.Ordinal);
    }

    [Fact]
    public void WingetManifestGenerator_RefusesUnsignedBinariesAndDeclaresDualArchDualScopeContract()
    {
        string wingetScript = File.ReadAllText(TestPaths.FromRepository("scripts/New-DeskBoxWingetManifest.ps1"));
        string verifyScript = File.ReadAllText(TestPaths.FromRepository("scripts/Verify-DeskBoxSignedReleaseAssets.ps1"));
        string codeSigningDoc = File.ReadAllText(TestPaths.FromRepository("docs/code-signing.md"));

        foreach (string token in new[]
                 {
                     "$packageIdentifier = \"Tianyu199509.DeskBox\"",
                     @"winget\manifests\t\Tianyu199509\DeskBox\$Version",
                     "InstallerType: inno",
                     "Custom: /CURRENTUSER",
                     "Custom: /ALLUSERS",
                     "ElevationRequirement: elevatesSelf",
                     "UpgradeBehavior: install",
                     "- deskbox",
                     "- dbxwidget",
                     "Publisher: Tianyu Zhu",
                     "License: GPL-3.0-or-Commercial"
                 })
        {
            Assert.Contains(token, wingetScript, StringComparison.Ordinal);
        }

        foreach (string token in new[]
                 {
                     "CN=Tianyu Zhu",
                     "Certum Code Signing",
                     "TimeStamperCertificate",
                     "AppxBundleManifest.xml"
                 })
        {
            Assert.Contains(token, verifyScript, StringComparison.Ordinal);
        }

        Assert.Contains("https://www.microsoft.com/wdsi/filesubmission", codeSigningDoc, StringComparison.Ordinal);
        Assert.Contains("New-DeskBoxWingetManifest.ps1", codeSigningDoc, StringComparison.Ordinal);
        const string catalogPath = @".\.artifacts\winget\manifests\t\Tianyu199509\DeskBox\";
        Assert.Contains($"winget validate --manifest {catalogPath}", codeSigningDoc, StringComparison.Ordinal);
        Assert.Contains($"wingetcreate submit {catalogPath}", codeSigningDoc, StringComparison.Ordinal);

        string x64Unsigned = Path.Combine(_testRoot, "DeskBox_Setup_1.6.3_x64.exe");
        string arm64Unsigned = Path.Combine(_testRoot, "DeskBox_Setup_1.6.3_arm64.exe");
        Directory.CreateDirectory(_testRoot);
        File.WriteAllBytes(x64Unsigned, [0x4D, 0x5A, 0x00, 0x00]);
        File.WriteAllBytes(arm64Unsigned, [0x4D, 0x5A, 0x00, 0x00]);

        ProcessResult unsignedRun = RunPowerShellScript(
            "scripts/New-DeskBoxWingetManifest.ps1",
            "-Version", "1.6.3",
            "-X64InstallerPath", x64Unsigned,
            "-Arm64InstallerPath", arm64Unsigned,
            "-OutputDirectory", Path.Combine(_testRoot, "winget-out"),
            "-SkipScoopManifest");
        Assert.NotEqual(0, unsignedRun.ExitCode);
        Assert.Contains("not Authenticode-signed", unsignedRun.CombinedOutput, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(_testRoot, "winget-out")));
    }

    public void Dispose()
    {
        if (Directory.Exists(_testRoot))
        {
            Directory.Delete(_testRoot, recursive: true);
        }
    }

    private static ProcessResult RunPowerShellScript(string relativeScriptPath, params string[] arguments)
    {
        string powershell = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            "WindowsPowerShell",
            "v1.0",
            "powershell.exe");
        ProcessStartInfo startInfo = new()
        {
            FileName = powershell,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("-NoProfile");
        startInfo.ArgumentList.Add("-NonInteractive");
        startInfo.ArgumentList.Add("-ExecutionPolicy");
        startInfo.ArgumentList.Add("Bypass");
        startInfo.ArgumentList.Add("-File");
        startInfo.ArgumentList.Add(TestPaths.FromRepository(relativeScriptPath));
        foreach (string argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using Process process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Unable to start Windows PowerShell.");
        string stdout = process.StandardOutput.ReadToEnd();
        string stderr = process.StandardError.ReadToEnd();
        Assert.True(process.WaitForExit(30000), $"Script timed out: {relativeScriptPath}");
        return new ProcessResult(process.ExitCode, stdout, stderr);
    }

    private sealed record ProcessResult(int ExitCode, string StandardOutput, string StandardError)
    {
        public string CombinedOutput => string.Concat(StandardOutput, Environment.NewLine, StandardError);
    }
}
