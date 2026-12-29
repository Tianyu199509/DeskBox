using System.Buffers;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using DeskBox.Models;

namespace DeskBox.Services;

// Disk-only projection. Keep IPC on the current model and omit the layout
// only after its independent file has committed successfully.
public sealed partial class SettingsService
{
    private static void WriteSettingsStrippingTopLevelKeys(
        IBufferWriter<byte> destination,
        AppSettings settings,
        JsonTypeInfo<AppSettings> typeInfo,
        IReadOnlySet<string>? keysToStrip, bool project, CommittedStorage? preserveStorage)
    {
        var rawBuffer = new ArrayBufferWriter<byte>(32 * 1024);
        using (var rawWriter = new Utf8JsonWriter(rawBuffer))
        {
            SerializeSettingsToWriter(rawWriter, settings, typeInfo);
            rawWriter.Flush();
        }

        var reader = new Utf8JsonReader(rawBuffer.WrittenSpan);
        using var writer = new Utf8JsonWriter(
            destination,
            new JsonWriterOptions { Indented = true });

        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
        {
            return;
        }

        writer.WriteStartObject();
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                continue;
            }

            string propertyName = reader.GetString()!;
            if (keysToStrip?.Contains(propertyName) == true)
            {
                if (reader.Read())
                {
                    reader.Skip();
                }

                continue;
            }

            // A failed layout commit still has to rescue the widget list.
            // Keep unconfirmed file destinations out of that rescue image.
            if (preserveStorage is { } committed && propertyName is "syncMappedWidgetShortcuts" or "customWidgetExportRootPath")
            {
                reader.Read();
                if (propertyName == "syncMappedWidgetShortcuts") writer.WriteBoolean(propertyName, committed.SyncShortcuts);
                else writer.WriteString(propertyName, committed.ExportRoot);
                continue;
            }
            if (project && propertyName == "schemaVersion")
            {
                reader.Read();
                writer.WriteNumber(propertyName, SettingsFileCompatibility.ReaderSchema);
                writer.WriteNumber(SettingsFileCompatibility.WriterKey, settings.SchemaVersion);
                continue;
            }
            if (project && propertyName == "desktopAutoOrganizationBaselineUtc" &&
                SettingsCompatibilityFields.LegacyBaseline(settings) is { } baseline)
            {
                reader.Read();
                writer.WriteString(propertyName, baseline);
                continue;
            }
            writer.WritePropertyName(propertyName);
            if (reader.Read())
            {
                CopyJsonTokenTree(ref reader, writer);
            }
        }

        writer.WriteEndObject();
        writer.Flush();
    }

    private static void CopyJsonTokenTree(ref Utf8JsonReader reader, Utf8JsonWriter writer)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.StartObject:
                writer.WriteStartObject();
                while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
                {
                    if (reader.TokenType != JsonTokenType.PropertyName)
                    {
                        continue;
                    }

                    if (reader.ValueIsEscaped)
                    {
                        writer.WritePropertyName(reader.GetString()!);
                    }
                    else
                    {
                        writer.WritePropertyName(reader.ValueSpan);
                    }

                    if (reader.Read())
                    {
                        CopyJsonTokenTree(ref reader, writer);
                    }
                }

                writer.WriteEndObject();
                break;

            case JsonTokenType.StartArray:
                writer.WriteStartArray();
                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                {
                    CopyJsonTokenTree(ref reader, writer);
                }

                writer.WriteEndArray();
                break;

            case JsonTokenType.String:
                if (reader.ValueIsEscaped)
                {
                    writer.WriteStringValue(reader.GetString());
                }
                else
                {
                    writer.WriteStringValue(reader.ValueSpan);
                }

                break;

            case JsonTokenType.Number:
                writer.WriteRawValue(reader.ValueSpan, skipInputValidation: true);
                break;

            case JsonTokenType.True:
                writer.WriteBooleanValue(true);
                break;

            case JsonTokenType.False:
                writer.WriteBooleanValue(false);
                break;

            case JsonTokenType.Null:
                writer.WriteNullValue();
                break;
        }
    }
}
