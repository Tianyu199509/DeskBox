using DeskBox.Platform;
using DeskBox.Services;

namespace DeskBox.Tests;

public sealed class NonAdminExecutionContractTests
{
    [Fact]
    public void Manifest_StaysAtInvokerWithoutUiAccess()
    {
        string manifest = File.ReadAllText(TestPaths.FromRepository("src/DeskBox/app.manifest"));

        Assert.Contains("level=\"asInvoker\"", manifest, StringComparison.Ordinal);
        Assert.Contains("uiAccess=\"false\"", manifest, StringComparison.Ordinal);
    }

    [Fact]
    public void UIAccessHelperManifest_UsesAsInvokerWithUiAccessTrue()
    {
        string helperManifest = File.ReadAllText(
            TestPaths.FromRepository("native/deskbox-uiaccess/DeskBox.UIAccess.manifest"));

        Assert.Contains("level=\"asInvoker\"", helperManifest, StringComparison.Ordinal);
        Assert.Contains("uiAccess=\"true\"", helperManifest, StringComparison.Ordinal);
        Assert.DoesNotContain("requireAdministrator", helperManifest, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("highestAvailable", helperManifest, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("PerMonitorV2", helperManifest, StringComparison.Ordinal);
        Assert.Contains("UTF-8", helperManifest, StringComparison.Ordinal);
    }

    [Fact]
    public void StoreDistribution_StrictlyExcludesUIAccessHelper()
    {
        string csproj = File.ReadAllText(TestPaths.FromRepository("src/DeskBox/DeskBox.csproj"));
        string appxManifest = File.ReadAllText(TestPaths.FromRepository("src/DeskBox/Package.appxmanifest"));
        string storeAuditScript = File.ReadAllText(
            TestPaths.FromRepository("scripts/audit-store-native-aot-package.ps1"));

        Assert.Contains(
            "<DeskBoxUIAccessHelper Condition=\"'$(DeskBoxDistribution)' == 'Store'\">false</DeskBoxUIAccessHelper>",
            csproj,
            StringComparison.Ordinal);
        Assert.DoesNotContain("PrepareDeskBoxStoreUIAccess", csproj, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("TargetPath>DeskBox.UIAccess", csproj, StringComparison.OrdinalIgnoreCase);

        Assert.DoesNotContain("DeskBox.UIAccess", appxManifest, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("uiAccess=\"true\"", appxManifest, StringComparison.OrdinalIgnoreCase);

        Assert.Contains("DeskBox\\.UIAccess", storeAuditScript, StringComparison.Ordinal);
    }

    [Fact]
    public void UIAccessWireProtocol_ExposesOnlyFixedPrimitivesWithoutArbitraryKeyInjection()
    {
        string[] commandNames = Enum.GetNames<UIAccessCommandKind>();
        Assert.Equal(
            [
                nameof(UIAccessCommandKind.SyncHotkeys),
                nameof(UIAccessCommandKind.SetDesktopDoubleClickEnabled),
                nameof(UIAccessCommandKind.TransferForeground),
                nameof(UIAccessCommandKind.ExecutePasteChord),
                nameof(UIAccessCommandKind.Shutdown),
                nameof(UIAccessCommandKind.ForceRehook),
            ],
            commandNames);

        foreach (string name in commandNames)
        {
            Assert.DoesNotContain("SendKey", name, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("SendText", name, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("InjectKey", name, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("KeyStroke", name, StringComparison.OrdinalIgnoreCase);
        }

        string rustProtocol = File.ReadAllText(
            TestPaths.FromRepository("native/deskbox-uiaccess/src/protocol.rs"));
        Assert.Contains("CMD_EXECUTE_PASTE_CHORD", rustProtocol, StringComparison.Ordinal);
        Assert.DoesNotContain("CMD_SEND_KEY", rustProtocol, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("CMD_INJECT", rustProtocol, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ProtectedSystemDirectoryCheck_AcceptsTrustedRootsAndRejectsPerUserOrPrefixSpoof()
    {
        string[] fakeRoots =
        [
            @"C:\Program Files",
            @"C:\Program Files (x86)",
            @"C:\Windows\System32",
        ];

        Assert.True(UIAccessPlatformInterop.IsProtectedSystemDirectoryPath(
            @"C:\Program Files\DeskBox\DeskBox.UIAccess.exe",
            fakeRoots));
        Assert.True(UIAccessPlatformInterop.IsProtectedSystemDirectoryPath(
            @"c:\program files (x86)\DeskBox\DeskBox.exe",
            fakeRoots));
        Assert.True(UIAccessPlatformInterop.IsProtectedSystemDirectoryPath(
            @"C:\Windows\System32\DeskBox\DeskBox.UIAccess.exe",
            fakeRoots));

        Assert.False(UIAccessPlatformInterop.IsProtectedSystemDirectoryPath(
            @"C:\Program Files",
            fakeRoots));
        Assert.False(UIAccessPlatformInterop.IsProtectedSystemDirectoryPath(
            @"C:\Program Files_Evil\DeskBox\DeskBox.UIAccess.exe",
            fakeRoots));
        Assert.False(UIAccessPlatformInterop.IsProtectedSystemDirectoryPath(
            @"C:\Users\Alice\AppData\Local\Programs\DeskBox\DeskBox.UIAccess.exe",
            fakeRoots));
    }

    [Fact]
    public async Task UIAccessRelayProtocol_RoundTripsFramesAndMapsAllReservedModes()
    {
        foreach (ReservedHotkeyMode mode in Enum.GetValues<ReservedHotkeyMode>())
        {
            Assert.NotEqual(
                UIAccessReservedHotkeyMode.None,
                UIAccessRelayService.MapReservedMode(mode));
        }

        using var stream = new MemoryStream();
        byte[] payload = [1, 2, 3, 4, 5];
        await UIAccessRelayService.WriteRawFrameAsync(
            stream,
            (byte)UIAccessCommandKind.SetDesktopDoubleClickEnabled,
            payload,
            CancellationToken.None);

        stream.Position = 0;
        (byte kind, byte[] decodedPayload) = await UIAccessRelayService.ReadRawFrameAsync(
            stream,
            CancellationToken.None);
        Assert.Equal((byte)UIAccessCommandKind.SetDesktopDoubleClickEnabled, kind);
        Assert.Equal(payload, decodedPayload);
    }

    [Fact]
    public void Installer_OffersBothScopesAndLaunchesTheAppAsOriginalUser()
    {
        string installer = File.ReadAllText(TestPaths.FromRepository("installer/DeskBox.iss"));

        Assert.Contains("PrivilegesRequired=admin", installer, StringComparison.Ordinal);
        Assert.Contains("PrivilegesRequiredOverridesAllowed=dialog commandline", installer, StringComparison.Ordinal);
        Assert.Contains("UsePreviousPrivileges=yes", installer, StringComparison.Ordinal);
        Assert.Contains("runasoriginaluser", installer, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void DirectStartupTask_UsesDirectComWithoutShellOrElevation()
    {
        string source = File.ReadAllText(TestPaths.FromRepository(
            "src/DeskBox/Services/DirectStartupTaskBackend.cs"));

        Assert.Contains("DirectStartupTaskXmlReader.Register(", source, StringComparison.Ordinal);
        Assert.Contains("DirectStartupTaskXmlReader.Read(", source, StringComparison.Ordinal);
        Assert.Contains("DirectStartupTaskXmlReader.Delete(", source, StringComparison.Ordinal);
        Assert.Contains("InteractiveToken", source, StringComparison.Ordinal);
        Assert.Contains("LeastPrivilege", source, StringComparison.Ordinal);
        Assert.DoesNotContain("schtasks.exe", source, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Process.Start", source, StringComparison.Ordinal);
        Assert.DoesNotContain("HighestAvailable", source, StringComparison.Ordinal);
        Assert.DoesNotContain("runas", source, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("cmd.exe", source, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("powershell", source, StringComparison.OrdinalIgnoreCase);
    }
}
