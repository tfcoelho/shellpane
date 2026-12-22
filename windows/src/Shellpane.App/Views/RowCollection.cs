using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace Shellpane.App.Views;

/// <summary>A pane's rows. A new listing goes in as one change, so a folder of thousands of files isn't added to the list one by one.</summary>
sealed class RowCollection<T> : ObservableCollection<T>
{
    public void ReplaceAll(IEnumerable<T> rows)
    {
        // Emptied first, so the list lets go of its old selection and current row before the new rows arrive.
        if (Count > 0) Clear();
        CheckReentrancy();
        foreach (var r in rows) Items.Add(r);
        if (Count == 0) return;
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}
