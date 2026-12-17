using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Ocean.App.ViewModels;

namespace Ocean.App.Views;

/// <summary>Library › Messages (see <see cref="ViewModels.ChatViewModel"/>).</summary>
public partial class ChatView : UserControl
{
    /// <summary>When New's list last closed: the click on New that closed it doesn't open it again.</summary>
    private DateTime _newClosed;

    public ChatView() => InitializeComponent();

    private ChatViewModel? Chat => DataContext as ChatViewModel;

    /// <summary>New: a list to find whom to write to, by typing; it opens under the button, its right edge on the button's.</summary>
    private void New_Click(object sender, RoutedEventArgs e)
    {
        if (DateTime.UtcNow - _newClosed < TimeSpan.FromMilliseconds(250)) return;
        NewPopup.HorizontalOffset = NewButton.ActualWidth - 290;
        NewSearch.Text = "";
        Filter();
        NewPopup.IsOpen = true;
    }

    private void NewPopup_Opened(object? sender, EventArgs e) =>
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () => { NewSearch.Focus(); Keyboard.Focus(NewSearch); });

    private void NewPopup_Closed(object? sender, EventArgs e) => _newClosed = DateTime.UtcNow;

    private void NewSearch_TextChanged(object sender, TextChangedEventArgs e) => Filter();

    /// <summary>
    /// Everyone on the network whose name, user or PC has what was typed (each word, in any order), online first,
    /// then by name. The first one is chosen, so Enter writes to it.
    /// </summary>
    private void Filter()
    {
        if (Chat is not { } chat) return;
        var words = NewSearch.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var found = chat.Peers
            .Where(p => words.All(w => p.Label.Contains(w, StringComparison.CurrentCultureIgnoreCase)
                                    || p.Name.Contains(w, StringComparison.CurrentCultureIgnoreCase)
                                    || p.Host.Contains(w, StringComparison.CurrentCultureIgnoreCase)))
            .OrderByDescending(p => p.Online).ThenBy(p => p.Label, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        NewList.ItemsSource = found;
        NewList.SelectedIndex = found.Count > 0 ? 0 : -1;
        if (found.Count > 0) NewList.ScrollIntoView(found[0]);
        NewList.Visibility = found.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        NewNone.Visibility = found.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
        NewNone.Text = chat.Peers.Count == 0 ? "Nobody else is on the network yet." : $"Nobody called “{NewSearch.Text.Trim()}” on the network.";
    }

    /// <summary>In the search box: Up and Down go through the list, Enter writes to the one chosen, Esc closes.</summary>
    private void NewSearch_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        var count = NewList.Items.Count;
        switch (e.Key)
        {
            case Key.Down when count > 0:
                NewList.SelectedIndex = Math.Min(count - 1, NewList.SelectedIndex + 1);
                NewList.ScrollIntoView(NewList.SelectedItem);
                e.Handled = true;
                break;
            case Key.Up when count > 0:
                NewList.SelectedIndex = Math.Max(0, NewList.SelectedIndex - 1);
                NewList.ScrollIntoView(NewList.SelectedItem);
                e.Handled = true;
                break;
            case Key.Enter:
                Pick(NewList.SelectedItem as PeerVm);
                e.Handled = true;
                break;
            case Key.Escape:
                NewPopup.IsOpen = false;
                e.Handled = true;
                break;
        }
    }

    private void NewList_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { Pick(NewList.SelectedItem as PeerVm); e.Handled = true; }
        else if (e.Key == Key.Escape) { NewPopup.IsOpen = false; e.Handled = true; }
    }

    private void NewList_Pick(object sender, MouseButtonEventArgs e)
    {
        if ((e.OriginalSource as DependencyObject) is { } hit && ItemsControl.ContainerFromElement(NewList, hit) is ListBoxItem { DataContext: PeerVm peer })
            Pick(peer);
    }

    private void Pick(PeerVm? peer)
    {
        if (peer is null) return;
        NewPopup.IsOpen = false;
        Chat?.NewConversationCommand.Execute(peer);
    }
}
