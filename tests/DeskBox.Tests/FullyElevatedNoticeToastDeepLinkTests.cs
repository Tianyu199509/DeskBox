namespace DeskBox.Tests;

/// <summary>
/// The one-time fully-elevated notice (built-in Administrator / UAC-off
/// desktops) is a toast whose body says "click for details". The body click
/// must land on the About section, which hosts the drag-drop compatibility
/// diagnostics card; the Maintenance section (backup / restore / data health)
/// explains nothing about the elevated session.
/// </summary>
public sealed class FullyElevatedNoticeToastDeepLinkTests
{
    [Fact]
    public void FullyElevatedNoticeToast_DeepLinksToTheCompatibilityDiagnosticsPage()
    {
        string app = ReadNormalized("src/DeskBox/App.xaml.cs");
        string navigation = ReadNormalized("src/DeskBox/Views/SettingsWindow.Navigation.cs");
        string settingsXaml = ReadNormalized("src/DeskBox/Views/SettingsWindow.xaml");

        int methodStart = app.IndexOf(
            "private void ShowFullyElevatedNoticeToast(",
            StringComparison.Ordinal);
        Assert.True(methodStart >= 0, "ShowFullyElevatedNoticeToast is missing.");
        string method = app[methodStart..];
        int callEnd = method.IndexOf(");", StringComparison.Ordinal);
        Assert.True(callEnd > 0, "The toast call inside ShowFullyElevatedNoticeToast is missing.");
        string toastCall = method[..callEnd];

        // The diagnostics card lives in the About section, after Maintenance.
        int maintenanceSection = settingsXaml.IndexOf("x:Name=\"MaintenanceSection\"", StringComparison.Ordinal);
        int aboutSection = settingsXaml.IndexOf("x:Name=\"AboutSection\"", StringComparison.Ordinal);
        int diagnosticsCard = settingsXaml.IndexOf(
            "svc:Localized.HeaderKey=\"Settings.DragDropPermission.Title\"",
            StringComparison.Ordinal);
        Assert.True(maintenanceSection >= 0, "MaintenanceSection is missing.");
        Assert.True(aboutSection > maintenanceSection, "AboutSection is missing or precedes MaintenanceSection.");
        Assert.True(diagnosticsCard > aboutSection, "The drag-drop diagnostics card is no longer in the About section.");

        // So the toast must deep-link to that card's page, never to Maintenance.
        Assert.Contains("\"CompatibilityDiagnosticsSettings\"", toastCall, StringComparison.Ordinal);
        Assert.DoesNotContain("\"Maintenance\"", toastCall, StringComparison.Ordinal);

        Assert.Contains("Tray.StartupElevationMismatch.Message", app, StringComparison.Ordinal);
        int destination = navigation.IndexOf("case \"CompatibilityDiagnosticsSettings\":", StringComparison.Ordinal);
        Assert.True(destination >= 0);
        int end = navigation.IndexOf("break;", destination, StringComparison.Ordinal);
        Assert.Contains("OpenAboutDiagnosticsSubPage(animate: false)", navigation[destination..end], StringComparison.Ordinal);
        Assert.Contains("RefreshDragDropPermissionDiagnostic()", navigation[destination..end], StringComparison.Ordinal);

        // ...and that key must still resolve to About.
        Assert.Contains(
            "\"CompatibilityDiagnosticsSettings\" => \"About\",",
            navigation,
            StringComparison.Ordinal);
    }

    private static string ReadNormalized(string relativePath) =>
        File.ReadAllText(TestPaths.FromRepository(relativePath))
            .Replace("\r\n", "\n", StringComparison.Ordinal);
}
