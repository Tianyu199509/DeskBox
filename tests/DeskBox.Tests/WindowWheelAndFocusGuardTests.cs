using System.Text.Json;
using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Platform;
using DeskBox.Services;
using DeskBox.Views;

namespace DeskBox.Tests;

public sealed class WindowWheelAndFocusGuardTests
{
    [Fact]
    public void WheelForwardGate_ForwardsHostWheels_AndSuppressesBubbledIslandWheels()
    {
        var gate = new WheelForwardGate();

        // Direct host wheels while not inside an island dispatch are always forwarded.
        Assert.True(gate.ShouldForwardHostWheelToIsland(hasSubclassedIsland: true));
        Assert.False(gate.ShouldForwardHostWheelToIsland(hasSubclassedIsland: false));

        // Direct or PopupRoot wheel on InputSiteWindowClass enters the nesting guard;
        // synchronous DefWindowProc bubble-back to the host must NOT re-forward.
        gate.EnterIslandWheel();
        Assert.True(gate.IsInsideIslandWheel);
        Assert.False(gate.ShouldForwardHostWheelToIsland(hasSubclassedIsland: true));

        // Nested bubble/re-entry remains suppressed until all island frames unwind.
        gate.EnterIslandWheel();
        gate.ExitIslandWheel();
        Assert.False(gate.ShouldForwardHostWheelToIsland(hasSubclassedIsland: true));

        gate.ExitIslandWheel();
        Assert.False(gate.IsInsideIslandWheel);
        Assert.True(gate.ShouldForwardHostWheelToIsland(hasSubclassedIsland: true));
    }

    [Theory]
    [InlineData(36.0, 1.5, 54)]
    [InlineData(32.0, 1.0, 32)]
    [InlineData(0.0, 1.5, 60)]
    [InlineData(double.NaN, 1.25, 50)]
    [InlineData(38.0, 0.0, 38)]
    public void ResolveExpandedGroupWheelTitleHeightPixels_UsesMeasuredTitleHeightInsteadOfBroad72Dip(
        double actualTitleBarHeightDip,
        double dpiScale,
        int expectedPixels)
    {
        int actualPixels = WidgetWindowBase.ResolveExpandedGroupWheelTitleHeightPixels(
            actualTitleBarHeightDip,
            dpiScale);

        Assert.Equal(expectedPixels, actualPixels);
    }

    [Fact]
    public void AllScrollableHostWindows_AttachWindowWheelAndFocusGuard()
    {
        string[] hostWindowSources =
        [
            "src/DeskBox/Views/WidgetWindowBase.Bounds.cs",
            "src/DeskBox/Views/SearchPopupWindow.xaml.cs",
            "src/DeskBox/Views/SettingsWindow.xaml.cs",
            "src/DeskBox/Views/CustomWidgetStudioWindow.xaml.cs",
            "src/DeskBox/Views/ClipboardQuickPasteWindow.xaml.cs",
            "src/DeskBox/Views/StackPopoverHostWindow.cs",
            "src/DeskBox/Views/QuickCapturePopoutWindow.xaml.cs",
            "src/DeskBox/Views/DesktopOrganizationWindow.xaml.cs",
            "src/DeskBox/Views/ReleaseNotesWindow.xaml.cs",
            "src/DeskBox/Views/OnboardingWindow.xaml.cs",
            "src/DeskBox/Views/WidgetEditorPopoverWindow.cs",
            "src/DeskBox/Views/ElevationNoticeWindow.xaml.cs",
            "src/DeskBox/Views/AgentCommitApprovalWindow.xaml.cs",
            "src/DeskBox/Views/FolderMappingConflictWindow.xaml.cs",
            "src/DeskBox/Views/RecoveryOfferWindow.xaml.cs"
        ];

        foreach (string relativePath in hostWindowSources)
        {
            string source = File.ReadAllText(TestPaths.FromRepository(relativePath));
            Assert.Contains("WindowWheelAndFocusGuard.Attach(", source, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void MouseInputDiagnostic_QueriesLiveParametersAndRoundTripsThroughSourceGeneratedJson()
    {
        var (hoverEnabled, routingRaw, wheelLines, wheelChars) =
            Win32Helper.QuerySystemMouseWheelParameters();

        Assert.NotNull(hoverEnabled);
        Assert.NotNull(wheelLines);
        Assert.NotNull(wheelChars);

        var snapshot = new DeskBoxDiagnosticSnapshot(
            SchemaVersion: 10,
            GeneratedAtUtc: DateTimeOffset.UtcNow,
            AppVersion: "1.6.2",
            DistributionChannel: "Direct",
            IsPackaged: false,
            OperatingSystem: "Microsoft Windows 10.0.19044",
            ProcessArchitecture: "X64",
            UiCulture: "zh-CN",
            Hotkeys: new DeskBoxHotkeyDiagnostic(
                true, true, 0, 118, 0, 0, 0, false, 0, 0, 0, 0, 0, false,
                true, true, 1, 68),
            Settings: new DeskBoxSettingsDiagnostic(SettingsLoadRecoveryState.Primary, false, null, null),
            RecoveryOffer: new DeskBoxRecoveryOfferDiagnostic(false, null, null, null, 0, "NotOffered"),
            ShortcutNative: new DeskBoxShortcutNativeDiagnostic("Rust", "deskbox_native.dll", true, "X64", null, true, "Loaded", 2, 511),
            RuntimeHealth: null,
            WidgetManager: DeskBoxWidgetManagerDiagnostic.Empty,
            Displays: [],
            MouseInput: new DeskBoxMouseInputDiagnostic(
                HoverInactiveWindowScrollEnabled: false,
                MouseWheelRoutingRaw: routingRaw ?? 0,
                WheelScrollLines: 3,
                WheelScrollChars: 3,
                IsProcessElevated: true,
                IsExplorerElevated: true,
                IsUacEnabled: true));

        string json = JsonSerializer.Serialize(snapshot, DiagnosticsJsonContext.Default.DiagnosticSnapshot);
        Assert.Contains("\"mouseInput\":", json, StringComparison.Ordinal);
        Assert.Contains("\"hoverInactiveWindowScrollEnabled\": false", json, StringComparison.Ordinal);

        DeskBoxDiagnosticSnapshot? roundTripped = JsonSerializer.Deserialize(
            json,
            DiagnosticsJsonContext.Default.DiagnosticSnapshot);
        Assert.NotNull(roundTripped?.MouseInput);
        Assert.Equal(false, roundTripped.MouseInput.HoverInactiveWindowScrollEnabled);
        Assert.Equal(3, roundTripped.MouseInput.WheelScrollLines);
        Assert.True(roundTripped.MouseInput.IsProcessElevated);
    }

    [Fact]
    public void AllLocales_DefineMouseWheelUipiHint()
    {
        string stringsDir = TestPaths.FromRepository("src/DeskBox/Strings");
        string[] localeFiles = Directory.GetFiles(stringsDir, "*.json");
        Assert.NotEmpty(localeFiles);

        foreach (string file in localeFiles)
        {
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(file));
            Assert.True(
                doc.RootElement.TryGetProperty("Settings.DragDropPermission.MouseWheelUipiHint", out JsonElement val) &&
                !string.IsNullOrWhiteSpace(val.GetString()),
                $"Missing or empty Settings.DragDropPermission.MouseWheelUipiHint in {Path.GetFileName(file)}");
        }
    }
}
