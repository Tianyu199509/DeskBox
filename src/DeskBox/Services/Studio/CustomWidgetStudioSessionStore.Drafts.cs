using DeskBox.Platform;

namespace DeskBox.Services;

public sealed partial class CustomWidgetStudioSessionStore
{
    private const int LargeDraftChars = 64 * 1024;
    private readonly object _draftGate = new();
    private string? _basePath;
    private string? _baseId;
    private long _baseWriteTime;
    private WeakReference<StudioPersistedRevision>[] _baseRevisions = [];

    private static string MetadataPath(string dir) => Path.Combine(dir, HistoryDirectory, "draft-meta.json");

    private void SaveDraft(string dir, StudioDraftSnapshot draft)
    {
        lock (_draftGate)
        {
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, DraftFileName);
            if (CanReuseBase(path, draft.Revisions))
            {
                string metadata = MetadataPath(dir);
                Directory.CreateDirectory(Path.GetDirectoryName(metadata)!);
                CustomWidgetStorageFileOps.ReplaceTextFileAtomically(metadata,
                    SerializeDraftJson(draft with { Revisions = [], BaseSnapshotId = _baseId }));
                return;
            }

            string id = Guid.NewGuid().ToString("N");
            string json = SerializeDraftJson(draft with { BaseSnapshotId = id });
            CustomWidgetStorageFileOps.ReplaceTextFileAtomically(path, json);
            // An old overlay cannot apply to the new base, even if a process exits here.
            _basePath = json.Length >= LargeDraftChars ? path : null;
            _baseId = id;
            _baseWriteTime = File.GetLastWriteTimeUtc(path).Ticks;
            _baseRevisions = _basePath is null ? [] :
                draft.Revisions.Select(r => new WeakReference<StudioPersistedRevision>(r)).ToArray();
        }
    }

    private bool CanReuseBase(string path, IReadOnlyList<StudioPersistedRevision> revisions)
    {
        if (path != _basePath || revisions.Count != _baseRevisions.Length ||
            File.GetLastWriteTimeUtc(path).Ticks != _baseWriteTime) return false;
        for (int i = 0; i < revisions.Count; i++)
            if (!_baseRevisions[i].TryGetTarget(out var previous) || !ReferenceEquals(previous, revisions[i]))
                return false;
        return true;
    }

    private StudioDraftSnapshot? LoadDraft(string dir, string attachments)
    {
        lock (_draftGate)
        {
            string path = Path.Combine(dir, DraftFileName);
            if (!File.Exists(path)) return null;
            var baseline = ParseDraftJson(SafeReadAllText(path), attachments);
            string metadata = MetadataPath(dir);
            if (baseline?.BaseSnapshotId is null || !File.Exists(metadata)) return baseline;
            return ParseDraft(SafeReadAllText(metadata), attachments, baseline) ?? baseline;
        }
    }
}
