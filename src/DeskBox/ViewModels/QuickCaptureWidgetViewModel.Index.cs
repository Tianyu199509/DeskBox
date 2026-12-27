using DeskBox.Models;

namespace DeskBox.ViewModels;

public sealed partial class QuickCaptureWidgetViewModel
{
    private NoteIndex? _noteIndex;

    // A view/search/restore may repeatedly project the same read-only snapshot.
    // Keep only references to its rows, and never retain a previous revision.
    private sealed class NoteIndex
    {
        public List<QuickCaptureItem> Records { get; } = [];
        public List<QuickCaptureItem> Pinned { get; } = [];
        public List<QuickCaptureItem> Archived { get; } = [];
        public Dictionary<string,int> RecordTags { get; } = new(StringComparer.CurrentCultureIgnoreCase);
        public Dictionary<string,int> PinTags { get; } = new(StringComparer.CurrentCultureIgnoreCase);
        public Dictionary<string,int> ArchiveTags { get; } = new(StringComparer.CurrentCultureIgnoreCase);
        private readonly Dictionary<Dictionary<string,int>,string[]> _tagLists = [];

        public IReadOnlyList<string> TagsFor(Dictionary<string,int> counts)
        {
            if (_tagLists.TryGetValue(counts,out var list)) return list;
            var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string tag in counts.Keys)
            {
                keys.Add(tag);
                for (int slash = tag.IndexOf('/'); slash > 0; slash = tag.IndexOf('/',slash+1))
                    keys.Add(tag[..slash]);
            }
            return _tagLists[counts] = keys.Order(StringComparer.CurrentCultureIgnoreCase).ToArray();
        }

        public static NoteIndex Build(QuickCaptureStoreData data)
        {
            var view = new NoteIndex();
            foreach (var item in data.Items)
            {
                if (item.IsDeleted) continue;
                bool archived = item.ArchivedAt.HasValue;
                (archived ? view.Archived : view.Records).Add(item);
                bool pin = !archived && item.IsPinned;
                if (pin) view.Pinned.Add(item);
                var counts = archived ? view.ArchiveTags : view.RecordTags;
                foreach (string tag in item.Tags ?? [])
                {
                    if (string.IsNullOrWhiteSpace(tag)) continue;
                    counts[tag] = counts.GetValueOrDefault(tag) + 1;
                    if (pin) view.PinTags[tag] = view.PinTags.GetValueOrDefault(tag) + 1;
                }
            }
            static int Order(QuickCaptureItem a, QuickCaptureItem b) =>
                a.SortOrder != b.SortOrder ? a.SortOrder.CompareTo(b.SortOrder) : b.UpdatedAt.CompareTo(a.UpdatedAt);
            view.Records.Sort(Order);
            view.Pinned.Sort(static (a,b) =>
            {
                int left = a.PinnedSortOrder < 0 ? int.MaxValue : a.PinnedSortOrder;
                int right = b.PinnedSortOrder < 0 ? int.MaxValue : b.PinnedSortOrder;
                return left == right ? Order(a,b) : left.CompareTo(right);
            });
            view.Archived.Sort(static (a,b) => a.ArchivedAt != b.ArchivedAt
                ? Nullable.Compare(b.ArchivedAt, a.ArchivedAt) : a.SortOrder.CompareTo(b.SortOrder));
            return view;
        }
    }
}
