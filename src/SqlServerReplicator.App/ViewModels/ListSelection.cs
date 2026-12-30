using System.ComponentModel;

namespace SqlServerReplicator.App.ViewModels;

/// <summary>What stays selected when a page fills its list again.</summary>
internal static class ListSelection
{
    /// <summary>
    /// The row that was selected, if it's still there and the search doesn't hide it. A list that was empty until now
    /// starts with its first row. Otherwise nothing: the buttons next to the list act on the selected row, so another
    /// one must never take its place unasked.
    /// </summary>
    public static T? Restore<T>(ICollectionView view, bool wasEmpty, Func<T, bool> wasSelected)
        where T : class
    {
        var visible = view.OfType<T>().ToList();
        return visible.FirstOrDefault(wasSelected) ?? (wasEmpty ? visible.FirstOrDefault() : null);
    }
}
