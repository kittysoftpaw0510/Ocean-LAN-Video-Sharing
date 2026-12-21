using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Ocean.App.ViewModels;

namespace Ocean.App.Views;

/// <summary>Library › Messages (see <see cref="ViewModels.ChatViewModel"/>).</summary>
public partial class ChatView : UserControl
{
    public ChatView()
    {
        InitializeComponent();
        // Ctrl+N: New's list, to write to someone
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.N || Keyboard.Modifiers != ModifierKeys.Control) return;
            e.Handled = true;
            New.Open();
        };
    }

    private void New_Picked(PeerVm peer) => (DataContext as ChatViewModel)?.NewConversationCommand.Execute(peer);

    /// <summary>The right button doesn't pick a conversation (that would open it): it only brings up its menu.</summary>
    private void List_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e) => e.Handled = true;

    // ------------------------------------------------------------------ what a search found

    private void Found_Pick(object sender, MouseButtonEventArgs e)
    {
        if (sender is ListBoxItem { DataContext: var item }) Pick(item);
    }

    private void Found_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || Found.SelectedItem is not { } item) return;
        e.Handled = true;
        Pick(item);
    }

    /// <summary>A conversation found: opened. A message: its conversation, at it.</summary>
    private void Pick(object item)
    {
        if (DataContext is not ChatViewModel chat) return;
        if (item is ChatConversationVm conv) chat.SelectedConversation = conv;
        else if (item is ChatHitVm hit) chat.OpenHit(hit);
    }
}

/// <summary>The rows of a search's results, each as it is: a heading, a conversation (with its menu), a message.</summary>
public sealed class FoundStyleSelector : StyleSelector
{
    public Style? Conversation { get; set; }
    public Style? Hit { get; set; }
    public Style? Header { get; set; }

    public override Style? SelectStyle(object item, DependencyObject container) => item switch
    {
        ChatConversationVm => Conversation,
        ChatHitVm => Hit,
        _ => Header,
    };
}
