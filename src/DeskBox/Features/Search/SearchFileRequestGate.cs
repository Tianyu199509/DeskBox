using DeskBox.Models;

namespace DeskBox.Features.Search;

/// <summary>Only the most recent user gesture may dispatch a delayed file command.</summary>
internal sealed class SearchFileRequestGate
{
    private int _generation;
    internal int Begin() => ++_generation;
    internal void Invalidate() => ++_generation;
    internal bool IsCurrent(int generation) => generation == _generation;

    internal bool Matches(int generation, SearchResultItem[] items, bool multi,
        SearchResultItem? selected, HashSet<SearchResultItem> selectedItems) =>
        IsCurrent(generation) && items.Length > 0 &&
        (multi ? selectedItems.SetEquals(items) :
            selectedItems.Count == 0 && ReferenceEquals(selected, items[0]));
}
