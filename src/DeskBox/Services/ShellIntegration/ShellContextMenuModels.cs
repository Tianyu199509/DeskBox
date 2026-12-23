using System.Text.Json.Serialization;

namespace DeskBox.Services.ShellIntegration;

public sealed record ShellMenuWidgetEntry(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string Name);

public sealed record ShellMenuStrings(
    [property: JsonPropertyName("rootSendToDeskBox")] string RootSendToDeskBox,
    [property: JsonPropertyName("rootBackground")] string RootBackground,
    [property: JsonPropertyName("moreWidgets")] string MoreWidgets,
    [property: JsonPropertyName("createWidgetAndImport")] string CreateWidgetAndImport,
    [property: JsonPropertyName("mapFolderAsWidget")] string MapFolderAsWidget,
    [property: JsonPropertyName("organizeDesktopNow")] string OrganizeDesktopNow,
    [property: JsonPropertyName("createManagedWidget")] string CreateManagedWidget,
    [property: JsonPropertyName("toggleAllWidgets")] string ToggleAllWidgets,
    [property: JsonPropertyName("mapCurrentFolderAsWidget")] string MapCurrentFolderAsWidget,
    [property: JsonPropertyName("openSettings")] string OpenSettings);

public sealed record ShellMenuStateDocument(
    [property: JsonPropertyName("schemaVersion")] int SchemaVersion,
    [property: JsonPropertyName("channel")] string Channel,
    [property: JsonPropertyName("enabled")] bool Enabled,
    [property: JsonPropertyName("instanceScope")] string InstanceScope,
    [property: JsonPropertyName("pipeName")] string PipeName,
    [property: JsonPropertyName("activationEventName")] string ActivationEventName,
    [property: JsonPropertyName("pendingImportsDir")] string PendingImportsDir,
    [property: JsonPropertyName("exePath")] string? ExePath,
    [property: JsonPropertyName("mruWidgetId")] string? MruWidgetId,
    [property: JsonPropertyName("widgets")] ShellMenuWidgetEntry[] Widgets,
    [property: JsonPropertyName("strings")] ShellMenuStrings Strings,
    [property: JsonPropertyName("suppressFileOperations")] bool SuppressFileOperations = false,
    [property: JsonPropertyName("hiddenDisplayWidgets"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? HiddenDisplayWidgets = null);

public sealed record ShellContextMenuCommandEnvelope(
    [property: JsonPropertyName("schemaVersion")] int SchemaVersion,
    [property: JsonPropertyName("action")] string Action,
    [property: JsonPropertyName("targetWidgetId")] string? TargetWidgetId,
    [property: JsonPropertyName("paths")] string[]? Paths)
{
    [JsonPropertyName("requestId")]
    public Guid? RequestId { get; init; }
}
