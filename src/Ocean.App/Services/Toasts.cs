using System.Windows.Threading;
using Microsoft.Toolkit.Uwp.Notifications;

namespace Ocean.App.Services;

/// <summary>
/// Windows notifications with buttons (the tray balloons have none). Ocean isn't a Store app, so the toolkit registers
/// it with Windows once, per Windows user (its name and icon, and how a click reaches it: straight to the running app,
/// or starting it); <c>Ocean.exe --forget-notifications</c>, run by the uninstaller, takes that away again.
/// Each notification is tagged, so a newer one replaces it and it can be taken back.
/// </summary>
public static class Toasts
{
    private const string Group = "ocean";
    private static bool _ready;

    /// <summary>A notification or one of its buttons was clicked: its arguments (on the UI thread).</summary>
    public static event Action<ToastArguments>? Activated;

    public static void Init(Dispatcher ui)
    {
        try
        {
            ToastNotificationManagerCompat.OnActivated += e =>
            {
                ToastArguments args;
                try { args = ToastArguments.Parse(e.Argument); } catch { return; }
                ui.BeginInvoke(() => Activated?.Invoke(args));
            };
            _ready = true;
        }
        catch (Exception ex) { AppLog.Warn("Toasts", "Windows notifications aren't available", ex); }
    }

    /// <summary>Shows it (replacing the one with the same tag); false when Windows notifications can't be used.</summary>
    public static bool Show(ToastContentBuilder content, string tag, DateTimeOffset? expires = null)
    {
        if (!_ready) return false;
        try
        {
            content.Show(t =>
            {
                t.Tag = tag; t.Group = Group;
                if (expires is { } at) t.ExpirationTime = at;
            });
            return true;
        }
        catch (Exception ex) { AppLog.Warn("Toasts", "notification not shown", ex); return false; }
    }

    /// <summary>Takes it back (from the screen and from the notification center).</summary>
    public static void Remove(string tag)
    {
        if (!_ready) return;
        try { ToastNotificationManagerCompat.History.Remove(tag, Group); } catch (Exception ex) { AppLog.Warn("Toasts", "notification not removed", ex); }
    }

    /// <summary>Uninstalling: Ocean's registration for notifications, and any it left in the notification center.</summary>
    public static void Forget()
    {
        try { ToastNotificationManagerCompat.Uninstall(); } catch { }
    }
}
