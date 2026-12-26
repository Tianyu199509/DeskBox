using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using DeskBox.Models;

namespace DeskBox.ViewModels;

/// <summary>
/// Publishes a complete directory or its visible prefix in one notification.
/// Refreshes and scroll growth continue to use incremental changes.
/// </summary>
internal sealed class FileItemCollection : ObservableCollection<WidgetItem>
{
    internal bool TryInitialize(IReadOnlyList<WidgetItem> snapshot)
    {
        if (Count != 0 || snapshot.Count < 32) return false;
        ReplaceDirectory(snapshot);
        return true;
    }

    internal void ReplaceDirectory(IReadOnlyList<WidgetItem> snapshot, int limit = int.MaxValue)
    {
        int count = Math.Min(snapshot.Count, limit);
        CheckReentrancy();
        Items.Clear();
        if (Items is List<WidgetItem> buffer) buffer.EnsureCapacity(count);
        for (int i = 0; i < count; ++i) Items.Add(snapshot[i]);
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}
