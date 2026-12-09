using DeskBox.Services;

namespace DeskBox.Tests;

/// <summary>
/// Regression coverage for the Studio AI diagnostic archive write path
/// (<see cref="CustomWidgetDiagnosticArchive.Record"/>): a broken archive file must not
/// silence every later record, and a merely locked archive must not be clobbered.
/// </summary>
public sealed class StudioDiagnosticArchiveResilienceTests
{
    private static StudioDiagnosticArchiveEntry CreateEntry(string entryId) => new(
        EntryId: entryId,
        CreatedAtUtc: "2026-11-30T00:00:00.0000000+00:00",
        EventKind: "studio-edit",
        WidgetId: "widget-a",
        ManifestId: "widget.a",
        ProviderId: "provider-a",
        Model: "model-a",
        ThinkingMode: "Auto",
        Success: true,
        WasAutoRepaired: false,
        LlmCalls: 1,
        ToolRounds: 0,
        RepairRounds: 0,
        ElapsedMs: 12,
        UserPrompt: "make it blue",
        SummaryOrError: "ok",
        Diagnostics: ["ERR x /path: message"],
        ManifestJson: "{}",
        LogicJs: null);

    [Fact]
    public void Record_WhenArchiveFileIsTruncatedJson_RebuildsArchiveAndKeepsRecording()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"deskbox-archive-corrupt-{Guid.NewGuid():N}");
        try
        {
            var archive = new CustomWidgetDiagnosticArchive(tempDir);
            string archivePath = archive.ArchiveFilePath;
            Assert.False(File.Exists(archivePath));

            // Simulates a half-written archive (power loss before flush, sync tool, manual edit).
            File.WriteAllText(archivePath, "{\"entries\": [ {\"entryId\": \"broken\"");

            archive.Record(CreateEntry("after-corrupt-1"));
            IReadOnlyList<StudioDiagnosticArchiveEntry> first = archive.ReadRecent();
            Assert.Single(first);
            Assert.Equal("after-corrupt-1", first[0].EntryId);

            // The second write must land too: the archive is healthy again.
            archive.Record(CreateEntry("after-corrupt-2"));
            IReadOnlyList<StudioDiagnosticArchiveEntry> second = archive.ReadRecent();
            Assert.Equal(2, second.Count);
            Assert.Equal("after-corrupt-2", second[0].EntryId);
            Assert.Equal("after-corrupt-1", second[1].EntryId);
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    [Fact]
    public void Record_WhenArchiveFileIsLockedByAnotherProcess_KeepsExistingEntries()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"deskbox-archive-locked-{Guid.NewGuid():N}");
        try
        {
            var archive = new CustomWidgetDiagnosticArchive(tempDir);
            string archivePath = archive.ArchiveFilePath;
            archive.Record(CreateEntry("healthy-1"));
            string healthyContent = File.ReadAllText(archivePath);
            Assert.Contains("healthy-1", healthyContent, StringComparison.Ordinal);

            // An IO failure (not corruption) must not be mistaken for an empty archive:
            // overwriting here would trade up to nine good entries for one new one.
            using (File.Open(archivePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                archive.Record(CreateEntry("while-locked"));
            }

            Assert.Equal(healthyContent, File.ReadAllText(archivePath));
            IReadOnlyList<StudioDiagnosticArchiveEntry> recent = archive.ReadRecent();
            Assert.Single(recent);
            Assert.Equal("healthy-1", recent[0].EntryId);
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    [Fact]
    public void Record_WhenArchiveFileIsEmpty_KeepsRecording()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"deskbox-archive-empty-{Guid.NewGuid():N}");
        try
        {
            var archive = new CustomWidgetDiagnosticArchive(tempDir);
            File.WriteAllText(archive.ArchiveFilePath, string.Empty);

            archive.Record(CreateEntry("after-empty"));

            IReadOnlyList<StudioDiagnosticArchiveEntry> recent = archive.ReadRecent();
            Assert.Single(recent);
            Assert.Equal("after-empty", recent[0].EntryId);
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    private static void TryDeleteDirectory(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        catch
        {
            // A leftover temp directory must not fail the test.
        }
    }
}
