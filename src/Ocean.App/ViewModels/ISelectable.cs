namespace Ocean.App.ViewModels;

/// <summary>
/// An entry of a multi-select list (videos, files, folders). Its <see cref="IsSelected"/> mirrors the list's own
/// selection (see <c>Controls.ListSelection</c>) and is read by the view model (counts, "Download n selected") and
/// by the item templates (the selected look); nothing else sets it, except to clear an entry the list no longer shows.
/// </summary>
public interface ISelectable
{
    bool IsSelected { get; set; }
}
