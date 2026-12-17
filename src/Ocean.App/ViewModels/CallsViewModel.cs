using System.Runtime.InteropServices;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Ocean.App.Services;
using Ocean.Core;

namespace Ocean.App.ViewModels;

/// <summary>
/// Calls and their recordings. A call starts (<see cref="CallWatcher"/>): Ocean's own notice (bottom right of the screen,
/// as the main window is usually closed during a call) and a banner on the home page offer to record it; nothing records
/// until the user clicks Record. The recording is the screen the call is on, with what the PC plays and the microphone,
/// and it stops when the call ends; then a notice asks whether to keep it (Save / Delete), and it is kept when nobody
/// answers within <see cref="KeepAfter"/>.
/// </summary>
public sealed partial class CallsViewModel : ObservableObject, IDisposable
{
    public static readonly TimeSpan KeepAfter = TimeSpan.FromSeconds(5);
    /// <summary>The offer's notice goes by itself after this (the home page's banner stays while the call is on).</summary>
    public static readonly TimeSpan OfferFor = TimeSpan.FromSeconds(30);

    private readonly MainViewModel _main;
    private readonly CallWatcher _watcher = new();
    private readonly DispatcherTimer _offerTimer = new() { Interval = OfferFor };
    private readonly DispatcherTimer _keepTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    /// <summary>The call offered (or being recorded).</summary>
    private CallInfo? _call;
    private CallPromptVm? _offer;
    /// <summary>The finished recording waiting for Save / Delete, its notice, and the seconds left until it is kept.</summary>
    private RecordingResult? _pending;
    private CallPromptVm? _keep;
    private string _keepText = "";
    private int _keepLeft;

    public CallsViewModel(MainViewModel main)
    {
        _main = main;
        _offerTimer.Tick += (_, _) => { _offerTimer.Stop(); CloseOffer(); };
        _keepTimer.Tick += (_, _) =>
        {
            if (--_keepLeft <= 0) { Keep(auto: true); return; }
            if (_keep is { } k) k.Detail = KeepDetail();
        };
        _watcher.Started += c => System.Windows.Application.Current?.Dispatcher.BeginInvoke(() => { _calls.Add(c.Id); InCall = true; OnStarted(c); });
        _watcher.Ended += c => System.Windows.Application.Current?.Dispatcher.BeginInvoke(() => { _calls.Remove(c.Id); InCall = _calls.Count > 0; OnEnded(c); });
        // stopped some other way (the recording bar, the tray) while the call goes on: the banner goes with it
        _main.Record.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(RecordViewModel.IsRecording) && !_main.Record.IsRecording && Recording)
            { _call = null; Recording = false; Banner = false; }
            if (e.PropertyName == nameof(RecordViewModel.ElapsedText) && Recording) Elapsed = "  " + _main.Record.ElapsedText;
        };
    }

    /// <summary>
    /// A call is on (whether or not recording it was offered): chat notices wait meanwhile, only the badge counts.
    /// </summary>
    [ObservableProperty] private bool _inCall;
    private readonly HashSet<string> _calls = new();

    /// <summary>Opens a notice (set by the app: <c>CallPromptWindow.Open</c>).</summary>
    public Action<CallPromptVm>? ShowPrompt { get; set; }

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
        CloseOffer();
        var since = c.StartedUtc.ToLocalTime().ToString("t");
        _offer = new CallPromptVm
        {
            Headline = "Record this call?",
            Detail = $"You're in {c.Describe()} (since {since}). Let everyone on the call know before you record.",
            PrimaryLabel = "Record", SecondaryLabel = "Not now",
            Answered = a => { _offerTimer.Stop(); _offer = null; if (a == true) Record(); else if (a == false) NotNow(); },
        };
        ShowPrompt?.Invoke(_offer);
        _offerTimer.Start();
    }

    private void OnEnded(CallInfo c)
    {
        if (_call?.Id != c.Id) return;
        CloseOffer();
        var recorded = Recording;
        _call = null; Recording = false; Banner = false;
        if (recorded && _main.Record.IsRecording) _main.Record.StopForCall(r => AskToKeep(c, r));
    }

    private void CloseOffer()
    {
        _offerTimer.Stop();
        var o = _offer; _offer = null;
        o?.Close();
    }

    // ------------------------------------------------------------------ the buttons

    [RelayCommand]
    private void Record()
    {
        CloseOffer();
        if (_call is not { } c || Recording) return;
        if (!_main.Record.StartForCall(ScreenOf(c.Window))) { Banner = false; return; }
        AppLog.Info("Calls", $"recording {c.Describe()}");
        Recording = true;
        ShowBanner();
    }

    [RelayCommand]
    private void NotNow()
    {
        CloseOffer();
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
        if (_pending is not null) Keep(auto: true); // (one before it, still unanswered: kept)
        if (ShowPrompt is null) { _main.Record.ShowSaved(r); return; }
        _pending = r;
        var length = r.Duration.TotalHours >= 1 ? r.Duration.ToString(@"h\:mm\:ss") : r.Duration.ToString(@"m\:ss");
        _keepText = $"{c.Short}, {length}, {Format.Bytes(r.Bytes)}.";
        _keepLeft = (int)KeepAfter.TotalSeconds;
        _keep = new CallPromptVm
        {
            Headline = "The call ended. Keep the recording?",
            Detail = KeepDetail(),
            PrimaryLabel = "Save", SecondaryLabel = "Delete",
            // (closed with ×: kept, as when nobody answers)
            Answered = a => { _keep = null; if (a == false) Delete(); else Keep(auto: a is null); },
        };
        ShowPrompt(_keep);
        _keepTimer.Start();
    }

    private string KeepDetail() => $"{_keepText} It's saved in {_keepLeft} s unless you delete it.";

    private void Keep(bool auto)
    {
        _keepTimer.Stop();
        var k = _keep; _keep = null; k?.Close();
        if (_pending is not { } r) return;
        _pending = null;
        AppLog.Info("Calls", auto ? "call recording kept (no answer)" : "call recording kept");
        _main.Record.ShowSaved(r);
    }

    private void Delete()
    {
        _keepTimer.Stop();
        var k = _keep; _keep = null; k?.Close();
        if (_pending is not { } r) return;
        _pending = null;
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
        CloseOffer();
        // (a recording still waiting for Save / Delete stays on disk: kept)
    }
}

/// <summary>One of Ocean's notices about a call: a headline, a line, two buttons (and × to close).</summary>
public sealed partial class CallPromptVm : ObservableObject
{
    private bool _done;
    public string Headline { get; init; } = "";
    [ObservableProperty] private string _detail = "";
    public string PrimaryLabel { get; init; } = "";
    public string SecondaryLabel { get; init; } = "";
    /// <summary>The answer: true the primary button, false the other, null closed with ×. Not called for <see cref="Close"/>.</summary>
    public Action<bool?>? Answered { get; init; }
    /// <summary>The window goes.</summary>
    public event Action? CloseRequested;

    public void Answer(bool? primary)
    {
        if (_done) return;
        _done = true;
        CloseRequested?.Invoke();
        Answered?.Invoke(primary);
    }

    public void Close()
    {
        if (_done) return;
        _done = true;
        CloseRequested?.Invoke();
    }
}
