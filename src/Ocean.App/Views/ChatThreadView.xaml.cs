using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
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

    /// <summary>Docked beside a page: shows "Open in Messages" and a close button.</summary>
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
        // (the Messages page is made anew on every visit: a view that left lets go of its conversation)
        DataContextChanged += (_, _) => { Detach(); if (IsLoaded) Attach(); };
        Loaded += (_, _) => Attach();
        Unloaded += (_, _) => Detach();
    }

    private void Attach()
    {
        Detach();
        _thread = DataContext as ChatThreadVm;
        if (_thread is null) return;
        _thread.FocusRequested += OnFocusRequested;
        _thread.ScrolledToEnd += OnScrolledToEnd;
        _thread.OlderInserted += OnOlderInserted;
        OnScrolledToEnd(true);
    }

    private void Detach()
    {
        if (_thread is null) return;
        _thread.FocusRequested -= OnFocusRequested;
        _thread.ScrolledToEnd -= OnScrolledToEnd;
        _thread.OlderInserted -= OnOlderInserted;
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

    private void Input_PreviewKeyDown(object sender, KeyEventArgs e)
    {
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

    /// <summary>When the picker last closed: a click on its button that closed it doesn't open it again.</summary>
    private DateTime _pickerClosed;

    private void Picker_Click(object sender, RoutedEventArgs e)
    {
        if (DateTime.UtcNow - _pickerClosed < TimeSpan.FromMilliseconds(250)) return;
        StickerGroups.ItemsSource = ChatThreadVm.StickerGroups();
        EmojiGroups.ItemsSource = EmojiSet.WithRecent(ChatPrefs.RecentEmoji());
        Picker.IsOpen = true;
    }

    private void Picker_Closed(object? sender, EventArgs e) => _pickerClosed = DateTime.UtcNow;

    /// <summary>A sticker goes at once; the picker closes.</summary>
    private void StickerPick_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string id } || _thread is null) return;
        Picker.IsOpen = false;
        _thread.SendStickerCommand.Execute(id);
        OnFocusRequested();
    }

    /// <summary>An emoji goes into the box where the cursor is; the picker stays for more.</summary>
    private void EmojiPick_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Content: string emoji }) return;
        Input.Focus();
        Input.SelectedText = emoji;
        Input.CaretIndex = Input.SelectionStart + Input.SelectionLength;
        Input.SelectionLength = 0;
        ChatPrefs.UsedEmoji(emoji);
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
}
