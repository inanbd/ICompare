using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace ICompare.App.ViewModels;

/// <summary>A list that can be exchanged at once. What stays the same keeps its selection and its place on the screen.</summary>
public sealed class ObservableList<T> : ObservableCollection<T>
{
    /// <summary>With more changes than this, it is faster to build the list again.</summary>
    private const int MaxSteps = 100;

    public void Update(IReadOnlyList<T> items)
    {
        // Opening a folder adds rows in one place, and closing it removes them.
        int start = 0, end = 0;
        while (start < Count && start < items.Count && Equals(this[start], items[start])) start++;
        while (end < Count - start && end < items.Count - start && Equals(this[Count - 1 - end], items[items.Count - 1 - end])) end++;
        int removed = Count - start - end, added = items.Count - start - end;
        if (removed + added <= MaxSteps)
        {
            for (int i = 0; i < removed; i++) RemoveAt(start);
            for (int i = 0; i < added; i++) Insert(start + i, items[start + i]);
            return;
        }

        Items.Clear();
        foreach (var item in items) Items.Add(item);
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}
