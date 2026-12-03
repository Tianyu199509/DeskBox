using System.Text.Json.Serialization;

namespace DeskBox.Services.ShellIntegration;

[JsonSourceGenerationOptions(
    WriteIndented = false,
    DefaultIgnoreCondition = JsonIgnoreCondition.Never)]
[JsonSerializable(typeof(ShellMenuStateDocument))]
[JsonSerializable(typeof(ShellContextMenuCommandEnvelope))]
internal sealed partial class ShellContextMenuJsonContext : JsonSerializerContext
{
}
