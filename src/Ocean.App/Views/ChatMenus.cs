using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Ocean.App.ViewModels;
using Ocean.Core.Protocol;

namespace Ocean.App.Views;

/// <summary>
/// "Send in a message": the people a video can go to, as menu items (see <see cref="ChatViewModel.Recipients"/>).
/// Picking one opens that conversation with the video in its box. Used by the video menus (a node's videos, My
/// shares) and the player's "Share this moment".
/// </summary>
public static class ChatMenus
{
    /// <summary>
    /// Fills a submenu when it opens. The submenu needs one item to begin with (WPF only opens a submenu that has
    /// some): put a placeholder in the XAML, it is replaced here.
    /// </summary>
    public static void Fill(ItemsControl menu, ChatViewModel chat, ChatVideoDto video)
    {
        menu.Items.Clear();
        var people = chat.Recipients(video.OwnerId);
        if (people.Count == 0)
        {
            menu.Items.Add(new MenuItem { Header = "No one else on the network yet", IsEnabled = false });
            return;
        }
        int? group = null;
        foreach (var r in people)
        {
            if (group is not null && r.Group != group) menu.Items.Add(new Separator());
            group = r.Group;
            // (a TextBlock header: an underscore in a name stays an underscore, not an access key)
            var item = new MenuItem { Header = new TextBlock { Text = r.Text } };
            if (!r.Online) item.Foreground = (Brush)Application.Current.FindResource("TextDim");
            var to = r.PeerId;
            item.Click += (_, _) => chat.Attach(to, video);
            menu.Items.Add(item);
        }
    }

    /// <summary>The same list as a menu of its own, under <paramref name="target"/> (a button).</summary>
    public static void Show(FrameworkElement target, ChatViewModel chat, ChatVideoDto video)
    {
        var menu = new ContextMenu { PlacementTarget = target, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom, MaxHeight = 460 };
        menu.Items.Add(new MenuItem { Header = "Send in a message to", IsEnabled = false });
        menu.Items.Add(new Separator());
        var people = new MenuItem();
        Fill(people, chat, video);
        foreach (var x in people.Items.Cast<object>().ToList()) { people.Items.Remove(x); menu.Items.Add(x); }
        menu.IsOpen = true;
    }
}
