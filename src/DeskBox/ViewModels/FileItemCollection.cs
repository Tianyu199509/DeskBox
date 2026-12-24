using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using DeskBox.Models;

namespace DeskBox.ViewModels;

/// <summary>
/// Only for the unbound file source. Initial load and committed directory
/// switches can publish a snapshot. The XAML render window stays incremental.
/// </summary>
internal sealed class FileItemCollection : ObservableCollection<WidgetItem>
{
    internal bool TryInitialize(IReadOnlyList<WidgetItem> snapshot)
    {
        if (Count != 0 || snapshot.Count < 32) return false;
        ReplaceDirectory(snapshot);
        return true;
    }

    internal void ReplaceDirectory(IReadOnlyList<WidgetItem> snapshot)
    {
        CheckReentrancy();
        Items.Clear();
        if (Items is List<WidgetItem> buffer) buffer.EnsureCapacity(snapshot.Count);
        for (int i = 0; i < snapshot.Count; ++i) Items.Add(snapshot[i]);
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}
