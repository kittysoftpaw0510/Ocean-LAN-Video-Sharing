using System.Collections.Specialized;
using System.Windows.Controls;
using Ocean.App.ViewModels;

namespace Ocean.App.Controls;

/// <summary>
/// Keeps the entries' <see cref="ISelectable.IsSelected"/> in step with a multi-select ListBox, one way: the list
/// decides, the entries follow.
/// <para>
/// A two-way IsSelected binding on the containers can't be used with a virtualizing panel. Only the visible entries
/// have containers, so the list could not clear the flag of a selected entry that was scrolled away (or hidden by
/// another folder, a sort or a filter) when something else was clicked. When that entry came back, its new
/// container read the stale flag and selected it again, next to the one just clicked: items selected "by themselves".
/// </para>
/// </summary>
internal static class ListSelection
{
    /// <summary>Follows <paramref name="list"/>'s selection; <paramref name="changed"/> runs after the entries are updated.</summary>
    public static void Attach(ListBox list, Action changed)
    {
        list.SelectionChanged += (_, e) =>
        {
            if (!ReferenceEquals(e.OriginalSource, list)) return; // a selector inside an item template
            foreach (var o in e.RemovedItems) if (o is ISelectable s) s.IsSelected = false;
            foreach (var o in e.AddedItems) if (o is ISelectable s) s.IsSelected = true;
            changed();
        };
        // New entries (another folder, a sort, a filter, a refresh) and a view built again for the same view model:
        // whatever the list doesn't hold selected is not selected.
        ((INotifyCollectionChanged)list.Items).CollectionChanged += (_, _) => Resync(list, changed);
        list.Loaded += (_, _) => Resync(list, changed);
    }

    private static void Resync(ListBox list, Action changed)
    {
        var selected = new HashSet<object>(list.SelectedItems.Cast<object>(), ReferenceEqualityComparer.Instance);
        foreach (var o in list.Items)
            if (o is ISelectable s && s.IsSelected != selected.Contains(o)) s.IsSelected = !s.IsSelected;
        changed();
    }
}
