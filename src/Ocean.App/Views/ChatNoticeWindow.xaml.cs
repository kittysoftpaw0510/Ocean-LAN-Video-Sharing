using System.Windows;
using System.Windows.Input;
using Ocean.App.Services;
using Ocean.App.ViewModels;

namespace Ocean.App.Views;

/// <summary>
/// The notice for a message while Ocean's window is away (see <see cref="ChatNoticeVm"/>): bottom right of the main
/// screen, above the other notices there, on every desktop. It doesn't take the focus until it is clicked (to reply).
/// </summary>
public partial class ChatNoticeWindow : Window
{
    private readonly ChatNoticeVm _notice;
    private readonly AllDesktops _allDesktops;

    private ChatNoticeWindow(ChatNoticeVm notice)
    {
        _notice = notice;
        InitializeComponent();
        DataContext = notice;
        _allDesktops = new AllDesktops(this);
        _allDesktops.Set(true);
        notice.CloseRequested += Close;
        Closed += (_, _) => { notice.CloseRequested -= Close; notice.Close(); _allDesktops.Dispose(); };
        MouseEnter += (_, _) => notice.Hot = true;
        MouseLeave += (_, _) => notice.Hot = ReplyBox.IsKeyboardFocusWithin;
        ReplyBox.GotKeyboardFocus += (_, _) => notice.Hot = true;
        ReplyBox.LostKeyboardFocus += (_, _) => notice.Hot = IsMouseOver;
        MouseLeftButtonDown += (_, e) => { if (e.ButtonState == MouseButtonState.Pressed) { try { DragMove(); } catch (InvalidOperationException) { } } };
        SizeChanged += (_, _) => Place();
    }

    public static void Open(ChatNoticeVm notice)
    {
        var w = new ChatNoticeWindow(notice);
        w.Show();
        w.Place();
    }

    /// <summary>Bottom right of the main screen's work area, above the notices already there (calls, screens, other messages).</summary>
    private void Place()
    {
        var area = SystemParameters.WorkArea;
        var below = Application.Current.Windows.OfType<Window>()
            .Where(w => w != this && w.IsVisible && w is ChatNoticeWindow or ScreenPromptWindow or CallPromptWindow)
            .Where(w => w is not ChatNoticeWindow other || other._opened < _opened)
            .Sum(w => w.ActualHeight + 10);
        Left = area.Right - Width - 16;
        Top = Math.Max(area.Top + 16, area.Bottom - 16 - below - ActualHeight);
    }

    private readonly long _opened = Environment.TickCount64;

    private void Reply_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { e.Handled = true; _notice.SendReplyCommand.Execute(null); }
        else if (e.Key == Key.Escape) { e.Handled = true; _notice.Close(); }
    }
}
