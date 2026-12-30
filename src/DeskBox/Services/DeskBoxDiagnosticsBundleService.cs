using System.IO.Compression;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using DeskBox.Models;

namespace DeskBox.Services;

public sealed record DeskBoxDiagnosticRect(
    double X,
    double Y,
    double Width,
    double Height);

public sealed record DeskBoxDisplayDiagnostic(
    int Number,
    bool IsPrimary,
    double DpiScale,
    DeskBoxDiagnosticRect MonitorBounds,
    DeskBoxDiagnosticRect WorkAreaBounds);

public sealed record DeskBoxWidgetHostDiagnostic(
    int Number,
    WidgetKind WidgetKind,
    string HostKind,
    bool IsGroupSurface,
    bool Visible,
    bool Raised,
    bool Compact,
    bool ImportBusy,
    long? ImportBusyElapsedMilliseconds,
    DeskBoxDiagnosticRect AnimationBounds,
    DeskBoxDiagnosticRect RestingBounds,
    bool InputSuppressed = false,
    // Native layer facts a dump cannot show after the fact: Show Desktop hides
    // a widget by z-order, not by logical visibility.
    bool NativeVisible = true,
    bool DesktopOwned = false,
    bool TopMost = false,
    bool Cloaked = false);

public sealed record DeskBoxTrayQueueDiagnostic(
    int PendingCount,
    bool WorkerRunning,
    long TotalRequests,
    long EffectiveToggles,
    long FoldedNoOpBatches,
    string? LastSource,
    bool LastRequestFailed);

public sealed record DeskBoxFileHostDiagnostic(
    string Strategy,
    bool LegacyFallbackAvailable,
    long TotalStandaloneCreationCount,
    long UnifiedStandaloneCreationCount,
    long LegacyStandaloneCreationCount,
    double? UnifiedStandaloneUsagePercent,
    int LoadedStandaloneCount,
    int LoadedGroupedCount,
    int FallbackRequestCount,
    string? LastFallbackReason);

public sealed record DeskBoxWidgetManagerDiagnostic(
    bool WidgetsRaisedFromTray,
    string SessionState,
    bool InteractionActive,
    int LoadedSurfaceCount,
    int VisibleSurfaceCount,
    DeskBoxFileHostDiagnostic FileHosts,
    DeskBoxTrayQueueDiagnostic ToggleQueue,
    IReadOnlyList<DeskBoxWidgetHostDiagnostic> Hosts,
    bool DesktopHostTopMost = false)
{
    public static DeskBoxWidgetManagerDiagnostic Empty { get; } = new(
        false,
        "Unavailable",
        false,
        0,
        0,
        new DeskBoxFileHostDiagnostic(
            "Unavailable",
            false,
            0,
            0,
            0,
            null,
            0,
            0,
            0,
            null),
        new DeskBoxTrayQueueDiagnostic(0, false, 0, 0, 0, null, false),
        []);
}

public sealed record DeskBoxSettingsDiagnostic(
    SettingsLoadRecoveryState LoadRecoveryState,
    bool HasPendingSave,
    string? LastSaveFailureOperation,
    DateTimeOffset? LastSaveFailureAtUtc,
    // Verbose traces (layer attach/detach, perf) are absent from the log tail
    // unless DESKBOX_VERBOSE_LOG was set; without this a reader cannot tell
    // "nothing happened" from "nothing was recorded".
    bool VerboseLogEnabled = false);

/// <summary>
/// What this launch concluded about the previous one from the startup
/// session ledger — the first place to look when a report describes
/// restart loops or unattended kills (feedback #576).
/// </summary>
public sealed record DeskBoxStartupLedgerDiagnostic(
    bool StormGuardActive,
    string? AssessmentReason,
    DateTimeOffset? PreviousLaunchStartedAtUtc);

public sealed record DeskBoxShortcutNativeDiagnostic(
    string SelectedBackend,
    string ModuleName,
    bool ModuleExists,
    string? ModuleArchitecture,
    string? ModuleSha256,
    bool LoadAttempted,
    string LoadState,
    uint? AbiVersion,
    ulong? Capabilities);

public sealed record DeskBoxHotkeyDiagnostic(
    bool ToggleEnabled,
    bool ToggleRegistered,
    int ToggleModifiers,
    int ToggleVirtualKey,
    long ToggleReceivedCount,
    long ToggleInvocationCount,
    long ToggleDispatchFailureCount,
    bool ToggleUsesReservedHook,
    uint ToggleReservedHookThreadId,
    int ToggleReservedHookLastErrorCode,
    long ToggleReservedHookTriggerCount,
    long ToggleReservedHookPostFailureCount,
    long ToggleReservedHookInputFailureCount,
    bool ToggleRegistrationFailed,
    bool SearchEnabled,
    bool SearchRegistered,
    int SearchModifiers,
    int SearchVirtualKey,
    bool ClipboardEnabled = false,
    bool ClipboardRegistered = false,
    int ClipboardModifiers = 0,
    int ClipboardVirtualKey = 0,
    long ClipboardReceivedCount = 0,
    long ClipboardInvocationCount = 0,
    long ClipboardDispatchFailureCount = 0,
    bool ClipboardUsesReservedHook = false,
    bool ClipboardRegistrationFailed = false,
    // 1.6.3 schema 12: the UIAccess relay only shows up in the log otherwise, which is
    // exactly what a user cannot attach when hotkeys "work until an elevated window is
    // in front". UsesUIAccessRelay = at least one slot is currently hosted by the helper.
    bool UsesUIAccessRelay = false,
    bool IsUIAccessActive = false,
    string? LastRelayFailureReason = null);

/// <summary>
/// Field-wide observability for the callback-isolation invariant (drag-freeze
/// family): window operations that ran inside a native callback frame, per
/// Win32 entry point, plus dispatcher posts dropped during shutdown.
/// </summary>
public sealed record DeskBoxCallbackRadarDiagnostic(
    long TotalWindowOperationsInCallback,
    IReadOnlyDictionary<string, long> WindowOperationCounts,
    long PostAfterCallbackDropped);

/// <summary>
/// Wipe-recovery offer state: whether a configuration wipe was detected with
/// a surviving snapshot, which snapshot it pointed at, and what this session's
/// offer concluded. The first place to look when a report says settings were
/// lost after a restart (or that the offer never appeared).
/// </summary>
public sealed record DeskBoxRecoveryOfferDiagnostic(
    bool MarkerPresent,
    DateTimeOffset? DetectedAtUtc,
    DateTimeOffset? SnapshotCreatedAtUtc,
    string? SnapshotAppVersion,
    int SnapshotWidgetCount,
    string LastOutcome);

public sealed record DeskBoxMouseInputDiagnostic(
    bool? HoverInactiveWindowScrollEnabled,
    int? MouseWheelRoutingRaw,
    int? WheelScrollLines,
    int? WheelScrollChars,
    bool IsProcessElevated,
    bool IsExplorerElevated,
    bool IsUacEnabled);

public sealed record DeskBoxCodeIntegrityDiagnostic(
    string ExecutableSignatureStatus,
    bool IsTrustedOfficialRelease,
    string? SignerCommonName,
    string SmartAppControlState);

public sealed record DeskBoxDiagnosticSnapshot(
    int SchemaVersion,
    DateTimeOffset GeneratedAtUtc,
    string AppVersion,
    string DistributionChannel,
    bool IsPackaged,
    string OperatingSystem,
    string ProcessArchitecture,
    string UiCulture,
    DeskBoxHotkeyDiagnostic Hotkeys,
    DeskBoxSettingsDiagnostic Settings,
    DeskBoxRecoveryOfferDiagnostic RecoveryOffer,
    DeskBoxShortcutNativeDiagnostic ShortcutNative,
    AppRuntimeHealthSnapshot? RuntimeHealth,
    DeskBoxWidgetManagerDiagnostic WidgetManager,
    IReadOnlyList<DeskBoxDisplayDiagnostic> Displays,
    ManagedStorageMigrationDiagnostic? StorageMigration = null,
    DeskBoxStartupLedgerDiagnostic? StartupLedger = null,
    DeskBoxCallbackRadarDiagnostic? CallbackRadar = null,
    IReadOnlyList<string>? RecentInteractionBreadcrumbs = null,
    DeskBoxMouseInputDiagnostic? MouseInput = null,
    DeskBoxCodeIntegrityDiagnostic? CodeIntegrity = null)
{
    public MusicPlaybackDiagnostic? MusicPlayback { get; init; }
    public TextShadowDiagnostic? TextShadow { get; init; }
    public BackgroundWorkDiagnostic? BackgroundWork { get; init; }
    public ThumbnailProxyDiagnostic? ThumbnailProxy { get; init; }
    public StartupAttempt? LastStartup { get; init; }
}

[JsonSourceGenerationOptions(
    GenerationMode = JsonSourceGenerationMode.Metadata,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true,
    WriteIndented = true)]
[JsonSerializable(
    typeof(DeskBoxDiagnosticSnapshot),
    TypeInfoPropertyName = "DiagnosticSnapshot")]
internal sealed partial class DiagnosticsJsonContext : JsonSerializerContext
{
}

/// <summary>
/// Exports a deliberately narrow, privacy-filtered support package. It never
/// includes settings.json, widget content stores, file inventories, or user
/// attachment data.
/// </summary>
public sealed partial class DeskBoxDiagnosticsBundleService
{
    /// <summary>
    /// Schema of the snapshot this build writes. Nothing reads the number back today
    /// (no upload path); it exists so a bundle can be told apart when a field is added.
    /// 13: native layer facts per widget host (NativeVisible / DesktopOwned /
    /// TopMost / Cloaked), DesktopHostTopMost, and VerboseLogEnabled.
    /// </summary>
    internal const int CurrentSchemaVersion = 16;
    private const int MaximumLogTailBytes = 2 * 1024 * 1024;
    private const string ReadmeText = """
        DeskBox diagnostic package

        This archive contains a runtime snapshot, a sanitized tail of the application log, metadata of recent
        crash events from the Windows Application event log (DeskBox and explorer.exe: times, exception codes,
        and faulting module names only — no event payloads or dump files), and (when present) recent Custom
        Widget Studio AI generation context (studio-ai-recent.json: recent Studio prompts, widget manifests,
        and widget script source).
        It does not contain settings.json, file lists, clipboard records, tasks, or attachments.
        Paths, account names, email addresses, URL query strings, and Windows security identifiers are
        automatically redacted. Please review the archive before sharing it with support.

        DeskBox 诊断包

        本压缩包包含运行状态快照、经过脱敏的应用日志末尾、Windows 应用程序日志中近期崩溃事件的元数据
        （仅 DeskBox 与 explorer.exe 的时间、异常代码和故障模块名，不含事件正文或转储文件），以及（若存在且已勾选）
        近期自定义组件工坊 Studio AI 生成上下文（studio-ai-recent.json：近期创作提示词、组件清单与脚本源码）。
        不包含设置文件、格子内容、文件列表、剪贴板记录、待办或附件。
        路径、账户名、电子邮箱、URL 查询参数和 Windows 安全标识符会自动隐藏。发送给支持人员前仍建议快速检查一次。
        """;

    private const string ReadmeTextWithoutStudioContext = """
        DeskBox diagnostic package

        This archive contains a runtime snapshot, a sanitized tail of the application log, and metadata of recent
        crash events from the Windows Application event log (DeskBox and explorer.exe: times, exception codes,
        and faulting module names only — no event payloads or dump files).
        Recent Custom Widget Studio AI prompts and widget script source (studio-ai-recent.json) were excluded.
        It does not contain settings.json, widget contents, file lists, clipboard records, tasks, or attachments.
        Paths, account names, email addresses, and Windows security identifiers are automatically redacted.
        Please review the archive before sharing it with support.

        DeskBox 诊断包

        本压缩包只包含运行状态快照、经过脱敏的应用日志末尾，以及 Windows 应用程序日志中近期崩溃事件的元数据
        （仅 DeskBox 与 explorer.exe 的时间、异常代码和故障模块名，不含事件正文或转储文件）。
        已按设置排除近期自定义组件工坊 Studio AI 提示词与脚本源码（studio-ai-recent.json）。
        不包含设置文件、格子内容、文件列表、剪贴板记录、待办或附件。
        路径、账户名、电子邮箱和 Windows 安全标识符会自动隐藏。发送给支持人员前仍建议快速检查一次。
        """;

    [GeneratedRegex(
        "\\b([a-z0-9_]*(?:path|folder|root|directory|dir|file|exe|commandline|token|secret|apikey|api_key|password|authorization)[a-z0-9_]*)\\s*=\\s*(?<value>'[^'\\r\\n]*'|\"[^\"\\r\\n]*\"|[^\\r\\n]*?)(?=\\s+[a-z0-9_]+\\s*=|\\r?$)",
        RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.IgnorePatternWhitespace | RegexOptions.CultureInvariant)]
    private static partial Regex SensitiveAssignmentRegex();

    [GeneratedRegex(
        @"\b(?:Bearer\s+[A-Za-z0-9\._\-+/=]{12,}|Basic\s+[A-Za-z0-9._\-+/=]{8,}|sk-[A-Za-z0-9_\-]{16,}|gh[pousr]_[A-Za-z0-9]{20,}|github_pat_[A-Za-z0-9_]{20,}|AIza[A-Za-z0-9_\-]{30,}|gsk_[A-Za-z0-9_\-]{16,}|xai-[A-Za-z0-9_\-]{16,}|xox[baprs]-[A-Za-z0-9_\-]{16,}|AKIA[0-9A-Z]{16}|eyJ[A-Za-z0-9_\-]{12,}\.eyJ[A-Za-z0-9_\-]{12,}\.[A-Za-z0-9_\-]{12,})\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex InlineCredentialTokenRegex();

    [GeneratedRegex(
        @"""(apiKey|api_key|api-key|x-api-key|secret|token|password|authorization|accessToken|access_token|refreshToken|refresh_token|authToken|auth_token|clientSecret|client_secret)""\s*:\s*""[^""]*""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex JsonSecretPropertyRegex();

    [GeneratedRegex(
        @"\b([a-z][a-z0-9+.\-]{1,15}://)([^/\s@'""\x60<>]+)@",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UrlUserinfoRegex();

    [GeneratedRegex(
        @"(?<hdr>\b(?:(?:proxy-)?authorization|x-api-key|api-key)\s*:\s*)[^\r\n""',}\]]+",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HttpHeaderSecretRegex();

    [GeneratedRegex(@"(https?://[^\s\x27""<>?]+)\?[^\s\x27""<>]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UrlQueryParametersRegex();

    [GeneratedRegex("(?<quote>['\"])(?:[a-z]:[\\\\/]|\\\\\\\\)[^\\r\\n]*?\\k<quote>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex QuotedWindowsPathRegex();

    [GeneratedRegex("(?<![\\w])(?:[a-z]:[\\\\/]|\\\\\\\\)[^\\s'\",;)\\]]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UnquotedWindowsPathRegex();

    [GeneratedRegex(@"\b[A-Z0-9._%+-]+@[A-Z0-9.-]+\.[A-Z]{2,}\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EmailRegex();

    [GeneratedRegex(@"\bS-1-(?:\d+-){1,14}\d+\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SecurityIdentifierRegex();

    [GeneratedRegex(@"^0x[0-9a-f]{1,8}[.,;:)]?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HexErrorCodeValueRegex();

    [GeneratedRegex(@"^[0-9]{1,9}[.,;:)]?$")]
    private static partial Regex PlainCountValueRegex();

    [GeneratedRegex(@"(?:token|secret|apikey|api_key|password|authorization)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SecretKeywordRegex();

    [GeneratedRegex(@"^(?:apiKey|api_key|api-key|x-api-key|secret|token|password|authorization|accessToken|access_token|refreshToken|refresh_token|authToken|auth_token|clientSecret|client_secret)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex StudioSecretJsonKeyRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9_])[A-Za-z]:(?:\\\\|\\)[^\s'""\x60,;)\]}>\\]+(?:[\\][^\s'""\x60,;)\]}>\\]+)*")]
    private static partial Regex StudioWindowsBackslashPathRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9_])[A-Za-z]:/(?!/)(?:Users|Windows|Program\s*Files(?:\s*\(x86\))?|ProgramData|Temp|inetpub|[A-Za-z0-9._\-]+/[A-Za-z0-9._\-])[^\s'""\x60,;)\]}>]*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex StudioWindowsForwardSlashPathRegex();

    [GeneratedRegex(@"(?<![\\/])\\\\[A-Za-z0-9._\-]{1,63}\\[A-Za-z0-9._$\-]+[^\s'""\x60,;)\]}>]*")]
    private static partial Regex StudioUncPathRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9_/:\\])/(?:Users|home)/[A-Za-z0-9._\-]+(?:/[^\s'""\x60,;)\]}>\\]*)?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex StudioUnixUserPathRegex();

    [GeneratedRegex(@"\b(?<key>apiKey|api_key|secret|password|accessToken|access_token|refreshToken|refresh_token|authToken|auth_token|clientSecret|client_secret)\s*=\s*(?<quote>[""'\x60])[^""'\x60\r\n]+\k<quote>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex StudioJsSecretLiteralAssignmentRegex();

    [GeneratedRegex(@"\b(?<key>token)\s*=\s*(?<quote>[""'\x60])[A-Za-z0-9._\-+/=]{8,}\k<quote>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex StudioJsTokenLiteralAssignmentRegex();

    [GeneratedRegex(@"(?<quote>[""'])(?<key>apiKey|api_key|api-key|x-api-key|secret|token|password|authorization)\k<quote>\s*:\s*(?<valQuote>[""'])[^""'\r\n]*\k<valQuote>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex StudioQuotedObjectSecretRegex();

    [GeneratedRegex(@"(https?://[^\s\x27""\x60<>?)]+)\?[^\s\x27""\x60<>)]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex StudioUrlQueryParametersRegex();

    [GeneratedRegex(
        @"(?<prefix>^\s*(?:[0-9]{4}-[0-9]{2}-[0-9]{2}\s+[0-9:.]+\s+)?(?:Original Setup EXE|Dest filename|Creating directory|Filename|Uninstaller filename|Directory for uninstall files|Uninstalling from|Deleting file|Deleting directory)\s*:\s*)(?:[a-z]:[\\/]|\\\\)[^\r\n]+",
        RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex InnoLogPathLineRegex();

    private static readonly Lazy<Platform.AuthenticodeVerificationResult> CachedSelfSignatureVerification =
        new(VerifyCurrentProcessExecutableOnce, LazyThreadSafetyMode.ExecutionAndPublication);

    public static void WarmUpSelfCodeIntegrityCacheInBackground()
    {
        if (CachedSelfSignatureVerification.IsValueCreated)
        {
            return;
        }

        _ = Task.Run(static () => _ = CachedSelfSignatureVerification.Value);
    }

    private static Platform.AuthenticodeVerificationResult VerifyCurrentProcessExecutableOnce()
    {
        string? exePath = AppExecutablePath.ResolveMainExecutablePath();
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
        {
            exePath = Path.Combine(AppContext.BaseDirectory, "DeskBox.exe");
        }

        return Platform.AuthenticodeTrustVerifier.VerifyFile(exePath);
    }

    public async Task<string> ExportAsync(
        string destinationDirectory,
        DeskBoxDiagnosticSnapshot snapshot,
        string? logFilePath,
        CancellationToken cancellationToken = default,
        bool includeStudioRecentContext = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationDirectory);
        ArgumentNullException.ThrowIfNull(snapshot);

        return await Task.Run(
            () => ExportCoreAsync(
                destinationDirectory,
                snapshot,
                logFilePath,
                cancellationToken,
                includeStudioRecentContext),
            cancellationToken).ConfigureAwait(false);
    }

    public Task<string> ExportEmergencyFromHostAsync(
        string destinationDirectory,
        string fallbackReason,
        CancellationToken cancellationToken = default,
        bool includeStudioRecentContext = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationDirectory);

        DeskBoxMouseInputDiagnostic? mouseInput = null;
        try
        {
            var (hoverScrollEnabled, mouseWheelRoutingRaw, wheelScrollLines, wheelScrollChars) =
                Platform.Win32Helper.QuerySystemMouseWheelParameters();
            var elevation = DragDropPermissionService.AssessStartupElevation();
            mouseInput = new DeskBoxMouseInputDiagnostic(
                HoverInactiveWindowScrollEnabled: hoverScrollEnabled,
                MouseWheelRoutingRaw: mouseWheelRoutingRaw,
                WheelScrollLines: wheelScrollLines,
                WheelScrollChars: wheelScrollChars,
                IsProcessElevated: elevation.IsCurrentProcessElevated,
                IsExplorerElevated: elevation.IsExplorerElevated,
                IsUacEnabled: !elevation.IsUacDisabled);
        }
        catch
        {
        }

        DeskBoxCodeIntegrityDiagnostic? codeIntegrity = CaptureCodeIntegrityDiagnosticSafe();

        var snapshot = new DeskBoxDiagnosticSnapshot(
            SchemaVersion: CurrentSchemaVersion,
            GeneratedAtUtc: DateTimeOffset.UtcNow,
            AppVersion: typeof(DeskBoxDiagnosticsBundleService).Assembly.GetName().Version?.ToString(3) ?? "unknown",
            DistributionChannel: AppDistributionService.Current.ChannelName,
            IsPackaged: AppDistributionService.Current.IsPackaged,
            OperatingSystem: System.Runtime.InteropServices.RuntimeInformation.OSDescription,
            ProcessArchitecture: System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString(),
            UiCulture: System.Globalization.CultureInfo.CurrentUICulture.Name,
            Hotkeys: new DeskBoxHotkeyDiagnostic(false, false, 0, 0, 0, 0, 0, false, 0, 0, 0, 0, 0, false, false, false, 0, 0),
            Settings: new DeskBoxSettingsDiagnostic(SettingsLoadRecoveryState.Primary, false, null, null),
            RecoveryOffer: new DeskBoxRecoveryOfferDiagnostic(false, null, null, null, 0, "UnknownFromSettingsHost"),
            ShortcutNative: new DeskBoxShortcutNativeDiagnostic("Unknown", string.Empty, false, null, null, false, "Unavailable", null, null),
            RuntimeHealth: null,
            WidgetManager: DeskBoxWidgetManagerDiagnostic.Empty with
            {
                SessionState = string.IsNullOrWhiteSpace(fallbackReason)
                    ? "MainProcessUnresponsiveFallback"
                    : fallbackReason
            },
            Displays: [],
            MouseInput: mouseInput,
            CodeIntegrity: codeIntegrity);

        return ExportAsync(
            destinationDirectory,
            snapshot,
            DeskBoxDataPathService.Current.LogFilePath,
            cancellationToken,
            includeStudioRecentContext);
    }

    private async Task<string> ExportCoreAsync(
        string destinationDirectory,
        DeskBoxDiagnosticSnapshot snapshot,
        string? logFilePath,
        CancellationToken cancellationToken,
        bool includeStudioRecentContext)
    {
        Directory.CreateDirectory(destinationDirectory);
        string archivePath = GetAvailableArchivePath(destinationDirectory, snapshot.GeneratedAtUtc);
        string temporaryPath = archivePath + ".tmp";

        try
        {
            await using (var output = new FileStream(
                temporaryPath,
                FileMode.CreateNew,
                FileAccess.ReadWrite,
                FileShare.None,
                81920,
                FileOptions.Asynchronous | FileOptions.SequentialScan))
            using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: false))
            {
                snapshot = snapshot with { ThumbnailProxy = ThumbnailProxyDiagnostic.Capture(AppContext.BaseDirectory) };
                await WriteJsonEntryAsync(archive, snapshot, cancellationToken);
                await WriteTextEntryAsync(
                    archive,
                    "README.txt",
                    includeStudioRecentContext ? ReadmeText : ReadmeTextWithoutStudioContext,
                    cancellationToken);

                string sanitizedLog = await ReadSanitizedLogTailAsync(logFilePath, cancellationToken);
                await WriteTextEntryAsync(
                    archive,
                    "DeskBox-sanitized.log",
                    sanitizedLog,
                    cancellationToken);

                // Extract from the already bounded, sanitized tail only. A settings
                // host exporting on behalf of the UI reads the same main log.
                string layoutLog = SelectLayoutTrace(sanitizedLog);
                if (layoutLog.Length != 0)
                    await WriteTextEntryAsync(archive, "display-layout.log", layoutLog, cancellationToken);

                await WriteOptionalCompanionArtifactsAsync(
                    archive,
                    logFilePath,
                    includeStudioRecentContext,
                    cancellationToken);

                var crashEventCollector = new WindowsCrashEventCollector();
                WindowsCrashEventReport crashEvents = await crashEventCollector.CollectAsync(
                    SanitizeDiagnosticsValue,
                    cancellationToken);
                await WriteTextEntryAsync(
                    archive,
                    "windows-events.json",
                    WindowsCrashEventCollector.SerializeReport(crashEvents),
                    cancellationToken);
            }

            File.Move(temporaryPath, archivePath);
            return archivePath;
        }
        catch
        {
            TryDeleteTemporaryFile(temporaryPath);
            throw;
        }
    }

    private static async Task WriteOptionalCompanionArtifactsAsync(
        ZipArchive archive,
        string? logFilePath,
        bool includeStudioRecentContext,
        CancellationToken cancellationToken)
    {
        string appRoot = Path.GetFullPath(DeskBoxDataPathService.Current.RootPath);
        string? resolvedLogRoot = !string.IsNullOrWhiteSpace(logFilePath)
            ? Path.GetDirectoryName(Path.GetFullPath(logFilePath))
            : appRoot;
        bool isAppRootExport = string.IsNullOrWhiteSpace(logFilePath) ||
            (resolvedLogRoot is not null &&
             string.Equals(
                 Path.TrimEndingDirectorySeparator(resolvedLogRoot),
                 Path.TrimEndingDirectorySeparator(appRoot),
                 StringComparison.OrdinalIgnoreCase));

        (string EntryName, string? FilePath)[] optionalLogs =
        [
            ("DeskBox.Crash-sanitized.log", isAppRootExport
                ? Platform.CrashRecovery.ReportPath
                : (resolvedLogRoot is not null ? Path.Combine(resolvedLogRoot, Platform.CrashRecovery.LogFileName) : null)),
            ("DeskBox.Settings-sanitized.log", isAppRootExport
                ? DeskBoxDataPathService.Current.SettingsHostLogFilePath
                : (resolvedLogRoot is not null ? Path.Combine(resolvedLogRoot, "DeskBox.Settings.log") : null)),
            ("DeskBox.Studio-sanitized.log", isAppRootExport
                ? DeskBoxDataPathService.Current.StudioHostLogFilePath
                : (resolvedLogRoot is not null ? Path.Combine(resolvedLogRoot, "DeskBox.Studio.log") : null)),
            ("DeskBox.Updater-sanitized.log", isAppRootExport
                ? DeskBoxDataPathService.Current.UpdaterLogFilePath
                : (resolvedLogRoot is not null ? Path.Combine(resolvedLogRoot, "DeskBox.Updater.log") : null)),
            ("deskbox-settings-host-sanitized.log", isAppRootExport
                ? Path.Combine(Path.GetTempPath(), "deskbox-settings-host.log")
                : (resolvedLogRoot is not null ? Path.Combine(resolvedLogRoot, "deskbox-settings-host.log") : null))
        ];

        foreach ((string entryName, string? candidatePath) in optionalLogs)
        {
            if (string.IsNullOrWhiteSpace(candidatePath) || !File.Exists(candidatePath))
            {
                continue;
            }

            try
            {
                string sanitized = await ReadSanitizedLogTailAsync(candidatePath, cancellationToken);
                await WriteTextEntryAsync(archive, entryName, sanitized, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // Best-effort companion artifact; never fail primary support export.
            }
        }

        // LocalDumps is opt-in. Match only DeskBox.exe.<pid>.dmp in known
        // folders. Never open a dump or include filenames in the package.
        if (resolvedLogRoot is not null)
        {
            string evidence = GetLocalDumpMetadata(isAppRootExport
                ? [Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DeskBox", "CrashDumps"),
                   Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CrashDumps")]
                : [Path.Combine(resolvedLogRoot, "CrashDumps")]);
            if (evidence.Length > 0)
                await WriteTextEntryAsync(archive, "crash-dump-metadata.txt", evidence, cancellationToken);
        }

        string? updatesDirectory = isAppRootExport
            ? DeskBoxDataPathService.Current.UpdatesDirectory
            : (resolvedLogRoot is not null ? Path.Combine(resolvedLogRoot, "updates") : null);
        if (!string.IsNullOrWhiteSpace(updatesDirectory) && Directory.Exists(updatesDirectory))
        {
            try
            {
                string[] recentInstallerLogs = Directory.EnumerateFiles(
                        updatesDirectory,
                        "installer-*.log",
                        SearchOption.TopDirectoryOnly)
                    .Select(path => new FileInfo(path))
                    // A cancelled setup can leave an empty preflight reservation.
                    .Where(info => info.Exists && !info.Attributes.HasFlag(FileAttributes.ReparsePoint) && info.Length > 0)
                    .OrderByDescending(info => info.LastWriteTimeUtc)
                    .ThenByDescending(info => info.Name, StringComparer.OrdinalIgnoreCase)
                    .Take(2)
                    .Select(info => info.FullName)
                    .ToArray();

                for (int index = 0; index < recentInstallerLogs.Length; index++)
                {
                    string entryName = index == 0
                        ? "installer-latest-sanitized.log"
                        : "installer-previous-sanitized.log";
                    try
                    {
                        string sanitized = await ReadSanitizedLogTailAsync(recentInstallerLogs[index], cancellationToken);
                        await WriteTextEntryAsync(archive, entryName, sanitized, cancellationToken);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch
                    {
                        // Best-effort companion artifact; never fail primary support export.
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // Best-effort companion artifact; never fail primary support export.
            }
        }

        string? studioArchivePath = includeStudioRecentContext
            ? (isAppRootExport
                ? Path.Combine(DeskBoxDataPathService.Current.DataDirectory, "cache", CustomWidgetDiagnosticArchive.FileName)
                : (resolvedLogRoot is not null ? Path.Combine(resolvedLogRoot, "data", "cache", CustomWidgetDiagnosticArchive.FileName) : null))
            : null;
        if (!string.IsNullOrWhiteSpace(studioArchivePath) && File.Exists(studioArchivePath))
        {
            try
            {
                string rawStudioJson = await File.ReadAllTextAsync(studioArchivePath, Encoding.UTF8, cancellationToken);
                string sanitizedStudioJson = SanitizeStudioArchiveJson(rawStudioJson);
                await WriteTextEntryAsync(archive, "studio-ai-recent.json", sanitizedStudioJson, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // Best-effort companion artifact; never fail primary support export.
            }
        }
    }

    internal static string GetLocalDumpMetadata(string[] directories)
    {
        List<(DateTime Time, int Pid, long Bytes)> entries = [];
        DateTime cutoff = DateTime.UtcNow.AddDays(-7);
        foreach (string directory in directories)
        {
            try
            {
                var folder = new DirectoryInfo(directory);
                if (!folder.Exists || folder.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                foreach (var file in folder.EnumerateFiles("DeskBox.exe.*.dmp").Take(64))
                {
                    var parts = file.Name.Split('.');
                    if (parts.Length == 4 && int.TryParse(parts[2], out int pid) && pid > 0 &&
                        !file.Attributes.HasFlag(FileAttributes.ReparsePoint) && file.LastWriteTimeUtc >= cutoff)
                        entries.Add((file.LastWriteTimeUtc, pid, file.Length));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                // Optional, including profiles where the dump directory is inaccessible.
            }
        }
        return string.Join(Environment.NewLine, entries.OrderByDescending(e => e.Time).Take(5)
            .Select(e => FormattableString.Invariant($"{e.Time:O} pid={e.Pid} bytes={e.Bytes}")));
    }

    internal static DeskBoxCodeIntegrityDiagnostic CaptureCodeIntegrityDiagnosticSafe(string? executablePathOverride = null)
    {
        try
        {
            Platform.AuthenticodeVerificationResult sigResult = string.IsNullOrWhiteSpace(executablePathOverride)
                ? CachedSelfSignatureVerification.Value
                : Platform.AuthenticodeTrustVerifier.VerifyFile(executablePathOverride);
            string sigStatus = sigResult.HasAnyValidAuthenticodeSignature
                ? "Valid"
                : sigResult.WinTrustStatus == Platform.AuthenticodeTrustVerifier.TrustENoSignature
                    ? "Unsigned"
                    : $"Invalid(0x{sigResult.WinTrustStatus:X8})";

            return new DeskBoxCodeIntegrityDiagnostic(
                ExecutableSignatureStatus: sigStatus,
                IsTrustedOfficialRelease: sigResult.IsTrustedOfficialRelease,
                SignerCommonName: sigResult.SignerCommonName,
                SmartAppControlState: ReadSmartAppControlPolicyState());
        }
        catch
        {
            return new DeskBoxCodeIntegrityDiagnostic(
                ExecutableSignatureStatus: "Unknown",
                IsTrustedOfficialRelease: false,
                SignerCommonName: null,
                SmartAppControlState: ReadSmartAppControlPolicyState());
        }
    }

    internal static string ReadSmartAppControlPolicyState()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Control\CI\Policy",
                writable: false);
            return FormatSmartAppControlPolicyState(key?.GetValue("VerifiedAndReputablePolicyState"));
        }
        catch
        {
            return "Unknown";
        }
    }

    internal static string FormatSmartAppControlPolicyState(object? rawValue) =>
        rawValue switch
        {
            null => "NotPresent",
            0 => "Off",
            1 => "Enforcement",
            2 => "Evaluation",
            string s when int.TryParse(s, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int parsed) =>
                FormatSmartAppControlPolicyState(parsed),
            _ => $"Unknown({rawValue})"
        };

    internal static string FormatExecutableSignatureSummary(DeskBoxCodeIntegrityDiagnostic diagnostic)
    {
        if (string.Equals(diagnostic.ExecutableSignatureStatus, "Valid", StringComparison.Ordinal))
        {
            return $"Valid(CN={diagnostic.SignerCommonName ?? "unknown"},Official={diagnostic.IsTrustedOfficialRelease})";
        }

        return diagnostic.ExecutableSignatureStatus;
    }

    internal static string SanitizeStudioArchiveJson(string rawJson)
    {
        const string fallbackEmptyJson = "{\n  \"schemaVersion\": 1,\n  \"entries\": []\n}";
        if (string.IsNullOrWhiteSpace(rawJson))
        {
            return fallbackEmptyJson;
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(
                rawJson,
                new JsonDocumentOptions
                {
                    AllowTrailingCommas = true,
                    CommentHandling = JsonCommentHandling.Skip
                });
            using var buffer = new MemoryStream();
            using (var writer = new Utf8JsonWriter(
                       buffer,
                       new JsonWriterOptions
                       {
                           Indented = true,
                           Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
                       }))
            {
                WriteSanitizedStudioJsonElement(writer, document.RootElement, propertyName: null, insideManifest: false);
            }

            return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, checked((int)buffer.Length));
        }
        catch (JsonException)
        {
            return fallbackEmptyJson;
        }
    }

    private static void WriteSanitizedStudioJsonElement(
        Utf8JsonWriter writer,
        JsonElement element,
        string? propertyName,
        bool insideManifest)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (JsonProperty prop in element.EnumerateObject())
                {
                    writer.WritePropertyName(prop.Name);
                    if (StudioSecretJsonKeyRegex().IsMatch(prop.Name) &&
                        prop.Value.ValueKind is JsonValueKind.String or JsonValueKind.Number)
                    {
                        writer.WriteStringValue("<REDACTED>");
                        continue;
                    }

                    WriteSanitizedStudioJsonElement(writer, prop.Value, prop.Name, insideManifest);
                }

                writer.WriteEndObject();
                break;

            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (JsonElement item in element.EnumerateArray())
                {
                    WriteSanitizedStudioJsonElement(writer, item, propertyName, insideManifest);
                }

                writer.WriteEndArray();
                break;

            case JsonValueKind.String:
                string raw = element.GetString() ?? string.Empty;
                if (!insideManifest && string.Equals(propertyName, "manifestJson", StringComparison.Ordinal))
                {
                    writer.WriteStringValue(SanitizeEmbeddedManifestJsonString(raw));
                }
                else if (insideManifest || string.Equals(propertyName, "logicJs", StringComparison.Ordinal))
                {
                    writer.WriteStringValue(ScrubStudioCodeOrConfigString(raw));
                }
                else if (propertyName is "entryId" or "createdAtUtc" or "eventKind" or "thinkingMode")
                {
                    writer.WriteStringValue(raw);
                }
                else
                {
                    writer.WriteStringValue(ScrubStudioFreeText(raw));
                }

                break;

            default:
                element.WriteTo(writer);
                break;
        }
    }

    private static string SanitizeEmbeddedManifestJsonString(string rawManifest)
    {
        if (string.IsNullOrWhiteSpace(rawManifest))
        {
            return string.Empty;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(
                rawManifest,
                new JsonDocumentOptions
                {
                    AllowTrailingCommas = true,
                    CommentHandling = JsonCommentHandling.Skip
                });
            using var buffer = new MemoryStream();
            using (var writer = new Utf8JsonWriter(
                       buffer,
                       new JsonWriterOptions
                       {
                           Indented = true,
                           Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
                       }))
            {
                WriteSanitizedStudioJsonElement(writer, doc.RootElement, propertyName: null, insideManifest: true);
            }

            return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, checked((int)buffer.Length));
        }
        catch (JsonException)
        {
            return ScrubStudioCodeOrConfigString(rawManifest);
        }
    }

    private static string ScrubStudioCodeOrConfigString(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        string scrubbed = value;
        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            string normalizedBackslash = userProfile.TrimEnd('\\', '/');
            string normalizedForward = normalizedBackslash.Replace('\\', '/');
            scrubbed = scrubbed.Replace(normalizedBackslash, "<PATH>", StringComparison.OrdinalIgnoreCase);
            scrubbed = scrubbed.Replace(normalizedForward, "<PATH>", StringComparison.OrdinalIgnoreCase);
        }

        scrubbed = StudioQuotedObjectSecretRegex().Replace(
            scrubbed,
            "${quote}${key}${quote}: ${valQuote}<REDACTED>${valQuote}");
        scrubbed = StudioJsSecretLiteralAssignmentRegex().Replace(
            scrubbed,
            "${key} = ${quote}<REDACTED>${quote}");
        scrubbed = StudioJsTokenLiteralAssignmentRegex().Replace(
            scrubbed,
            "${key} = ${quote}<REDACTED>${quote}");
        scrubbed = HttpHeaderSecretRegex().Replace(scrubbed, "${hdr}<REDACTED>");
        scrubbed = InlineCredentialTokenRegex().Replace(scrubbed, "<SECRET>");
        scrubbed = StudioUncPathRegex().Replace(scrubbed, "<PATH>");
        scrubbed = StudioWindowsBackslashPathRegex().Replace(scrubbed, "<PATH>");
        scrubbed = StudioWindowsForwardSlashPathRegex().Replace(scrubbed, "<PATH>");
        scrubbed = StudioUnixUserPathRegex().Replace(scrubbed, "<PATH>");
        scrubbed = UrlUserinfoRegex().Replace(scrubbed, "$1<CREDENTIALS_REDACTED>@");
        scrubbed = StudioUrlQueryParametersRegex().Replace(scrubbed, "$1?<QUERY_REDACTED>");
        scrubbed = EmailRegex().Replace(scrubbed, "<EMAIL>");
        scrubbed = SecurityIdentifierRegex().Replace(scrubbed, "<SID>");
        return scrubbed;
    }

    private static string ScrubStudioFreeText(string value)
    {
        string scrubbed = ScrubStudioCodeOrConfigString(value);
        foreach (string accountValue in GetAccountValues())
        {
            try
            {
                scrubbed = Regex.Replace(
                    scrubbed,
                    $@"(?<![A-Za-z0-9_.$]){Regex.Escape(accountValue)}(?![A-Za-z0-9_.$:(])",
                    "<USER>",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
                    TimeSpan.FromMilliseconds(200));
            }
            catch (RegexMatchTimeoutException)
            {
            }
        }

        return scrubbed;
    }

    internal static string SelectLayoutTrace(string sanitizedLog)
    {
        if (!sanitizedLog.Contains(DisplayLayoutTrace.Tag, StringComparison.Ordinal)) return string.Empty;
        using var reader = new StringReader(sanitizedLog);
        var rows = new System.Text.StringBuilder();
        while (reader.ReadLine() is { } line)
        {
            int timestamp = line.IndexOf("] ", StringComparison.Ordinal);
            if (timestamp is > 0 and < 40 && line[0] == '[' &&
                line.AsSpan(timestamp + 2).StartsWith("[LayoutTrace] v=1 session=", StringComparison.Ordinal))
                rows.AppendLine(line);
        }
        return rows.ToString();
    }

    internal static string SanitizeLog(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        string sanitized = SensitiveAssignmentRegex().Replace(
            value,
            match =>
            {
                string key = match.Groups[1].Value;
                string raw = match.Groups["value"].Value;
                // The key keywords substring-match unrelated keys ("executeHr" contains
                // "exe", "paths=1" / "pathCount=4" / "file=2" are plain item counts).
                // Preserve booleans, HRESULT hex values, and non-secret integer counts.
                bool isSafeNonSecretCount = PlainCountValueRegex().IsMatch(raw) &&
                    !SecretKeywordRegex().IsMatch(key);
                return bool.TryParse(raw, out _) ||
                       HexErrorCodeValueRegex().IsMatch(raw) ||
                       isSafeNonSecretCount
                    ? match.Value
                    : $"{key}=<REDACTED>";
            });
        sanitized = JsonSecretPropertyRegex().Replace(sanitized, "\"$1\":\"<REDACTED>\"");
        sanitized = HttpHeaderSecretRegex().Replace(sanitized, "${hdr}<REDACTED>");
        sanitized = InnoLogPathLineRegex().Replace(sanitized, "${prefix}<PATH>");
        sanitized = ScrubKnownUserProfilePaths(sanitized);
        sanitized = QuotedWindowsPathRegex().Replace(sanitized, "'<PATH>'");
        sanitized = UnquotedWindowsPathRegex().Replace(sanitized, "<PATH>");
        sanitized = InlineCredentialTokenRegex().Replace(sanitized, "<SECRET>");
        sanitized = UrlUserinfoRegex().Replace(sanitized, "$1<CREDENTIALS_REDACTED>@");
        sanitized = UrlQueryParametersRegex().Replace(sanitized, "$1?<QUERY_REDACTED>");
        sanitized = EmailRegex().Replace(sanitized, "<EMAIL>");
        sanitized = SecurityIdentifierRegex().Replace(sanitized, "<SID>");

        foreach (string accountValue in GetAccountValues())
        {
            sanitized = sanitized.Replace(
                accountValue,
                "<USER>",
                StringComparison.OrdinalIgnoreCase);
        }

        return sanitized;
    }

    private static string ScrubKnownUserProfilePaths(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return value;
        }

        string scrubbed = value;
        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            string normalizedBackslash = userProfile.TrimEnd('\\', '/');
            string? profileParent = Path.GetDirectoryName(normalizedBackslash);
            if (!string.IsNullOrWhiteSpace(profileParent))
            {
                // Preserve the drive-rooted prefix ("C:\Users\__USER__") so any space inside the
                // Windows account folder is eliminated while downstream UnquotedWindowsPathRegex
                // still recognizes and redacts the full path cleanly.
                string safePlaceholderBackslash = Path.Combine(profileParent.TrimEnd('\\', '/'), "__USER__");
                string normalizedForward = normalizedBackslash.Replace('\\', '/');
                string safePlaceholderForward = safePlaceholderBackslash.Replace('\\', '/');
                scrubbed = scrubbed.Replace(normalizedBackslash, safePlaceholderBackslash, StringComparison.OrdinalIgnoreCase);
                scrubbed = scrubbed.Replace(normalizedForward, safePlaceholderForward, StringComparison.OrdinalIgnoreCase);
            }
        }

        return scrubbed;
    }

    /// <summary>
    /// Redacts a single structured value (event-log properties). Unlike
    /// <see cref="SanitizeLog"/> this keeps the file name of a path — the
    /// image name is the diagnostic signal ("DeskBox.exe" vs
    /// "explorer.exe") while the directory is the private part. Log tails
    /// stay fully redacted.
    /// </summary>
    internal static string SanitizeDiagnosticsValue(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        string sanitized = ScrubKnownUserProfilePaths(value);
        sanitized = UnquotedWindowsPathRegex().Replace(
            sanitized,
            match =>
            {
                string fileName = Path.GetFileName(match.Value.TrimEnd('.', ','));
                return string.IsNullOrEmpty(fileName) ? "<PATH>" : $"<PATH>\\{fileName}";
            });
        sanitized = HttpHeaderSecretRegex().Replace(sanitized, "${hdr}<REDACTED>");
        sanitized = InlineCredentialTokenRegex().Replace(sanitized, "<SECRET>");
        sanitized = UrlUserinfoRegex().Replace(sanitized, "$1<CREDENTIALS_REDACTED>@");
        sanitized = UrlQueryParametersRegex().Replace(sanitized, "$1?<QUERY_REDACTED>");
        sanitized = EmailRegex().Replace(sanitized, "<EMAIL>");
        sanitized = SecurityIdentifierRegex().Replace(sanitized, "<SID>");

        foreach (string accountValue in GetAccountValues())
        {
            sanitized = sanitized.Replace(
                accountValue,
                "<USER>",
                StringComparison.OrdinalIgnoreCase);
        }

        return sanitized;
    }

    private static async Task WriteJsonEntryAsync(
        ZipArchive archive,
        DeskBoxDiagnosticSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        ZipArchiveEntry entry = archive.CreateEntry("diagnostics.json", CompressionLevel.Optimal);
        await using Stream stream = entry.Open();
        await JsonSerializer.SerializeAsync(
            stream,
            snapshot,
            DiagnosticsJsonContext.Default.DiagnosticSnapshot,
            cancellationToken);
    }

    private static async Task WriteTextEntryAsync(
        ZipArchive archive,
        string name,
        string content,
        CancellationToken cancellationToken)
    {
        ZipArchiveEntry entry = archive.CreateEntry(name, CompressionLevel.Optimal);
        await using Stream stream = entry.Open();
        await using var writer = new StreamWriter(stream, new UTF8Encoding(false));
        await writer.WriteAsync(content.AsMemory(), cancellationToken);
    }

    private static async Task<string> ReadSanitizedLogTailAsync(
        string? logFilePath,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(logFilePath) || !File.Exists(logFilePath))
        {
            return "DeskBox log was not available when the package was created.";
        }

        await using var stream = new FileStream(
            logFilePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            81920,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        long start = Math.Max(0, stream.Length - MaximumLogTailBytes);
        stream.Position = start;
        byte[] buffer = new byte[checked((int)(stream.Length - start))];
        int totalRead = 0;
        while (totalRead < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(totalRead), cancellationToken);
            if (read == 0)
            {
                break;
            }

            totalRead += read;
        }

        string log = Encoding.UTF8.GetString(buffer, 0, totalRead);
        if (start > 0)
        {
            int firstLineBreak = log.IndexOf('\n');
            log = firstLineBreak >= 0 ? log[(firstLineBreak + 1)..] : string.Empty;
        }

        return SanitizeLog(log);
    }

    private static IEnumerable<string> GetAccountValues()
    {
        string[] candidates =
        [
            Environment.UserName,
            Environment.GetEnvironmentVariable("USERNAME") ?? string.Empty,
            Environment.GetEnvironmentVariable("USERDOMAIN") ?? string.Empty
        ];

        return candidates
            .Where(static value =>
                !string.IsNullOrWhiteSpace(value) &&
                (value.Length >= 3 || (value.Length >= 2 && !Ascii.IsValid(value))))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(value => value.Length);
    }

    private static string GetAvailableArchivePath(
        string destinationDirectory,
        DateTimeOffset generatedAtUtc)
    {
        string stem = FormattableString.Invariant($"DeskBox-Diagnostics-{generatedAtUtc.ToLocalTime():yyyyMMdd-HHmmss}");
        string path = Path.Combine(destinationDirectory, stem + ".zip");
        for (int suffix = 2; File.Exists(path) || File.Exists(path + ".tmp"); suffix++)
        {
            path = Path.Combine(destinationDirectory, $"{stem}-{suffix}.zip");
        }

        return path;
    }

    private static void TryDeleteTemporaryFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }
}
