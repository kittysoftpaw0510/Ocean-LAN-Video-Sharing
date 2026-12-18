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
}
