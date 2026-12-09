using System.Collections.ObjectModel;

namespace Doorman.App.ViewModels;

/// <summary>
/// Brings an ObservableCollection in line with a fresh snapshot without replacing items that are still present,
/// so cards keep their state (and their controls keep focus) across refreshes.
/// </summary>
internal static class CollectionSync
{
    public static void Sync<TSource, TItem>(
        ObservableCollection<TItem> target,
        IEnumerable<TSource> source,
        Func<TSource, Guid> key,
        Func<TItem, Guid> itemKey,
        Func<TSource, TItem> create,
        Action<TItem, TSource> update)
    {
        var existing = target.ToDictionary(itemKey);
        var next = new List<TItem>();
        foreach (var value in source)
        {
            if (existing.TryGetValue(key(value), out var item))
            {
                update(item, value);
                next.Add(item);
            }
            else
            {
                next.Add(create(value));
            }
        }

        if (next.SequenceEqual(target))
        {
            return;
        }

        target.Clear();
        foreach (var item in next)
        {
            target.Add(item);
        }
    }
}
