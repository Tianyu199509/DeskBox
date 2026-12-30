namespace DeskBox.Tests;

public sealed class DeskBoxUpdaterTests
{
    [Fact]
    public void InstallerArguments_ShowProgressAndLockTheExistingDirectory()
    {
        const string InstallDirectory = @"D:\Apps\DeskBox";

        IReadOnlyList<string> arguments = DeskBox.Updater.Program.BuildInstallerArguments(
            InstallDirectory,
            silent: true,
            DeskBox.Updater.DirectInstallScope.CurrentUser);

        Assert.Contains($"/DIR={InstallDirectory}", arguments);
        Assert.Contains("/CURRENTUSER", arguments);
        Assert.DoesNotContain("/ALLUSERS", arguments);
        Assert.Contains("/SILENT", arguments);
        Assert.Contains("/DESKBOXUPDATE", arguments);
        Assert.Contains("/SP-", arguments);
        Assert.Contains("/NORESTART", arguments);
        Assert.Contains("/FORCECLOSEAPPLICATIONS", arguments);
        Assert.DoesNotContain("/VERYSILENT", arguments);
        Assert.DoesNotContain("/SUPPRESSMSGBOXES", arguments);
        Assert.DoesNotContain(arguments, argument =>
            argument.StartsWith("/LANG=", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void MachineWideInstallerArguments_PreserveAllUsersScope()
    {
        IReadOnlyList<string> arguments = DeskBox.Updater.Program.BuildInstallerArguments(
            @"C:\Program Files\DeskBox",
            silent: true,
            DeskBox.Updater.DirectInstallScope.AllUsers);

        Assert.Contains("/ALLUSERS", arguments);
        Assert.DoesNotContain("/CURRENTUSER", arguments);
    }

    [Fact]
    public void SilentInstallerArguments_PinTheAppLanguageWhenProvided()
    {
        IReadOnlyList<string> arguments = DeskBox.Updater.Program.BuildInstallerArguments(
            @"D:\Apps\DeskBox",
            silent: true,
            DeskBox.Updater.DirectInstallScope.CurrentUser,
            installerLanguage: "english");

        Assert.Contains("/LANG=english", arguments);
    }

    [Fact]
    public void SilentInstallerArguments_OmitLanguageWhenNoneResolved()
    {
        IReadOnlyList<string> arguments = DeskBox.Updater.Program.BuildInstallerArguments(
            @"D:\Apps\DeskBox",
            silent: true,
            DeskBox.Updater.DirectInstallScope.CurrentUser,
            installerLanguage: "");

        Assert.DoesNotContain(arguments, argument =>
            argument.StartsWith("/LANG=", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void InteractiveInstallerArguments_NeverPinLanguage()
    {
        // A matching /LANG suppresses Inno's Select Language dialog even in
        // interactive runs, which would take the language choice away from a
        // user running Setup manually. The pin must stay silent-only.
        IReadOnlyList<string> arguments = DeskBox.Updater.Program.BuildInstallerArguments(
            @"D:\Apps\DeskBox",
            silent: false,
            DeskBox.Updater.DirectInstallScope.CurrentUser,
            installerLanguage: "english");

        Assert.DoesNotContain("/SILENT", arguments);
        Assert.DoesNotContain("/DESKBOXUPDATE", arguments);
        Assert.DoesNotContain(arguments, argument =>
            argument.StartsWith("/LANG=", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData("english", "english")]
    [InlineData("English", "english")]
    [InlineData("chinesesimplified", "chinesesimplified")]
    [InlineData("chinesetraditional", "chinesetraditional")]
    [InlineData("japanese", "japanese")]
    [InlineData("german", "german")]
    [InlineData("brazilianportuguese", "brazilianportuguese")]
    [InlineData("hindi", "hindi")]
    [InlineData("spanish", "spanish")]
    [InlineData("french", "french")]
    [InlineData("arabic", "arabic")]
    [InlineData("bengali", "bengali")]
    [InlineData("russian", "russian")]
    [InlineData("korean", "korean")]
    [InlineData("turkish", "turkish")]
    [InlineData("", "")]
    [InlineData(null, "")]
    [InlineData("zh-CN", "")]
    [InlineData("not-a-language", "")]
    [InlineData("english /SILENT", "")]
    public void InstallerLanguageResolver_WhitelistsKnownInstallerNamesOnly(
        string? requested,
        string expected)
    {
        Assert.Equal(expected, DeskBox.Updater.Program.ResolveInstallerLanguage(requested));
    }

    [Fact]
    public void ProgramFilesInstallWithoutRegistration_FallsBackToAllUsersScope()
    {
        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        Assert.False(string.IsNullOrWhiteSpace(programFiles));

        string unregisteredPath = Path.Combine(
            programFiles,
            $"DeskBox-Scope-Probe-{Guid.NewGuid():N}");

        Assert.Equal(
            DeskBox.Updater.DirectInstallScope.AllUsers,
            DeskBox.Updater.Program.ResolveInstallScope(unregisteredPath));
    }

    [Fact]
    public void PerUserInstallWithoutRegistration_DefaultsToCurrentUserScope()
    {
        string localAppData = Environment.GetFolderPath(
            Environment.SpecialFolder.LocalApplicationData);
        Assert.False(string.IsNullOrWhiteSpace(localAppData));

        string unregisteredPath = Path.Combine(
            localAppData,
            $"DeskBox-Scope-Probe-{Guid.NewGuid():N}");

        Assert.Equal(
            DeskBox.Updater.DirectInstallScope.CurrentUser,
            DeskBox.Updater.Program.ResolveInstallScope(unregisteredPath));
    }

    [Theory]
    [InlineData(2, "cancelled")]
    [InlineData(5, "cancelled")]
    [InlineData(20, "path-mismatch")]
    [InlineData(1, "failed")]
    [InlineData(99, "failed")]
    public void IncompleteInstallerExitCode_MapsToRecoveryOutcome(int exitCode, string expected)
    {
        Assert.Equal(expected, DeskBox.Updater.Program.GetIncompleteUpdateOutcome(exitCode));
    }

    [Theory]
    [InlineData(1, true, false, "cancelled")]
    [InlineData(1, true, true, "failed")]
    [InlineData(1, false, false, "failed")]
    [InlineData(99, true, false, "failed")]
    public void ElevationBootstrapCancellation_MapsToCancelledOnlyWhenInnerLogWasNeverOpened(
        int exitCode,
        bool elevationRequired,
        bool installerLogWritten,
        string expected)
    {
        Assert.Equal(
            expected,
            DeskBox.Updater.Program.GetIncompleteUpdateOutcome(
                exitCode,
                elevationRequired,
                installerLogWritten));
    }

    [Theory]
    // Unsigned installer under ValidateAdminCodeSignatures=1 -> blocked-by-policy:
    [InlineData(1, true, false, true, false, "blocked-by-policy")]
    // Signed 1.6.3+ installer under ValidateAdminCodeSignatures=1 -> genuine UAC cancellation:
    [InlineData(1, true, false, true, true, "cancelled")]
    // ValidateAdminCodeSignatures=0 -> UAC cancellation regardless of signature:
    [InlineData(1, true, false, false, false, "cancelled")]
    [InlineData(1, true, false, false, true, "cancelled")]
    // Inner installer already opened log and then exited 1 -> real install failure:
    [InlineData(1, true, true, true, true, "failed")]
    [InlineData(1, true, true, true, false, "failed")]
    // Explicit cancellation code:
    [InlineData(2, true, false, true, false, "cancelled")]
    public void ElevationSignaturePolicyAndSignedUacCancellation_ClassifyAccurately(
        int exitCode,
        bool elevationRequired,
        bool installerLogWritten,
        bool validateAdminCodeSignatures,
        bool installerHasValidSignature,
        string expected)
    {
        Assert.Equal(
            expected,
            DeskBox.Updater.Program.GetIncompleteUpdateOutcome(
                exitCode,
                elevationRequired,
                installerLogWritten,
                validateAdminCodeSignatures,
                installerHasValidSignature));
    }

    [Theory]
    [InlineData(4551, true)] // ERROR_SYSTEM_INTEGRITY_POLICY_VIOLATION (Smart App Control / WDAC)
    [InlineData(4556, true)] // ERROR_SYSTEM_INTEGRITY_REPUTATION_MALICIOUS
    [InlineData(4557, true)] // ERROR_SYSTEM_INTEGRITY_REPUTATION_PUA
    [InlineData(4558, true)] // ERROR_SYSTEM_INTEGRITY_REPUTATION_DANGEROUS_EXT
    [InlineData(4559, true)] // ERROR_SYSTEM_INTEGRITY_REPUTATION_OFFLINE
    [InlineData(4580, true)] // ERROR_SYSTEM_INTEGRITY_REPUTATION_UNFRIENDLY_FILE
    [InlineData(4581, true)] // ERROR_SYSTEM_INTEGRITY_REPUTATION_UNATTAINABLE
    [InlineData(4582, true)] // ERROR_SYSTEM_INTEGRITY_REPUTATION_EXPLICIT_DENY_FILE
    [InlineData(1260, true)] // ERROR_ACCESS_DISABLED_BY_POLICY
    [InlineData(786, true)]  // ERROR_ACCESS_DISABLED_NO_SAFER_UI_BY_POLICY
    [InlineData(577, true)]  // ERROR_INVALID_IMAGE_HASH
    [InlineData(8235, true)] // ERROR_DS_REFERRAL (ValidateAdminCodeSignatures)
    [InlineData(unchecked((int)0x800711C7), true)] // HRESULT_FROM_WIN32(4551)
    [InlineData(unchecked((int)0x800704EC), true)] // HRESULT_FROM_WIN32(1260)
    [InlineData(4555, false)] // Adjacent non-reputation CI error
    [InlineData(4560, false)] // Adjacent non-reputation CI error
    [InlineData(4579, false)] // Adjacent boundary below 4580
    [InlineData(4583, false)] // ERROR_SYSTEM_INTEGRITY_WHQL_NOT_SATISFIED (driver-only boundary)
    [InlineData(0, false)]
    [InlineData(2, false)]    // ERROR_FILE_NOT_FOUND
    [InlineData(5, false)]    // ERROR_ACCESS_DENIED
    [InlineData(1223, false)] // ERROR_CANCELLED (UAC declined)
    [InlineData(1460, false)] // ERROR_TIMEOUT
    public void PolicyOrSignatureBlockWin32Error_ClassifiesSmartAppControlAndPolicyCodes(
        int nativeErrorCode,
        bool expected)
    {
        Assert.Equal(expected, DeskBox.Updater.Program.IsPolicyOrSignatureBlockWin32Error(nativeErrorCode));
        Assert.Equal(expected, DeskBox.Services.AppUpdateService.IsPolicyOrSignatureBlockWin32Error(nativeErrorCode));
    }

    [Theory]
    [InlineData(DeskBox.Updater.Program.PolicyBlockedExitCode, "blocked-by-policy")]
    [InlineData(4551, "blocked-by-policy")]
    [InlineData(4580, "blocked-by-policy")]
    [InlineData(1260, "blocked-by-policy")]
    [InlineData(1460, "failed")]
    public void IncompleteInstallerExitCode_MapsPolicyBlockToBlockedByPolicyOutcome(
        int exitCode,
        string expected)
    {
        Assert.Equal(expected, DeskBox.Updater.Program.GetIncompleteUpdateOutcome(exitCode));
    }

    [Theory]
    [InlineData("blocked-by-policy", "blocked-by-policy")]
    [InlineData(" BLOCKED-BY-POLICY ", "blocked-by-policy")]
    [InlineData("\"blocked-by-policy\"", "blocked-by-policy")]
    [InlineData("cancelled", "cancelled")]
    [InlineData("path-mismatch", "path-mismatch")]
    [InlineData("failed", "failed")]
    [InlineData("unknown-outcome", null)]
    public void NormalizeUpdateInstallOutcome_AcceptsBlockedByPolicyAcrossAppAndSettingsHost(
        string raw,
        string? expected)
    {
        Assert.Equal(expected, DeskBox.App.NormalizeUpdateInstallOutcome(raw));
        Assert.Equal(
            expected,
            DeskBox.App.SettingsHostLaunch.TryGetInstallResultArgument(
                ["DeskBox.exe", "--settings", "1234", "--settings-install-result", raw]));
    }

    [Fact]
    public void ResolveUpdateInstallResultDialog_RoutesBlockedByPolicyToBothManualDownloadAndStoreAction()
    {
        var policySpec = DeskBox.Views.SettingsWindow.ResolveUpdateInstallResultDialog("blocked-by-policy");
        Assert.Equal("Settings.Update.InstallBlockedByPolicyTitle", policySpec.TitleKey);
        Assert.Equal("Settings.Update.InstallBlockedByPolicyBody", policySpec.BodyKey);
        Assert.True(policySpec.OfferManualDownload);
        Assert.True(policySpec.OfferMicrosoftStoreSecondaryAction);

        var cancelledSpec = DeskBox.Views.SettingsWindow.ResolveUpdateInstallResultDialog("cancelled");
        Assert.Equal("Settings.Update.InstallCancelledTitle", cancelledSpec.TitleKey);
        Assert.Equal("Settings.Update.InstallCancelledBody", cancelledSpec.BodyKey);
        Assert.True(cancelledSpec.OfferManualDownload);
        Assert.False(cancelledSpec.OfferMicrosoftStoreSecondaryAction);

        var mismatchSpec = DeskBox.Views.SettingsWindow.ResolveUpdateInstallResultDialog("path-mismatch");
        Assert.Equal("Settings.Update.InstallFailedTitle", mismatchSpec.TitleKey);
        Assert.Equal("Settings.Update.InstallPathMismatchBody", mismatchSpec.BodyKey);
        Assert.True(mismatchSpec.OfferManualDownload);
        Assert.False(mismatchSpec.OfferMicrosoftStoreSecondaryAction);

        var failedSpec = DeskBox.Views.SettingsWindow.ResolveUpdateInstallResultDialog("failed");
        Assert.Equal("Settings.Update.InstallFailedTitle", failedSpec.TitleKey);
        Assert.Equal("Settings.Update.InstallFailedBody", failedSpec.BodyKey);
        Assert.True(failedSpec.OfferManualDownload);
        Assert.False(failedSpec.OfferMicrosoftStoreSecondaryAction);
    }

    [Fact]
    public void AppUpdateInstallResult_PolicyBlocked_RoundTripsThroughSettingsIpcJson()
    {
        var original = DeskBox.Models.AppUpdateInstallResult.PolicyBlocked("Blocked by Smart App Control");
        string? encoded = DeskBox.Services.SettingsIpcPayload.Encode(
            original,
            DeskBox.Services.SettingsIpcJsonContext.Default.AppUpdateInstallResult);
        DeskBox.Models.AppUpdateInstallResult? decoded = DeskBox.Services.SettingsIpcPayload.Decode(
            encoded,
            DeskBox.Services.SettingsIpcJsonContext.Default.AppUpdateInstallResult);

        Assert.NotNull(decoded);
        Assert.False(decoded.Success);
        Assert.True(decoded.BlockedByPolicy);
        Assert.Equal("Blocked by Smart App Control", decoded.ErrorMessage);
    }

    [Fact]
    public void VerifyInstallerIntegrityBeforeLaunch_EnforcesNonEmptySha256SignatureAndMissingFileGuards()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"DeskBox_UpdaterIntegrity_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string installerPath = Path.Combine(tempDir, "DeskBoxSetup.exe");
            byte[] payload = "DeskBox-Test-Installer-Payload-v1"u8.ToArray();
            File.WriteAllBytes(installerPath, payload);
            string expectedHex = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(payload));

            static DeskBox.UpdaterPlatform.AuthenticodeVerificationResult TrustedStub(string _) =>
                new(
                    IsTrustedOfficialRelease: true,
                    HasAnyValidAuthenticodeSignature: true,
                    WinTrustStatus: 0,
                    SignerCommonName: "Tianyu Zhu",
                    RootThumbprint: "D3DD483E2BBF4C05E8AF10F5FA7626CFD3DC3092",
                    FailureReason: string.Empty);

            static DeskBox.UpdaterPlatform.AuthenticodeVerificationResult UntrustedStub(string _) =>
                new(
                    IsTrustedOfficialRelease: false,
                    HasAnyValidAuthenticodeSignature: false,
                    WinTrustStatus: DeskBox.UpdaterPlatform.AuthenticodeTrustVerifier.TrustENoSignature,
                    SignerCommonName: null,
                    RootThumbprint: null,
                    FailureReason: "Unsigned");

            var messages = new List<string>();
            bool Verify(string path, string hash,
                Func<string, DeskBox.UpdaterPlatform.AuthenticodeVerificationResult>? verifier = null) =>
                DeskBox.Updater.Program.VerifyInstallerIntegrityBeforeLaunch(path, hash, messages.Add, verifier);

            // Valid SHA-256 + trusted official signature passes:
            Assert.True(Verify(installerPath, expectedHex, TrustedStub));
            Assert.True(Verify(
                installerPath,
                $"sha256:{expectedHex.ToLowerInvariant()}",
                TrustedStub));

            // Empty or whitespace SHA-256 bypass is strictly rejected:
            Assert.False(Verify(installerPath, string.Empty, TrustedStub));
            Assert.False(Verify(installerPath, "   ", TrustedStub));

            // Untrusted signature is rejected even when SHA-256 matches:
            Assert.False(Verify(installerPath, expectedHex, UntrustedStub));
            // With no stub the real WinVerifyTrust call rejects the unsigned payload.
            Assert.False(Verify(installerPath, expectedHex));

            // Mismatched SHA-256 or missing file is rejected:
            Assert.False(Verify(
                installerPath,
                new string('0', 64),
                TrustedStub));
            Assert.False(Verify(
                Path.Combine(tempDir, "missing.exe"),
                expectedHex,
                TrustedStub));

            Assert.Equal(6, messages.Count);
            Assert.Contains(messages, m => m.Contains("missing.exe", StringComparison.Ordinal));
            Assert.Contains(messages, m => m.Contains("SHA-256 mismatch", StringComparison.Ordinal));

            // VerifyAndLockInstallerBeforeLaunch keeps a FileShare.Read handle open to block TOCTOU writes
            // while still permitting concurrent read/execute opens by Windows CreateProcess/SetupLdr:
            bool lockedOk = DeskBox.Updater.Program.VerifyAndLockInstallerBeforeLaunch(
                installerPath,
                expectedHex,
                static (path, handle) =>
                {
                    Assert.NotNull(handle);
                    Assert.False(handle.IsInvalid);
                    Assert.False(handle.IsClosed);
                    return TrustedStub(path);
                },
                out _,
                out FileStream? heldReadLock,
                messages.Add);
            Assert.True(lockedOk);
            Assert.NotNull(heldReadLock);
            using (heldReadLock)
            {
                Assert.Throws<IOException>(() =>
                    new FileStream(installerPath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite));
                using var concurrentReader = new FileStream(installerPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                Assert.Equal(payload.Length, concurrentReader.Length);
            }
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Theory]
    [InlineData(null, "1.6.4", false)] // check-only button or external activation
    [InlineData("", "", false)]
    [InlineData("1.6.4", null, false)]
    [InlineData("1.6.4", "1.6.5", false)]
    [InlineData("1.6.4", "1.6.4", true)]
    public void RestartConsentAppliesOnlyToTheSelectedVersion(string? approved, string? offered, bool expected)
    {
        Assert.Equal(expected, DeskBox.Views.SettingsWindow.HasUpdateRestartConsent(approved, offered));
    }

    [Theory]
    [InlineData(5, "access-denied", "Settings.Update.InstallAccessDeniedBody")]
    [InlineData(740, "access-denied", "Settings.Update.InstallAccessDeniedBody")]
    [InlineData(32, "files-in-use", "Settings.Update.InstallFilesInUseBody")]
    [InlineData(33, "files-in-use", "Settings.Update.InstallFilesInUseBody")]
    public void LaunchErrorsRemainDistinctFromSetupCancellation(int win32, string expected, string key)
    {
        int code = DeskBox.Updater.Program.GetLaunchFailureExitCode(win32);
        string outcome = DeskBox.Updater.Program.GetIncompleteUpdateOutcome(code);
        Assert.Equal(expected, DeskBox.App.NormalizeUpdateInstallOutcome(outcome));
        Assert.Equal(key, DeskBox.Views.SettingsWindow.ResolveUpdateInstallResultDialog(outcome).BodyKey);
        Assert.Equal("cancelled", DeskBox.Updater.Program.GetIncompleteUpdateOutcome(5));
    }

    [Theory]
    [InlineData(12)]
    [InlineData(DeskBox.Updater.Program.VersionMismatchExitCode)]
    public void VerificationFailuresSurviveSettingsHostRelaunch(int code)
    {
        string outcome = DeskBox.Updater.Program.GetIncompleteUpdateOutcome(code);
        Assert.Equal("verification-failed", DeskBox.App.SettingsHostLaunch.TryGetInstallResultArgument(
            ["DeskBox.exe", "--settings", "1234", "--settings-install-result", outcome]));
        Assert.Equal("Settings.Update.InstallVerificationFailedBody",
            DeskBox.Views.SettingsWindow.ResolveUpdateInstallResultDialog(outcome).BodyKey);
    }

    [Fact]
    public void AppToHelperPinsTargetAndRetainsLegacySilentFlag()
    {
        var request = new DeskBox.Services.SettingsIpcStartInstaller(@"D:\My Downloads\setup.exe", true, "zh-CN");
        var info = DeskBox.Services.SettingsIpcJsonContext.Default.SettingsIpcStartInstaller;
        string? payload = DeskBox.Services.SettingsIpcPayload.Encode(request, info);
        var command = DeskBox.Services.SettingsIpcPayload.Decode(payload, info);
        Assert.NotNull(command);
        Assert.True(command.Silent);
        var start = new System.Diagnostics.ProcessStartInfo();
        DeskBox.Services.AppUpdateService.AddAutomaticInstallArguments(start, "v1.6.4", command.AppCultureName);
        Assert.Contains("--silent", start.ArgumentList);
        var parsed = DeskBox.Updater.Program.UpdateOptions.Parse(start.ArgumentList);
        Assert.True(parsed.Silent);
        Assert.Equal("1.6.4", parsed.TargetVersion);
        Assert.Equal("chinesesimplified", parsed.InstallerLanguage);
        var legacy = DeskBox.Updater.Program.UpdateOptions.Parse(["--silent"]);
        Assert.True(legacy.Silent);
        Assert.Null(legacy.TargetVersion);
        Assert.True(DeskBox.Updater.Program.UpdateOptions.Parse(["--target-version", "1.6.4"]).Silent);
    }

    [Fact]
    public void UpdateOptionsParse_ParsesFlagsValuesAndHandlesMalformedTail()
    {
        DeskBox.Updater.Program.UpdateOptions parsed = DeskBox.Updater.Program.UpdateOptions.Parse(
        [
            "--pid", "4242",
            "--installer", @"C:\Temp\DeskBoxSetup.exe",
            "--sha256", "ABCDEF",
            "--app", @"C:\Apps\DeskBox\DeskBox.exe",
            "--install-dir", @"C:\Apps\DeskBox",
            "--installer-lang", "chinesesimplified",
            "--silent",
            "--restart-only",
            "--installer" // dangling value-less flag at tail must not throw
        ]);

        Assert.Equal(4242, parsed.ParentProcessId);
        Assert.Equal(@"C:\Temp\DeskBoxSetup.exe", parsed.InstallerPath);
        Assert.Equal("ABCDEF", parsed.ExpectedSha256);
        Assert.Equal(@"C:\Apps\DeskBox\DeskBox.exe", parsed.AppPath);
        Assert.Equal(@"C:\Apps\DeskBox", parsed.InstallDirectory);
        Assert.Equal("chinesesimplified", parsed.InstallerLanguage);
        Assert.True(parsed.Silent);
        Assert.True(parsed.RestartOnly);

        DeskBox.Updater.Program.UpdateOptions badPid = DeskBox.Updater.Program.UpdateOptions.Parse(
            ["--pid", "not-a-number"]);
        Assert.Equal(0, badPid.ParentProcessId);
    }
}
