using System.Collections.Concurrent;
using System.Diagnostics;
using DeskBox.Models;
using DeskBox.Services;

namespace DeskBox.Tests;

/// <summary>
/// CW-1 (capability and permission boundary) regression tests.
/// </summary>
public sealed class CustomWidgetCapabilityBoundaryRegressionTests
{
    private static string CreateTempDirectory(string prefix)
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        return tempDir;
    }

    private static void TryDeleteDirectory(string? tempDir)
    {
        if (string.IsNullOrWhiteSpace(tempDir))
        {
            return;
        }

        try
        {
            Directory.Delete(tempDir, recursive: true);
        }
        catch
        {
        }
    }

#if !DESKBOX_STORE
    [Fact]
    public async Task CommandRunner_DescendantHoldingStdout_NoOutputCallbackAfterOutcomeReturned()
    {
        string? cmdExe = Environment.GetEnvironmentVariable("ComSpec");
        if (string.IsNullOrWhiteSpace(cmdExe) || !File.Exists(cmdExe))
        {
            cmdExe = "cmd.exe";
        }

        string marker = "DESKBOX_ZOMBIE_" + Guid.NewGuid().ToString("N");
        var observedLines = new ConcurrentQueue<string>();
        var stopwatch = Stopwatch.StartNew();

        // The parent cmd exits immediately. "start /b" leaves a grandchild alive that inherited the
        // redirected stdout handle and prints the marker roughly five seconds later.
        CustomWidgetCommandOutcome outcome = await CustomWidgetCommandRunner.ExecuteAsync(
            cmdExe,
            rawArguments: $"/d /c start \"\" /b cmd /d /c \"ping -n 6 127.0.0.1 >nul & echo {marker}\"",
            timeoutMs: 15_000,
            onOutputLine: (line, _, _) => observedLines.Enqueue(line),
            idleStallTimeoutMs: 15_000);
        TimeSpan returnedAfter = stopwatch.Elapsed;

        Assert.False(outcome.Cancelled);
        Assert.True(
            returnedAfter < TimeSpan.FromSeconds(4),
            $"ExecuteAsync waited {returnedAfter.TotalSeconds:0.0}s on a descendant process.");

        // Wait past the point where the grandchild prints, so a leaked reader would deliver the line.
        TimeSpan remaining = TimeSpan.FromSeconds(7.5) - returnedAfter;
        if (remaining > TimeSpan.Zero)
        {
            await Task.Delay(remaining);
        }

        Assert.DoesNotContain(
            observedLines,
            static line => line.Contains("DESKBOX_ZOMBIE_", StringComparison.Ordinal));
    }
#endif

    [Fact]
    public async Task WriteTextFile_TargetLockedByAnotherProcess_LeavesNoTempFileBehind()
    {
        string tempDir = CreateTempDirectory("deskbox-cw1-write");
        try
        {
            string target = Path.Combine(tempDir, "notes.md");
            await File.WriteAllTextAsync(target, "original");

            using (var lockHandle = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                CustomWidgetFileWriteOutcome outcome = await CustomWidgetLocalFileEngine.WriteTextFileAsync(
                    target,
                    "replacement");

                Assert.False(outcome.Succeeded);
                Assert.False(string.IsNullOrWhiteSpace(outcome.ErrorMessage));
                Assert.Empty(Directory.GetFiles(tempDir, "*.tmp"));
            }

            Assert.Equal("original", await File.ReadAllTextAsync(target));
            Assert.Empty(Directory.GetFiles(tempDir, "*.tmp"));
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    [Fact]
    public void NetworkSource_SecretReferenceScan_MatchesEvaluatorTokenSpellings()
    {
        Assert.Equal(
            new[] { "apiKey" },
            NetworkCapabilityProvider.ScanSecretReferenceKeys("https://api.example.com/v1?k=$secrets.apiKey"));
        Assert.Equal(
            new[] { "apiKey" },
            NetworkCapabilityProvider.ScanSecretReferenceKeys("https://api.example.com/v1?k=${$secrets.apiKey}"));
        Assert.Equal(
            new[] { "apiKey" },
            NetworkCapabilityProvider.ScanSecretReferenceKeys("https://api.example.com/v1?k=${secrets.apiKey}"));
        Assert.Equal(
            new[] { "apiKey" },
            NetworkCapabilityProvider.ScanSecretReferenceKeys("https://api.example.com/v1?k=${SECRETS.apiKey}"));
        Assert.Equal(
            new[] { "alpha", "beta_key" },
            NetworkCapabilityProvider.ScanSecretReferenceKeys("https://x/?a=${secrets.alpha}&b=${$Secrets.beta_key}"));
        Assert.Equal(
            new[] { "token" },
            NetworkCapabilityProvider.ScanSecretReferenceKeys("Bearer ${$secrets.token}"));

        // Lookalikes that are not secret tokens must not trigger the "missing secret" gate.
        Assert.Empty(NetworkCapabilityProvider.ScanSecretReferenceKeys("https://x/?q=${settings.mysecrets.note}"));
        Assert.Empty(NetworkCapabilityProvider.ScanSecretReferenceKeys("https://x/plain?fixed=1"));
        Assert.Empty(NetworkCapabilityProvider.ScanSecretReferenceKeys(null));
        Assert.Empty(NetworkCapabilityProvider.ScanSecretReferenceKeys("${secrets.}"));
    }

    [Fact]
    public async Task SystemControl_NonFiniteSetValues_AreRejected()
    {
        var service = new CustomWidgetSystemControlService();

        CustomWidgetSystemControlOutcome nanBrightness =
            await service.ExecuteControlAsync("brightness.set", "NaN", IntPtr.Zero, "en-US");
        Assert.False(nanBrightness.Succeeded);
        Assert.False(nanBrightness.UsedSettingsFallback);

        CustomWidgetSystemControlOutcome infiniteBrightness =
            await service.ExecuteControlAsync("brightness.set", "-Infinity", IntPtr.Zero, "en-US");
        Assert.False(infiniteBrightness.Succeeded);
        Assert.False(infiniteBrightness.UsedSettingsFallback);

        CustomWidgetSystemControlOutcome nanVolume =
            await service.ExecuteControlAsync("volume.set", "NaN", IntPtr.Zero, "en-US");
        Assert.False(nanVolume.Succeeded);
    }

    [Fact]
    public void TrustStore_CorruptedPermissionsFile_FailsClosedAndKeepsDamagedCopy()
    {
        string tempDir = CreateTempDirectory("deskbox-cw1-trust");
        try
        {
            const string corruptJson = "{\"version\":1,\"widgets\":{\"widget-imported\":{\"trustedLocalAuthoring\":false,\"overrides\":{";
            File.WriteAllText(Path.Combine(tempDir, "widget-permissions.json"), corruptJson);

            var store = new CustomWidgetTrustStore(tempDir);

            // Any unrelated mutation rewrites the file from the (now empty) in-memory set.
            store.SetPermissionOverride("other-widget", CustomWidgetPermissionKind.Notifications, true);

            CustomWidgetTrustProfile profile = store.GetProfile(
                "widget-without-entry",
                CustomWidgetOriginKinds.Official,
                CustomWidgetTemplates.SystemPulseTemplateId);
            Assert.False(profile.TrustedLocalAuthoring);
            Assert.False(profile.IsPermissionGranted(CustomWidgetPermissionKind.LocalFileAccess));
            Assert.False(profile.IsPermissionGranted(CustomWidgetPermissionKind.LocalNetwork));
            Assert.False(profile.IsPermissionGranted(CustomWidgetPermissionKind.SystemAndClipboard));

            string backupPath = store.FilePath + ".corrupt.bak";
            Assert.True(File.Exists(backupPath), "damaged permissions file must be preserved before being overwritten");
            Assert.Equal(corruptJson, File.ReadAllText(backupPath));
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    [Fact]
    public void TrustStore_MissingPermissionsFile_KeepsBaselineTrustForOfficialBuiltInTemplates()
    {
        string tempDir = CreateTempDirectory("deskbox-cw1-trust-baseline");
        try
        {
            var store = new CustomWidgetTrustStore(tempDir);

            CustomWidgetTrustProfile profile = store.GetProfile(
                "widget-legacy",
                CustomWidgetOriginKinds.Official,
                CustomWidgetTemplates.SystemPulseTemplateId);

            Assert.True(profile.TrustedLocalAuthoring);
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    [Fact]
    public void SecretStore_CorruptedVaultFile_KeepsDamagedCopyBeforeNextSave()
    {
        string tempDir = CreateTempDirectory("deskbox-cw1-secrets");
        try
        {
            const string corruptJson = "{\"version\":1,\"widgets\":{\"widget-a\":{\"apiKey\":\"AQAAANCMnd8BFdERjHoApw";
            File.WriteAllText(Path.Combine(tempDir, "widget-secrets.json"), corruptJson);

            var store = new CustomWidgetSecretStore(tempDir);
            Assert.Empty(store.GetSecretsForWidget("widget-a"));

            store.SetSecret("widget-b", "token", "new-value");
            Assert.Equal("new-value", store.GetSecret("widget-b", "token"));

            string backupPath = store.FilePath + ".corrupt.bak";
            Assert.True(File.Exists(backupPath), "damaged vault file must be preserved before being overwritten");
            Assert.Equal(corruptJson, File.ReadAllText(backupPath));
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }
}
