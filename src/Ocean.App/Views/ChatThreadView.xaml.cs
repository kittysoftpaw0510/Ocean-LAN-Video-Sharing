using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using Ocean.App.Services;
using Ocean.App.ViewModels;

namespace Ocean.App.Views;

/// <summary>
/// One conversation (see <see cref="ChatThreadVm"/>). Stays at the newest message while the reader is there (not when
/// they scrolled up to read older ones, unless they send something themselves); Enter sends, Shift+Enter is a new line.
/// </summary>
public partial class ChatThreadView : UserControl
{
    public static readonly DependencyProperty DockedProperty =
        DependencyProperty.Register(nameof(Docked), typeof(bool), typeof(ChatThreadView), new PropertyMetadata(false));

    public static readonly DependencyProperty CanGoBackProperty =
        DependencyProperty.Register(nameof(CanGoBack), typeof(bool), typeof(ChatThreadView), new PropertyMetadata(false));
    public static readonly DependencyProperty BackBadgeProperty =
        DependencyProperty.Register(nameof(BackBadge), typeof(int), typeof(ChatThreadView), new PropertyMetadata(0));

    /// <summary>In the narrow Messages window: a back arrow to the list of conversations (<see cref="BackRequested"/>).</summary>
    public bool CanGoBack { get => (bool)GetValue(CanGoBackProperty); set => SetValue(CanGoBackProperty, value); }
    /// <summary>Unread messages in the other conversations, on the back arrow.</summary>
    public int BackBadge { get => (int)GetValue(BackBadgeProperty); set => SetValue(BackBadgeProperty, value); }
    public static readonly DependencyProperty HeaderExtraProperty =
        DependencyProperty.Register(nameof(HeaderExtra), typeof(object), typeof(ChatThreadView), new PropertyMetadata(null));

    /// <summary>Buttons the host puts in the header, before the conversation's menu.</summary>
    public object? HeaderExtra { get => GetValue(HeaderExtraProperty); set => SetValue(HeaderExtraProperty, value); }

    /// <summary>The back arrow (or Esc) was pressed.</summary>
    public event Action? BackRequested;

    /// <summary>Docked beside a page: shows "Open in Messages", "Move to a separate window" and a close button.</summary>
    public bool Docked
    {
        get => (bool)GetValue(DockedProperty);
        set => SetValue(DockedProperty, value);
    }

    private ChatThreadVm? _thread;
    /// <summary>The reader is at the newest message: new ones keep it there.</summary>
    private bool _stick = true;
    /// <summary>Older messages were put above: how far from the end the reader was, to keep them there.</summary>
    private double? _keepFromBottom;

    public ChatThreadView()
    {
        InitializeComponent();
        // a picture (or a file) copied to the clipboard, pasted into the box: it goes with the message
        CommandManager.AddPreviewCanExecuteHandler(Input, Input_PreviewCanPaste);
        CommandManager.AddPreviewExecutedHandler(Input, Input_PreviewPaste);
        // (the Messages page is made anew on every visit: a view that left lets go of its conversation)
        DataContextChanged += (_, _) => { Detach(); if (IsLoaded) Attach(); };
        Loaded += (_, _) => Attach();
        Unloaded += (_, _) => Detach();
    }

    private void Attach()
    {
        Detach();
        PickerOpen.AddValueChanged(Picker, Picker_IsOpenChanged);
        _thread = DataContext as ChatThreadVm;
        if (_thread is null) return;
        _thread.FocusRequested += OnFocusRequested;
        _thread.ScrolledToEnd += OnScrolledToEnd;
        _thread.OlderInserted += OnOlderInserted;
        _thread.JumpRequested += OnJumpRequested;
        OnScrolledToEnd(true);
        if (_thread.TakePendingJump() is { } id) OnJumpRequested(id);
    }

    private void Detach()
    {
        PickerOpen.RemoveValueChanged(Picker, Picker_IsOpenChanged); // (the descriptor would keep this view alive)
        if (_thread is null) return;
        _thread.FocusRequested -= OnFocusRequested;
        _thread.ScrolledToEnd -= OnScrolledToEnd;
        _thread.OlderInserted -= OnOlderInserted;
        _thread.JumpRequested -= OnJumpRequested;
        _thread = null;
    }

    private MainViewModel? Main => Window.GetWindow(this)?.DataContext as MainViewModel;

    private void OnFocusRequested() =>
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () => { Input.Focus(); Input.CaretIndex = Input.Text.Length; });

    private void OnScrolledToEnd(bool force)
    {
        if (force) _stick = true;
        if (_stick) Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => Scroller.ScrollToEnd());
    }

    private void OnOlderInserted() => _keepFromBottom = Scroller.ExtentHeight - Scroller.VerticalOffset;

    private void Scroller_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (e.ExtentHeightChange == 0) { _stick = Scroller.VerticalOffset >= Scroller.ScrollableHeight - 24; return; }
        if (_keepFromBottom is { } d) { _keepFromBottom = null; Scroller.ScrollToVerticalOffset(Scroller.ExtentHeight - d); return; }
        if (_stick) Scroller.ScrollToEnd();
    }

    private void Input_PreviewCanPaste(object sender, CanExecuteRoutedEventArgs e)
    {
        if (e.Command != ApplicationCommands.Paste || _thread is null || !ChatImages.CanPaste()) return;
        e.CanExecute = true;
        e.Handled = true;
    }

    private void Input_PreviewPaste(object sender, ExecutedRoutedEventArgs e)
    {
        if (e.Command != ApplicationCommands.Paste || _thread is null || !ChatImages.CanPaste()) return;
        e.Handled = true;
        _thread.PasteFile();
    }

    /// <summary>The screen button: its menu (Share my screen, Screenshot) over it.</summary>
    private void ScreenMenu_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { ContextMenu: { } menu } b) return;
        menu.PlacementTarget = b;
        menu.DataContext = b.DataContext;
        menu.IsOpen = true;
    }

    private void Input_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        // Esc while replying: not a reply after all (the words stay)
        if (e.Key == Key.Escape && _thread?.IsReplying == true) { e.Handled = true; _thread.CancelReplyCommand.Execute(null); return; }
        if (e.Key != Key.Enter || (Keyboard.Modifiers & ModifierKeys.Shift) != 0) return;
        e.Handled = true;
        if (_thread?.SendCommand.CanExecute(null) == true) _thread.SendCommand.Execute(null);
    }

    private void Menu_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { ContextMenu: { } menu } button) return;
        menu.DataContext = DataContext;
        menu.PlacementTarget = button;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    // ------------------------------------------------------------------ stickers and emoji

    // The button is a toggle. The picker closes itself on the press outside it (StaysOpen="False"), and that press
    // then goes on to the button, whose click would open it again. So the press on the button is decided as it comes,
    // before it can become a click: with the picker open, or closed by this very press, it only closes the picker
    // (and is swallowed). "Closed by this press" is marked the moment IsOpen turns false (not on Closed, which comes
    // after the fade-out: too late, the click has opened it again by then); a mark no press took goes once input is done.
    private bool _closedByPress;
    private static readonly System.ComponentModel.DependencyPropertyDescriptor PickerOpen =
        System.ComponentModel.DependencyPropertyDescriptor.FromProperty(Popup.IsOpenProperty, typeof(Popup));

    private void Picker_IsOpenChanged(object? sender, EventArgs e)
    {
        if (Picker.IsOpen) return;
        _closedByPress = PressedOnPickerButton();
        if (_closedByPress) Dispatcher.BeginInvoke(() => _closedByPress = false, DispatcherPriority.Background);
    }

    private void PickerButton_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!Picker.IsOpen && !_closedByPress) return; // (a press that opens it: on to the click)
        _closedByPress = false;
        Picker.IsOpen = false;
        e.Handled = true;
    }

    private void Picker_Click(object sender, RoutedEventArgs e)
    {
        if (Picker.IsOpen) { Picker.IsOpen = false; return; } // (the keyboard, say: it's open still)
        FillPicker();
        Picker.IsOpen = true;
    }

    /// <summary>The left button is down on the picker's button (the mouse is captured elsewhere, so by position).</summary>
    private bool PressedOnPickerButton() =>
        Mouse.LeftButton == MouseButtonState.Pressed && PickerButton.IsVisible
        && new Rect(PickerButton.RenderSize).Contains(Mouse.GetPosition(PickerButton));

    private void FillPicker()
    {
        var stickers = ChatPrefs.RecentStickers().Select(Stickers.Find).OfType<Stickers.Sticker>().ToList();
        // mine first (with the tile that makes one), then the app's; the ones used lately above all
        _stickers.Show(Stickers.Groups.Prepend(Stickers.MineGroup).ToList(), stickers.Count == 0 ? null : new Stickers.Group("Used lately", stickers),
            string.Join(" ", stickers.Select(s => s.Id)));
        var emoji = ChatPrefs.RecentEmoji();
        _emoji.Show(EmojiSet.All, emoji.Count == 0 ? null : new EmojiSet.Group("Used lately", emoji), string.Join(" ", emoji));
        // (each opening starts without words)
        if (PickerSearchBox.Text.Length > 0) PickerSearchBox.Text = ""; else ShowFound();
    }

    // ------------------------------------------------------------------ finding stickers and emoji by words

    private void Picker_Opened(object? sender, EventArgs e) =>
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () => PickerSearchBox.Focus());

    private void PickerSearch_TextChanged(object sender, TextChangedEventArgs e) => ShowFound();

    /// <summary>The tabs as they are (no words), or what the words find in each.</summary>
    private void ShowFound()
    {
        var query = PickerSearchBox.Text.Trim();
        if (query.Length == 0)
        {
            StickerGroups.ItemsSource = _stickers.Groups;
            EmojiGroups.ItemsSource = _emoji.Groups;
            return;
        }
        var words = PickerSearch.Words(query);
        var stickers = Stickers.Groups.Prepend(Stickers.MineGroup).SelectMany(g => g.Items).Where(s => !s.IsAdd).DistinctBy(s => s.Id)
            .Where(s => PickerSearch.Sticker(s, query, words)).ToList();
        var emoji = EmojiSet.All.SelectMany(g => g.Items).Distinct().Where(x => PickerSearch.Emoji(x, query, words)).ToList();
        StickerGroups.ItemsSource = new[] { new Stickers.Group(stickers.Count == 0 ? $"No stickers match “{query}”" : "Found", stickers) };
        EmojiGroups.ItemsSource = new[] { new EmojiSet.Group(emoji.Count == 0 ? $"No emoji match “{query}”" : "Found", emoji) };
        StickerScroll.ScrollToTop();
        EmojiScroll.ScrollToTop();
    }

    private void PickerSearch_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            if (PickerSearchBox.Text.Length > 0) PickerSearchBox.Text = "";
            else { Picker.IsOpen = false; OnFocusRequested(); }
        }
        else if (e.Key == Key.Enter && PickerSearchBox.Text.Trim().Length > 0)
        {
            // the first found, in the tab shown
            e.Handled = true;
            if (StickersTab.IsChecked == true && StickersTab.Visibility == Visibility.Visible)
            {
                if ((StickerGroups.ItemsSource as IEnumerable<Stickers.Group>)?.FirstOrDefault()?.Items.FirstOrDefault() is { } s) PickSticker(s.Id);
            }
            else if ((EmojiGroups.ItemsSource as IEnumerable<EmojiSet.Group>)?.FirstOrDefault()?.Items.FirstOrDefault() is { } emoji) PickEmoji(emoji);
        }
    }

    private readonly Shelf<Stickers.Group> _stickers = new();
    private readonly Shelf<EmojiSet.Group> _emoji = new();

    /// <summary>
    /// What a tab of the picker shows: its groups, made once (a thousand emoji take a moment), with the ones used
    /// lately on top, the only row that changes.
    /// </summary>
    private sealed class Shelf<T> where T : class
    {
        public ObservableCollection<T> Groups { get; } = new();
        private string? _recentKey;
        private bool _hasRecent;

        public void Show(IReadOnlyList<T> all, T? recent, string recentKey)
        {
            if (Groups.Count == 0) foreach (var g in all) Groups.Add(g);
            if (recentKey == _recentKey) return;
            _recentKey = recentKey;
            if (_hasRecent) Groups.RemoveAt(0);
            _hasRecent = recent is not null;
            if (recent is not null) Groups.Insert(0, recent);
        }
    }

    private void Picker_Closed(object? sender, EventArgs e)
    {
        if (_reactingTo is null) return;
        // (it was open for a reaction: as it was for the box again)
        _reactingTo = null;
        StickersTab.Visibility = Visibility.Visible;
        Picker.PlacementTarget = PickerButton;
        Picker.Placement = PlacementMode.Top;
    }

    /// <summary>A sticker goes at once; the picker closes. ("Add": a sticker made from a picture, then the picker again, showing it.)</summary>
    private void StickerPick_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string id }) PickSticker(id);
    }

    private void PickSticker(string id)
    {
        if (_thread is null) return;
        Picker.IsOpen = false;
        if (id == Stickers.AddTile.Id) { _ = MakeStickerAsync(_thread); return; }
        _thread.SendStickerCommand.Execute(id);
        OnFocusRequested();
    }

    private async Task MakeStickerAsync(ChatThreadVm thread)
    {
        if (!await thread.Chat.MakeStickerAsync() || _thread != thread) return;
        // the picker again, at the top: the new one is the first of mine
        FillPicker();
        StickersTab.IsChecked = true;
        Picker.IsOpen = true;
        StickerScroll.ScrollToTop();
    }

    /// <summary>× on one of mine: no longer in my list (the picker stays).</summary>
    private void StickerDrop_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string id } || _thread is null) return;
        e.Handled = true;
        _ = _thread.Chat.RemoveStickerAsync(id);
    }

    /// <summary>A message's menu: whether its sticker is one of mine may have changed since it was shown.</summary>
    private void BubbleMenu_Opened(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ChatMessageVm m }) m.RefreshStickerMine();
    }

    /// <summary>An emoji goes into the box where the cursor is; the picker stays for more.</summary>
    private void EmojiPick_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string emoji }) PickEmoji(emoji);
    }

    private void PickEmoji(string emoji)
    {
        if (_reactingTo is { } message)
        {
            ChatPrefs.UsedEmoji(emoji);
            Picker.IsOpen = false;
            message.ReactCommand.Execute(emoji);
            return;
        }
        Input.Focus();
        Input.SelectedText = emoji;
        Input.CaretIndex = Input.SelectionStart + Input.SelectionLength;
        Input.SelectionLength = 0;
        ChatPrefs.UsedEmoji(emoji);
    }

    // ------------------------------------------------------------------ replies and reactions

    /// <summary>The message the emoji picker is open for (its + under React); null: it is open for the box.</summary>
    private ChatMessageVm? _reactingTo;
    private readonly DispatcherTimer _unflash = new() { Interval = TimeSpan.FromSeconds(1.6) };
    private ChatMessageVm? _flashed;

    /// <summary>A reply's quote: to the message it answers (loading earlier ones if need be), lit a moment.</summary>
    private async void Quote_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: ChatMessageVm { ReplyTo: { } quoted } } || _thread is not { } thread) return;
        e.Handled = true;
        var target = await thread.FindAsync(quoted.Id);
        if (target is null || _thread != thread) return; // (cleared here since: the quote is all there is)
        ShowLit(target);
    }

    /// <summary>A message a search found: the conversation loaded (if it wasn't), then to it, lit.</summary>
    private async void OnJumpRequested(string id)
    {
        if (_thread is not { } thread) return;
        await thread.EnsureLoadedAsync();
        for (var i = 0; i < 200 && thread.Loading; i++) await Task.Delay(50); // (being loaded already: once it is)
        if (_thread != thread) return;
        var target = await thread.FindAsync(id);
        if (target is null || _thread != thread) return;
        // after the scroll to the newest that loading asked for
        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background);
        if (_thread == thread) ShowLit(target);
    }

    /// <summary>To a message (a third of the way down), lit a moment.</summary>
    private void ShowLit(ChatMessageVm target)
    {
        List.UpdateLayout();
        if (List.ItemContainerGenerator.ContainerFromItem(target) is FrameworkElement row && Scroller.Content is UIElement content)
        {
            var y = row.TranslatePoint(new Point(0, 0), content).Y;
            _stick = false;
            Scroller.ScrollToVerticalOffset(Math.Max(0, y - Scroller.ViewportHeight / 3));
        }
        if (_flashed is not null) _flashed.Flash = false;
        _flashed = target;
        target.Flash = true;
        _unflash.Stop();
        _unflash.Tick -= Unflash;
        _unflash.Tick += Unflash;
        _unflash.Start();
    }

    private void Unflash(object? sender, EventArgs e)
    {
        _unflash.Stop();
        if (_flashed is not null) _flashed.Flash = false;
        _flashed = null;
    }

    /// <summary>React (over a message): the quick ones above it, mine lit (picked again: taken back), and + for any emoji.</summary>
    private void React_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ChatMessageVm m } target) OpenReactions(m, target);
    }

    /// <summary>The reactions under a message: mine there, a click takes it back; else it opens React.</summary>
    private void Pill_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: ChatMessageVm m } target) return;
        if (m.MyReaction is not null) m.TakeBackReactionCommand.Execute(null);
        else OpenReactions(m, target);
    }

    /// <summary>A quick reaction in the row at the top of a message's right-click menu (mine again: taken back).</summary>
    private void MenuReact_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string emoji } b || MenuOf(b) is not { DataContext: ChatMessageVm m } menu) return;
        menu.IsOpen = false;
        m.ReactCommand.Execute(emoji);
    }

    /// <summary>+ in that row: every emoji, beside the message.</summary>
    private void MenuReactMore_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button b || MenuOf(b) is not { DataContext: ChatMessageVm m } menu) return;
        menu.IsOpen = false;
        OpenReactPicker(m, LineOf(menu.PlacementTarget as FrameworkElement ?? b));
    }

    private static ContextMenu? MenuOf(DependencyObject? d)
    {
        for (; d is not null; d = System.Windows.Media.VisualTreeHelper.GetParent(d) ?? LogicalTreeHelper.GetParent(d))
            if (d is ContextMenu menu) return menu;
        return null;
    }

    /// <summary>
    /// The message's line (bubble and reactions) around <paramref name="from"/>: what React's row and the picker open
    /// beside. Not the button: it goes when the mouse leaves the message for them.
    /// </summary>
    private static FrameworkElement LineOf(FrameworkElement from)
    {
        for (DependencyObject? d = from; d is not null; d = System.Windows.Media.VisualTreeHelper.GetParent(d))
            if (d is FrameworkElement { Name: "Line" } line) return line;
        return from;
    }

    private void OpenReactions(ChatMessageVm m, FrameworkElement from)
    {
        var target = LineOf(from);
        ReactRow.Children.Clear();
        foreach (var emoji in ChatMessageVm.QuickReactions)
        {
            var b = new Button
            {
                Style = (Style)FindResource("BtnGhost"), Width = 36, Height = 36, Padding = new Thickness(0),
                Content = new Controls.EmojiView { Emoji = emoji, Width = 24, Height = 24 },
                ToolTip = emoji == m.MyReaction ? "Take it back" : null,
            };
            // mine: lit
            if (emoji == m.MyReaction) b.Background = (System.Windows.Media.Brush)FindResource("AccentSoft");
            b.Click += (_, _) => { ReactPopup.IsOpen = false; m.ReactCommand.Execute(emoji); };
            ReactRow.Children.Add(b);
        }
        var more = new Button { Style = (Style)FindResource("BtnIcon"), Width = 36, Height = 36, FontSize = 14, Content = "\uE710", ToolTip = "Any emoji" };
        AutomationProperties.SetName(more, "Any emoji");
        more.Click += (_, _) => { ReactPopup.IsOpen = false; OpenReactPicker(m, target); };
        ReactRow.Children.Add(more);
        ReactPopup.PlacementTarget = target;
        ReactPopup.IsOpen = true;
    }

    /// <summary>Every emoji, for this message, under it (no stickers: a reaction is an emoji).</summary>
    private void OpenReactPicker(ChatMessageVm m, FrameworkElement target)
    {
        _reactingTo = m;
        FillPicker();
        StickersTab.Visibility = Visibility.Collapsed;
        EmojiTab.IsChecked = true;
        Picker.PlacementTarget = target;
        Picker.Placement = PlacementMode.Bottom;
        Picker.IsOpen = true;
    }

    /// <summary>One file dropped on the conversation goes into the box (a folder, or several files at once, don't).</summary>
    private static string? DroppedFile(DragEventArgs e) =>
        e.Data.GetData(DataFormats.FileDrop) is string[] { Length: 1 } paths && System.IO.File.Exists(paths[0]) ? paths[0] : null;

    // (before the box sees it: it would take a file for text; anything else is left to it)
    private void Root_DragOver(object sender, DragEventArgs e)
    {
        if (DroppedFile(e) is null) return;
        e.Effects = DragDropEffects.Copy;
        e.Handled = true;
    }

    private void Root_Drop(object sender, DragEventArgs e)
    {
        if (DroppedFile(e) is not { } path || _thread is null) return;
        e.Handled = true;
        _thread.AttachFile(path);
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Main?.Chat.CloseDockCommand.Execute(null);
    private void OpenInMessages_Click(object sender, RoutedEventArgs e) => Main?.Chat.OpenInMessagesCommand.Execute(null);
    private void PopOut_Click(object sender, RoutedEventArgs e) => Main?.Chat.PopOutCommand.Execute(_thread);
    private void Back_Click(object sender, RoutedEventArgs e) => BackRequested?.Invoke();
}
