using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace SpaceGuard.UI.Helpers;

/// <summary>
/// <see cref="ObservableCollection{T}"/> that supports replacing all items with a single
/// <see cref="NotifyCollectionChangedAction.Reset"/> notification instead of per-item Add/Clear events.
/// </summary>
public class RangeObservableCollection<T> : ObservableCollection<T>
{
    public RangeObservableCollection()
    {
    }

    public RangeObservableCollection(IEnumerable<T> collection) : base(collection)
    {
    }

    public void ReplaceAll(IEnumerable<T> items)
    {
        ArgumentNullException.ThrowIfNull(items);

        CheckReentrancy();

        Items.Clear();
        if (items is ICollection<T> collection)
        {
            foreach (T item in collection)
            {
                Items.Add(item);
            }
        }
        else
        {
            foreach (T item in items)
            {
                Items.Add(item);
            }
        }

        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}
