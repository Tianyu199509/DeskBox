using System.Text;
using DeskBox.Models;
using DeskBox.Services;

namespace DeskBox.Tests;

/// <summary>
/// Regression coverage for <see cref="CustomWidgetStudioSessionStore.DiscardWidgetDraft"/>:
/// the orphan sweep must never run with an empty keep-set when the committed chat file
/// still has content, because that deletes every attachment the committed chat points at.
/// </summary>
public sealed class StudioDraftDiscardAttachmentSafetyTests
{
    private const string WidgetId = "widget-discard-safety";

    private static StudioChatMessage CommittedUserMessage(params string[] fileNames) => new()
    {
        Id = "msg-u1",
        Role = "user",
        Kind = "prompt",
        Text = "make it look like this",
        ReferenceImages = fileNames
            .Select(name => new StudioReferenceImageAttachment(
                Id: Path.GetFileNameWithoutExtension(name),
                FileName: name,
                MimeType: "image/png",
                Width: 8,
                Height: 8,
                ByteLength: 16))
            .ToList()
    };

    private static void WriteAttachment(string attachmentsDir, string fileName)
    {
        Directory.CreateDirectory(attachmentsDir);
        File.WriteAllBytes(Path.Combine(attachmentsDir, fileName), [0x89, 0x50, 0x4E, 0x47, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12]);
    }

    [Fact]
    public void DiscardWidgetDraft_WithReadableCommittedChat_DeletesOnlyOrphanAttachments()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"deskbox-discard-ok-{Guid.NewGuid():N}");
        try
        {
            var store = new CustomWidgetStudioSessionStore(tempRoot);
            store.SaveCommittedWidgetSession(WidgetId, null, [], [CommittedUserMessage("ref-keep.png")]);
            string attachmentsDir = store.GetWidgetAttachmentsDirectory(WidgetId);
            WriteAttachment(attachmentsDir, "ref-keep.png");
            WriteAttachment(attachmentsDir, "ref-orphan.png");
            store.SaveWidgetDraft(WidgetId, new StudioDraftSnapshot { StartDraftIdea = "draft" });
            string widgetDir = store.GetWidgetDirectory(WidgetId);

            store.DiscardWidgetDraft(WidgetId);

            Assert.False(File.Exists(Path.Combine(widgetDir, CustomWidgetStudioSessionStore.DraftFileName)));
            Assert.True(File.Exists(Path.Combine(attachmentsDir, "ref-keep.png")));
            Assert.False(File.Exists(Path.Combine(attachmentsDir, "ref-orphan.png")));
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public void DiscardWidgetDraft_WhenCommittedChatIsCorrupt_KeepsAttachments()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"deskbox-discard-corrupt-{Guid.NewGuid():N}");
        try
        {
            var store = new CustomWidgetStudioSessionStore(tempRoot);
            string widgetDir = store.GetWidgetDirectory(WidgetId);
            string attachmentsDir = store.GetWidgetAttachmentsDirectory(WidgetId);

            // A truncated chat file: it still references ref-keep.png, but parses to zero messages.
            Directory.CreateDirectory(widgetDir);
            File.WriteAllText(
                Path.Combine(widgetDir, CustomWidgetStudioSessionStore.ChatFileName),
                "{\"schemaVersion\":1,\"messages\":[ {\"id\":\"msg-u1\",\"role\":\"user\",\"text\":\"hi\"," +
                "\"referenceImages\":[ {\"fileName\":\"ref-keep.png\"} ]",
                Encoding.UTF8);
            WriteAttachment(attachmentsDir, "ref-keep.png");
            WriteAttachment(attachmentsDir, "ref-draft-only.png");
            store.SaveWidgetDraft(WidgetId, new StudioDraftSnapshot { StartDraftIdea = "draft" });

            store.DiscardWidgetDraft(WidgetId);

            Assert.False(File.Exists(Path.Combine(widgetDir, CustomWidgetStudioSessionStore.DraftFileName)));
            Assert.True(File.Exists(Path.Combine(attachmentsDir, "ref-keep.png")));
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public void DiscardWidgetDraft_WhenCommittedChatIsLocked_KeepsAttachments()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"deskbox-discard-locked-{Guid.NewGuid():N}");
        try
        {
            var store = new CustomWidgetStudioSessionStore(tempRoot);
            store.SaveCommittedWidgetSession(WidgetId, null, [], [CommittedUserMessage("ref-keep.png")]);
            string widgetDir = store.GetWidgetDirectory(WidgetId);
            string attachmentsDir = store.GetWidgetAttachmentsDirectory(WidgetId);
            WriteAttachment(attachmentsDir, "ref-keep.png");
            store.SaveWidgetDraft(WidgetId, new StudioDraftSnapshot { StartDraftIdea = "draft" });

            // Another process holding the chat file: reading it fails instead of yielding
            // "no committed messages".
            using (File.Open(
                Path.Combine(widgetDir, CustomWidgetStudioSessionStore.ChatFileName),
                FileMode.Open,
                FileAccess.ReadWrite,
                FileShare.None))
            {
                store.DiscardWidgetDraft(WidgetId);
            }

            Assert.False(File.Exists(Path.Combine(widgetDir, CustomWidgetStudioSessionStore.DraftFileName)));
            Assert.True(File.Exists(Path.Combine(attachmentsDir, "ref-keep.png")));
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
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
