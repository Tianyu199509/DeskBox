namespace DeskBox.Tests;

public sealed class InstallerUninstallContractTests
{
    private static readonly string[] InstallerLanguages =
    [
        "english",
        "chinesesimplified",
        "chinesetraditional",
        "japanese",
        "german",
        "brazilianportuguese",
        "hindi",
        "spanish",
        "french",
        "arabic",
        "bengali",
        "russian",
        "korean",
        "turkish"
    ];

    private static readonly string[] AppDataChoiceMessages =
    [
        "AppDataChoiceTitle",
        "ConfirmRemoveAppData",
        "KeepAppDataButton",
        "RemoveAppDataButton",
        "AppDataCleanupFailed"
    ];

    private static readonly string[] ManagedStorageShortcutMessages =
    [
        "ManagedStorageShortcutPrompt",
        "ManagedStorageShortcutCreateFailed"
    ];

    private static readonly string[] StoreEditionMessages =
    [
        "StoreEditionDataPreserved",
        "StoreEditionStateUnknown"
    ];

    private static readonly string[] DependencyMessages =
    [
        "DependencyDownloadCancelled",
        "DependencyDownloadFailed",
        "DependencyDownloadFailedSummary",
        "DependencyInstallStartFailed",
        "DependencyInstallFailed",
        "DependencyInstallFailedSummary",
        "RuntimeDependencyComment"
    ];

    private static readonly string[] PerUserMigrationMessages =
    [
        "ProxyRepairHint",
        "PerUserMigrateTitle",
        "PerUserMigratePrompt",
        "PerUserMigrateToAllUsersButton",
        "PerUserKeepInPlaceButton",
        "PerUserMigrateConfirmBody",
        "PerUserMigrateElevationCancelled",
        "PerUserMigrateCleanupFailed"
    ];

    [Fact]
    public void Uninstall_OffersSafeKeepOrPurgeChoice()
    {
        string code = ReadRepositoryFile("installer/DeskBox.Uninstall.iss");

        Assert.Contains("ChooseAppDataRemoval", code, StringComparison.Ordinal);
        Assert.Contains("SuppressibleTaskDialogMsgBox", code, StringComparison.Ordinal);
        Assert.Contains("IDYES", code, StringComparison.Ordinal);
        Assert.Contains("DeskBoxPurgeUserDataParameter = '/PURGEUSERDATA'", code, StringComparison.Ordinal);
        Assert.Contains("DeskBoxAppDataRootPath = '{localappdata}\\DeskBox'", code, StringComparison.Ordinal);
        Assert.Contains("DeskBoxRecoveryRootPath = '{localappdata}\\DeskBox-Recovery'", code, StringComparison.Ordinal);
        Assert.Contains("DeskBoxTemporaryRootPath = '{%TEMP}\\DeskBox'", code, StringComparison.Ordinal);
        Assert.Contains("MB_YESNO or MB_DEFBUTTON2", code, StringComparison.Ordinal);
        Assert.Contains("RemoveNotificationRegistration", code, StringComparison.Ordinal);
        Assert.Contains("if ActivatorId <> '' then", code, StringComparison.Ordinal);
        Assert.DoesNotContain("Format(ExpandConstant('{cm:", code, StringComparison.Ordinal);
        Assert.DoesNotContain("DelTree(GetManagedStorageRootPath", code, StringComparison.Ordinal);
        Assert.Contains("OfferManagedStorageShortcut", code, StringComparison.Ordinal);
        Assert.Contains("managedStorageDesktopShortcutPath", code, StringComparison.Ordinal);
        Assert.Contains("GetManagedStorageShortcutPath", code, StringComparison.Ordinal);
        Assert.DoesNotContain("managedStorageDesktopShortcutEnabled", code, StringComparison.Ordinal);
        Assert.DoesNotContain("if not ShortcutEnabled", code, StringComparison.Ordinal);
        Assert.Contains("if FileExists(ExpandConstant(DeskBoxDataSettingsPath)) then", code, StringComparison.Ordinal);
        int adminShortcutGuard = code.IndexOf(
            "if FileExists(ExpandConstant(DeskBoxDataSettingsPath)) then",
            code.IndexOf("if IsAdminInstallMode then", StringComparison.Ordinal),
            StringComparison.Ordinal);
        int adminStorageConfirm = code.IndexOf("Result := ConfirmManagedStoragePreserved;", adminShortcutGuard, StringComparison.Ordinal);
        int adminShortcutOffer = code.IndexOf("OfferManagedStorageShortcut", adminShortcutGuard, StringComparison.Ordinal);
        int adminAppDataChoice = code.IndexOf("Result := ChooseAppDataRemoval;", adminShortcutOffer, StringComparison.Ordinal);
        int adminBranchResult = code.IndexOf("Result := True;", adminAppDataChoice, StringComparison.Ordinal);
        Assert.True(
            adminShortcutGuard >= 0 &&
            adminStorageConfirm > adminShortcutGuard &&
            adminShortcutOffer > adminStorageConfirm &&
            adminAppDataChoice > adminShortcutOffer &&
            adminBranchResult > adminAppDataChoice,
            "The default all-users uninstall path should confirm managed storage, offer the shortcut, and offer the app-data keep/remove choice when the initiating profile has DeskBox settings.");
        int postUninstallStep = code.IndexOf(
            "if CurUninstallStep = usPostUninstall then",
            StringComparison.Ordinal);
        Assert.True(postUninstallStep >= 0);
        string postUninstallBody = code[postUninstallStep..];
        Assert.DoesNotContain("if IsAdminInstallMode then", postUninstallBody, StringComparison.Ordinal);
        Assert.Contains("RemoveStartupRegistryEntry;", postUninstallBody, StringComparison.Ordinal);
        Assert.Contains("RemoveTaskbarPinnedShortcut;", postUninstallBody, StringComparison.Ordinal);
        Assert.Contains("RemoveAppCompatFlag;", postUninstallBody, StringComparison.Ordinal);
        Assert.Contains("RemoveNotificationRegistration;", postUninstallBody, StringComparison.Ordinal);
        Assert.Contains("RemoveDeskBoxProtocolRegistration;", postUninstallBody, StringComparison.Ordinal);
        Assert.Contains("DeskBoxProtocolRegistryKey = 'Software\\Classes\\deskbox'", code, StringComparison.Ordinal);
        Assert.Contains("DeskBoxProtocolRegistryKey + '\\shell\\open\\command'", code, StringComparison.Ordinal);
        Assert.Contains("RemoveDeskBoxDataDirectories;", postUninstallBody, StringComparison.Ordinal);
        Assert.Contains("CreateOleObject('WScript.Shell')", code, StringComparison.Ordinal);
        Assert.Contains("ShortcutObject.TargetPath := FolderPath", code, StringComparison.Ordinal);
        Assert.Contains("MB_YESNO or MB_DEFBUTTON1", code, StringComparison.Ordinal);
        Assert.Contains("if CurrentProfileHasDeskBoxData then", code, StringComparison.Ordinal);
        Assert.Equal(5, CountOccurrences(code, "UninstallSilent"));
        Assert.Contains("RemoveOwnedNotificationActivators", code, StringComparison.Ordinal);
        Assert.Contains("RegGetSubkeyNames(", code, StringComparison.Ordinal);
        Assert.Contains("DeskBoxStartupApprovedRunKey", code, StringComparison.Ordinal);
        Assert.Contains("DeskBoxFeedbackTemporaryRootPath = '{%TEMP}\\DeskBoxFeedback'", code, StringComparison.Ordinal);
        Assert.Contains("DeskBoxSettingsHostTraceLogPath = '{%TEMP}\\deskbox-settings-host.log'", code, StringComparison.Ordinal);
        Assert.Contains("3bd2d2b294e73d6e.customDestinations-ms", code, StringComparison.Ordinal);
        Assert.Contains("RemoveAppCompatFlagForRootAndExe(HKEY_LOCAL_MACHINE, ExePath)", code, StringComparison.Ordinal);
        Assert.Contains("RemoveAppCompatFlagForRootAndExe(HKEY_LOCAL_MACHINE, SettingsExePath)", code, StringComparison.Ordinal);
    }

    [Fact]
    public void Uninstall_RemovesOnlyTheStartupTaskOwnedByCurrentInstall()
    {
        string code = ReadRepositoryFile("installer/DeskBox.Uninstall.iss");
        string installerX64 = ReadRepositoryFile("installer/DeskBox.iss");
        string installerArm64 = ReadRepositoryFile("installer/DeskBox.arm64.iss");

        Assert.Contains(
            "DeskBoxStartupTaskNamePrefix = 'DeskBox User Startup'",
            code,
            StringComparison.Ordinal);
        Assert.Contains("CreateOleObject('Schedule.Service')", code, StringComparison.Ordinal);
        Assert.Contains("TaskDefinition.Actions", code, StringComparison.Ordinal);
        Assert.Contains(
            "ActionPath := UnquoteExecutablePath(Action.Path);",
            code,
            StringComparison.Ordinal);
        Assert.Contains(
            "SameInstallPath(ExtractFileDir(ActionPath), ExpandConstant('{app}'))",
            code,
            StringComparison.Ordinal);
        Assert.Contains(
            "IsOwnedStartupExecutableName(ExtractFileName(ActionPath))",
            code,
            StringComparison.Ordinal);
        Assert.Contains(
            "RootFolder.DeleteTask(TaskName, 0)",
            code,
            StringComparison.Ordinal);
        Assert.Contains("HKEY_USERS", code, StringComparison.Ordinal);
        Assert.Contains("{commonstartup}\\DeskBox.lnk", code, StringComparison.Ordinal);
        Assert.DoesNotContain("{autostartup}\\{#MyAppName}.lnk", installerX64, StringComparison.Ordinal);
        Assert.DoesNotContain("{autostartup}\\{#MyAppName}.lnk", installerArm64, StringComparison.Ordinal);
        Assert.True(
            code.LastIndexOf("RemoveStartupScheduledTasks;", StringComparison.Ordinal) <
            code.LastIndexOf("RemoveStartupRegistryEntry;", StringComparison.Ordinal));
    }

    [Fact]
    public void DirectInstallers_UseUnifiedPublisherWhileStoreManifestPreservesPartnerCenterDisplayName()
    {
        string installerX64 = ReadRepositoryFile("installer/DeskBox.iss");
        string installerArm64 = ReadRepositoryFile("installer/DeskBox.arm64.iss");
        string storeManifest = ReadRepositoryFile("src/DeskBox/Package.appxmanifest");

        Assert.Contains("#define MyAppPublisher \"Tianyu Zhu\"", installerX64, StringComparison.Ordinal);
        Assert.Contains("#define MyAppPublisher \"Tianyu Zhu\"", installerArm64, StringComparison.Ordinal);
        Assert.DoesNotContain("#define MyAppPublisher \"朱天雨\"", installerX64, StringComparison.Ordinal);
        Assert.DoesNotContain("#define MyAppPublisher \"朱天雨\"", installerArm64, StringComparison.Ordinal);
        Assert.Contains("<PublisherDisplayName>朱天雨</PublisherDisplayName>", storeManifest, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("installer/DeskBox.iss")]
    [InlineData("installer/DeskBox.arm64.iss")]
    public void DirectInstaller_SupportsMachineAndCurrentUserScopes(string scriptPath)
    {
        string installer = ReadRepositoryFile(scriptPath);
        string installation = ReadRepositoryFile("installer/DeskBox.Installation.iss");
        string migration = ReadRepositoryFile("installer/DeskBox.Migration.iss");

        Assert.Contains("PrivilegesRequired=admin", installer, StringComparison.Ordinal);
        Assert.Contains("PrivilegesRequiredOverridesAllowed=dialog commandline", installer, StringComparison.Ordinal);
        Assert.Contains("UsePreviousPrivileges=yes", installer, StringComparison.Ordinal);
        Assert.Contains("SetupLogging=yes", installer, StringComparison.Ordinal);
        Assert.Contains("UninstallLogging=yes", installer, StringComparison.Ordinal);
        Assert.Contains("{autoprograms}", installer, StringComparison.Ordinal);
        Assert.Contains("{autodesktop}", installer, StringComparison.Ordinal);
        Assert.Contains("Root: HKA; Subkey: \"Software\\DeskBox\\DirectInstall\"", installer, StringComparison.Ordinal);
        Assert.Contains("ValueName: \"InstallScope\"", installer, StringComparison.Ordinal);
        Assert.Contains("ValueName: \"InstallLanguage\"; ValueData: \"{code:InstallLanguageCode}\"", installer, StringComparison.Ordinal);
        Assert.Contains("if (CurStep = ssPostInstall) and (not IsAdminInstallMode) then", installer, StringComparison.Ordinal);
        Assert.DoesNotContain("Root: HKCU; Subkey: \"Software\\DeskBox\"; ValueType: string; ValueName: \"InstallLanguage\"", installer, StringComparison.Ordinal);
        Assert.Contains("ExpandConstant('{autopf}\\DeskBox')", installation, StringComparison.Ordinal);
        Assert.Contains("HKEY_LOCAL_MACHINE, DeskBoxInstallStateKey", installation, StringComparison.Ordinal);
        Assert.Contains("IsPerUserProfileInstallPath(ExistingInstallPath)", installation, StringComparison.Ordinal);
        Assert.Contains("{cm:PerUserUpgradeScopeMismatch}", installation, StringComparison.Ordinal);
        Assert.DoesNotContain("DelTree(LegacyInstallPath", migration, StringComparison.Ordinal);
        Assert.DoesNotContain("DeskBoxAdminCleanupParam", migration, StringComparison.Ordinal);
        Assert.Equal(2, CountOccurrences(installer, "AppUserModelID: \"DeskBox.DeskBox\""));
        Assert.Contains("'DeskBox.Settings.exe'", installation, StringComparison.Ordinal);
        Assert.Contains("K32EnumProcesses@kernel32.dll", installation, StringComparison.Ordinal);
        Assert.Contains("QueryFullProcessImageNameW@kernel32.dll", installation, StringComparison.Ordinal);
        Assert.Contains("TerminateProcess@kernel32.dll", installation, StringComparison.Ordinal);
        Assert.Contains("WaitForSingleObject@kernel32.dll", installation, StringComparison.Ordinal);
        Assert.DoesNotContain("powershell", installation, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("powershell", migration, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("cleanup-deskbox-install.ps1", installer, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("DeskBox.Settings.exe", migration, StringComparison.Ordinal);
        string stage7c1 = ReadRepositoryFile("scripts/build-stage-7c1-distribution.ps1");
        // Legacy cleanup above stays for test builds that shipped the old
        // companion; the distribution itself must never contain it again.
        Assert.DoesNotContain(
            "Join-Path $directPublishDirectory \"DeskBox.Settings.exe\"",
            stage7c1,
            StringComparison.Ordinal);
        Assert.Contains(
            "'(^|/)DeskBox\\.Settings\\.(?:exe|pri|dll)$'",
            stage7c1,
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("installer/DeskBox.Installation.iss")]
    [InlineData("installer/DeskBox.Dependencies.iss")]
    [InlineData("installer/DeskBox.Dependencies.arm64.iss")]
    public void InstallerCustomMessagePlaceholders_UseFmtMessage(string path)
    {
        string code = ReadRepositoryFile(path);

        Assert.DoesNotContain("Format(ExpandConstant('{cm:", code, StringComparison.Ordinal);
    }

    [Fact]
    public void UninstallChoice_IsLocalizedForEveryInstallerLanguage()
    {
        string messages =
            ReadRepositoryFile("installer/DeskBox.iss") + Environment.NewLine +
            ReadRepositoryFile("installer/DeskBox.NewLanguageCustomMessages.iss");

        foreach (string language in InstallerLanguages)
        {
            foreach (string message in AppDataChoiceMessages)
            {
                Assert.Contains(
                    $"{language}.{message}=",
                    messages,
                    StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public void DependencyMessages_AreLocalizedForEveryInstallerLanguage()
    {
        string messages = ReadRepositoryFile("installer/DeskBox.DependencyCustomMessages.iss");

        foreach (string language in InstallerLanguages)
        {
            foreach (string message in DependencyMessages)
            {
                Assert.Contains(
                    $"{language}.{message}=",
                    messages,
                    StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public void PerUserMigrationMessages_AreLocalizedAndWiredForEveryInstallerLanguage()
    {
        string messages = ReadRepositoryFile("installer/DeskBox.MigrationCustomMessages.iss");
        string installerX64 = ReadRepositoryFile("installer/DeskBox.iss");
        string installerArm64 = ReadRepositoryFile("installer/DeskBox.arm64.iss");
        string installation = ReadRepositoryFile("installer/DeskBox.Installation.iss");
        string migration = ReadRepositoryFile("installer/DeskBox.Migration.iss");

        Assert.Contains("#include \"DeskBox.MigrationCustomMessages.iss\"", installerX64, StringComparison.Ordinal);
        Assert.Contains("#include \"DeskBox.MigrationCustomMessages.iss\"", installerArm64, StringComparison.Ordinal);
        Assert.Contains("RestoreMigratedPerUserAutoStart(WizardDirValue);", installerX64, StringComparison.Ordinal);
        Assert.Contains("RestoreMigratedPerUserAutoStart(WizardDirValue);", installerArm64, StringComparison.Ordinal);
        Assert.Contains("HasInstallerCmdArg('/CURRENTUSER')", installation, StringComparison.Ordinal);
        Assert.Contains("MigrateOutOldPerUserInstallation", migration, StringComparison.Ordinal);

        foreach (string language in InstallerLanguages)
        {
            foreach (string message in PerUserMigrationMessages)
            {
                Assert.Contains(
                    $"{language}.{message}=",
                    messages,
                    StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public void AllInstallerInnoScripts_StartWithUtf8ByteOrderMark()
    {
        string installerDir = Path.Combine(FindRepositoryRoot(), "installer");
        string[] scripts = Directory.GetFiles(installerDir, "*.iss", SearchOption.TopDirectoryOnly);
        Assert.NotEmpty(scripts);

        foreach (string scriptPath in scripts)
        {
            byte[] bytes = File.ReadAllBytes(scriptPath);
            Assert.True(
                bytes.Length >= 3 &&
                bytes[0] == 0xEF &&
                bytes[1] == 0xBB &&
                bytes[2] == 0xBF,
                $"Inno Setup 6 requires UTF-8 BOM on '{Path.GetFileName(scriptPath)}' so localized messages never mojibake.");
        }
    }

    [Fact]
    public void FullRetailInstallers_SkipExternalDependenciesAndKeepStandardNames()
    {
        foreach (string script in new[] { "installer/DeskBox.iss", "installer/DeskBox.arm64.iss" })
        {
            string content = ReadRepositoryFile(script);
            Assert.Contains("#ifndef DeskBoxBundledRuntime", content, StringComparison.Ordinal);
            Assert.Contains("#define MyAppPackageSuffix \"\"", content, StringComparison.Ordinal);
            Assert.Contains("{#MyAppPackageSuffix}", content, StringComparison.Ordinal);
            Assert.Contains("DeskBox.InstallManifest.txt", content, StringComparison.Ordinal);
            Assert.Contains("BeforeInstall: CleanupDeskBoxInstall", content, StringComparison.Ordinal);
            Assert.Contains(
                $"OutputBaseFilename={{#MyAppOutputBaseName}}_{{#MyAppVersion}}_{(script.EndsWith("arm64.iss", StringComparison.Ordinal) ? "arm64" : "x64")}",
                content,
                StringComparison.Ordinal);
            Assert.DoesNotContain("Type: filesandordirs; Name: \"{app}\\Microsoft.WindowsAppRuntime\"", content, StringComparison.Ordinal);
            Assert.DoesNotContain(
                "#define MyAppPackageSuffix \"_Full\"",
                content,
                StringComparison.Ordinal);
        }

        string distribution = ReadRepositoryFile("scripts/build-stage-7c1-distribution.ps1");
        Assert.Contains("\"/DDeskBoxBundledRuntime=1\"", distribution, StringComparison.Ordinal);
        Assert.Contains(
            "$installerOutputBaseName = \"{0}_{1}_{2}\"",
            distribution,
            StringComparison.Ordinal);
        Assert.DoesNotContain("_Full.exe", distribution, StringComparison.Ordinal);

        foreach (string dependencyScript in new[]
                 {
                     "installer/DeskBox.Dependencies.iss",
                     "installer/DeskBox.Dependencies.arm64.iss"
                 })
        {
            string content = ReadRepositoryFile(dependencyScript);
            Assert.Contains("#if DeskBoxBundledRuntime", content, StringComparison.Ordinal);
            Assert.Contains("external runtime dependency setup skipped", content, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void NativeShortcutModule_IsPackagedByX64AndArm64NativeAotInstallers()
    {
        string x64 = ReadRepositoryFile("installer/DeskBox.iss");
        string arm64 = ReadRepositoryFile("installer/DeskBox.arm64.iss");
        string retailPublish = ReadRepositoryFile("scripts/publish-aot-retail.ps1");
        const string nativeSource =
            "Source: \"{#MyAppReleaseDir}\\deskbox_native.dll\"; DestDir: \"{app}\"; Flags: ignoreversion";
        const string nativeExclusions =
            "Excludes: \"DeskBox.exe,DeskBox.Updater.*,DeskBox.ThumbnailProxy.exe,deskbox_native.dll,deskbox_shell_ext.dll,*.pdb,.mimosa\\*,*\\.mimosa\\*\"";

        Assert.Contains("-p:DeskBoxRustNative=true", retailPublish, StringComparison.Ordinal);
        Assert.Contains(nativeExclusions, x64, StringComparison.Ordinal);
        Assert.Contains(nativeSource, x64, StringComparison.Ordinal);

        Assert.Contains(nativeExclusions, arm64, StringComparison.Ordinal);
        Assert.Contains("#if DeskBoxNativeAot", arm64, StringComparison.Ordinal);
        Assert.Contains(nativeSource, arm64, StringComparison.Ordinal);
    }

    [Fact]
    public void ManagedStorageShortcutPrompt_IsLocalizedForEveryInstallerLanguage()
    {
        string messages = ReadRepositoryFile("installer/DeskBox.UninstallCustomMessages.iss");

        foreach (string language in InstallerLanguages)
        {
            foreach (string message in ManagedStorageShortcutMessages)
            {
                Assert.Contains(
                    $"{language}.{message}=",
                    messages,
                    StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public void Uninstall_StoreEditionProbe_IsThreeStateWithPlatformPrecheck()
    {
        string code = ReadRepositoryFile("installer/DeskBox.Uninstall.iss");

        Assert.Contains("GetStoreDeskBoxInstallState", code, StringComparison.Ordinal);
        Assert.Contains("StoreDeskBoxStateNotInstalled", code, StringComparison.Ordinal);
        Assert.Contains("StoreDeskBoxStateInstalled", code, StringComparison.Ordinal);
        Assert.Contains("StoreDeskBoxStateUnknown", code, StringComparison.Ordinal);
        Assert.Contains("Result := StoreDeskBoxStateUnknown;", code, StringComparison.Ordinal);
        Assert.DoesNotContain("IsStoreDeskBoxInstalled", code, StringComparison.Ordinal);

        // The platform pre-check must decide whether AppX can exist at all
        // with native Inno Setup probes only, without spawning another process.
        Assert.Contains(
            "DirExists(ExpandConstant('{win}\\System32\\WindowsApps'))",
            code,
            StringComparison.Ordinal);
        Assert.Contains(
            "RegKeyExists(HKEY_LOCAL_MACHINE, 'SYSTEM\\CurrentControlSet\\Services\\AppXSvc')",
            code,
            StringComparison.Ordinal);

        // The Store edition probe must inspect only the current user's AppModel
        // package repository using native registry APIs without spawning PowerShell.
        Assert.Contains(
            "Software\\Classes\\Local Settings\\Software\\Microsoft\\Windows\\CurrentVersion\\AppModel\\Repository\\Packages",
            code,
            StringComparison.Ordinal);
        Assert.Contains("RegGetSubkeyNames(", code, StringComparison.Ordinal);
        Assert.Contains("DeskBoxStorePackageIdentityName + '_'", code, StringComparison.Ordinal);
        Assert.DoesNotContain("powershell", code, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Get-AppxPackage", code, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Uninstall_StoreEditionUnknownState_FailsClosed()
    {
        string code = ReadRepositoryFile("installer/DeskBox.Uninstall.iss");

        // Both the /PURGEUSERDATA path and the interactive keep-or-remove path
        // must branch on the tri-state probe and treat Unknown exactly like
        // installed: the purge stays blocked and the dedicated message is shown.
        Assert.Equal(2, CountOccurrences(code, "case GetStoreDeskBoxInstallState of"));
        Assert.Equal(2, CountOccurrences(code, "StoreDeskBoxStateUnknown:"));
        Assert.Equal(2, CountOccurrences(code, "{cm:StoreEditionStateUnknown}"));
        Assert.Contains("{cm:StoreEditionDataPreserved}", code, StringComparison.Ordinal);
    }

    [Fact]
    public void StoreEditionMessages_AreLocalizedForEveryInstallerLanguage()
    {
        string messages = ReadRepositoryFile("installer/DeskBox.UninstallCustomMessages.iss");

        foreach (string language in InstallerLanguages)
        {
            foreach (string message in StoreEditionMessages)
            {
                Assert.Contains(
                    $"{language}.{message}=",
                    messages,
                    StringComparison.Ordinal);
            }
        }

        // The corrected copy must not claim the two editions share one
        // application-data directory: the Store edition keeps its data in its
        // own MSIX LocalCache and this uninstaller never touches it.
        Assert.DoesNotContain(
            "Both editions share the same application data",
            messages,
            StringComparison.Ordinal);
        Assert.DoesNotContain("两个版本共用同一应用数据目录", messages, StringComparison.Ordinal);
    }

    [Fact]
    public void UninstallCustomMessages_KeySetsAreAlignedAcrossLanguages()
    {
        string messages = ReadRepositoryFile("installer/DeskBox.UninstallCustomMessages.iss");
        string code = ReadRepositoryFile("installer/DeskBox.Uninstall.iss");
        var tables = InstallerLanguages.ToDictionary(
            language => language,
            _ => new HashSet<string>(StringComparer.Ordinal),
            StringComparer.Ordinal);

        foreach (string line in messages.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            int dotIndex = line.IndexOf('.');
            int equalsIndex = line.IndexOf('=');
            if (dotIndex <= 0 || equalsIndex <= dotIndex)
            {
                continue;
            }

            string language = line[..dotIndex].Trim();
            if (tables.TryGetValue(language, out HashSet<string>? keys))
            {
                keys.Add(line[(dotIndex + 1)..equalsIndex].Trim());
            }
        }

        HashSet<string> english = tables["english"];
        Assert.Contains("StoreEditionDataPreserved", english);
        Assert.Contains("StoreEditionStateUnknown", english);
        Assert.Contains("StoreEditionInstallNotice", english);
        foreach ((string language, HashSet<string> keys) in tables)
        {
            Assert.Equal(
                english.OrderBy(key => key, StringComparer.Ordinal),
                keys.OrderBy(key => key, StringComparer.Ordinal));
        }

        foreach (string message in StoreEditionMessages)
        {
            Assert.Contains("{cm:" + message + "}", code, StringComparison.Ordinal);
        }

        string installationCode = ReadRepositoryFile("installer/DeskBox.Installation.iss");
        Assert.Contains("{cm:StoreEditionInstallNotice}", installationCode, StringComparison.Ordinal);
    }

    [Fact]
    public void CustomMessageKeysAndPlaceholders_AreAlignedAcrossLanguages()
    {
        string messages = string.Join(
            Environment.NewLine,
            ReadRepositoryFile("installer/DeskBox.iss"),
            ReadRepositoryFile("installer/DeskBox.NewLanguageCustomMessages.iss"),
            ReadRepositoryFile("installer/DeskBox.UninstallCustomMessages.iss"),
            ReadRepositoryFile("installer/DeskBox.DependencyCustomMessages.iss"));
        var tables = InstallerLanguages.ToDictionary(
            language => language,
            _ => new Dictionary<string, string>(StringComparer.Ordinal),
            StringComparer.Ordinal);

        foreach (string line in messages.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            int equalsIndex = line.IndexOf('=');
            int dotIndex = line.IndexOf('.');
            if (dotIndex <= 0 || equalsIndex <= dotIndex)
            {
                continue;
            }

            string language = line[..dotIndex].Trim();
            if (!tables.TryGetValue(language, out Dictionary<string, string>? table))
            {
                continue;
            }

            string key = line[(dotIndex + 1)..equalsIndex].Trim();
            Assert.True(table.TryAdd(key, line[(equalsIndex + 1)..]), $"Duplicate {language}.{key}");
        }

        Dictionary<string, string> english = tables["english"];
        foreach ((string language, Dictionary<string, string> table) in tables)
        {
            Assert.Equal(
                english.Keys.OrderBy(key => key, StringComparer.Ordinal),
                table.Keys.OrderBy(key => key, StringComparer.Ordinal));

            foreach ((string key, string englishValue) in english)
            {
                Assert.Equal(
                    GetInnoPlaceholders(englishValue),
                    GetInnoPlaceholders(table[key]));
            }
        }
    }

    [Fact]
    public void TraditionalChinese_IsImmediatelyAfterSimplifiedChinese()
    {
        string simplified =
            "Name: \"chinesesimplified\"; MessagesFile: \"Languages\\ChineseSimplified.isl\"";
        string traditional =
            "Name: \"chinesetraditional\"; MessagesFile: \"Languages\\ChineseTraditional.isl\"";

        foreach (string script in new[] { "installer/DeskBox.iss", "installer/DeskBox.arm64.iss" })
        {
            string content = ReadRepositoryFile(script);
            int simplifiedIndex = content.IndexOf(simplified, StringComparison.Ordinal);
            int traditionalIndex = content.IndexOf(traditional, StringComparison.Ordinal);

            Assert.True(simplifiedIndex >= 0);
            Assert.True(traditionalIndex > simplifiedIndex);
            Assert.Contains(
                "#include \"DeskBox.DependencyCustomMessages.iss\"",
                content,
                StringComparison.Ordinal);
            Assert.Contains(
                "AppComments={cm:RuntimeDependencyComment}",
                content,
                StringComparison.Ordinal);
        }

        string languageFile = ReadRepositoryFile("installer/Languages/ChineseTraditional.isl");
        Assert.Contains("LanguageName=繁體中文", languageFile, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("hindi", "hi-IN")]
    [InlineData("spanish", "es-ES")]
    [InlineData("french", "fr-FR")]
    [InlineData("arabic", "ar-SA")]
    [InlineData("bengali", "bn-BD")]
    [InlineData("russian", "ru-RU")]
    [InlineData("korean", "ko-KR")]
    [InlineData("turkish", "tr-TR")]
    [InlineData("chinesetraditional", "zh-TW")]
    public void InstallerLanguage_IsPassedToFirstAppLaunch(
        string installerLanguage,
        string appLanguage)
    {
        foreach (string script in new[] { "installer/DeskBox.iss", "installer/DeskBox.arm64.iss" })
        {
            string content = ReadRepositoryFile(script);
            Assert.Contains(
                $"ActiveLanguage = '{installerLanguage}' then Result := '{appLanguage}'",
                content,
                StringComparison.Ordinal);
            Assert.Contains(
                "#include \"DeskBox.Uninstall.iss\"",
                content,
                StringComparison.Ordinal);
        }
    }

    [Fact]
    public void DirectInstaller_DiscoversHeuristicInstallationsAndFiltersExclusions()
    {
        string installation = ReadRepositoryFile("installer/DeskBox.Installation.iss");

        Assert.Contains("if Pos('{', TrimmedPath) > 0 then", installation, StringComparison.Ordinal);
        Assert.Contains("UnquoteExecutablePath", installation, StringComparison.Ordinal);
        Assert.Contains("TryGetUserProfileRootForPath", installation, StringComparison.Ordinal);
        Assert.Contains("IsOtherUserProfileInstallPath", installation, StringComparison.Ordinal);
        Assert.Contains("IsExcludedHeuristicInstallPath", installation, StringComparison.Ordinal);
        Assert.Contains("AddHeuristicInstallCandidate", installation, StringComparison.Ordinal);
        Assert.Contains("AddStartupRunInstallCandidate", installation, StringComparison.Ordinal);
        Assert.Contains("AddLoadedUserHivesCandidates", installation, StringComparison.Ordinal);
        Assert.Contains("HasLoadedUserHiveRegistrationForPath(ExistingInstallPath)", installation, StringComparison.Ordinal);
        Assert.Contains("AddStartupScheduledTaskCandidates", installation, StringComparison.Ordinal);
        Assert.Contains("AddAllUserProfileInstallCandidates", installation, StringComparison.Ordinal);
        Assert.Contains("AddRunningProcessInstallCandidates", installation, StringComparison.Ordinal);
        Assert.Contains("AddRunningProcessCandidatesViaWin32", installation, StringComparison.Ordinal);
        Assert.Contains("WbemScripting.SWbemLocator", installation, StringComparison.Ordinal);
        Assert.Contains("SELECT ExecutablePath FROM Win32_Process WHERE Name = ''DeskBox.exe''", installation, StringComparison.Ordinal);

        Assert.Contains("'\\WINDOWSAPPS\\'", installation, StringComparison.Ordinal);
        Assert.Contains("'\\APPDATA\\LOCAL\\TEMP\\'", installation, StringComparison.Ordinal);
        Assert.Contains("'\\APPDATA\\LOCAL\\DESKBOX\\UPDATES\\'", installation, StringComparison.Ordinal);
        Assert.Contains("'\\BIN\\DEBUG\\'", installation, StringComparison.Ordinal);
        Assert.Contains("'\\BIN\\RELEASE\\'", installation, StringComparison.Ordinal);
        Assert.Contains("'\\.ARTIFACTS\\'", installation, StringComparison.Ordinal);
        Assert.Contains("'\\ARTIFACTS\\'", installation, StringComparison.Ordinal);
        Assert.Contains("'\\APPPACKAGES\\'", installation, StringComparison.Ordinal);
    }

    [Fact]
    public void InstallerScripts_RefuseUnsignedRetailBuildsUnlessTheBuildOptsIn()
    {
        const string gate = "#ifndef DeskBoxAllowUnsignedOutput";
        const string errorDirective = "#error Compiling a retail installer without signing.";

        foreach (string script in new[] { "installer/DeskBox.iss", "installer/DeskBox.arm64.iss" })
        {
            string source = ReadRepositoryFile(script);
            int gateIndex = source.IndexOf(gate, StringComparison.Ordinal);
            Assert.True(gateIndex >= 0, $"{script} must carry the unsigned-output gate");
            Assert.Contains(errorDirective, source, StringComparison.Ordinal);

            // Ahead of [Setup], so a refused build never gets as far as evaluating settings.
            Assert.True(
                gateIndex < source.IndexOf("[Setup]", StringComparison.Ordinal),
                $"{script}: the gate must precede [Setup]");
        }

        // The gate must stay out of the shared sections: two contract-test probes include
        // those without any signing define and have to keep compiling.
        foreach (string shared in new[]
                 {
                     "installer/DeskBox.Installation.iss",
                     "installer/DeskBox.Migration.iss",
                     "installer/DeskBox.Uninstall.iss",
                     "installer/DeskBox.Dependencies.iss",
                     "installer/DeskBox.Dependencies.arm64.iss"
                 })
        {
            Assert.DoesNotContain(errorDirective, ReadRepositoryFile(shared), StringComparison.Ordinal);
        }

        // The CI audit build is the one pipeline caller that produces unsigned output on
        // purpose; it states so, while the signing branch keeps passing DeskBoxUseSignTool.
        string stage7c1 = ReadRepositoryFile("scripts/build-stage-7c1-distribution.ps1");
        Assert.Contains("\"/DDeskBoxAllowUnsignedOutput=1\"", stage7c1, StringComparison.Ordinal);
        Assert.Contains("\"/DDeskBoxUseSignTool=1\"", stage7c1, StringComparison.Ordinal);

        string? isccPath = TryFindInnoSetupCompiler();
        if (isccPath is null)
        {
            return;
        }

        // Behavioural half: the compiler really refuses the build that stays silent.
        string repoRoot = FindRepositoryRoot();
        string scratch = Path.Combine(
            Path.GetTempPath(),
            "DeskBox-InstallerGate-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(scratch);
        try
        {
            Exception? refusal = Record.Exception(() => RunProcessOrThrow(
                isccPath,
                [
                    "/Qp",
                    "/DDeskBoxNativeAot=1",
                    "/DDeskBoxBundledRuntime=1",
                    $"/DMyAppReleaseDir={scratch}",
                    $"/O{scratch}",
                    Path.Combine(repoRoot, "installer", "DeskBox.iss")
                ]));
            Assert.NotNull(refusal);
            Assert.Contains("retail installer without signing", refusal!.ToString(), StringComparison.Ordinal);
            Assert.Empty(Directory.GetFiles(scratch, "*.exe"));
        }
        finally
        {
            try
            {
                if (Directory.Exists(scratch))
                {
                    Directory.Delete(scratch, recursive: true);
                }
            }
            catch
            {
            }
        }
    }

    [Fact]
    public void LegacyUpdatesOfferLocalizedRepairWithoutLaunchingArbitraryPaths()
    {
        string messages = ReadRepositoryFile("installer/DeskBox.UpdateMessages.iss");
        foreach (string lang in InstallerLanguages)
        {
            Assert.Contains(lang + ".UpdateManualRepair=", messages, StringComparison.Ordinal);
            Assert.Contains(lang + ".UpdateShellBusy=", messages, StringComparison.Ordinal);
            Assert.Contains("MCP", Assert.Single(messages.Split('\n').Where(value =>
                value.StartsWith(lang + ".UpdateImageBusy=", StringComparison.Ordinal))));
            string line = Assert.Single(messages.Split('\n').Where(value =>
                value.StartsWith(lang + ".UpdateArm64Required=", StringComparison.Ordinal)));
            Assert.Contains("ARM64", line);
            Assert.Contains("%1", line);
        }
        string update = ReadRepositoryFile("installer/DeskBox.Update.iss");
        Assert.Contains("IsAdmin or IsAdminInstallMode", update);
        Assert.Contains("not InstallCandidateListContains(Candidate)", update);
        Assert.Contains("not SameInstallPath(Candidate, ExplicitDirectory)", update);
        Assert.Contains("ExecAsOriginalUser", update);
        Assert.Contains("https://deskbox.fun/download/", update);
        string install = ReadRepositoryFile("installer/DeskBox.Installation.iss");
        Assert.Contains("not IsX64Compatible", install);
        Assert.True(install.IndexOf("not IsX64Compatible", StringComparison.Ordinal) <
                    install.IndexOf("if IsDeskBoxUpdateRun then", StringComparison.Ordinal));
    }

    [Fact]
    public void ShellExtension_IsStagedOnceBeforeTheMainImageForBothArchitectures()
    {
        foreach (string name in new[] { "DeskBox.iss", "DeskBox.arm64.iss" })
        {
            string source = ReadRepositoryFile($"installer/{name}");
            Assert.Contains("#include \"DeskBox.CoreImages.iss\"", source, StringComparison.Ordinal);
            string filter = Assert.Single(source.Split('\n').Where(l => l.StartsWith("CloseApplicationsFilter=")));
            Assert.DoesNotContain("deskbox_shell_ext.dll", filter, StringComparison.OrdinalIgnoreCase);
            string[] wildcards = source.Split('\n').Where(l => l.StartsWith("Source: \"{#MyAppReleaseDir}\\*\"")).ToArray();
            Assert.Equal(2, wildcards.Length);
            Assert.All(wildcards, l => Assert.Contains(",deskbox_shell_ext.dll,", l, StringComparison.OrdinalIgnoreCase));
        }
    }

    [Fact]
    public void DirectInstaller_ShellExtension_MappedUpgradeBusyRollbackAndRepair()
    {
        string? compiler = TryFindInnoSetupCompiler();
        if (compiler is null)
        {
            Assert.False(Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true" &&
                         Environment.GetEnvironmentVariable("RUNNER_ARCH") == "X64",
                "The Windows CI job needs Inno Setup to run the shell extension upgrade probe.");
            return;
        }

        string root = Directory.CreateTempSubdirectory("DeskBox-ShellGuard-").FullName;
        try
        {
            string installer = Path.Combine(FindRepositoryRoot(), "installer");
            string payload = Directory.CreateDirectory(Path.Combine(root, "payload")).FullName;
            string target = Directory.CreateDirectory(Path.Combine(root, "target")).FullName;
            string image = Path.Combine(target, "DeskBox.exe");
            const string dll = "deskbox_shell_ext.dll";
            string extension = Path.Combine(target, dll);
            string stop = Path.Combine(root, "abort-before-copy");
            string canary = Path.Combine(target, ".deskbox-shell-" + new string('0', 64) + "-0.retired");
            File.WriteAllText(canary, "not a retired extension");
            File.WriteAllText(image, "old app");
            File.WriteAllText(extension, "old DLL");
            File.WriteAllText(Path.Combine(payload, "DeskBox.exe"), "new app");
            File.WriteAllText(Path.Combine(payload, dll), "new DLL");

            string script = Path.Combine(root, "probe.iss");
            File.WriteAllText(script, $$"""
                #define MyAppReleaseDir "{{payload}}"
                #define MyAppExeName "DeskBox.exe"
                #define DeskBoxInstallerPeMachineHex "$8664"
                [Setup]
                AppName=DeskBoxShellGuardProbe
                AppVersion=1
                DefaultDirName={{target}}
                UsePreviousAppDir=no
                Uninstallable=no
                PrivilegesRequired=lowest
                CloseApplications=no
                OutputDir={{root}}
                OutputBaseFilename=probe
                [CustomMessages]
                UpdateImageBusy=Image busy
                UpdateShellBusy=Extension busy
                #include "{{installer}}\DeskBox.CoreImages.iss"
                #include "{{installer}}\DeskBox.Installation.iss"
                #include "{{installer}}\DeskBox.ImageGuard.iss"
                [Code]
                procedure CurStepChanged(CurStep: TSetupStep);
                begin
                  if (CurStep = ssInstall) and FileExists('{{stop}}') then Abort;
                end;
                """, System.Text.Encoding.UTF8);
            RunProcessOrThrow(compiler, ["/Q", script]);
            string exe = Path.Combine(root, "probe.exe");
            string[] args = ["/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART"];

            // An exclusive lock prevents even a rename. No other image may change.
            using (File.Open(extension, FileMode.Open, FileAccess.Read, FileShare.Read))
                Assert.NotEqual(0, RunProcess(exe, args).ExitCode);
            Assert.Equal("old app", File.ReadAllText(image));
            Assert.Equal("old DLL", File.ReadAllText(extension));

            File.WriteAllText(stop, "");
            string log = Path.Combine(root, "rollback.log");
            Assert.NotEqual(0, RunProcess(exe, [.. args, $"/LOG={log}"]).ExitCode);
            Assert.Contains("Restored previous DeskBox shell extension.", File.ReadAllText(log), StringComparison.Ordinal);
            Assert.Equal("old DLL", File.ReadAllText(extension));
            Assert.Equal("old app", File.ReadAllText(image));
            File.Delete(stop);

            // Keep an actual view of the old bytes while the installer promotes the new DLL.
            using (var stream = File.Open(extension, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            using (var map = System.IO.MemoryMappedFiles.MemoryMappedFile.CreateFromFile(stream, null, 0,
                       System.IO.MemoryMappedFiles.MemoryMappedFileAccess.Read, HandleInheritability.None, false))
            using (var view = map.CreateViewAccessor(0, 0, System.IO.MemoryMappedFiles.MemoryMappedFileAccess.Read))
            {
                RunProcessOrThrow(exe, args);
                Assert.Equal((byte)'o', view.ReadByte(0));
                Assert.Equal("new DLL", File.ReadAllText(extension));
                Assert.Equal("new app", File.ReadAllText(image));
            }
            // Repair should reuse a matching file even under a non-delete-sharing handle.
            using (File.Open(extension, FileMode.Open, FileAccess.Read, FileShare.Read))
                RunProcessOrThrow(exe, args);
            Assert.Equal("new DLL", File.ReadAllText(extension));
            Assert.Equal("not a retired extension", File.ReadAllText(canary));
            Assert.Equal(canary, Assert.Single(Directory.GetFiles(target, "*.retired")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void DirectInstaller_ImageGuard_BlocksReconnectionAndSkippedExeBeforePayload()
    {
        string? compiler = TryFindInnoSetupCompiler();
        if (compiler is null)
            return;

        string root = Directory.CreateTempSubdirectory("DeskBox-ImageGuard-").FullName;
        try
        {
            string installer = Path.Combine(FindRepositoryRoot(), "installer");
            string payload = Directory.CreateDirectory(Path.Combine(root, "payload")).FullName;
            string target = Directory.CreateDirectory(Path.Combine(root, "target")).FullName;
            string image = Path.Combine(target, "DeskBox.exe");
            string marker = Path.Combine(target, "Assets", "other.txt");
            File.WriteAllText(image, "old");
            File.WriteAllText(Path.Combine(payload, "DeskBox.exe"), "new");
            Directory.CreateDirectory(Path.Combine(payload, "Assets"));
            File.WriteAllText(Path.Combine(payload, "Assets", "other.txt"), "payload");
            string script = Path.Combine(root, "guard.iss");
            File.WriteAllText(script, $$"""
                #define MyAppReleaseDir "{{payload}}"
                #define MyAppExeName "DeskBox.exe"
                #define DeskBoxInstallerPeMachineHex "$8664"
                [Setup]
                AppName=DeskBoxImageGuardProbe
                AppVersion=1
                DefaultDirName={{target}}
                UsePreviousAppDir=no
                Uninstallable=no
                PrivilegesRequired=lowest
                CloseApplications=no
                OutputDir={{root}}
                OutputBaseFilename=probe
                [CustomMessages]
                UpdateImageBusy=Cannot replace image
                [Files]
                Source: "{{payload}}\DeskBox.exe"; DestDir: "{app}"; Flags: ignoreversion; BeforeInstall: ReleaseDeskBoxImage; Check: CopyImage
                Source: "{{payload}}\*"; DestDir: "{code:VerifiedDeskBoxDir}"; Excludes: "DeskBox.exe"; Flags: ignoreversion recursesubdirs createallsubdirs
                #include "{{installer}}\DeskBox.Installation.iss"
                #include "{{installer}}\DeskBox.ImageGuard.iss"
                [Code]
                function CopyImage: Boolean;
                begin
                  Result := not FileExists('{{root}}\skip');
                end;
                """, System.Text.Encoding.UTF8);
            RunProcessOrThrow(compiler, ["/Q", script]);
            string probe = Path.Combine(root, "probe.exe");
            string[] args = ["/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART"];
            using (File.Open(image, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                Assert.NotEqual(0, RunProcess(probe, args).ExitCode);
                Assert.False(File.Exists(marker));
            }
            Assert.Equal("old", File.ReadAllText(image));
            File.WriteAllText(Path.Combine(root, "skip"), "");
            string skipLog = Path.Combine(root, "skip.log");
            Assert.True(RunProcess(probe, [.. args, $"/LOG={skipLog}"]).ExitCode != 0, File.ReadAllText(skipLog));
            Assert.False(File.Exists(marker));
            File.Delete(Path.Combine(root, "skip"));
            RunProcessOrThrow(probe, args);
            Assert.Equal("new", File.ReadAllText(image));
            Assert.Equal("payload", File.ReadAllText(marker));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void DirectInstaller_InstallationScript_CompilesAndEvaluatesDiscoveryRules()
    {
        string? isccPath = TryFindInnoSetupCompiler();
        if (isccPath is null)
        {
            return;
        }

        string repoRoot = FindRepositoryRoot();
        string tempRoot = Path.Combine(
            Path.GetTempPath(),
            "DeskBox-InstallerContract-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            string fakePublish = Path.Combine(tempRoot, "publish");
            Directory.CreateDirectory(Path.Combine(fakePublish, "Assets"));
            File.WriteAllText(Path.Combine(fakePublish, "DeskBox.exe"), "MZ");
            File.WriteAllText(Path.Combine(fakePublish, "DeskBox.Updater.exe"), "MZ");
            File.WriteAllText(Path.Combine(fakePublish, "DeskBox.ThumbnailProxy.exe"), "MZ");
            File.WriteAllText(Path.Combine(fakePublish, "deskbox_native.dll"), "MZ");
            File.WriteAllText(Path.Combine(fakePublish, "DeskBox.InstallManifest.txt"), "DeskBox.exe");
            File.Copy(
                Path.Combine(repoRoot, "src", "DeskBox", "Assets", "deskbox.ico"),
                Path.Combine(fakePublish, "Assets", "deskbox.ico"),
                overwrite: true);

            string compiledInstallerDir = Path.Combine(tempRoot, "compiled");
            Directory.CreateDirectory(compiledInstallerDir);
            foreach (string scriptName in new[] { "DeskBox.iss", "DeskBox.arm64.iss" })
            {
                RunProcessOrThrow(
                    isccPath,
                    [
                        "/Qp",
                        "/DDeskBoxNativeAot=1",
                        "/DDeskBoxBundledRuntime=1",
                        // The installer scripts refuse an unsigned retail build unless the
                        // build opts in; this probe installer is never distributed.
                        "/DDeskBoxAllowUnsignedOutput=1",
                        $"/DMyAppReleaseDir={fakePublish}",
                        $"/O{compiledInstallerDir}",
                        Path.Combine(repoRoot, "installer", scriptName)
                    ]);
            }

            foreach (string compiledExe in Directory.GetFiles(compiledInstallerDir, "*.exe"))
            {
                byte[] compiledBytes = File.ReadAllBytes(compiledExe);
                string asciiView = System.Text.Encoding.ASCII.GetString(compiledBytes);
                string utf16View = System.Text.Encoding.Unicode.GetString(compiledBytes);
                Assert.DoesNotContain("powershell.exe", asciiView, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("powershell.exe", utf16View, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("-ExecutionPolicy", asciiView, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("-ExecutionPolicy", utf16View, StringComparison.OrdinalIgnoreCase);
            }

            if (System.Runtime.InteropServices.RuntimeInformation.OSArchitecture ==
                System.Runtime.InteropServices.Architecture.X64)
            {
                string arm64InstallerExe = Directory.GetFiles(compiledInstallerDir, "*_arm64.exe").Single();
                string arm64RejectLog = Path.Combine(tempRoot, "arm64-on-x64.log");
                using (var arm64Proc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = arm64InstallerExe,
                    Arguments = $"/CURRENTUSER /LANG=chinesesimplified /VERYSILENT /SUPPRESSMSGBOXES \"/LOG={arm64RejectLog}\"",
                    UseShellExecute = false,
                    CreateNoWindow = true
                }))
                {
                    Assert.NotNull(arm64Proc);
                    Assert.True(arm64Proc.WaitForExit(15000), "ARM64 architecture rejection probe timed out.");
                    Assert.NotEqual(0, arm64Proc.ExitCode);
                }

                string arm64RejectLogText = File.ReadAllText(arm64RejectLog);
                Assert.Contains("_x64.exe", arm64RejectLogText, StringComparison.Ordinal);
                Assert.Contains("仅适用于 ARM64 处理器电脑", arm64RejectLogText, StringComparison.Ordinal);

                // Compatibility shims are host policy and can be silently ignored.
                // Exercise Inno's real early version rejection with the shipped
                // language tables, without ever starting an installable payload.
                string installerDir = Path.Combine(repoRoot, "installer");
                string retailScript = File.ReadAllText(Path.Combine(installerDir, "DeskBox.iss"));
                Assert.Contains("MinVersion=10.0.19041", retailScript, StringComparison.Ordinal);
                int languagesStart = retailScript.IndexOf("[Languages]", StringComparison.Ordinal);
                int languagesEnd = retailScript.IndexOf("[Messages]", languagesStart, StringComparison.Ordinal);
                string languages = retailScript[languagesStart..languagesEnd].Replace(
                    "MessagesFile: \"Languages", $"MessagesFile: \"{installerDir}\\Languages", StringComparison.Ordinal);
                string versionProbe = Path.Combine(tempRoot, "MinVersionProbe.iss");
                File.WriteAllText(versionProbe, $$"""
                    #define MyAppOutputBaseName "DeskBoxProbe"
                    #define MyAppVersion "1.0"
                    #define MyAppRuntimeArchitecture "x64"
                    [Setup]
                    AppName=DeskBoxMinVersionProbe
                    AppVersion=1.0
                    MinVersion=99.0
                    CreateAppDir=no
                    Uninstallable=no
                    PrivilegesRequired=lowest
                    OutputBaseFilename=MinVersionProbe
                    {{languages}}
                    [Messages]
                    #include "{{Path.Combine(installerDir, "DeskBox.StartupErrorMessages.iss")}}"
                    [Code]
                    function InitializeSetup(): Boolean;
                    begin
                      Result := False;
                    end;
                    """, System.Text.Encoding.UTF8);
                RunProcessOrThrow(isccPath, ["/Qp", $"/O{compiledInstallerDir}", versionProbe]);
                string compatRejectLog = Path.Combine(tempRoot, "minversion.log");
                using (var probe = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = Path.Combine(compiledInstallerDir, "MinVersionProbe.exe"),
                    Arguments = $"/LANG=chinesesimplified /VERYSILENT /SUPPRESSMSGBOXES \"/LOG={compatRejectLog}\"",
                    UseShellExecute = false,
                    CreateNoWindow = true
                }))
                {
                    Assert.NotNull(probe);
                    Assert.True(probe.WaitForExit(15000), "Minimum-version probe timed out.");
                    Assert.NotEqual(0, probe.ExitCode);
                }

                string compatRejectLogText = File.ReadAllText(compatRejectLog);
                Assert.Contains("以兼容模式运行这个程序", compatRejectLogText, StringComparison.Ordinal);
            }

            string installationScriptPath = Path.Combine(repoRoot, "installer", "DeskBox.Installation.iss");
            string uninstallScriptPath = Path.Combine(repoRoot, "installer", "DeskBox.Uninstall.iss");
            string storeProbeRegBase = @"Software\DeskBoxInstallerProbe_" + Guid.NewGuid().ToString("N");
            string currentUserProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile).TrimEnd('\\');
            string usersRoot = Path.GetDirectoryName(currentUserProfile) ?? @"C:\Users";
            string probeScriptPath = Path.Combine(tempRoot, "DiscoveryProbe.iss");
            string probeOutputDir = Path.Combine(tempRoot, "probe");
            Directory.CreateDirectory(probeOutputDir);

            File.WriteAllText(
                probeScriptPath,
                $$"""
                #define MyAppExeName "DeskBox.exe"
                #define DeskBoxInstallerPeMachineHex "$8664"

                [Setup]
                AppName=DeskBoxDiscoveryProbe
                AppVersion=1.6.0
                DefaultDirName={autopf}\DeskBoxDiscoveryProbe
                PrivilegesRequired=lowest
                OutputDir={{probeOutputDir}}
                OutputBaseFilename=DeskBoxDiscoveryProbe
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
                StoreEditionDataPreserved=Preserved
                StoreEditionStateUnknown=Unknown
                StoreEditionInstallNotice=StoreNotice
                KeepUserDataPrompt=Keep
                KeepUserDataButton=KeepBtn
                DeleteUserDataButton=DelBtn
                ManagedStoragePreservedBody=%1
                ManagedStorageShortcutPrompt=Shortcut

                #include "{{installationScriptPath}}"

                [Code]
                const
                  DeskBoxAppCompatLayersKey = 'Software\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Layers';

                #include "{{uninstallScriptPath}}"

                [Code]
                procedure LogBool(Tag: string; Value: Boolean);
                begin
                  if Value then
                    Log('PROBE:' + Tag + '=1')
                  else
                    Log('PROBE:' + Tag + '=0');
                end;

                function InitializeSetup: Boolean;
                var
                  SelfExePath: string;
                  Image: THandle;
                begin
                  Log('PROBE:BRACE=' + NormalizeDirPath('C:\Portable\{LiteralBrace}\DeskBox\'));
                  Log('PROBE:UNQUOTE_SPACE=' + UnquoteExecutablePath('C:\Program Files\DeskBox\DeskBox.exe'));
                  Log('PROBE:UNQUOTE_QUOTED=' + UnquoteExecutablePath('"C:\Users\Test User\Desktop\DeskBox\DeskBox.exe"'));
                  LogBool('PERUSER_DESKTOP_POC', IsPerUserProfileInstallPath('{{currentUserProfile}}\Desktop\DeskBox-160-poc-vm-x64\DeskBox-160-poc-vm-x64'));
                  LogBool('PERUSER_OTHER_ACCOUNT', IsPerUserProfileInstallPath('{{usersRoot}}\AnotherDeskBoxUser\Desktop\DeskBox'));
                  LogBool('PERUSER_PUBLIC', IsPerUserProfileInstallPath('{{usersRoot}}\Public\DeskBox'));
                  LogBool('PERUSER_PF', IsPerUserProfileInstallPath(ExpandConstant('{commonpf}\DeskBox')));
                  LogBool('PERUSER_PORTABLE_DRIVE', IsPerUserProfileInstallPath('D:\PortableApps\DeskBox'));
                  LogBool('EXCL_STORE', IsExcludedHeuristicInstallPath('C:\Program Files\WindowsApps\D1FC332A.DeskBoxWidgets_1.6.0.0_x64\DeskBox'));
                  LogBool('EXCL_ALIAS', IsExcludedHeuristicInstallPath(ExpandConstant('{localappdata}\Microsoft\WindowsApps')));
                  LogBool('EXCL_TEMP', IsExcludedHeuristicInstallPath(ExpandConstant('{%TEMP}\DeskBoxExtract')));
                  LogBool('EXCL_UPDATES', IsExcludedHeuristicInstallPath(ExpandConstant('{localappdata}\DeskBox\updates\1.6.0')));
                  LogBool('EXCL_DEBUG', IsExcludedHeuristicInstallPath('D:\project\wingezi\src\DeskBox\bin\Debug\net10.0-windows10.0.22621.0'));
                  LogBool('EXCL_ARTIFACTS', IsExcludedHeuristicInstallPath('D:\project\wingezi\.artifacts\aot-retail\win-x64\publish'));
                  LogBool('EXCL_OTHER_USER_IN_USER_MODE', IsExcludedHeuristicInstallPath('{{usersRoot}}\AnotherDeskBoxUser\AppData\Local\Programs\DeskBox'));
                  LogBool('EXCL_OWN_DESKTOP_POC', IsExcludedHeuristicInstallPath('{{currentUserProfile}}\Desktop\DeskBox-160-poc-vm-x64\DeskBox-160-poc-vm-x64'));
                  LogBool('EXCL_PORTABLE_DRIVE', IsExcludedHeuristicInstallPath('D:\PortableApps\DeskBox'));
                  LogBool('SID_USER', IsLoadedUserAccountSid('S-1-5-21-2861986738-4030568935-1047302796-1000'));
                  LogBool('SID_CLASSES', IsLoadedUserAccountSid('S-1-5-21-2861986738-4030568935-1047302796-1000_Classes'));
                  LogBool('SID_SYSTEM', IsLoadedUserAccountSid('S-1-5-18'));
                  LogBool('TASK_EXACT', IsInstallStartupTaskName('DeskBox User Startup'));
                  LogBool('TASK_SID', IsInstallStartupTaskName('DeskBox User Startup-S-1-5-21-2861986738-4030568935-1047302796-1000'));
                  LogBool('TASK_UNRELATED', IsInstallStartupTaskName('Other Startup Task'));
                  LogBool('WIN32_SELF_PATH', TryQueryProcessExecutablePath(GetCurrentProcessId, SelfExePath) and FileExists(SelfExePath));
                  LogBool('WIN32_SELF_ACTIVE', IsProcessStillActive(GetCurrentProcessId));
                  LogBool('IMAGE_RUNNING', not TryReserveDeskBoxImage(SelfExePath, Image));
                  LogBool('IMAGE_MISSING', TryReserveDeskBoxImage('{{tempRoot}}\Missing.exe', Image) and (Image = 0));
                  SaveStringToFile('{{tempRoot}}\Idle.exe', 'stub', False);
                  LogBool('IMAGE_IDLE', TryReserveDeskBoxImage('{{tempRoot}}\Idle.exe', Image) and (Image <> 0));
                  CloseHandle(Image);
                  LogBool('IMAGE_RELEASED', DeleteFile('{{tempRoot}}\Idle.exe'));
                  try
                    RegWriteStringValue(HKEY_CURRENT_USER, '{{storeProbeRegBase}}\Installed\AppModel\Repository\Packages\D1FC332A.DeskBoxWidgets_1.6.0.0_x64__abc', '', '');
                    RegWriteStringValue(HKEY_CURRENT_USER, '{{storeProbeRegBase}}\NotInstalled\AppModel\Repository\Packages\OtherVendor.OtherApp_1.0.0.0_x64__xyz', '', '');
                    RegWriteStringValue(HKEY_CURRENT_USER, '{{storeProbeRegBase}}\FreshProfile\Explorer', '', '');
                    Log('PROBE:STORE_INSTALLED=' + IntToStr(ProbeStoreDeskBoxRegistryKey(HKEY_CURRENT_USER, '{{storeProbeRegBase}}\Installed\AppModel\Repository\Packages', '{{storeProbeRegBase}}\Installed')));
                    Log('PROBE:STORE_NOT_INSTALLED=' + IntToStr(ProbeStoreDeskBoxRegistryKey(HKEY_CURRENT_USER, '{{storeProbeRegBase}}\NotInstalled\AppModel\Repository\Packages', '{{storeProbeRegBase}}\NotInstalled')));
                    Log('PROBE:STORE_FRESH_PROFILE=' + IntToStr(ProbeStoreDeskBoxRegistryKey(HKEY_CURRENT_USER, '{{storeProbeRegBase}}\FreshProfile\AppModel\Repository\Packages', '{{storeProbeRegBase}}\FreshProfile')));
                    Log('PROBE:STORE_UNKNOWN=' + IntToStr(ProbeStoreDeskBoxRegistryKey(HKEY_CURRENT_USER, '{{storeProbeRegBase}}\MissingAncestor\AppModel\Repository\Packages', '{{storeProbeRegBase}}\MissingAncestor')));
                  finally
                    RegDeleteKeyIncludingSubkeys(HKEY_CURRENT_USER, '{{storeProbeRegBase}}');
                  end;
                  AddRunningProcessInstallCandidates;
                  AddStartupScheduledTaskCandidates;
                  ExistingInstallCount := 0;
                  ExistingInstallPath := '';
                  SetArrayLength(RunningUnregisteredProcessPaths, 0);
                  ForceDirectories('{{tempRoot}}\PortableUnregistered');
                  SaveStringToFile('{{tempRoot}}\PortableUnregistered\DeskBox.exe', 'stub', False);
                  ForceDirectories('{{tempRoot}}\RegisteredWithUninstaller');
                  SaveStringToFile('{{tempRoot}}\RegisteredWithUninstaller\DeskBox.exe', 'stub', False);
                  SaveStringToFile('{{tempRoot}}\RegisteredWithUninstaller\unins000.dat', 'stub', False);
                  LogBool('FOOTPRINT_PORTABLE', HasAnyInstallFootprintForPath('{{tempRoot}}\PortableUnregistered'));
                  LogBool('FOOTPRINT_UNINS', HasAnyInstallFootprintForPath('{{tempRoot}}\RegisteredWithUninstaller'));
                  LogBool('MIGRATE_SELF_PERUSER', CanMigrateCurrentUserInstallPath('{{currentUserProfile}}\AppData\Local\Programs\DeskBox'));
                  LogBool('MIGRATE_OTHER_USER', CanMigrateCurrentUserInstallPath('{{usersRoot}}\AnotherDeskBoxUser\AppData\Local\Programs\DeskBox'));
                  LogBool('MIGRATE_TARGET_PF', IsPerUserMigrationTargetCompatible('C:\Program Files\DeskBox', '{{currentUserProfile}}\AppData\Local\Programs\DeskBox'));
                  LogBool('MIGRATE_TARGET_PROFILE', IsPerUserMigrationTargetCompatible('{{currentUserProfile}}\AppData\Local\Programs\DeskBox', '{{currentUserProfile}}\AppData\Local\Programs\DeskBox'));
                  ForceDirectories('{{tempRoot}}\PerUserMig');
                  SaveStringToFile('{{tempRoot}}\PerUserMig\DeskBox.exe', 'stub', False);
                  SaveStringToFile('{{tempRoot}}\PerUserMig\unrelated-user-note.txt', 'keep', False);
                  SelfExePath := '';
                  LogBool('MIGRATE_EXEC_CLEANUP', MigrateOutOldPerUserInstallation('{{tempRoot}}\PerUserMig', SelfExePath));
                  LogBool('MIGRATE_EXE_GONE', not FileExists('{{tempRoot}}\PerUserMig\DeskBox.exe'));
                  LogBool('MIGRATE_NOTE_KEPT', FileExists('{{tempRoot}}\PerUserMig\unrelated-user-note.txt'));
                  // Excluded temp root is bypassed only when probing outside %TEMP%; testHasAnyInstallFootprint directly above,
                  // and test AddRunningUnregisteredProcessPath + AddHeuristicInstallCandidate separation:
                  AddRunningUnregisteredProcessPath('D:\PortableApps\DeskBox', 'probe');
                  Log('PROBE:UNREG_COUNT=' + IntToStr(GetArrayLength(RunningUnregisteredProcessPaths)));
                  Log('PROBE:INSTALL_COUNT_AFTER_UNREG=' + IntToStr(ExistingInstallCount));
                  Log('PROBE:DONE');
                  Result := False;
                end;
                """);

            RunProcessOrThrow(isccPath, ["/Qp", probeScriptPath]);

            string probeExePath = Path.Combine(probeOutputDir, "DeskBoxDiscoveryProbe.exe");
            string probeLogPath = Path.Combine(tempRoot, "probe.log");
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = probeExePath,
                Arguments = $"/VERYSILENT /SUPPRESSMSGBOXES \"/LOG={probeLogPath}\"",
                UseShellExecute = false,
                CreateNoWindow = true
            });
            Assert.NotNull(process);
            Assert.True(process.WaitForExit(15000), "Discovery probe installer timed out.");

            string log = File.ReadAllText(probeLogPath);
            Assert.Contains(@"PROBE:BRACE=C:\Portable\{LiteralBrace}\DeskBox", log, StringComparison.Ordinal);
            Assert.Contains(@"PROBE:UNQUOTE_SPACE=C:\Program Files\DeskBox\DeskBox.exe", log, StringComparison.Ordinal);
            Assert.Contains(@"PROBE:UNQUOTE_QUOTED=C:\Users\Test User\Desktop\DeskBox\DeskBox.exe", log, StringComparison.Ordinal);
            Assert.Contains("PROBE:PERUSER_DESKTOP_POC=1", log, StringComparison.Ordinal);
            Assert.Contains("PROBE:PERUSER_OTHER_ACCOUNT=1", log, StringComparison.Ordinal);
            Assert.Contains("PROBE:PERUSER_PUBLIC=0", log, StringComparison.Ordinal);
            Assert.Contains("PROBE:PERUSER_PF=0", log, StringComparison.Ordinal);
            Assert.Contains("PROBE:PERUSER_PORTABLE_DRIVE=0", log, StringComparison.Ordinal);
            Assert.Contains("PROBE:EXCL_STORE=1", log, StringComparison.Ordinal);
            Assert.Contains("PROBE:EXCL_ALIAS=1", log, StringComparison.Ordinal);
            Assert.Contains("PROBE:EXCL_TEMP=1", log, StringComparison.Ordinal);
            Assert.Contains("PROBE:EXCL_UPDATES=1", log, StringComparison.Ordinal);
            Assert.Contains("PROBE:EXCL_DEBUG=1", log, StringComparison.Ordinal);
            Assert.Contains("PROBE:EXCL_ARTIFACTS=1", log, StringComparison.Ordinal);
            Assert.Contains("PROBE:EXCL_OTHER_USER_IN_USER_MODE=1", log, StringComparison.Ordinal);
            Assert.Contains("PROBE:EXCL_OWN_DESKTOP_POC=0", log, StringComparison.Ordinal);
            Assert.Contains("PROBE:EXCL_PORTABLE_DRIVE=0", log, StringComparison.Ordinal);
            Assert.Contains("PROBE:SID_USER=1", log, StringComparison.Ordinal);
            Assert.Contains("PROBE:SID_CLASSES=0", log, StringComparison.Ordinal);
            Assert.Contains("PROBE:SID_SYSTEM=0", log, StringComparison.Ordinal);
            Assert.Contains("PROBE:TASK_EXACT=1", log, StringComparison.Ordinal);
            Assert.Contains("PROBE:TASK_SID=1", log, StringComparison.Ordinal);
            Assert.Contains("PROBE:TASK_UNRELATED=0", log, StringComparison.Ordinal);
            Assert.Contains("PROBE:WIN32_SELF_PATH=1", log, StringComparison.Ordinal);
            Assert.Contains("PROBE:WIN32_SELF_ACTIVE=1", log, StringComparison.Ordinal);
            foreach (string state in new[] { "RUNNING", "MISSING", "IDLE", "RELEASED" })
            {
                Assert.Contains($"PROBE:IMAGE_{state}=1", log, StringComparison.Ordinal);
            }
            Assert.Contains("PROBE:STORE_INSTALLED=1", log, StringComparison.Ordinal);
            Assert.Contains("PROBE:STORE_NOT_INSTALLED=0", log, StringComparison.Ordinal);
            Assert.Contains("PROBE:STORE_FRESH_PROFILE=0", log, StringComparison.Ordinal);
            Assert.Contains("PROBE:STORE_UNKNOWN=2", log, StringComparison.Ordinal);
            Assert.Contains("PROBE:FOOTPRINT_PORTABLE=0", log, StringComparison.Ordinal);
            Assert.Contains("PROBE:FOOTPRINT_UNINS=1", log, StringComparison.Ordinal);
            Assert.Contains("PROBE:MIGRATE_SELF_PERUSER=1", log, StringComparison.Ordinal);
            Assert.Contains("PROBE:MIGRATE_OTHER_USER=0", log, StringComparison.Ordinal);
            Assert.Contains("PROBE:MIGRATE_TARGET_PF=1", log, StringComparison.Ordinal);
            Assert.Contains("PROBE:MIGRATE_TARGET_PROFILE=0", log, StringComparison.Ordinal);
            Assert.Contains("PROBE:MIGRATE_EXEC_CLEANUP=1", log, StringComparison.Ordinal);
            Assert.Contains("PROBE:MIGRATE_EXE_GONE=1", log, StringComparison.Ordinal);
            Assert.Contains("PROBE:MIGRATE_NOTE_KEPT=1", log, StringComparison.Ordinal);
            Assert.Contains("PROBE:UNREG_COUNT=1", log, StringComparison.Ordinal);
            Assert.Contains("PROBE:INSTALL_COUNT_AFTER_UNREG=0", log, StringComparison.Ordinal);
            Assert.Contains("PROBE:DONE", log, StringComparison.Ordinal);
        }
        finally
        {
            try
            {
                Directory.Delete(tempRoot, recursive: true);
            }
            catch
            {
                // Best-effort cleanup of temp compiler outputs.
            }
        }
    }

    private static string? TryFindInnoSetupCompiler()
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

    private static void RunProcessOrThrow(string fileName, IReadOnlyList<string> arguments)
    {
        var (exitCode, stdout, stderr) = RunProcess(fileName, arguments);
        Assert.True(
            exitCode == 0,
            $"Command failed with exit code {exitCode}: {fileName}{Environment.NewLine}{stdout}{Environment.NewLine}{stderr}");
    }

    private static (int ExitCode, string Stdout, string Stderr) RunProcess(string fileName, IReadOnlyList<string> arguments)
    {
        var psi = new System.Diagnostics.ProcessStartInfo
        {
            FileName = fileName,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (string argument in arguments)
        {
            psi.ArgumentList.Add(argument);
        }

        using var process = System.Diagnostics.Process.Start(psi);
        Assert.NotNull(process);
        string stdout = process.StandardOutput.ReadToEnd();
        string stderr = process.StandardError.ReadToEnd();
        Assert.True(process.WaitForExit(30000), $"Process timed out: {fileName}");
        return (process.ExitCode, stdout, stderr);
    }

    private static string ReadRepositoryFile(string relativePath)
    {
        string root = FindRepositoryRoot();
        return File.ReadAllText(Path.Combine(
            root,
            relativePath.Replace('/', Path.DirectorySeparatorChar)));
    }

    private static string[] GetInnoPlaceholders(string value)
    {
        return System.Text.RegularExpressions.Regex.Matches(value, @"%(?:n|\d+)")
            .Select(match => match.Value)
            .OrderBy(placeholder => placeholder, StringComparer.Ordinal)
            .ToArray();
    }

    private static int CountOccurrences(string text, string value)
    {
        int count = 0;
        int index = 0;
        while ((index = text.IndexOf(value, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += value.Length;
        }

        return count;
    }

    private static string FindRepositoryRoot()
    {
        DirectoryInfo? current = new(AppContext.BaseDirectory);
        while (current is not null)
        {
            if (File.Exists(Path.Combine(
                    current.FullName,
                    "src",
                    "DeskBox",
                    "DeskBox.csproj")))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        throw new DirectoryNotFoundException("DeskBox repository root was not found.");
    }
}
