using DeskBox.Services;

namespace DeskBox.Tests;

/// <summary>
/// The Windows Application log writes a .NET Runtime 1026 event (managed
/// unhandled exception) as one unnamed <c>&lt;Data&gt;</c> whose text is the
/// whole runtime message. Shape captured from a real <c>wevtutil qe /f:Xml</c>
/// run: the labels are localized ("Application:" / "Exception Info:" on an
/// English system, translated elsewhere), so only the image name and the
/// exception type are metadata — the description and stack frames are payload.
/// </summary>
public sealed class WindowsCrashEventRuntimeMessageTests
{
    private static string RuntimeCrashXml(string message) =>
        "<Events><Event xmlns='http://schemas.microsoft.com/win/2004/08/events/event'>" +
        "<System><Provider Name='.NET Runtime'/><EventID Qualifiers='0'>1026</EventID><Version>0</Version>" +
        "<Level>2</Level><Task>0</Task><Opcode>0</Opcode><Keywords>0x80000000000000</Keywords>" +
        "<TimeCreated SystemTime='2026-11-30T11:49:00.5847171Z'/><EventRecordID>86576</EventRecordID>" +
        "<Correlation/><Execution ProcessID='41420' ThreadID='0'/><Channel>Application</Channel>" +
        "<Computer>someone</Computer><Security/></System>" +
        $"<EventData><Data>{message}</Data></EventData></Event></Events>";

    private const string EnglishMessage =
        "Application: DeskBox.exe\n" +
        "Framework Version: v9.0.0\n" +
        "Description: The process was terminated due to an unhandled exception.\n" +
        "Exception Info: System.NullReferenceException\n" +
        "   at DeskBox.Services.WidgetManager.CloseAll()\n" +
        "   at DeskBox.App.ShutdownCoreAsync()\n";

    private const string LocalizedMessage =
        "应用程序: DeskBox.exe\n" +
        "Framework 版本: v9.0.0\n" +
        "说明: 由于未经处理的异常，进程终止。\n" +
        "异常信息: System.AccessViolationException\n" +
        "   在 IfvProbe.Run(System.String, System.String)\n" +
        "   在 System.Threading.ThreadHelper.ThreadStart()\n";

    private static string Identity(string value) => value;

    [Theory]
    [InlineData(EnglishMessage, "DeskBox.exe", "System.NullReferenceException")]
    [InlineData(LocalizedMessage, "DeskBox.exe", "System.AccessViolationException")]
    public void ManagedUnhandledException_IsCollected_WithImageAndExceptionTypeOnly(
        string message,
        string expectedApplication,
        string expectedExceptionType)
    {
        // wevtutil emits CRLF line endings inside the message.
        IReadOnlyList<WindowsCrashEventEntry> events = WindowsCrashEventCollector.ParseEvents(
            RuntimeCrashXml(message.Replace("\n", "\r\n", StringComparison.Ordinal)),
            Identity);

        WindowsCrashEventEntry entry = Assert.Single(events);
        Assert.Equal(".NET Runtime", entry.Provider);
        Assert.Equal(1026, entry.EventId);
        Assert.Equal(
            expectedApplication,
            entry.Properties[WindowsCrashEventFilterPolicy.RuntimeMessageApplicationKey]);
        Assert.Equal(
            expectedExceptionType,
            entry.Properties[WindowsCrashEventFilterPolicy.RuntimeMessageExceptionTypeKey]);
        Assert.Equal(2, entry.Properties.Count);
    }

    [Fact]
    public void ManagedCrash_KeepsDescriptionAndStackTraceOutOfThePackage()
    {
        IReadOnlyList<WindowsCrashEventEntry> events = WindowsCrashEventCollector.ParseEvents(
            RuntimeCrashXml(EnglishMessage),
            Identity);

        WindowsCrashEventEntry entry = Assert.Single(events);
        foreach ((_, string value) in entry.Properties)
        {
            Assert.DoesNotContain("terminated", value, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("CloseAll", value, StringComparison.Ordinal);
            Assert.DoesNotContain("ShutdownCoreAsync", value, StringComparison.Ordinal);
            Assert.DoesNotContain("v9.0.0", value, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("Application: powershell.exe\nFramework Version: v4.0.30319\nException Info: System.AccessViolationException\n   at IfvProbe.Run()")]
    [InlineData("")]
    public void RuntimeMessage_ForAnotherAppOrEmpty_IsExcluded(string message)
    {
        IReadOnlyList<WindowsCrashEventEntry> events = WindowsCrashEventCollector.ParseEvents(
            RuntimeCrashXml(message),
            Identity);

        Assert.Empty(events);
    }

    [Fact]
    public void DerivedValues_PassThroughTheDiagnosticsSanitizer()
    {
        // The image filter runs on sanitized values (the named-Data path has
        // always worked this way), so the sanitizer must leave the image-name
        // suffix recognizable; a case change is observable and still matches.
        IReadOnlyList<WindowsCrashEventEntry> events = WindowsCrashEventCollector.ParseEvents(
            RuntimeCrashXml(EnglishMessage),
            value => value.ToUpperInvariant());

        WindowsCrashEventEntry entry = Assert.Single(events);
        Assert.Equal("DESKBOX.EXE", entry.Properties[WindowsCrashEventFilterPolicy.RuntimeMessageApplicationKey]);
        Assert.Equal("SYSTEM.NULLREFERENCEEXCEPTION", entry.Properties[WindowsCrashEventFilterPolicy.RuntimeMessageExceptionTypeKey]);
    }

    [Fact]
    public void NamedDataEvents_KeepTheirNames_AndMixedEventsKeepBothShapes()
    {
        const string xml =
            "<Events><Event xmlns='http://schemas.microsoft.com/win/2004/08/events/event'>" +
            "<System><Provider Name='Application Error'/><EventID>1000</EventID><Version>0</Version>" +
            "<TimeCreated SystemTime='2026-11-30T11:49:00.5847171Z'/></System>" +
            "<EventData><Data Name='AppName'>DeskBox.exe</Data><Data Name='ExceptionCode'>0xc0000409</Data></EventData>" +
            "</Event></Events>";

        WindowsCrashEventEntry entry = Assert.Single(WindowsCrashEventCollector.ParseEvents(xml, Identity));

        Assert.Equal("Application Error", entry.Provider);
        Assert.Equal("DeskBox.exe", entry.Properties["AppName"]);
        Assert.Equal("0xc0000409", entry.Properties["ExceptionCode"]);
        Assert.Equal(2, entry.Properties.Count);
    }

    [Fact]
    public void RuntimeMessageMetadata_RecognizesShape_NotLabels_AndSkipsVersionsAndFrames()
    {
        Assert.True(WindowsCrashEventFilterPolicy.TryReadRuntimeMessageMetadata(
            EnglishMessage,
            out string application,
            out string exceptionType));
        Assert.Equal("DeskBox.exe", application);
        Assert.Equal("System.NullReferenceException", exceptionType);

        Assert.True(WindowsCrashEventFilterPolicy.TryReadRuntimeMessageMetadata(
            LocalizedMessage,
            out application,
            out exceptionType));
        Assert.Equal("DeskBox.exe", application);
        Assert.Equal("System.AccessViolationException", exceptionType);

        // No application line: the exception type alone is still worth keeping.
        Assert.True(WindowsCrashEventFilterPolicy.TryReadRuntimeMessageMetadata(
            "Something went wrong.\nException Info: System.IO.IOException\n   at Foo()",
            out application,
            out exceptionType));
        Assert.Equal(string.Empty, application);
        Assert.Equal("System.IO.IOException", exceptionType);

        Assert.False(WindowsCrashEventFilterPolicy.TryReadRuntimeMessageMetadata(
            "Framework Version: v4.0.30319\nDescription: no crash here",
            out _,
            out _));
        Assert.False(WindowsCrashEventFilterPolicy.TryReadRuntimeMessageMetadata(string.Empty, out _, out _));
    }
}
