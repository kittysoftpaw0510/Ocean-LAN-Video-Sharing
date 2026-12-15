using System.Runtime.InteropServices;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Toolkit.Uwp.Notifications;
using Ocean.App.Services;
using Ocean.Core;

namespace Ocean.App.ViewModels;

/// <summary>
/// Calls and their recordings. A call starts (<see cref="CallWatcher"/>): a Windows notification and a banner on the
/// home page offer to record it; nothing records until the user clicks Record. The recording is the screen the call
/// is on, with what the PC plays and the microphone, and it stops when the call ends; then a notification asks
/// whether to keep it (Save / Delete), and it is kept when nobody answers within <see cref="KeepAfter"/>.
/// </summary>
public sealed partial class CallsViewModel : ObservableObject, IDisposable
{
    public static readonly TimeSpan KeepAfter = TimeSpan.FromSeconds(5);
    private const string CallTag = "call", KeepTag = "keep";

    private readonly MainViewModel _main;
    private readonly CallWatcher _watcher = new();
    private readonly DispatcherTimer _keepTimer = new() { Interval = KeepAfter };
    /// <summary>The call offered (or being recorded).</summary>
    private CallInfo? _call;
    /// <summary>The finished recording waiting for Save / Delete, and its key in the notification.</summary>
    private RecordingResult? _pending;
    private string _pendingKey = "";

    public CallsViewModel(MainViewModel main)
    {
        _main = main;
        _keepTimer.Tick += (_, _) => { _keepTimer.Stop(); Keep(_pendingKey, auto: true); };
        _watcher.Started += c => System.Windows.Application.Current?.Dispatcher.BeginInvoke(() => OnStarted(c));
        _watcher.Ended += c => System.Windows.Application.Current?.Dispatcher.BeginInvoke(() => OnEnded(c));
        Toasts.Activated += OnActivated;
        // stopped some other way (the recording bar, the tray) while the call goes on: the banner goes with it
        _main.Record.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(RecordViewModel.IsRecording) && !_main.Record.IsRecording && Recording)
            { _call = null; Recording = false; Banner = false; }
            if (e.PropertyName == nameof(RecordViewModel.ElapsedText) && Recording) Elapsed = "  " + _main.Record.ElapsedText;
        };
    }

    /// <summary>The app wants its window (a notification's text was clicked).</summary>
    public event Action? ShowRequested;

    public void Start() => _watcher.Start();

    // ------------------------------------------------------------------ the home page's banner

    /// <summary>The banner shows: a call is on and Record was offered, or it is being recorded.</summary>
    [ObservableProperty] private bool _banner;
    [ObservableProperty] private bool _recording;
    [ObservableProperty] private string _bannerTitle = "";
    [ObservableProperty] private string _bannerHint = "";
    /// <summary>"  12:34" while it records, else nothing (after the title).</summary>
    [ObservableProperty] private string _elapsed = "";
    partial void OnRecordingChanged(bool value) => Elapsed = value ? "  " + _main.Record.ElapsedText : "";

    private void ShowBanner()
    {
        if (_call is not { } c) { Banner = false; return; }
        var since = c.StartedUtc.ToLocalTime().ToString("t");
        BannerTitle = Recording ? $"Recording {c.Describe()}" : $"You're in {c.Describe()}";
        BannerHint = Recording ? "It stops when the call ends; then you can keep it or delete it."
                               : $"Since {since}. Record it? Let everyone on the call know before you record.";
        Banner = true;
    }

    // ------------------------------------------------------------------ a call starts, ends

    private void OnStarted(CallInfo c)
    {
        if (!_main.Record.SuggestCalls) return;
        if (_main.Record.Busy) return; // recording something already (this call or anything else)
        _call = c; Recording = false;
        ShowBanner();
        var since = c.StartedUtc.ToLocalTime().ToString("t");
        Toasts.Show(new ToastContentBuilder()
            .AddArgument("call", c.Id)
            .AddText("Record this call?")
            .AddText($"You're in {c.Describe()} (since {since}).")
            .AddText("Let everyone on the call know before you record.")
            .AddButton(new ToastButton().SetContent("Record").AddArgument("action", "record").AddArgument("call", c.Id))
            .AddButton(new ToastButton().SetContent("Not now").AddArgument("action", "notnow").AddArgument("call", c.Id))
            .SetToastDuration(ToastDuration.Long), CallTag);
    }

    private void OnEnded(CallInfo c)
    {
        if (_call?.Id != c.Id) return;
        Toasts.Remove(CallTag);
        var recorded = Recording;
        _call = null; Recording = false; Banner = false;
        if (recorded && _main.Record.IsRecording) _main.Record.StopForCall(r => AskToKeep(c, r));
    }

    // ------------------------------------------------------------------ the buttons

    private void OnActivated(ToastArguments args)
    {
        args.TryGetValue("action", out var action);
        switch (action)
        {
            case "record" when args.TryGetValue("call", out var id) && id == _call?.Id: Record(); break;
            case "notnow" when args.TryGetValue("call", out var id) && id == _call?.Id: NotNow(); break;
            case "save" when args.TryGetValue("rec", out var key): Keep(key, auto: false); break;
            case "delete" when args.TryGetValue("rec", out var key): Delete(key); break;
            case null when args.TryGetValue("call", out _) || args.TryGetValue("rec", out _):
                ShowRequested?.Invoke(); // the notification itself: Ocean's window
                break;
        }
    }

    [RelayCommand]
    private void Record()
    {
        if (_call is not { } c || Recording) return;
        Toasts.Remove(CallTag);
        if (!_main.Record.StartForCall(ScreenOf(c.Window))) { Banner = false; return; }
        AppLog.Info("Calls", $"recording {c.Describe()}");
        Recording = true;
        ShowBanner();
    }

    [RelayCommand]
    private void NotNow()
    {
        Toasts.Remove(CallTag);
        if (!Recording) { _call = null; Banner = false; }
    }

    /// <summary>The banner's Stop while recording: the recording as any other (the saved card), the call goes on.</summary>
    [RelayCommand]
    private void Stop()
    {
        if (!Recording) return;
        _call = null; Recording = false; Banner = false;
        _main.Record.StopCommand.Execute(null);
    }

    // ------------------------------------------------------------------ keep or delete

    private void AskToKeep(CallInfo c, RecordingResult r)
    {
        _keepTimer.Stop();
        if (_pending is not null) Keep(_pendingKey, auto: true); // (one before it, still unanswered: kept)
        _pending = r; _pendingKey = Guid.NewGuid().ToString("N")[..12];
        var length = r.Duration.TotalHours >= 1 ? r.Duration.ToString(@"h\:mm\:ss") : r.Duration.ToString(@"m\:ss");
        var shown = Toasts.Show(new ToastContentBuilder()
            .AddArgument("rec", _pendingKey)
            .AddText("The call ended. Keep the recording?")
            .AddText($"{c.Short}, {length}, {Format.Bytes(r.Bytes)}. It's saved in {KeepAfter.TotalSeconds:0} seconds unless you delete it.")
            .AddButton(new ToastButton().SetContent("Save").AddArgument("action", "save").AddArgument("rec", _pendingKey))
            .AddButton(new ToastButton().SetContent("Delete").AddArgument("action", "delete").AddArgument("rec", _pendingKey)),
            KeepTag, DateTimeOffset.Now + KeepAfter + TimeSpan.FromSeconds(1));
        if (!shown) { Keep(_pendingKey, auto: true); return; } // no notifications: kept, as when nobody answers
        _keepTimer.Start();
    }

    private void Keep(string key, bool auto)
    {
        if (_pending is not { } r || key != _pendingKey) return;
        _keepTimer.Stop();
        _pending = null;
        Toasts.Remove(KeepTag);
        AppLog.Info("Calls", auto ? "call recording kept (no answer)" : "call recording kept");
        _main.Record.ShowSaved(r);
    }

    private void Delete(string key)
    {
        if (_pending is not { } r || key != _pendingKey) return;
        _keepTimer.Stop();
        _pending = null;
        Toasts.Remove(KeepTag);
        try { File.Delete(r.Path!); }
        catch (Exception ex)
        {
            AppLog.Warn("Calls", "call recording not deleted", ex);
            _main.Toast("The recording wasn't deleted", ex.Message, "warn");
            _main.Record.ShowSaved(r);
            return;
        }
        AppLog.Info("Calls", "call recording deleted");
        _main.Toast("Recording deleted", "Nothing of the call was kept.", "info");
    }

    // ------------------------------------------------------------------ what to record

    /// <summary>The whole screen the call's window is on (a call's own window shrinks, moves and hides while screens are
    /// shared; the screen stays), else the main one.</summary>
    private static ScreenPick ScreenOf(IntPtr window)
    {
        var monitors = ScreenSources.Monitors();
        var on = window != IntPtr.Zero ? MonitorFromWindow(window, 2 /* nearest */) : IntPtr.Zero;
        var m = monitors.FirstOrDefault(x => x.Handle == on) ?? monitors.FirstOrDefault(x => x.Primary) ?? monitors[0];
        return new ScreenPick { Kind = ScreenPick.Kinds.Monitor, Monitor = m.Handle, SourceWidth = m.Bounds.Width, SourceHeight = m.Bounds.Height, Title = m.Name };
    }

    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    public void Dispose()
    {
        _watcher.Dispose();
        Toasts.Remove(CallTag);
    }
}
