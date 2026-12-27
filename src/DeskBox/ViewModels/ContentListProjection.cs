using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace DeskBox.ViewModels;

/// <summary>
/// Maintain row identity and keyboard/selection state for small edits. An unrelated
/// projection gets a single Reset; never run an IndexOf/Move loop over a large list.
/// The WinRT-facing object[] stays stable when only row properties changed.
/// </summary>
internal sealed class ContentListProjection<T> : ObservableCollection<T> where T : class
{
    // Project object rather than a generic VM across the WinRT boundary.
    // The adapter exists only for a realized widget. It keeps the native
    // ListView and its container pool alive on replacements and forwards
    // the same small edits as the typed sequence.
    private ContentListProjection<object>? _presentation;

    internal object Presentation
    {
        get
        {
            if (_presentation is null)
            {
                _presentation = new ContentListProjection<object>();
                _presentation.Apply((IReadOnlyList<object>)this);
            }
            return _presentation;
        }
    }

    internal bool Apply(IReadOnlyList<T> target, T? moved = null)
    {
        bool changed = ApplyCore(target, moved);
        if (changed && _presentation is not null)
            _presentation.ApplyCore(target, moved);
        return changed;
    }

    internal void RetryPresentation() => _presentation?.ApplyCore(this, null);

    private bool ApplyCore(IReadOnlyList<T> target, T? moved)
    {
        int common = Math.Min(Count, target.Count);
        int first = 0;
        while (first < common && ReferenceEquals(this[first], target[first])) first++;
        if (first == Count && first == target.Count) return false;

        int tail = 0;
        while (tail < common - first && ReferenceEquals(this[Count - 1 - tail], target[target.Count - 1 - tail])) tail++;
        int remove = Count - tail - first, add = target.Count - tail - first;
        if (remove == add && moved is not null && (ReferenceEquals(target[first], moved) || ReferenceEquals(this[first], moved)))
        {
            int last = first + add - 1;
            int from = ReferenceEquals(this[first], moved) ? first : last;
            int to = from == first ? last : first;
            bool same = ReferenceEquals(this[from], moved) && ReferenceEquals(target[to], moved);
            for (int i = first; same && i <= last; i++)
            {
                if (i != to) same = ReferenceEquals(this[i + (from < to ? 1 : -1)], target[i]);
            }
            if (same)
            {
                Move(from, to);
                return true;
            }
        }
        if (remove + add <= 12)
        {
            for (int i = 0; i < remove; i++) RemoveAt(first);
            for (int i = 0; i < add; i++) Insert(first + i, target[first + i]);
        }
        else
        {
            CheckReentrancy();
            Items.Clear();
            foreach (T row in target) Items.Add(row);
            OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
            OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
            OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
        }
        return true;
    }
}
