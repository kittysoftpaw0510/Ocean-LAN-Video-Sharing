using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
using Ocean.App.Services;
using Ocean.App.ViewModels;
using Ocean.App.Views;
using Ocean.Core;

namespace Ocean.App;

public partial class App : Application
{
    // One Ocean app per device (see SingleInstance). The "show" event is per session: a second launch in the
    // same session brings the running window forward.
    private static readonly string ShowEventName = @"Local\Ocean.App.ShowWindow" + SingleInstance.Scope;

    private SingleInstance? _instance;
    private EventWaitHandle? _showEvent;
    private TrayIcon? _tray;
    private MainWindow? _window;
    private MainViewModel? _vm;
    private bool _exiting;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        AppLog.Start(e.Args);
        AppLog.Info("App", "networking: " + NetworkCompat.Describe());
        DispatcherUnhandledException += OnUnhandled;
        Services.ScreenSources.GuardPopups(); // (tooltips of the board and the bars stay out of a shared screen)
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            AppLog.Warn("App", "background task failed (ignored)", args.Exception.InnerException ?? args.Exception);
            args.SetObserved();
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            AppLog.Error("App", "app crashed", args.ExceptionObject as Exception);

        _instance = new SingleInstance("Ocean.App");
        if (!_instance.IsFirst)
        {
            AppLog.Info("App", _instance.OwnedByOtherUser
                ? "another user already has Ocean open on this PC; exiting"
                : "already running in this session; bringing that window forward and exiting");
            var shown = false;
            if (!_instance.OwnedByOtherUser)
            {
                try { EventWaitHandle.OpenExisting(ShowEventName).Set(); shown = true; } catch { }
            }
            if (!shown)
            {
                // Running in another user's session on this PC; windows cannot cross sessions.
                MessageBox.Show(
                    "Ocean is already open for another user on this PC.\n\n" +
                    "Only one copy of Ocean runs per device. Sharing continues in the background either way; " +
                    "ask that user to close Ocean (tray icon › Exit) if you want to use it here.",
                    "Ocean is already running", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            Shutdown();
            return;
        }
        _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        _ = Task.Run(() =>
        {
            while (_showEvent.WaitOne()) Dispatcher.InvokeAsync(ShowWindow);
        });

        var minimized = e.Args.Contains("--minimized", StringComparer.OrdinalIgnoreCase);
        try
        {
            var (api, status, spawned) = await ServiceConnector.ConnectAsync(null, CancellationToken.None);
            AppLog.Info("App", $"connected to the service: Ocean {status.Version}, {(status.RunningAsService ? "Windows service" : spawned ? "background process started by this app" : "background process")}, " +
                               $"node {status.NodeName} ({status.UserName})");
            _vm = new MainViewModel(api);
            _window = new MainWindow(_vm);
            _vm.Dialogs = _window;
            _tray = new TrayIcon();
            WireTray();
            await _vm.InitializeAsync(status);
            UpdateTray();
            _vm.Calls.ShowPrompt = CallPromptWindow.Open;
            _vm.Calls.Start();
            // chat: a message while the window is away gets Ocean's corner notice; "read" needs the window in front
            _vm.Chat.ShowNotice = ChatNoticeWindow.Open;
            _vm.Chat.ShowWindow = ShowWindow;
            _vm.Chat.ShowChatWindow = peer => ChatWindow.Open(_vm.Chat, peer);
            // Messages from anywhere: the shortcut opens the Messages window (again: puts it away)
            MessagesShortcut.Changed += UpdateTray;
            MessagesShortcut.Start(() => ChatWindow.Toggle(_vm.Chat));
            void active() => _vm.Chat.WindowActive = _window.IsVisible && _window.IsActive && _window.WindowState != WindowState.Minimized;
            _window.Activated += (_, _) => active();
            _window.Deactivated += (_, _) => active();
            _window.IsVisibleChanged += (_, _) => active();
            _window.StateChanged += (_, _) => active();
            _vm.Chat.PropertyChanged += (_, args) => { if (args.PropertyName == nameof(ChatViewModel.Unread)) UpdateTray(); };
            _vm.Peers.CollectionChanged += (_, _) => UpdateTray();
            _vm.PropertyChanged += (_, args) => { if (args.PropertyName is nameof(MainViewModel.TotalNew) or nameof(MainViewModel.SharingPaused) or nameof(MainViewModel.StatusText)) UpdateTray(); };
            if (!minimized) ShowWindow();
            // --page shares|downloads|settings opens a specific page (also used by shortcuts).
            var pageIndex = Array.FindIndex(e.Args, a => a.Equals("--page", StringComparison.OrdinalIgnoreCase));
            if (pageIndex >= 0 && pageIndex + 1 < e.Args.Length) OpenPage(e.Args[pageIndex + 1]);
        }
        catch (Exception ex)
        {
            AppLog.Error("App", "could not start", ex);
            MessageBox.Show(ex.Message, "Ocean could not start", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown();
        }
    }

    private void WireTray()
    {
        if (_tray is null || _vm is null) return;
        _tray.OpenRequested += () => Dispatcher.InvokeAsync(ShowWindow);
        _tray.MessagesRequested += () => Dispatcher.InvokeAsync(() => ChatWindow.Open(_vm.Chat, null));
        _tray.SettingsRequested += () => Dispatcher.InvokeAsync(() => { ShowWindow(); OpenPage("settings"); });
        _tray.ExitRequested += () => Dispatcher.InvokeAsync(() => ExitApp(stopService: false));
        _tray.ExitAndStopRequested += () => Dispatcher.InvokeAsync(() => ExitApp(stopService: true));
        _tray.PauseToggled += _ => Dispatcher.InvokeAsync(() => _vm.TogglePauseCommand.Execute(null));
        // recording from the tray: Ocean's window stays hidden if it is
        _tray.RecordRequested += () => Dispatcher.InvokeAsync(() => _vm.Record.StartCommand.Execute(null));
        _tray.RecordPauseRequested += () => Dispatcher.InvokeAsync(() => _vm.Record.TogglePauseCommand.Execute(null));
        _tray.RecordStopRequested += () => Dispatcher.InvokeAsync(() => _vm.Record.StopCommand.Execute(null));
        _tray.RecordAgainRequested += () => Dispatcher.InvokeAsync(() => _vm.Record.RecordAgainCommand.Execute(null));
        _vm.Record.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(RecordViewModel.IsRecording) or nameof(RecordViewModel.Paused) or nameof(RecordViewModel.ElapsedText) or nameof(RecordViewModel.Saving) or nameof(RecordViewModel.RecordAgainText)) UpdateTray();
        };
        _vm.AccessRequested += req => Dispatcher.InvokeAsync(() => AccessRequestWindow.Show(_vm, req, _window));
    }

    private void OpenPage(string page)
    {
        if (_vm is null) return;
        switch (page.ToLowerInvariant())
        {
            case "shares": _vm.ShowShares(); break;
            case "downloads": _vm.ShowDownloads(); break;
            case "settings": _vm.ShowSettings(); break;
            case "messages": _vm.ShowMessages(); break;
            default: _vm.ShowHome(); break;
        }
    }

    private void UpdateTray()
    {
        if (_tray is null || _vm is null) return;
        var unread = _vm.Chat.Unread;
        _tray.SetBadge(_vm.TotalNew > 0 || unread > 0);
        _tray.SetPaused(_vm.SharingPaused);
        _tray.SetMessages(unread, MessagesShortcut.On && !MessagesShortcut.Taken ? MessagesShortcut.Text : null);
        var rec = _vm.Record;
        _tray.SetRecording(rec.IsRecording && !rec.Saving, rec.Paused, rec.ElapsedText, rec.RecordAgainText);
        _tray.SetText(rec.IsRecording
            ? (rec.Saving ? "Ocean: saving the recording…" : rec.Paused ? $"Ocean: recording paused at {rec.ElapsedText}" : $"Ocean: recording {rec.ElapsedText}")
            : unread > 0 ? $"Ocean: {unread} unread message{(unread == 1 ? "" : "s")}" + (_vm.TotalNew > 0 ? $"  ·  {_vm.TotalNew} new videos" : "")
            : "Ocean: " + _vm.StatusText + (_vm.TotalNew > 0 ? $"  ·  {_vm.TotalNew} new" : ""));
    }

    private void ShowWindow()
    {
        if (_window is null) return;
        if (!_window.IsVisible) _window.Show();
        if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
        _window.Activate();
        _window.Topmost = true; _window.Topmost = false;
    }

    public async void ExitApp(bool stopService)
    {
        if (_exiting) return;
        _exiting = true;
        AppLog.Info("App", stopService ? "exit requested (and stop sharing)" : "exit requested");
        try
        {
            if (stopService && _vm is not null)
            {
                // The installed Windows service keeps running for other users and at boot; "stop sharing"
                // therefore pauses sharing (resume from the tray or the sidebar). A private background
                // process is simply shut down.
                if (_vm.Status?.RunningAsService == true)
                    try { await _vm.Api.PostAsync("/api/sharing/pause?paused=true"); } catch { }
                else
                    try { await _vm.Api.PostAsync("/api/shutdown"); } catch { }
            }
        }
        finally
        {
            _vm?.Shutdown();
            ChatWindow.Current?.Close();
            MessagesShortcut.Stop();
            _window?.ForceClose();
            _tray?.Dispose();
            Shutdown();
        }
    }

    private void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        e.Handled = true;
        AppLog.Error("App", "unhandled error in the window (kept running)", e.Exception);
        _vm?.Toast("Something went wrong", e.Exception.Message, "error");
        Debug.WriteLine(e.Exception);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        AppLog.Info("App", $"exit (code {e.ApplicationExitCode})");
        _vm?.Calls.Dispose();
        MessagesShortcut.Stop();
        _tray?.Dispose();
        _instance?.Dispose();
        base.OnExit(e);
    }
}
