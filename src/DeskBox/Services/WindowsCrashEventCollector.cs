using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml;
using DeskBox.Platform;

namespace DeskBox.Services;

internal sealed record WindowsCrashEventEntry(
    DateTimeOffset TimeCreatedUtc,
    string Provider,
    long EventId,
    IReadOnlyDictionary<string, string> Properties);

internal sealed record WindowsCrashEventReport(
    int SchemaVersion,
    string Status,
    DateTimeOffset? WindowStartUtc,
    IReadOnlyList<WindowsCrashEventEntry> Events);

/// <summary>
/// Decides which collected crash events belong in the support package.
/// DeskBox crashes are the direct subject; explorer.exe crashes are the
/// first cause of the logon restart loops (feedback #576) and without them
/// the package cannot attribute "who died first".
/// </summary>
internal static class WindowsCrashEventFilterPolicy
{
    private static readonly string[] MonitoredImageNames =
    [
        "DeskBox.exe",
        "explorer.exe"
    ];

    internal static bool ShouldInclude(IReadOnlyDictionary<string, string> properties)
    {
        foreach ((_, string value) in properties)
        {
            foreach (string imageName in MonitoredImageNames)
            {
                if (EndsWithImageName(value, imageName))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool EndsWithImageName(string value, string imageName)
    {
        if (string.IsNullOrEmpty(value))
        {
            return false;
        }

        string trimmed = value.Trim().Trim('"', '\'');
        return trimmed.EndsWith(imageName, StringComparison.OrdinalIgnoreCase) &&
            (trimmed.Length == imageName.Length ||
                trimmed[^(imageName.Length + 1)] is '\\' or '/');
    }

    internal const string RuntimeMessageApplicationKey = "Application";
    internal const string RuntimeMessageExceptionTypeKey = "ExceptionInfo";

    /// <summary>
    /// Reads the two metadata values of a .NET Runtime 1026 message. That
    /// event carries one unnamed <c>Data</c> holding the whole runtime
    /// message, with localized labels ("Application: DeskBox.exe" /
    /// "Exception Info: System.NullReferenceException" on an English system,
    /// translated elsewhere). The image name and the exception type name are
    /// the metadata the package wants; the description and the stack frames
    /// are payload and stay out. Values are therefore recognized by shape,
    /// never by label.
    /// </summary>
    internal static bool TryReadRuntimeMessageMetadata(
        string message,
        out string application,
        out string exceptionType)
    {
        application = string.Empty;
        exceptionType = string.Empty;
        if (string.IsNullOrEmpty(message))
        {
            return false;
        }

        foreach (string rawLine in message.Split('\n'))
        {
            string line = rawLine.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            int labelEnd = line.IndexOf(':');
            string value = (labelEnd > 0 && labelEnd < 32 ? line[(labelEnd + 1)..] : line).Trim();
            if (value.Length == 0)
            {
                continue;
            }

            if (application.Length == 0 && LooksLikeImageName(value))
            {
                application = value;
            }
            else if (exceptionType.Length == 0 && LooksLikeNamespaceQualifiedTypeName(value))
            {
                exceptionType = value;
            }
        }

        return application.Length > 0 || exceptionType.Length > 0;
    }

    // "DeskBox.exe" and nothing else: no path, no arguments, no quotes.
    private static bool LooksLikeImageName(string value)
    {
        if (value.Length is <= 4 or > 255 ||
            !value.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        foreach (char c in value)
        {
            if (c is ' ' or '\t' or '\\' or '/' or ':' or '"' or '\'')
            {
                return false;
            }
        }

        return true;
    }

    private static bool LooksLikeNamespaceQualifiedTypeName(string value)
    {
        // "System.NullReferenceException", "DeskBox.Services.SomeException":
        // an uppercase leading letter, dotted segments that each start with a
        // letter or underscore, and nothing else. Versions ("v4.0.30319"),
        // paths, and stack frames ("at Foo.Bar() in ...") all fail the shape.
        if (value.Length is < 3 or > 200 ||
            value[0] is not (>= 'A' and <= 'Z'))
        {
            return false;
        }

        bool hasDot = false;
        bool segmentStart = true;
        foreach (char c in value)
        {
            if (c == '.')
            {
                if (segmentStart)
                {
                    return false;
                }

                hasDot = true;
                segmentStart = true;
                continue;
            }

            if (segmentStart)
            {
                if (!(char.IsAsciiLetter(c) || c == '_'))
                {
                    return false;
                }

                segmentStart = false;
            }
            else if (!(char.IsAsciiLetterOrDigit(c) || c == '_'))
            {
                return false;
            }
        }

        return hasDot && !segmentStart;
    }
}

/// <summary>
/// Collects metadata (timestamps, exception codes, faulting modules) for
/// recent crash events from the Application event log. Values are redacted
/// through the diagnostics sanitizer before they ever leave this class.
///
/// The query shells out to the inbox wevtutil: the project deliberately does
/// not reference the Windows Desktop framework, so System.Diagnostics.Eventing
/// is unavailable, and pulling the whole desktop reference set into the
/// NativeAOT publish graph for a diagnostics-only read is not worth it. The
/// process spawn happens once per user-triggered package export.
/// </summary>
internal sealed class WindowsCrashEventCollector
{
    internal const int SchemaVersion = 1;
    internal static readonly TimeSpan LookBackWindow = TimeSpan.FromDays(7);
    internal const int MaximumEvents = 60;
    private const int MaximumScannedEvents = 200;

    // Application Error (1000) carries exception code and faulting module;
    // Application Hang (1002) covers the frozen-explorer variants of restart
    // loops; .NET Runtime (1026) covers managed unhandled exceptions; Windows
    // Error Reporting (1001) adds the bucketed report signature.
    private const string QueryXPath =
        "*[System[Provider[@Name='Application Error' or @Name='Application Hang' or " +
        "@Name='.NET Runtime' or @Name='Windows Error Reporting'] and " +
        "TimeCreated[timediff(@SystemTime) <= 604800000]]]";

    private static readonly string[] WevtutilArguments =
    [
        "qe",
        "Application",
        "/q:" + QueryXPath,
        "/c:" + MaximumScannedEvents.ToString(System.Globalization.CultureInfo.InvariantCulture),
        "/rd:true",
        "/f:Xml",
        "/e:Events"
    ];

    private readonly Func<Task<string>>? _stdoutOverride;

    public WindowsCrashEventCollector()
    {
    }

    /// <summary>Test seam: replaces the wevtutil spawn with a canned payload.</summary>
    internal WindowsCrashEventCollector(Func<Task<string>> stdoutOverride)
    {
        _stdoutOverride = stdoutOverride;
    }

    public async Task<WindowsCrashEventReport> CollectAsync(
        Func<string, string> valueSanitizer,
        CancellationToken cancellationToken = default)
    {
        DateTimeOffset windowStartUtc = DateTimeOffset.UtcNow - LookBackWindow;
        try
        {
            string xml = _stdoutOverride is not null
                ? await _stdoutOverride()
                : await RunWevtutilAsync(cancellationToken);
            IReadOnlyList<WindowsCrashEventEntry> events = ParseEvents(xml, valueSanitizer);
            return new WindowsCrashEventReport(
                SchemaVersion,
                events.Count == 0 ? "no-matching-events" : "ok",
                windowStartUtc,
                events);
        }
        catch (Exception ex)
        {
            // The package must still export when event logs are unavailable
            // (locked down machines, stripped images, spawn failures).
            App.Log($"[Diagnostics] Crash event collection unavailable: {ex.Message}");
            return new WindowsCrashEventReport(
                SchemaVersion,
                "unavailable",
                windowStartUtc,
                []);
        }
    }

    internal static IReadOnlyList<WindowsCrashEventEntry> ParseEvents(
        string xml,
        Func<string, string> valueSanitizer)
    {
        var events = new List<WindowsCrashEventEntry>();
        var settings = new XmlReaderSettings
        {
            Async = false,
            IgnoreWhitespace = true,
            DtdProcessing = DtdProcessing.Prohibit
        };

        // Single linear pass with explicit event boundaries. Element content is
        // captured through the text node that follows the element, never by an
        // inline ReadElementContent* call: those advance onto the next sibling,
        // and the following Read() would then skip it entirely (a self-closing
        // TimeCreated right after EventID is exactly that shape).
        DateTimeOffset? created = null;
        string? provider = null;
        long eventId = 0;
        Dictionary<string, string>? properties = null;
        bool insideEventData = false;
        string? pendingDataName = null;
        bool pendingEventId = false;

        using var reader = XmlReader.Create(new StringReader(xml), settings);
        while (reader.Read() && events.Count < MaximumEvents)
        {
            if (reader.NodeType == XmlNodeType.EndElement &&
                reader.LocalName == "Event")
            {
                if (created is not null && !string.IsNullOrEmpty(provider))
                {
                    var candidate = new WindowsCrashEventEntry(
                        created.Value,
                        provider,
                        eventId,
                        properties ?? []);
                    if (WindowsCrashEventFilterPolicy.ShouldInclude(candidate.Properties))
                    {
                        events.Add(candidate);
                    }
                }

                created = null;
                provider = null;
                eventId = 0;
                properties = null;
                insideEventData = false;
                pendingDataName = null;
                pendingEventId = false;
                continue;
            }

            if (reader.NodeType == XmlNodeType.Text)
            {
                if (pendingEventId)
                {
                    _ = long.TryParse(reader.Value.Trim(), out eventId);
                    pendingEventId = false;
                }
                else if (pendingDataName is not null)
                {
                    properties ??= [];
                    properties[pendingDataName] = valueSanitizer(reader.Value);
                    pendingDataName = null;
                }
                else if (insideEventData)
                {
                    // Unnamed <Data>: the .NET Runtime 1026 message. Without
                    // this branch the event carries no property at all, so the
                    // image filter dropped every managed unhandled exception
                    // — the crash type a .NET app reports first. Only the image
                    // name and exception type are kept (never the stack).
                    if (WindowsCrashEventFilterPolicy.TryReadRuntimeMessageMetadata(
                            reader.Value,
                            out string application,
                            out string exceptionType))
                    {
                        properties ??= [];
                        if (application.Length > 0)
                        {
                            properties[WindowsCrashEventFilterPolicy.RuntimeMessageApplicationKey] =
                                valueSanitizer(application);
                        }

                        if (exceptionType.Length > 0)
                        {
                            properties[WindowsCrashEventFilterPolicy.RuntimeMessageExceptionTypeKey] =
                                valueSanitizer(exceptionType);
                        }
                    }
                }

                continue;
            }

            if (reader.NodeType != XmlNodeType.Element)
            {
                continue;
            }

            switch (reader.LocalName)
            {
                case "Event":
                    created = null;
                    provider = null;
                    eventId = 0;
                    properties = null;
                    insideEventData = false;
                    pendingDataName = null;
                    pendingEventId = false;
                    break;

                case "EventData":
                    insideEventData = true;
                    properties ??= [];
                    break;

                case "Data" when insideEventData:
                    pendingDataName = reader.GetAttribute("Name");
                    break;

                case "Provider" when !insideEventData:
                    provider = reader.GetAttribute("Name");
                    break;

                case "EventID" when !insideEventData:
                    pendingEventId = true;
                    break;

                case "TimeCreated" when !insideEventData:
                    // Event-log timestamps carry 100ns precision (9 fractional
                    // digits), which DateTimeOffset.TryParse rejects; XmlConvert
                    // accepts the full range.
                    string? systemTime = reader.GetAttribute("SystemTime");
                    try
                    {
                        created = systemTime is null
                            ? null
                            : XmlConvert.ToDateTimeOffset(systemTime);
                    }
                    catch (FormatException)
                    {
                        // Leave created null; the event is skipped.
                    }

                    break;
            }
        }

        return events;
    }

    internal static string SerializeReport(WindowsCrashEventReport report)
    {
        return JsonSerializer.Serialize(
            report,
            CrashEventJsonContext.Default.WindowsCrashEventReport);
    }

    private async Task<string> RunWevtutilAsync(CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "wevtutil.exe",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8
        };
        foreach (string argument in WevtutilArguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        if (_stdoutOverride is not null)
        {
            return await _stdoutOverride();
        }

        if (Win32Helper.IsWindowsInSModeLockdown())
        {
            throw new PlatformNotSupportedException("wevtutil is skipped under Windows S Mode lockdown policy.");
        }

        return await RunProcessAsync(startInfo, cancellationToken);
    }

    private static readonly TimeSpan WevtutilTimeout = TimeSpan.FromSeconds(8);

    private static async Task<string> RunProcessAsync(
        ProcessStartInfo startInfo,
        CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(WevtutilTimeout);
        CancellationToken token = timeoutCts.Token;

        using var process = new Process { StartInfo = startInfo };
        if (!process.Start())
        {
            throw new InvalidOperationException("wevtutil failed to start.");
        }

        try
        {
            Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync(token);
            Task<string> stderrTask = process.StandardError.ReadToEndAsync(token);
            await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);
            await process.WaitForExitAsync(token).ConfigureAwait(false);

            string output = await stdoutTask.ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(output))
            {
                throw new InvalidOperationException(
                    $"wevtutil produced no output (exit code {process.ExitCode}).");
            }

            return output;
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch
            {
                // Best-effort cleanup when EventLog / wevtutil is hung.
            }

            throw;
        }
    }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    WriteIndented = true)]
[JsonSerializable(
    typeof(WindowsCrashEventReport),
    TypeInfoPropertyName = "WindowsCrashEventReport")]
internal sealed partial class CrashEventJsonContext : JsonSerializerContext
{
}
