using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace PS2DFB.UI.ViewModels;

/// <summary>
/// ObservableCollection that can be repopulated in a single batch, raising one
/// Reset notification instead of one-per-item. A grouped ListView otherwise
/// re-groups on every insert, which blocks the UI thread — and freezes the
/// loading spinner — while a large directory is filled in.
/// </summary>
public class RangeObservableCollection<T> : ObservableCollection<T>
{
    /// <summary>Clears the collection and adds <paramref name="items"/> in one shot.</summary>
    public void ReplaceAll(IEnumerable<T> items)
    {
        Items.Clear();
        foreach (var i in items) Items.Add(i);

        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}
