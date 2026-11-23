using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace JsonInsight.ViewModels;

/// <summary>
/// An <see cref="ObservableCollection{T}"/> that can replace its whole content with one notification.
///
/// <para>
/// <c>Clear</c> followed by one <c>Add</c> per item raises one <c>CollectionChanged</c> per item, and
/// each of those is a full re-render in the Blazor window (WPF absorbs them more cheaply, but still
/// pays for each). <see cref="ReplaceAll"/> raises a single <see cref="NotifyCollectionChangedAction.Reset"/>,
/// which both front ends already handle as "read it again".
/// </para>
/// </summary>
public sealed class BulkObservableCollection<T> : ObservableCollection<T>
{
    public void ReplaceAll(IEnumerable<T> items)
    {
        CheckReentrancy();

        Items.Clear();
        foreach (var item in items)
        {
            Items.Add(item);
        }

        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}
