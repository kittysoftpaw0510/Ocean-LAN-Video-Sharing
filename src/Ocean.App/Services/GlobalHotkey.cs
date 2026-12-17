using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows.Input;
using System.Windows.Interop;

namespace Ocean.App.Services;

/// <summary>
/// One keyboard shortcut that works anywhere in Windows, whatever app is in front (RegisterHotKey, on a hidden
/// message-only window). Another app may hold the same keys already: <see cref="TrySet"/> then says no, and the
/// shortcut there stays theirs.
/// </summary>
public sealed class GlobalHotkey : IDisposable
{
    private const int WmHotkey = 0x0312;
    private const uint ModAlt = 0x1, ModControl = 0x2, ModShift = 0x4, ModWin = 0x8, ModNoRepeat = 0x4000;
    private static readonly IntPtr MessageOnly = new(-3);
    private static int _nextId = 0x5A00;

    private readonly HwndSource _window;
    private readonly int _id = Interlocked.Increment(ref _nextId);
    private bool _registered;

    /// <summary>The keys were pressed (on the app's thread).</summary>
    public event Action? Pressed;

    public ModifierKeys Modifiers { get; private set; }
    public Key Key { get; private set; } = Key.None;
    public bool IsSet => _registered;

    public GlobalHotkey()
    {
        _window = new HwndSource(new HwndSourceParameters("Ocean hotkey") { ParentWindow = MessageOnly, Width = 0, Height = 0, WindowStyle = 0 });
        _window.AddHook(Hook);
    }

    private IntPtr Hook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmHotkey && wParam.ToInt32() == _id) { handled = true; Pressed?.Invoke(); }
        return IntPtr.Zero;
    }

    /// <summary>Takes these keys (letting go of the ones before); false: another app has them, or they can't be one.</summary>
    public bool TrySet(ModifierKeys modifiers, Key key)
    {
        if (!IsUsable(modifiers, key)) return false;
        if (_registered && modifiers == Modifiers && key == Key) return true;
        var had = _registered ? (Modifiers, Key) : ((ModifierKeys, Key)?)null;
        Clear();
        if (Register(modifiers, key)) return true;
        if (had is { } h) Register(h.Item1, h.Item2); // (the old ones go on working)
        return false;
    }

    private bool Register(ModifierKeys modifiers, Key key)
    {
        uint mods = ModNoRepeat;
        if (modifiers.HasFlag(ModifierKeys.Alt)) mods |= ModAlt;
        if (modifiers.HasFlag(ModifierKeys.Control)) mods |= ModControl;
        if (modifiers.HasFlag(ModifierKeys.Shift)) mods |= ModShift;
        if (modifiers.HasFlag(ModifierKeys.Windows)) mods |= ModWin;
        _registered = RegisterHotKey(_window.Handle, _id, mods, (uint)KeyInterop.VirtualKeyFromKey(key));
        if (_registered) { Modifiers = modifiers; Key = key; }
        else AppLog.Info("Hotkey", $"{Describe(modifiers, key)} is taken (error {Marshal.GetLastWin32Error()})");
        return _registered;
    }

    public void Clear()
    {
        if (_registered) UnregisterHotKey(_window.Handle, _id);
        _registered = false;
    }

    /// <summary>A shortcut needs Ctrl or Alt (Shift alone would take a letter from every app) and a key that isn't one of them.</summary>
    public static bool IsUsable(ModifierKeys modifiers, Key key) =>
        key is not (Key.None or Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift
            or Key.LWin or Key.RWin or Key.System or Key.Escape or Key.Tab or Key.CapsLock or Key.NumLock or Key.Scroll)
        && (modifiers.HasFlag(ModifierKeys.Control) || modifiers.HasFlag(ModifierKeys.Alt));

    /// <summary>"Ctrl + Alt + M", as people read it.</summary>
    public static string Describe(ModifierKeys modifiers, Key key)
    {
        var parts = new List<string>();
        if (modifiers.HasFlag(ModifierKeys.Control)) parts.Add("Ctrl");
        if (modifiers.HasFlag(ModifierKeys.Alt)) parts.Add("Alt");
        if (modifiers.HasFlag(ModifierKeys.Shift)) parts.Add("Shift");
        if (modifiers.HasFlag(ModifierKeys.Windows)) parts.Add("Win");
        parts.Add(KeyName(key));
        return string.Join(" + ", parts);
    }

    private static string KeyName(Key key) => key switch
    {
        >= Key.D0 and <= Key.D9 => ((int)(key - Key.D0)).ToString(CultureInfo.InvariantCulture),
        >= Key.NumPad0 and <= Key.NumPad9 => "Num " + (int)(key - Key.NumPad0),
        Key.OemComma => ",", Key.OemPeriod => ".", Key.OemMinus => "-", Key.OemPlus => "=", Key.OemQuestion => "/",
        Key.OemSemicolon => ";", Key.OemQuotes => "'", Key.OemOpenBrackets => "[", Key.OemCloseBrackets => "]",
        Key.OemPipe => "\\", Key.OemTilde => "`", Key.Space => "Space", Key.Return => "Enter", Key.Back => "Backspace",
        Key.Prior => "Page Up", Key.Next => "Page Down",
        _ => key.ToString(),
    };

    public void Dispose()
    {
        Clear();
        _window.RemoveHook(Hook);
        _window.Dispose();
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
}
