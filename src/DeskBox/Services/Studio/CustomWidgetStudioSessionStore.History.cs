using DeskBox.Platform;
using DeskBox.Models;

namespace DeskBox.Services;

public sealed partial class CustomWidgetStudioSessionStore
{
    internal const string HistoryDirectory = "studio-history";
    internal const int HistoryPageSize = 8;

    private string SessionDirectory(string? widgetId) =>
        string.IsNullOrWhiteSpace(widgetId) ? GetCreateDraftDirectory() : GetWidgetDirectory(widgetId);

    internal string ArchiveChatPage(string? widgetId, IReadOnlyList<StudioChatMessage> messages)
    {
        string pending = Path.Combine(SessionDirectory(widgetId), HistoryDirectory, "draft");
        Directory.CreateDirectory(pending);
        string id = Guid.NewGuid().ToString("N");
        var page = messages.Select(m => m with
        {
            ThinkingText = null, ExecutionSteps = [], ActionChips = []
        }).ToArray();
        CustomWidgetStorageFileOps.ReplaceTextFileAtomically(Path.Combine(pending, id + ".json"), SerializeChatMessagesJson(page));
        return id;
    }

    internal IReadOnlyList<StudioChatMessage> ReadHistoryPage(string? widgetId, string? pageId)
    {
        if (!Guid.TryParseExact(pageId, "N", out Guid parsed)) return [];
        string root = Path.Combine(SessionDirectory(widgetId), HistoryDirectory);
        string file = parsed.ToString("N") + ".json";
        string pending = Path.Combine(root, "draft", file);
        string path = File.Exists(pending) ? pending : Path.Combine(root, file);
        return File.Exists(path) ? ParseChatMessagesJson(SafeReadAllText(path),
            Path.Combine(SessionDirectory(widgetId), StudioReferenceImageAttachment.SubdirectoryName)) : [];
    }

    private static void PromoteHistoryPages(string sourceSession, string destinationSession)
    {
        string pending = Path.Combine(sourceSession, HistoryDirectory, "draft");
        if (!Directory.Exists(pending)) return;
        string destination = Path.Combine(destinationSession, HistoryDirectory);
        Directory.CreateDirectory(destination);
        foreach (string path in Directory.EnumerateFiles(pending, "*.json"))
        {
            string target = Path.Combine(destination, Path.GetFileName(path));
            if (File.Exists(target)) continue;
            string page = File.ReadAllText(path);
            if (sourceSession != destinationSession)
            {
                string sourceImages = Path.Combine(sourceSession, StudioReferenceImageAttachment.SubdirectoryName);
                string targetImages = Path.Combine(destinationSession, StudioReferenceImageAttachment.SubdirectoryName);
                foreach (var message in ParseChatMessagesJson(page, sourceImages))
                    StudioImageAttachmentProcessor.MigrateStagingAttachments(sourceImages, targetImages, message.ReferenceImages);
            }
            CustomWidgetStorageFileOps.ReplaceTextFileAtomically(target, page);
        }
    }

    private static void DeleteHistoryDirectory(string dir)
    {
        if (Directory.Exists(dir)) CustomWidgetStorageFileOps.DeleteDirectoryRecursive(dir);
    }
}
