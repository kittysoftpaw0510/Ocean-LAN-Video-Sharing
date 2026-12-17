using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace Ocean.App.Views;

/// <summary>Library › Messages (see <see cref="ViewModels.ChatViewModel"/>).</summary>
public partial class ChatView : UserControl
{
    public ChatView() => InitializeComponent();

    /// <summary>New: the nodes to write to, in a menu under the button.</summary>
    private void New_Click(object sender, RoutedEventArgs e)
    {
        if (NewButton.ContextMenu is not { } menu) return;
        menu.DataContext = DataContext;
        menu.PlacementTarget = NewButton;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }
}
