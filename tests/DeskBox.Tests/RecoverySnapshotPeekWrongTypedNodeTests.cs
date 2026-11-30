using System.IO.Compression;
using System.Text;
using DeskBox.Services;

namespace DeskBox.Tests;

/// <summary>
/// The wipe-recovery snapshot peek reads untrusted JSON out of zips in the
/// automatic-snapshot folders. A member that should be a string but holds another
/// JSON type (a numeric widget id, a numeric tombstone, a number where the manifest
/// kind belongs) must read as "absent": the old GetValue&lt;string&gt; read threw on
/// such nodes, the throw escaped the peek's catch list, and one malformed archive
/// abandoned the candidate scan for every older snapshot behind it.
/// </summary>
public sealed class RecoverySnapshotPeekWrongTypedNodeTests
{
    [Fact]
    public void Read_NumericManifestMembers_DoesNotThrowAndTreatsThemAsAbsent()
    {
        using ZipArchive archive = CreateArchive(
            manifest: "{\"kind\": 1, \"createdAtUtc\": \"2026-01-02T03:04:05Z\", \"appVersion\": 2, \"schemaVersion\": 1}",
            settings: "{\"schemaVersion\": 21, \"hasResolvedInitialFileWidgetSetup\": true, " +
                      "\"widgets\": [{\"id\": 1}, {\"id\": \"w2\"}], \"deletedWidgetIds\": [3, \"w2\"]}",
            layout: null);

        RecoverySnapshotPeek peek = RecoverySnapshotPeekReader.Read(archive);

        Assert.False(peek.ManifestReadable);
        Assert.True(peek.HasSettings);
        // A numeric id cannot be matched against the tombstone list, so it counts live;
        // the string id "w2" is tombstoned and does not.
        Assert.Equal(1, peek.LiveWidgetCount);
        Assert.Equal(
            RecoverySnapshotCandidateVerdict.RejectUnreadable,
            RecoverySnapshotCandidatePolicy.Evaluate(peek));
    }

    [Fact]
    public void Read_NumericWidgetIdUnderValidManifest_SkipsOnlyThatWidget()
    {
        using ZipArchive archive = CreateArchive(
            manifest: "{\"kind\": \"full\", \"createdAtUtc\": \"2026-01-02T03:04:05Z\", \"appVersion\": \"1.6.0\", \"schemaVersion\": 2}",
            settings: "{\"schemaVersion\": 21, \"hasResolvedInitialFileWidgetSetup\": true}",
            layout: "{\"layout\": {\"widgets\": [{\"id\": \"w1\"}, {\"id\": 7}, {\"id\": \"w3\"}], " +
                    "\"deletedWidgetIds\": [null, 4, \"w3\"]}}");

        RecoverySnapshotPeek peek = RecoverySnapshotPeekReader.Read(archive);

        Assert.True(peek.ManifestReadable);
        Assert.Equal(2, peek.LiveWidgetCount);
        Assert.Equal(RecoverySnapshotCandidateVerdict.Valid, RecoverySnapshotCandidatePolicy.Evaluate(peek));
    }

    [Fact]
    public void Read_ScalarEntryInsideWidgetArray_DoesNotThrow()
    {
        // The JsonObject indexer throws on a non-object node; a scalar or nested
        // array inside the widget list must not take the whole scan down with it.
        using ZipArchive archive = CreateArchive(
            manifest: "{\"kind\": \"full\", \"createdAtUtc\": \"2026-01-02T03:04:05Z\", \"appVersion\": \"1.6.0\", \"schemaVersion\": 2}",
            settings: "{\"schemaVersion\": 21, \"hasResolvedInitialFileWidgetSetup\": true}",
            layout: "{\"layout\": {\"widgets\": [\"w1\", 5, [], {\"id\": \"w2\"}], " +
                    "\"deletedWidgetIds\": [\"w2\"]}}");

        RecoverySnapshotPeek peek = RecoverySnapshotPeekReader.Read(archive);

        Assert.Equal(3, peek.LiveWidgetCount);
        Assert.Equal(RecoverySnapshotCandidateVerdict.Valid, RecoverySnapshotCandidatePolicy.Evaluate(peek));
    }

    private static ZipArchive CreateArchive(string manifest, string settings, string? layout)
    {
        byte[] bytes;
        using (var buffer = new MemoryStream())
        {
            using (var writer = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
            {
                void Put(string name, string json)
                {
                    using Stream entry = writer.CreateEntry(name).Open();
                    byte[] payload = Encoding.UTF8.GetBytes(json);
                    entry.Write(payload, 0, payload.Length);
                }

                Put("manifest.json", manifest);
                Put("data/settings.json", settings);
                if (layout is not null)
                {
                    Put("data/widget-layout.json", layout);
                }
            }

            bytes = buffer.ToArray();
        }

        return new ZipArchive(new MemoryStream(bytes, writable: false), ZipArchiveMode.Read);
    }
}
