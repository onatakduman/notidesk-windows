using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace NtfyDesktop.Services;

/// <summary>
/// An <see cref="ObservableCollection{T}"/> that can change many items with a single
/// notification. Clearing a topic used to raise one change per message, and each one
/// rebuilt the whole feed.
/// </summary>
public sealed partial class BulkObservableCollection<T> : ObservableCollection<T>
{
    /// <summary>Removes every item matching <paramref name="match"/>; returns the removed items.</summary>
    public List<T> RemoveWhere(Predicate<T> match)
    {
        var removed = new List<T>();
        var kept = new List<T>(Items.Count);
        foreach (var item in Items)
        {
            (match(item) ? removed : kept).Add(item);
        }
        if (removed.Count > 0)
        {
            ReplaceAll(kept);
        }
        return removed;
    }

    /// <summary>Replaces the contents, raising one Reset.</summary>
    public void ReplaceAll(IEnumerable<T> items)
    {
        CheckReentrancy();
        var list = new List<T>(items); // may be a query over this collection
        Items.Clear();
        foreach (var item in list)
        {
            Items.Add(item);
        }
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}
