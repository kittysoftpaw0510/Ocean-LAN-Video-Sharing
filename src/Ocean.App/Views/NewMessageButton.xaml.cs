using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Ocean.App.ViewModels;

namespace Ocean.App.Views;

/// <summary>
/// New (DataContext: <see cref="ChatViewModel"/>): a list under the button to find whom to write to, by typing.
/// What is picked is the host's to open (<see cref="Picked"/>): the Messages page and the Messages window open it
/// each in its own place.
/// </summary>
public partial class NewMessageButton : UserControl
{
    public static readonly DependencyProperty IconOnlyProperty =
        DependencyProperty.Register(nameof(IconOnly), typeof(bool), typeof(NewMessageButton), new PropertyMetadata(false, (d, e) => ((NewMessageButton)d).ApplyLook()));

    /// <summary>Just "+", a round icon button, where room is short (the Messages window).</summary>
    public bool IconOnly { get => (bool)GetValue(IconOnlyProperty); set => SetValue(IconOnlyProperty, value); }

    public static readonly DependencyProperty AnchorProperty =
        DependencyProperty.Register(nameof(Anchor), typeof(FrameworkElement), typeof(NewMessageButton), new PropertyMetadata(null));

    /// <summary>
    /// What the list opens under, as wide as it (the header of the conversations: the list then lines up with them,
    /// whatever else is beside New). Null: under the button, its right edge on the button's.
    /// </summary>
    public FrameworkElement? Anchor { get => (FrameworkElement?)GetValue(AnchorProperty); set => SetValue(AnchorProperty, value); }

    /// <summary>Someone was picked: open the conversation with them.</summary>
    public event Action<PeerVm>? Picked;

    private const double ListWidth = 290, LeastWidth = 240;
    /// <summary>When the list last closed: the click on New that closed it doesn't open it again.</summary>
    private DateTime _closed;

    public NewMessageButton()
    {
        InitializeComponent();
        ApplyLook();
    }

    private ChatViewModel? Chat => DataContext as ChatViewModel;

    private void ApplyLook()
    {
        // (wide: the theme's button. Not Style = null: that turns the theme's look off too, leaving Windows' grey one)
        if (IconOnly) NewButton.Style = (Style)FindResource("BtnIcon");
        else NewButton.ClearValue(StyleProperty);
        Words.Visibility = IconOnly ? Visibility.Collapsed : Visibility.Visible;
        if (IconOnly) { NewButton.FontSize = 14; NewButton.Width = 32; NewButton.Height = 32; }
    }

    /// <summary>Opens the list (Ctrl+N, or New): under <see cref="Anchor"/> and as wide, else under the button.</summary>
    public void Open()
    {
        if (DateTime.UtcNow - _closed < TimeSpan.FromMilliseconds(250)) return;
        if (Anchor is { ActualWidth: > 0 } anchor)
        {
            NewPopup.PlacementTarget = anchor;
            NewPopup.HorizontalOffset = 0;
            Panel.Width = Math.Max(LeastWidth, anchor.ActualWidth);
        }
        else
        {
            NewPopup.PlacementTarget = NewButton;
            Panel.Width = ListWidth;
            NewPopup.HorizontalOffset = NewButton.ActualWidth - ListWidth;
        }
        NewSearch.Text = "";
        Filter();
        NewPopup.IsOpen = true;
    }

    private void New_Click(object sender, RoutedEventArgs e) => Open();

    private void NewPopup_Opened(object? sender, EventArgs e) =>
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () => { NewSearch.Focus(); Keyboard.Focus(NewSearch); });

    private void NewPopup_Closed(object? sender, EventArgs e) => _closed = DateTime.UtcNow;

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
        Picked?.Invoke(peer);
    }
}
