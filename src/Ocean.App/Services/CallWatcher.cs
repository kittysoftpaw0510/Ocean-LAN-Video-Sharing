using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace Ocean.App.Services;

/// <summary>A call this PC is in: which app, since when, and the window it is in (for what to record).</summary>
public sealed class CallInfo
{
    /// <summary>The app and when it took the microphone: one call, however often it is looked at.</summary>
    public string Id { get; init; } = "";
    /// <summary>"Zoom", "Google Meet"; null for a call in a browser that doesn't say what it is.</summary>
    public string? App { get; init; }
    /// <summary>The browser it is in ("Chrome"), null for a desktop app.</summary>
    public string? Browser { get; init; }
    public DateTime StartedUtc { get; init; }
    public IntPtr Window { get; init; }

    /// <summary>"a Zoom call", "a Google Meet call in Chrome", "a call in Chrome".</summary>
    public string Describe() => App is null ? $"a call in {Browser}" : Browser is null ? $"a {App} call" : $"a {App} call in {Browser}";
    /// <summary>"Zoom call", "Google Meet call", "Chrome call".</summary>
    public string Short => $"{App ?? Browser} call";
}

/// <summary>
/// Notices calls: Zoom, Teams, Webex, Slack, Discord and other calling apps, and calls in a browser (Meet, Zoom or Teams
/// on the web). Windows records which programs use the microphone, for the privacy icon in the taskbar
/// (HKCU\...\CapabilityAccessManager\ConsentStore\microphone: per program, when it took the microphone and 0 for "when it
/// let go" while it still has it), for every recording device, virtual ones (VB-Cable, Voicemeeter) included. A known
/// calling app holding the microphone for <see cref="StartAfter"/> is a call; letting go of it for <see cref="EndAfter"/>
/// ends it. Windows says when that key changes, so nothing is polled while nothing happens.
/// Only the signed-in user's own record is read (this runs in the app, not in the service), and nothing leaves the PC.
/// </summary>
public sealed class CallWatcher : IDisposable
{
    public static readonly TimeSpan StartAfter = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan EndAfter = TimeSpan.FromSeconds(3);
    // (tests: OCEAN_TEST_MIC_KEY, a key under HKCU laid out the same way)
    private static readonly string MicKey = Environment.GetEnvironmentVariable("OCEAN_TEST_MIC_KEY") is { Length: > 0 } test ? test
        : @"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\microphone";

    /// <summary>A call started (raised on a background thread).</summary>
    public event Action<CallInfo>? Started;
    /// <summary>A call ended (raised on a background thread).</summary>
    public event Action<CallInfo>? Ended;

    // calling apps by program file name; the Store apps by their package family name's start
    private static readonly Dictionary<string, string> Apps = new(StringComparer.OrdinalIgnoreCase)
    {
        ["zoom.exe"] = "Zoom",
        ["ms-teams.exe"] = "Microsoft Teams", ["teams.exe"] = "Microsoft Teams",
        ["webex.exe"] = "Webex", ["ciscocollabhost.exe"] = "Webex", ["webexmta.exe"] = "Webex", ["atmgr.exe"] = "Webex",
        ["slack.exe"] = "Slack",
        ["discord.exe"] = "Discord",
        ["skype.exe"] = "Skype",
        ["whatsapp.exe"] = "WhatsApp",
        ["telegram.exe"] = "Telegram",
        ["signal.exe"] = "Signal",
        ["viber.exe"] = "Viber",
        ["g2mcomm.exe"] = "GoTo Meeting", ["gotomeeting.exe"] = "GoTo Meeting", ["goto.exe"] = "GoTo Meeting",
        ["ringcentral.exe"] = "RingCentral",
        ["lark.exe"] = "Lark", ["feishu.exe"] = "Lark",
        ["bluejeans.exe"] = "BlueJeans",
    };
    private static readonly (string Prefix, string App)[] Packages =
    {
        ("MSTeams_", "Microsoft Teams"), ("MicrosoftTeams_", "Microsoft Teams"),
        ("5319275A.WhatsAppDesktop_", "WhatsApp"), ("Microsoft.SkypeApp_", "Skype"),
        ("Microsoft.YourPhone_", "Phone Link"), ("TelegramMessengerLLP.TelegramDesktop_", "Telegram"),
    };
    private static readonly Dictionary<string, string> Browsers = new(StringComparer.OrdinalIgnoreCase)
    {
        ["chrome.exe"] = "Chrome", ["msedge.exe"] = "Edge", ["firefox.exe"] = "Firefox", ["brave.exe"] = "Brave",
        ["opera.exe"] = "Opera", ["vivaldi.exe"] = "Vivaldi", ["arc.exe"] = "Arc",
    };
    // what a browser window's title says while a call is the open tab
    private static readonly (string Text, string App)[] Titles =
    {
        ("Meet - ", "Google Meet"), ("Meet – ", "Google Meet"), ("Google Meet", "Google Meet"),
        ("Microsoft Teams", "Microsoft Teams"), ("| Teams", "Microsoft Teams"),
        ("Zoom", "Zoom"), ("Webex", "Webex"), ("Jitsi", "Jitsi Meet"), ("Whereby", "Whereby"),
        ("Discord", "Discord"), ("Slack", "Slack"), ("WhatsApp", "WhatsApp"), ("Skype", "Skype"), ("Messenger", "Messenger"),
    };

    /// <summary>One app holding the microphone (a browser counts as one app, whatever its tabs do).</summary>
    private sealed class Holder
    {
        public string Key = "";
        public string? App;
        public string? Browser;
        public string Exe = "";
        public long StartFt;
    }

    /// <summary>A call as it is being watched: not yet told (less than StartAfter), told, letting go.</summary>
    private sealed class Watch
    {
        public Holder Holder = null!;
        public DateTime StartedUtc;
        public CallInfo? Told;
        public DateTime? LetGoAt;
    }

    private readonly Dictionary<string, Watch> _watching = new();
    private readonly AutoResetEvent _changed = new(false);
    private volatile bool _stopped;
    private Thread? _thread;

    public void Start()
    {
        if (_thread is not null) return;
        _thread = new Thread(Run) { IsBackground = true, Name = "Ocean call watcher", Priority = ThreadPriority.BelowNormal };
        _thread.Start();
    }

    private void Run()
    {
        RegistryKey? key = null;
        var armed = false;
        while (!_stopped)
        {
            try
            {
                key ??= Registry.CurrentUser.OpenSubKey(MicKey);
                if (key is null) { _changed.WaitOne(TimeSpan.FromMinutes(1)); continue; } // no such record (yet): look again later
                // the next change of anything under it wakes us (armed before reading, so no change slips between;
                // once only: it stays armed until it fires)
                if (!armed) armed = RegNotifyChangeKeyValue(key.Handle, true, RegNotifyName | RegNotifyLastSet | RegNotifyThreadAgnostic, _changed.SafeWaitHandle, true) == 0;
                Look(key);
                // waiting on something (StartAfter, EndAfter): look again soon; otherwise only when it changes
                // (and now and then anyway: a program that crashed with the microphone never says it let go)
                var soon = _watching.Values.Any(w => w.Told is null || w.LetGoAt is not null);
                if (_changed.WaitOne(soon ? TimeSpan.FromMilliseconds(500) : armed ? TimeSpan.FromSeconds(30) : TimeSpan.FromSeconds(5))) armed = false;
            }
            catch (Exception ex)
            {
                AppLog.Warn("Calls", "looking for calls failed", ex);
                try { key?.Dispose(); } catch { }
                key = null; armed = false;
                if (!_stopped) _changed.WaitOne(TimeSpan.FromSeconds(30));
            }
        }
        key?.Dispose();
    }

    private void Look(RegistryKey mic)
    {
        var now = DateTime.UtcNow;
        var holding = Holders(mic).GroupBy(h => h.Key).ToDictionary(g => g.Key, g => g.OrderBy(h => h.StartFt).First());

        foreach (var (k, h) in holding)
        {
            if (!_watching.TryGetValue(k, out var w))
            {
                var started = h.StartFt > 0 ? DateTime.FromFileTimeUtc(h.StartFt) : now;
                if (started > now) started = now;
                _watching[k] = w = new Watch { Holder = h, StartedUtc = started };
            }
            w.LetGoAt = null; // (holding it again within EndAfter: the same call, a device switched)
            if (w.Told is null && now - w.StartedUtc >= StartAfter)
            {
                w.Told = Identify(w);
                AppLog.Info("Calls", $"call started: {w.Told.Describe()} (since {w.StartedUtc.ToLocalTime():HH:mm:ss})");
                Started?.Invoke(w.Told);
            }
        }

        foreach (var (k, w) in _watching.ToList())
        {
            if (holding.ContainsKey(k)) continue;
            if (w.Told is null) { _watching.Remove(k); continue; } // a moment's use (a voice message, a microphone test)
            w.LetGoAt ??= now;
            if (now - w.LetGoAt.Value < EndAfter) continue;
            _watching.Remove(k);
            AppLog.Info("Calls", $"call ended: {w.Told.Describe()} ({(now - w.StartedUtc):h\\:mm\\:ss})");
            Ended?.Invoke(w.Told);
        }
    }

    /// <summary>The calling apps and browsers holding the microphone right now.</summary>
    private static IEnumerable<Holder> Holders(RegistryKey mic)
    {
        foreach (var name in mic.GetSubKeyNames())
        {
            if (name.Equals("NonPackaged", StringComparison.OrdinalIgnoreCase))
            {
                using var np = mic.OpenSubKey(name);
                if (np is null) continue;
                foreach (var sub in np.GetSubKeyNames())
                {
                    // the program's path, with # for \ ("C:#Program Files#Zoom#bin#Zoom.exe")
                    var exe = Path.GetFileName(sub.Replace('#', '\\'));
                    var app = Apps.GetValueOrDefault(exe);
                    var browser = app is null ? Browsers.GetValueOrDefault(exe) : null;
                    if (app is null && browser is null) continue;
                    using var k = np.OpenSubKey(sub);
                    if (k is null || !InUse(k, out var start) || !Running(exe)) continue;
                    yield return new Holder { Key = (app ?? browser)!, App = app, Browser = browser, Exe = exe, StartFt = start };
                }
                continue;
            }
            var pkg = Packages.FirstOrDefault(p => name.StartsWith(p.Prefix, StringComparison.OrdinalIgnoreCase));
            if (pkg.App is null) continue;
            using var pk = mic.OpenSubKey(name);
            if (pk is null || !InUse(pk, out var pstart)) continue;
            yield return new Holder { Key = pkg.App, App = pkg.App, StartFt = pstart };
        }
    }

    private static bool InUse(RegistryKey k, out long start)
    {
        start = k.GetValue("LastUsedTimeStart") is long s ? s : 0;
        var stop = k.GetValue("LastUsedTimeStop") is long e ? e : -1;
        return start > 0 && stop == 0;
    }

    private static bool Running(string exe)
    {
        var ps = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(exe));
        foreach (var p in ps) p.Dispose();
        return ps.Length > 0;
    }

    /// <summary>What the call is (a browser's: by its windows' titles) and the window it is in.</summary>
    private static CallInfo Identify(Watch w)
    {
        var h = w.Holder;
        var app = h.App;
        var window = IntPtr.Zero;
        try
        {
            var windows = h.Exe.Length > 0 ? WindowsOf(Path.GetFileNameWithoutExtension(h.Exe)) : new();
            if (h.Browser is not null)
            {
                foreach (var (hwnd, title, _) in windows)
                {
                    var hit = Titles.FirstOrDefault(t => title.Contains(t.Text, StringComparison.OrdinalIgnoreCase));
                    if (hit.App is not null) { app = hit.App; window = hwnd; break; }
                }
            }
            if (window == IntPtr.Zero && windows.Count > 0) window = windows.OrderByDescending(x => x.Area).First().Handle;
        }
        catch (Exception ex) { AppLog.Warn("Calls", "the call's window wasn't found", ex); }
        var id = $"{h.Key}:{w.StartedUtc.Ticks}";
        return new CallInfo { Id = id, App = app, Browser = h.Browser, StartedUtc = w.StartedUtc, Window = window };
    }

    /// <summary>The visible, titled, not minimized top-level windows of the processes with this name.</summary>
    private static List<(IntPtr Handle, string Title, long Area)> WindowsOf(string processName)
    {
        var pids = new HashSet<uint>();
        foreach (var p in Process.GetProcessesByName(processName)) { pids.Add((uint)p.Id); p.Dispose(); }
        var found = new List<(IntPtr, string, long)>();
        if (pids.Count == 0) return found;
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd) || IsIconic(hwnd)) return true;
            GetWindowThreadProcessId(hwnd, out var pid);
            if (!pids.Contains(pid)) return true;
            var len = GetWindowTextLength(hwnd);
            if (len == 0) return true;
            var sb = new StringBuilder(len + 1);
            GetWindowText(hwnd, sb, sb.Capacity);
            GetWindowRect(hwnd, out var r);
            found.Add((hwnd, sb.ToString(), (long)Math.Max(0, r.Right - r.Left) * Math.Max(0, r.Bottom - r.Top)));
            return true;
        }, IntPtr.Zero);
        return found;
    }

    public void Dispose()
    {
        _stopped = true;
        try { _changed.Set(); } catch { }
    }

    private const int RegNotifyName = 0x1, RegNotifyLastSet = 0x4, RegNotifyThreadAgnostic = 0x10000000;
    [DllImport("advapi32.dll")] private static extern int RegNotifyChangeKeyValue(SafeRegistryHandle hKey, bool watchSubtree, int filter, SafeWaitHandle hEvent, bool asynchronous);
    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowTextLength(IntPtr hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int max);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out RECT r);
    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
}
