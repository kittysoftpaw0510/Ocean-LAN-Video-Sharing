using System.Windows.Input;
using Ocean.App.ViewModels;

namespace Ocean.App.Services;

/// <summary>
/// The shortcut that opens the Messages window from anywhere in Windows (Ctrl + Alt + M unless changed; Settings ›
/// Messages turns it off or changes it, for this Windows user). Pressed again while that window is in front, it puts
/// the window away.
/// </summary>
public static class MessagesShortcut
{
    private static GlobalHotkey? _hotkey;

    /// <summary>Whether it is on, its keys, and whether another app holds them (then it does nothing here).</summary>
    public static bool On { get; private set; }
    public static ModifierKeys Modifiers { get; private set; }
    public static Key Key { get; private set; }
    public static bool Taken => On && _hotkey is { IsSet: false };
    public static string Text => GlobalHotkey.Describe(Modifiers, Key);

    /// <summary>On, off, other keys: the tray and Settings show it again.</summary>
    public static event Action? Changed;

    public static void Start(Action pressed)
    {
        (On, Modifiers, Key) = ChatPrefs.Shortcut();
        if (!GlobalHotkey.IsUsable(Modifiers, Key)) (Modifiers, Key) = (ModifierKeys.Control | ModifierKeys.Alt, Key.M);
        _hotkey = new GlobalHotkey();
        _hotkey.Pressed += pressed;
        if (On && !_hotkey.TrySet(Modifiers, Key)) AppLog.Warn("Hotkey", $"the Messages shortcut {Text} is taken by another app");
        Changed?.Invoke();
    }

    public static void SetOn(bool on)
    {
        if (_hotkey is null || on == On) return;
        On = on;
        if (on) _hotkey.TrySet(Modifiers, Key); else _hotkey.Clear();
        ChatPrefs.SaveShortcut(On, Modifiers, Key);
        Changed?.Invoke();
    }

    /// <summary>Other keys. False: they can't be a shortcut, or another app has them (the ones before stay).</summary>
    public static bool TrySet(ModifierKeys modifiers, Key key)
    {
        if (_hotkey is null || !GlobalHotkey.IsUsable(modifiers, key)) return false;
        if (On && !_hotkey.TrySet(modifiers, key)) return false;
        (Modifiers, Key) = (modifiers, key);
        ChatPrefs.SaveShortcut(On, Modifiers, Key);
        Changed?.Invoke();
        return true;
    }

    /// <summary>While Settings waits for new keys: the old ones reach it instead of opening the window.</summary>
    public static void Pause() => _hotkey?.Clear();
    public static void Resume() { if (On) _hotkey?.TrySet(Modifiers, Key); }

    public static void Stop()
    {
        _hotkey?.Dispose();
        _hotkey = null;
    }
}
