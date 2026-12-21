using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Ocean.App.Services;
using Ocean.App.ViewModels;

namespace Ocean.App.Views;

/// <summary>
/// Messages in a window of their own (see <see cref="ChatViewModel.WindowThread"/>): one at a time, opened from the
/// Messages page, a docked conversation, the tray, a message's notice or the global shortcut. It remembers where it
/// was, its size and whether it stays on top. Esc goes back to the list (narrow), Ctrl+N writes to someone, Ctrl+W
/// closes.
/// </summary>
public partial class ChatWindow : Window
{
    /// <summary>From this width the list stands beside the conversation.</summary>
    private const double WideFrom = 640;
    private const double ListWidth = 280;

    /// <summary>The open one (null: none).</summary>
    public static ChatWindow? Current { get; private set; }

    private readonly ChatViewModel _chat;
    /// <summary>The pin in the conversation's header (narrow: the list's header isn't there).</summary>
    private readonly ToggleButton ThreadPin;
    /// <summary>What the list's header has (Ocean's window, the pin), in the conversation's when narrow.</summary>
    private readonly StackPanel ThreadTools;
    private readonly DispatcherTimer _noteTimer = new() { Interval = TimeSpan.FromSeconds(5) };
    private bool _wide;
    private bool _syncing;

    private ChatWindow(ChatViewModel chat)
    {
        _chat = chat;
        InitializeComponent();
        ThreadPin = new ToggleButton { Style = (Style)FindResource("PinBtn") };
        ThreadPin.Click += Pin_Click;
        ThreadTools = new StackPanel { Orientation = Orientation.Horizontal };
        ThreadTools.Children.Add(new Button { Style = (Style)FindResource("OceanBtn") });
        ThreadTools.Children.Add(ThreadPin);
        Thread.HeaderExtra = ThreadTools;
        DataContext = chat;
        Icon = IconFactory.WindowIcon();
        Place();
        Topmost = ChatPrefs.WindowOnTop();
        ListPin.IsChecked = ThreadPin.IsChecked = Topmost;

        SourceInitialized += (_, _) => DarkTitleBar.Apply(this);
        SizeChanged += (_, _) => Arrange();
        Activated += (_, _) => Active();
        Deactivated += (_, _) => { Active(); Remember(); };
        StateChanged += (_, _) => Active();
        IsVisibleChanged += (_, _) => Active();
        KeyDown += OnKeyDown;
        PreviewKeyDown += OnPreviewKeyDown;
        _noteTimer.Tick += (_, _) => { _noteTimer.Stop(); Note.Visibility = Visibility.Collapsed; };
        _chat.PropertyChanged += OnChatChanged;
        _chat.WindowSays += Say;
        Closing += (_, _) => Remember();
        Closed += (_, _) =>
        {
            _chat.PropertyChanged -= OnChatChanged;
            _chat.WindowSays -= Say;
            _chat.ChatWindowActive = false;
            _chat.ChatWindowOpen = false;
            _chat.WindowThread = null;
            _chat.WindowViewer.CloseCommand.Execute(null);
            if (Current == this) Current = null;
        };
        _chat.ChatWindowOpen = true;
        Arrange();
        Counts();
    }

    /// <summary>
    /// Opens the window (or brings it forward): at <paramref name="peerId"/>'s conversation, or where it chooses
    /// (<see cref="ChatViewModel.WindowStart"/>) when it wasn't open, else as it is.
    /// </summary>
    public static void Open(ChatViewModel chat, string? peerId)
    {
        var w = Current;
        if (w is null)
        {
            Current = w = new ChatWindow(chat);
            chat.WindowThread = peerId is not null ? chat.Thread(peerId) : chat.WindowStart();
            w.Show();
        }
        else if (peerId is not null) chat.WindowThread = chat.Thread(peerId);
        w.Forward();
        // (once the conversation is laid out in it: the cursor in its box, else on the list)
        w.Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, () =>
        {
            if (chat.WindowThread is { } t && w.ThreadShown) t.RequestFocus();
            else w.List.Focus();
        });
    }

    /// <summary>The global shortcut: opens it, or (in front already) puts it away, so the same keys go back to work.</summary>
    public static void Toggle(ChatViewModel chat)
    {
        if (Current is { IsActive: true, WindowState: not WindowState.Minimized } w) { w.WindowState = WindowState.Minimized; return; }
        Open(chat, null);
    }

    private void Forward()
    {
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        if (!Topmost) { Topmost = true; Topmost = false; }
    }

    // ------------------------------------------------------------------ narrow and wide

    /// <summary>A conversation fills the window, or stands beside the list.</summary>
    private bool ThreadShown => _wide || _chat.WindowThread is not null;

    private void Arrange()
    {
        _wide = ActualWidth >= WideFrom || (ActualWidth == 0 && Width >= WideFrom);
        var thread = _chat.WindowThread;
        if (_wide)
        {
            ListColumn.Width = new GridLength(ListWidth);
            ThreadColumn.Width = new GridLength(1, GridUnitType.Star);
            ListPane.Visibility = ThreadPane.Visibility = Visibility.Visible;
            ListPane.BorderThickness = new Thickness(0, 0, 1, 0);
        }
        else
        {
            var one = thread is not null;
            ListColumn.Width = one ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
            ThreadColumn.Width = one ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
            ListPane.Visibility = one ? Visibility.Collapsed : Visibility.Visible;
            ThreadPane.Visibility = one ? Visibility.Visible : Visibility.Collapsed;
            ListPane.BorderThickness = new Thickness(0);
        }
        Thread.CanGoBack = !_wide;
        // the pin (and Ocean's window) show once: in the list's header, or in the conversation's when that is all there is
        ThreadTools.Visibility = _wide ? Visibility.Collapsed : Visibility.Visible;
        _syncing = true;
        List.SelectedItem = thread?.Conversation;
        _syncing = false;
        Title = thread is not null && ThreadShown ? $"{thread.Conversation.Label}  ·  Messages" : "Messages";
    }

    private void OnChatChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(ChatViewModel.WindowThread): Arrange(); Counts(); break;
            case nameof(ChatViewModel.Unread): Counts(); break;
        }
    }

    private void List_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing || List.SelectedItem is not ChatConversationVm conv) return;
        var t = _chat.Thread(conv.PeerId);
        if (_chat.WindowThread == t) return;
        _chat.WindowThread = t;
        // (a click picks it and the cursor goes to the box; the arrow keys only look through the list, when wide)
        if (!_wide || Mouse.LeftButton == MouseButtonState.Pressed) t.RequestFocus();
    }

    /// <summary>The right button doesn't pick a conversation (that would open it): it only brings up its menu.</summary>
    private void List_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e) => e.Handled = true;

    /// <summary>A conversation's menu, here: without "Open in a separate window" (this is it).</summary>
    private void List_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject hit
            || ItemsControl.ContainerFromElement(List, hit) is not ListBoxItem { ContextMenu: { } menu }) return;
        foreach (var item in menu.Items.OfType<MenuItem>())
            if (item.Tag as string == "NotInWindow") item.Visibility = Visibility.Collapsed;
    }

    private void List_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || _chat.WindowThread is not { } t) return;
        e.Handled = true;
        t.RequestFocus();
    }

    private void Back()
    {
        if (_wide) return;
        var was = _chat.WindowThread?.Conversation;
        _chat.WindowThread = null;
        // the list, at the conversation just left
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            List.Focus();
            if (was is not null && List.ItemContainerGenerator.ContainerFromItem(was) is ListBoxItem row) { List.ScrollIntoView(was); row.Focus(); }
        });
    }

    private void New_Picked(PeerVm peer) => Open(_chat, peer.Id);

    // ------------------------------------------------------------------ keys

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.Control) return;
        if (e.Key == Key.N)
        {
            e.Handled = true;
            // New lives in the list's header: narrow, the list comes back first
            if (!_wide && _chat.WindowThread is not null) _chat.WindowThread = null;
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, New.Open);
        }
        else if (e.Key == Key.W) { e.Handled = true; Close(); }
    }

    // (after the rest, and only from the window itself: Esc in New's list or the sticker picker isn't also a step back)
    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || e.Handled || _wide || _chat.WindowThread is null) return;
        if (e.OriginalSource is Visual v && PresentationSource.FromVisual(v)?.RootVisual != this) return;
        e.Handled = true;
        Back();
    }

    // ------------------------------------------------------------------ on top, unread, read

    private void Pin_Click(object sender, RoutedEventArgs e)
    {
        Topmost = (sender as ToggleButton)?.IsChecked == true;
        ListPin.IsChecked = ThreadPin.IsChecked = Topmost;
        ChatPrefs.SetWindowOnTop(Topmost);
    }

    /// <summary>What waits unread: under the title, on the back arrow (the other conversations), on the taskbar button.</summary>
    private void Counts()
    {
        var all = _chat.Unread;
        var others = Math.Max(0, all - (_chat.WindowThread?.Conversation.Unread ?? 0));
        Thread.BackBadge = others;
        UnreadLine.Text = all == 1 ? "1 unread message" : $"{all} unread messages";
        UnreadLine.Visibility = all > 0 ? Visibility.Visible : Visibility.Collapsed;
        Taskbar.Overlay = all > 0 ? Badge(all) : null;
        Taskbar.Description = all > 0 ? $"Messages: {UnreadLine.Text}" : "Messages";
    }

    /// <summary>The taskbar button's badge: the count in a blue dot (9+ past nine).</summary>
    private static ImageSource Badge(int count)
    {
        var text = count > 9 ? "9+" : count.ToString(CultureInfo.CurrentCulture);
        var blue = (Brush)Application.Current.FindResource("Blue");
        var ft = new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal),
            count > 9 ? 9 : 11, new SolidColorBrush(Color.FromRgb(0x0A, 0x11, 0x20)), 1.0);
        var g = new DrawingGroup();
        using (var dc = g.Open())
        {
            dc.DrawEllipse(blue, null, new Point(8, 8), 8, 8);
            dc.DrawText(ft, new Point(8 - ft.Width / 2, 8 - ft.Height / 2));
        }
        var image = new DrawingImage(g);
        image.Freeze();
        return image;
    }

    /// <summary>In front, a conversation shown in it counts as read (and its messages don't pop up in a corner).</summary>
    private void Active() => _chat.ChatWindowActive = IsVisible && IsActive && WindowState != WindowState.Minimized;

    private void Say(string title, string text)
    {
        NoteTitle.Text = title;
        NoteText.Text = text;
        NoteText.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        Note.Visibility = Visibility.Visible;
        _noteTimer.Stop();
        _noteTimer.Start();
    }

    // ------------------------------------------------------------------ where it was

    /// <summary>Where it was last (if that is still on a screen), else bottom right of the main screen, by the tray.</summary>
    private void Place()
    {
        WindowStartupLocation = WindowStartupLocation.Manual;
        var area = SystemParameters.WorkArea;
        if (ChatPrefs.WindowPlace() is { } r && OnAScreen(r))
        {
            Left = r.Left; Top = r.Top;
            Width = Math.Max(MinWidth, r.Width); Height = Math.Max(MinHeight, r.Height);
            return;
        }
        Height = Math.Min(Height, area.Height - 32);
        Left = area.Right - Width - 16;
        Top = area.Bottom - Height - 16;
    }

    /// <summary>Its title bar on some screen (a screen unplugged since: it comes back to the main one).</summary>
    private static bool OnAScreen(Rect r)
    {
        var all = new Rect(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop, SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
        var bar = new Rect(r.Left + 40, r.Top, Math.Max(1, r.Width - 80), 30);
        return all.Contains(bar.TopLeft) || all.Contains(bar.TopRight);
    }

    private void Remember()
    {
        var r = WindowState == WindowState.Normal ? new Rect(Left, Top, ActualWidth, ActualHeight) : RestoreBounds;
        if (r.Width > 0 && r.Height > 0 && !double.IsInfinity(r.Left)) ChatPrefs.SaveWindowPlace(r);
    }
}
