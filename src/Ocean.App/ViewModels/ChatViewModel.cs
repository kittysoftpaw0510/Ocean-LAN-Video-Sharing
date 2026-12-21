using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Ocean.App.Services;
using Ocean.Core;
using Ocean.Core.Media;
using Ocean.Core.Protocol;

namespace Ocean.App.ViewModels;

/// <summary>
/// Chat with the other PCs (see the service's Social.Chat): the conversations (Library › Messages), the one docked
/// beside the page (Message on a node), unread counts for the sidebar and the tray, and the corner notice while the
/// window is away. The service keeps the messages; this only shows them.
/// </summary>
public sealed partial class ChatViewModel : ObservableObject
{
    private readonly MainViewModel _main;
    private readonly Dictionary<string, ChatConversationVm> _convs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ChatThreadVm> _threads = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ChatNoticeVm> _notices = new(StringComparer.Ordinal);
    private CancellationTokenSource? _reloadDebounce;

    /// <summary>Conversations with something in them (and the one just started): the pinned ones first (pinned last on top), then the others newest first.</summary>
    public ObservableCollection<ChatConversationVm> Conversations { get; } = new();
    public ObservableCollection<PeerVm> Peers => _main.Peers;
    public bool IsEmpty => Conversations.Count == 0;
    /// <summary>"No conversations yet": not while searching (what's found says it).</summary>
    public bool ShowEmpty => IsEmpty && !Searching;

    /// <summary>Messages from others not read yet, all conversations together.</summary>
    [ObservableProperty] private int _unread;
    /// <summary>The conversation docked to the right of the page (null: none).</summary>
    [ObservableProperty] private ChatThreadVm? _docked;
    /// <summary>The Messages page's choice.</summary>
    [ObservableProperty] private ChatConversationVm? _selectedConversation;
    [ObservableProperty] private ChatThreadVm? _selected;
    /// <summary>Ocean's window is shown and in front (set by the app).</summary>
    [ObservableProperty] private bool _windowActive;

    /// <summary>The conversation the Messages window shows (null: none, or its list only, when it is narrow).</summary>
    [ObservableProperty] private ChatThreadVm? _windowThread;
    /// <summary>The Messages window is open (set by it).</summary>
    [ObservableProperty] private bool _chatWindowOpen;
    /// <summary>The Messages window is shown and in front (set by it).</summary>
    [ObservableProperty] private bool _chatWindowActive;
    /// <summary>The conversation the Messages window showed last: where it opens again.</summary>
    private string? _lastWindowPeer;

    /// <summary>Docked beside the page; not on the Messages page (it is there already), not over a video played full screen.</summary>
    public bool ShowDock => Docked is not null && _main.Nav != "messages" && !_main.Player.IsFullscreen;

    /// <summary>Opens a corner notice (set by the app: <c>ChatNoticeWindow.Open</c>).</summary>
    public Action<ChatNoticeVm>? ShowNotice { get; set; }
    /// <summary>Brings Ocean's window forward (set by the app).</summary>
    public Action? ShowWindow { get; set; }

    /// <summary>The viewer over the Messages window (ChatWindow): a picture clicked there opens there, not behind it in Ocean's window.</summary>
    public ViewerViewModel WindowViewer { get; } = new();
    /// <summary>Opens the Messages window, or brings it forward, at a conversation or where it chooses (set by the app).</summary>
    public Action<string?>? ShowChatWindow { get; set; }
    /// <summary>A short word in the Messages window, while it is in front (Ocean's own notices show in its window).</summary>
    public event Action<string, string>? WindowSays;

    public ChatViewModel(MainViewModel main)
    {
        _main = main;
        Conversations.CollectionChanged += (_, _) => { OnPropertyChanged(nameof(IsEmpty)); OnPropertyChanged(nameof(ShowEmpty)); };
        _main.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(MainViewModel.Nav)) return;
            OnPropertyChanged(nameof(ShowDock));
            MarkVisibleRead();
        };
        _main.Player.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(PlayerViewModel.IsFullscreen)) OnPropertyChanged(nameof(ShowDock)); };
        // a file's card shows its download; a screen's card whether my sharing still runs
        _main.DownloadsVm.Jobs.CollectionChanged += (_, _) => { foreach (var m in Loaded().Where(m => m.HasFile && !m.Mine)) m.RefreshFile(); };
        _main.Screen.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ScreenViewModel.Mine)) foreach (var m in Loaded().Where(m => m.HasScreen && m.Mine)) m.RefreshScreen();
        };
    }

    /// <summary>The messages of every conversation opened so far.</summary>
    private IEnumerable<ChatMessageVm> Loaded() => _threads.Values.SelectMany(t => t.Messages).ToList();

    // ------------------------------------------------------------------ loading

    public async Task LoadAsync()
    {
        try
        {
            var list = await _main.Api.GetAsync<List<ChatConversationDto>>("/api/chat") ?? new();
            var keep = new HashSet<string>(StringComparer.Ordinal);
            foreach (var dto in list)
            {
                var conv = Conv(dto.PeerId, dto.Name);
                conv.Apply(dto);
                keep.Add(dto.PeerId);
            }
            // pinned: listed even when empty on the service (started, never written in)
            foreach (var id in ChatPrefs.Pinned()) if (keep.Add(id)) Conv(id);
            // gone on the service (deleted, or the service was reset): out of the list, unless it's the one open
            foreach (var c in Conversations.Where(c => !keep.Contains(c.PeerId) && c != SelectedConversation && c.PeerId != Docked?.PeerId && c.PeerId != WindowThread?.PeerId).ToList())
                Conversations.Remove(c);
            var sorted = _convs.Values.Where(c => keep.Contains(c.PeerId) || Conversations.Contains(c))
                .OrderBy(c => c.Pinned ? 0 : 1).ThenBy(c => ChatPrefs.PinRank(c.PeerId)).ThenByDescending(c => c.LastAt).ToList();
            for (var i = 0; i < sorted.Count; i++)
            {
                var at = Conversations.IndexOf(sorted[i]);
                if (at < 0) Conversations.Insert(i, sorted[i]);
                else if (at != i) Conversations.Move(at, i);
            }
            Unread = list.Sum(c => c.Unread);
            ApplyToPeers();
            foreach (var t in _threads.Values) if (t.Loaded) await t.ReloadAsync();
            MarkVisibleRead();
        }
        catch (Exception ex) { AppLog.Warn("Chat", "couldn't load the conversations", ex); }
    }

    /// <summary>States change in bursts (a PC back online delivers everything that waited): one list read for all.</summary>
    private void ScheduleReload()
    {
        _reloadDebounce?.Cancel();
        var cts = _reloadDebounce = new CancellationTokenSource();
        _ = Task.Delay(700, cts.Token).ContinueWith(t =>
        {
            if (!t.IsCanceled) Application.Current?.Dispatcher.InvokeAsync(ReloadListAsync);
        }, TaskScheduler.Default);
    }

    private async Task ReloadListAsync()
    {
        try
        {
            var list = await _main.Api.GetAsync<List<ChatConversationDto>>("/api/chat") ?? new();
            foreach (var dto in list) if (_convs.TryGetValue(dto.PeerId, out var c)) c.Apply(dto);
            Unread = list.Sum(c => c.Unread);
            ApplyToPeers();
        }
        catch { }
    }

    /// <summary>The sidebar's speech badges and each conversation's node (name, online), after the node list changed.</summary>
    public void ApplyToPeers()
    {
        foreach (var p in _main.Peers)
        {
            var conv = _convs.GetValueOrDefault(p.Id);
            p.ChatUnread = conv?.Unread ?? 0;
            conv?.SetPeer(p);
        }
        foreach (var c in _convs.Values)
            if (c.Peer is { } had && !_main.Peers.Contains(had)) c.SetPeer(null);
    }

    // ------------------------------------------------------------------ events from the service

    public void Handle(string type, string data)
    {
        var e = Json.Deserialize<ChatEventDto>(data);
        if (e is null) return;
        switch (type)
        {
            case "chat":
                if (e.Message is { } m) OnMessage(e, m);
                break;
            case "chatState":
                if (_threads.TryGetValue(e.PeerId, out var t) && e.Ids is { } ids) t.ApplyState(ids, e.State ?? "", e.Reason);
                ScheduleReload();
                break;
            case "chatRead":
                Unread = e.Unread;
                if (_convs.TryGetValue(e.PeerId, out var read)) read.Unread = 0;
                if (_threads.TryGetValue(e.PeerId, out var rt)) rt.MarkAllRead();
                ApplyToPeers();
                break;
            case "chatCleared":
                Cleared(e.PeerId);
                Unread = e.Unread;
                ApplyToPeers();
                break;
            case "chatUpdate":
                // a reaction (mine from the other window, or theirs): on the message, wherever it is in the conversation
                if (e.Message is { } um && _threads.TryGetValue(e.PeerId, out var ut)) ut.Update(um);
                break;
            case "chatRemoved":
                // mine that waited, taken back (here or from the other window): gone, and the list's counts again
                if (_threads.TryGetValue(e.PeerId, out var gt) && e.Ids is { } gone) gt.Remove(gone);
                ScheduleReload();
                break;
            case "chatTyping":
                if (_threads.TryGetValue(e.PeerId, out var tt)) tt.ShowTyping();
                if (_convs.TryGetValue(e.PeerId, out var tc)) tc.ShowTyping();
                break;
        }
    }

    private void OnMessage(ChatEventDto e, ChatMessageDto m)
    {
        var conv = Conv(e.PeerId, e.Name);
        conv.SetLast(m);
        if (!m.Mine && !m.Read) conv.Unread++;
        else if (m.Mine && m.State == ChatStates.Waiting) conv.Waiting++;
        conv.StopTyping();
        ToTop(conv);
        Unread = e.Unread;
        if (_threads.TryGetValue(e.PeerId, out var t)) t.Upsert(m);
        ApplyToPeers();
        if (m.Mine) return;
        if (IsVisible(e.PeerId)) { _ = MarkReadAsync(conv); return; }
        Notify(conv, m);
    }

    // ------------------------------------------------------------------ reading, notices

    private bool IsVisible(string peerId) =>
        (WindowActive && ((ShowDock && Docked!.PeerId == peerId) || (_main.Nav == "messages" && Selected?.PeerId == peerId)))
        || (ChatWindowActive && WindowThread?.PeerId == peerId);

    /// <summary>What can be seen now counts as read (the other PC is told if read receipts are on).</summary>
    private void MarkVisibleRead()
    {
        foreach (var c in _convs.Values.Where(c => c.Unread > 0 && IsVisible(c.PeerId)).ToList()) _ = MarkReadAsync(c);
        if (ShowDock) CloseNotice(Docked!.PeerId);
        if (_main.Nav == "messages" && Selected is { } s) CloseNotice(s.PeerId);
        if (ChatWindowActive && WindowThread is { } w) CloseNotice(w.PeerId);
    }

    private async Task MarkReadAsync(ChatConversationVm conv)
    {
        var had = conv.Unread;
        conv.Unread = 0;
        Unread = Math.Max(0, Unread - had);
        ApplyToPeers();
        CloseNotice(conv.PeerId);
        try { await _main.Api.PostAsync($"/api/chat/{conv.PeerId}/read"); } catch { /* the next visit marks it */ }
    }

    private void Notify(ChatConversationVm conv, ChatMessageDto m)
    {
        if (conv.Muted) return;
        if (_main.Calls.InCall) return; // the badge counts; nothing pops up over a call
        var text = Preview(m);
        if (WindowActive)
        {
            // a sticker (one this app has): moving, in the toast's corner, instead of its name
            var sticker = Stickers.Find(m.Sticker) is not null ? m.Sticker : null;
            _main.Toast(conv.Name, sticker is null ? text : "Sent a sticker", "info", () => Open(conv.PeerId), sticker);
            return;
        }
        // in the Messages window: its list (or its back arrow) shows it waiting; nothing pops up over it
        if (ChatWindowActive) return;
        if (_notices.TryGetValue(conv.PeerId, out var open)) { open.Add(m); return; }
        var n = new ChatNoticeVm(this, conv, m);
        _notices[conv.PeerId] = n;
        n.Closed += () => { if (_notices.TryGetValue(conv.PeerId, out var x) && x == n) _notices.Remove(conv.PeerId); };
        ShowNotice?.Invoke(n);
    }

    private void CloseNotice(string peerId)
    {
        if (_notices.TryGetValue(peerId, out var n)) n.Close();
    }

    public static string Preview(ChatMessageDto m)
    {
        var text = m.Text.ReplaceLineEndings(" ");
        var card = m.Video is { } v ? (v.AtSeconds is { } at ? $"▶ {Format.Duration(TimeSpan.FromSeconds(at))} in {v.Name}" : $"▶ {v.Name}")
            : m.File is { } f ? $"{FileWord(f)}: {f.Name}"
            : m.Screen is { } s ? (m.Mine ? "Shared my screen" : "Shares their screen") + (s.Title.Length > 0 ? $": {s.Title}" : "")
            : m.Sticker is { } st ? ("Sticker " + Stickers.EmojiOf(st)).TrimEnd()
            : null;
        if (card is not null) text = text.Length > 0 ? $"{card}  ·  {text}" : card;
        return text.Length > 160 ? text[..160].TrimEnd() + "…" : text;
    }

    partial void OnWindowActiveChanged(bool value) { if (value) MarkVisibleRead(); }
    partial void OnChatWindowActiveChanged(bool value) { if (value) MarkVisibleRead(); }

    partial void OnWindowThreadChanged(ChatThreadVm? value)
    {
        if (value is not null)
        {
            _lastWindowPeer = value.PeerId;
            if (!Conversations.Contains(value.Conversation)) ToTop(value.Conversation);
            _ = value.EnsureLoadedAsync();
        }
        MarkVisibleRead();
    }

    partial void OnDockedChanged(ChatThreadVm? value)
    {
        OnPropertyChanged(nameof(ShowDock));
        if (value is not null) _ = value.EnsureLoadedAsync();
        MarkVisibleRead();
    }

    partial void OnSelectedConversationChanged(ChatConversationVm? value)
    {
        var t = value is null ? null : Thread(value.PeerId);
        if (Selected != t) Selected = t;
    }

    partial void OnSelectedChanged(ChatThreadVm? value)
    {
        if (value is not null)
        {
            if (SelectedConversation != value.Conversation) SelectedConversation = value.Conversation;
            _ = value.EnsureLoadedAsync();
        }
        MarkVisibleRead();
    }

    // ------------------------------------------------------------------ opening

    private ChatConversationVm Conv(string peerId, string? name = null)
    {
        if (!_convs.TryGetValue(peerId, out var c))
        {
            var peer = _main.Peers.FirstOrDefault(p => p.Id == peerId);
            _convs[peerId] = c = new ChatConversationVm(peerId, name is { Length: > 0 } ? name : peer?.Label ?? ShortId(peerId), ChatPrefs.IsMuted(peerId), ChatPrefs.IsPinned(peerId));
            c.SetPeer(peer);
        }
        else if (name is { Length: > 0 }) c.Name = name;
        return c;
    }

    private static string ShortId(string id) => id.Length > 8 ? id[..8] : id;

    /// <summary>How the other person of a conversation is called.</summary>
    public string LabelOf(string peerId) => Conv(peerId).Label;

    /// <summary>What a file in a message is called in a line of it: a picture or a video shown by its preview, else a file.</summary>
    public static string FileWord(ChatFileDto f) => f.Preview is null ? "File" : f.Kind == MediaKinds.Image ? "Picture" : f.Kind == MediaKinds.Video ? "Video" : "File";

    /// <summary>
    /// A picture or a video of a message, clicked: the viewer over the window it was clicked in (Ocean's, or the Messages
    /// window; ←/→ through the conversation's pictures), a video in Ocean's player (its window brought forward when the
    /// click was in the Messages window). Theirs that isn't here is downloaded first (the viewer shows its preview meanwhile).
    /// </summary>
    public void OpenMedia(ChatMessageVm m)
    {
        if (m.File is not { } f || !m.HasMedia) return;
        var inWindow = ChatWindowActive;
        var viewer = inWindow ? WindowViewer : _main.Viewer;
        if (m.IsVideoFile)
        {
            void Play(string path)
            {
                if (inWindow) ShowWindow?.Invoke();
                _main.Player.OpenFile(path, f.Name, MediaSubtitle(m));
            }
            if (m.LocalFile is { } here) { Play(here); return; }
            viewer.OpenImages(new[] { MediaEntry(m) with { Play = Play } }, 0);
            return;
        }
        var pictures = (_threads.TryGetValue(m.PeerId, out var t) ? t.Messages.Where(x => x.HasMedia && !x.IsVideoFile).ToList() : new List<ChatMessageVm>());
        if (!pictures.Contains(m)) pictures = new List<ChatMessageVm> { m };
        viewer.OpenImages(pictures.Select(MediaEntry).ToList(), pictures.IndexOf(m));
    }

    private string MediaSubtitle(ChatMessageVm m) =>
        $"{(m.Mine ? "You" : LabelOf(m.PeerId))}  ·  {m.SentAt.ToLocalTime():g}" + (m.File is { } f ? $"  ·  {Format.Bytes(f.Size)}" : "");

    /// <summary>A picture of a message for the viewer: from its file when it's here, else once downloaded (never fetched ahead).</summary>
    private ViewerEntry MediaEntry(ChatMessageVm m)
    {
        var here = m.LocalFile;
        return new ViewerEntry(m.FileName, here ?? "chat:" + m.PeerId + "/" + m.Id, Local: true, MediaSubtitle(m), MediaKinds.Image,
            Preview: () => m.MediaPreview, Arrive: here is null ? m.ArriveAsync : null, Reveal: () => m.RevealFileCommand.Execute(null));
    }

    public ChatThreadVm Thread(string peerId)
    {
        if (!_threads.TryGetValue(peerId, out var t)) _threads[peerId] = t = new ChatThreadVm(_main, this, Conv(peerId));
        return t;
    }

    /// <summary>
    /// The conversation with <paramref name="peerId"/>, where it is seen best: chosen on the Messages page when that is
    /// the page, else docked beside whatever page is open (a node's videos, the player...). The cursor goes to the box.
    /// </summary>
    public void Open(string peerId)
    {
        var t = Thread(peerId);
        if (_main.Nav == "messages")
        {
            if (!Conversations.Contains(t.Conversation)) ToTop(t.Conversation);
            SelectedConversation = t.Conversation;
        }
        else Docked = t;
        _ = t.EnsureLoadedAsync();
        t.RequestFocus();
        MarkVisibleRead();
    }

    [RelayCommand] private void MessagePeer(PeerVm? peer) { if (peer is not null) Open(peer.Id); }

    [RelayCommand]
    private void NewConversation(PeerVm? peer)
    {
        if (peer is null) return;
        Open(peer.Id);
    }

    [RelayCommand] private void CloseDock() => Docked = null;

    /// <summary>
    /// Where the Messages window opens when it isn't told: the one conversation with something unread; with several,
    /// the list (to choose); else the conversation it showed last (null: its list).
    /// </summary>
    public ChatThreadVm? WindowStart()
    {
        var unread = Conversations.Where(c => c.Unread > 0).ToList();
        if (unread.Count == 1) return Thread(unread[0].PeerId);
        if (unread.Count > 1) return null;
        return _lastWindowPeer is { } p && _convs.ContainsKey(p) ? Thread(p) : null;
    }

    /// <summary>Messages, in a window of their own: at the conversation chosen on the Messages page (if one is).</summary>
    [RelayCommand]
    private void OpenWindow() => ShowChatWindow?.Invoke(_main.Nav == "messages" ? Selected?.PeerId : null);

    /// <summary>A conversation docked beside a page goes to the Messages window instead (the page gets its room back).</summary>
    [RelayCommand]
    private void PopOut(ChatThreadVm? thread)
    {
        if (thread is null) return;
        if (Docked == thread) Docked = null;
        ShowChatWindow?.Invoke(thread.PeerId);
    }

    /// <summary>A short word to the reader where they are: the Messages window when it is in front, else Ocean's notices.</summary>
    private void Say(string title, string text, string kind, Action? onClick = null)
    {
        if (ChatWindowActive && !WindowActive && WindowSays is not null) WindowSays(title, text);
        else _main.Toast(title, text, kind, onClick);
    }

    /// <summary>Something that went wrong, said where the reader is (the Messages window, or Ocean's notices).</summary>
    public void Fail(string title, Exception ex)
    {
        if (ApiClient.IsServiceUnreachable(ex)) { _main.Error(title, ex); return; }
        AppLog.Warn("Chat", title, ex);
        Say(title, ex.Message, "error");
    }

    // ------------------------------------------------------------------ stickers people made (Services.Stickers)

    /// <summary>A sticker made from a picture or a GIF the user picks, one of mine now. True when one was added.</summary>
    /// <summary>
    /// Stickers of mine made from pictures or GIFs picked (one or many at a time): true if any was added. A picture
    /// that can't be one is told and the others still go; the service refusing one (mine are full) stops there.
    /// </summary>
    public async Task<bool> MakeStickerAsync()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Make stickers from pictures or GIFs (pick one or several)", Filter = StickerMaker.Filter, CheckFileExists = true, Multiselect = true,
        };
        // (over the window it was asked from: Ocean's, or the Messages window)
        var owner = Application.Current?.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive) ?? Application.Current?.MainWindow;
        if (dlg.ShowDialog(owner) != true || dlg.FileNames.Length == 0) return false;
        var paths = dlg.FileNames;
        if (paths.Length > 1) Say($"Making {paths.Length} stickers…", "They show under My stickers when they're ready.", "info");
        var added = 0;
        var couldnt = new List<string>();
        string? stopped = null;
        foreach (var path in paths)
        {
            var name = System.IO.Path.GetFileNameWithoutExtension(path);
            var (file, error) = await StickerMaker.MakeAsync(path);
            if (file is null) { couldnt.Add($"“{System.IO.Path.GetFileName(path)}”" + (string.IsNullOrEmpty(error) ? "" : $": {error}")); continue; }
            try { if (await Stickers.AddAsync(file, name, refresh: paths.Length == 1) is not null) added++; }
            catch (Exception ex)
            {
                AppLog.Warn("Chat", $"couldn't add the sticker {name}", ex);
                stopped = ex.Message;
                break;
            }
        }
        if (paths.Length > 1 && added > 0) { try { await Stickers.RefreshMineAsync(); } catch (Exception ex) { AppLog.Warn("Chat", "couldn't read my stickers", ex); } }

        // one picked: as before (only a failure is told); several: how it went
        if (paths.Length == 1)
        {
            if (couldnt.Count > 0) Say("Couldn't make a sticker of it", couldnt[0], "error");
            else if (stopped is not null) Say("Couldn't add the sticker", stopped, "error");
            return added > 0;
        }
        var left = paths.Length - added - couldnt.Count;
        var notes = new List<string>();
        if (couldnt.Count > 0) notes.Add((couldnt.Count == 1 ? "Couldn't make one: " : $"Couldn't make {couldnt.Count}: ") + string.Join("; ", couldnt.Take(4)) + (couldnt.Count > 4 ? "; …" : ""));
        if (stopped is not null) notes.Add($"Stopped with {left} still to add: {stopped}");
        var title = added == paths.Length ? $"Added {added} stickers" : added == 0 ? "Couldn't add the stickers" : $"Added {added} of {paths.Length} stickers";
        Say(title, notes.Count > 0 ? string.Join("  ", notes) : "They're in the sticker picker, under My stickers.", added == 0 ? "error" : notes.Count > 0 ? "warn" : "info");
        return added > 0;
    }

    /// <summary>One a message shows becomes one of mine, to send.</summary>
    public async Task KeepStickerAsync(string id)
    {
        try
        {
            await Stickers.KeepAsync(id);
            Say("Added to your stickers", "It's in the sticker picker, under My stickers.", "info");
        }
        catch (Exception ex) { Fail("Couldn't add the sticker", ex); }
    }

    /// <summary>No longer one of mine (messages still show it).</summary>
    public async Task RemoveStickerAsync(string id)
    {
        try { await Stickers.RemoveAsync(id); }
        catch (Exception ex) { Fail("Couldn't remove the sticker", ex); }
    }

    /// <summary>Ocean's window, forward: what was asked from the Messages window (a video, someone's page) opens there.</summary>
    public void BringOceanForward() { if (!WindowActive) ShowWindow?.Invoke(); }

    /// <summary>From the Messages window: Ocean's window, on its Messages page, at the conversation the window shows (if one is).</summary>
    [RelayCommand]
    private void OpenInOcean()
    {
        ShowWindow?.Invoke();
        _main.ShowMessages();
        if (WindowThread is { } t) Open(t.PeerId);
    }

    /// <summary>The docked conversation, on the Messages page instead (more room, every conversation beside it).</summary>
    [RelayCommand]
    private void OpenInMessages()
    {
        var t = Docked;
        Docked = null;
        _main.ShowMessages();
        if (t is not null) Open(t.PeerId);
    }

    /// <summary>A video of <paramref name="ownerId"/>'s (mine too), or a moment of it, as a message carries it.</summary>
    public static ChatVideoDto VideoOf(string ownerId, ItemDto dto, double? at) => new()
    {
        OwnerId = ownerId, ItemId = dto.Id, Name = dto.Name, Size = dto.Size, DurationMs = dto.DurationMs,
        AtSeconds = at is { } s ? Math.Max(0, Math.Round(s)) : null,
    };

    /// <summary>The video goes into the box of the conversation with <paramref name="toPeerId"/>, which opens, to send with a few words or as it is.</summary>
    public void Attach(string toPeerId, ChatVideoDto video)
    {
        Thread(toPeerId).Attachment = video;
        Open(toPeerId);
    }

    /// <summary>One person a video can be sent to (the "Send in a message" list).</summary>
    public sealed record Recipient(string PeerId, string Text, bool Online, int Group);

    /// <summary>
    /// Whom a video can go to, in the order a menu lists them: the conversation open now and the video's owner first,
    /// then the conversations (newest first), then everyone else on the network (online first). Never this PC.
    /// </summary>
    public List<Recipient> Recipients(string? ownerId)
    {
        var me = _main.Status?.NodeId;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var list = new List<Recipient>();
        void Add(string id, string label, bool online, int group, string? note = null)
        {
            if (id == me || !seen.Add(id)) return;
            var text = label + (note is null ? "" : "  ·  " + note) + (online ? "" : "  ·  offline");
            list.Add(new Recipient(id, text, online, group));
        }
        var open = _main.Nav == "messages" ? Selected : ShowDock ? Docked : null;
        if (open is not null) Add(open.PeerId, open.Conversation.Label, open.Conversation.Online, 0, "open now");
        if (ownerId is not null && ownerId != me)
        {
            var owner = _main.Peers.FirstOrDefault(p => p.Id == ownerId);
            if (owner is not null) Add(owner.Id, owner.Label, owner.Online, 0, "it's theirs");
        }
        foreach (var c in Conversations) Add(c.PeerId, c.Label, c.Online, 1);
        foreach (var p in _main.Peers.OrderByDescending(p => p.Online).ThenBy(p => p.Label, StringComparer.CurrentCultureIgnoreCase))
            Add(p.Id, p.Label, p.Online, 2);
        return list;
    }

    /// <summary>Plays a video from a message: from the PC that shares it (or from my shares), at its moment if it has one.</summary>
    public async Task PlayAsync(ChatVideoDto v)
    {
        var at = v.AtSeconds ?? 0;
        try
        {
            if (v.OwnerId == _main.Status?.NodeId)
            {
                foreach (var share in _main.SharesVm.Shares.ToList())
                {
                    var items = await _main.Api.GetAsync<List<LocalItemDto>>($"/api/shares/{share.Id}/items") ?? new();
                    if (items.FirstOrDefault(i => i.Id == v.ItemId) is not { } mine) continue;
                    var local = new LocalItemVm(mine, _ => Task.FromResult<BitmapImage?>(null));
                    BringOceanForward();
                    if (local.IsPlayable) _main.Player.OpenLocal(local, share.Name, at);
                    else _main.OpenLocalItem(local, share.Name);
                    return;
                }
                Say("Not shared anymore", $"“{v.Name}” is no longer in your shares.", "warn");
                return;
            }
            var peer = _main.Peers.FirstOrDefault(p => p.Id == v.OwnerId);
            if (peer is null || !peer.Online)
            {
                Say($"{peer?.Label ?? "That PC"} is offline", $"“{v.Name}” plays from their PC: try again when it's back online.", "warn");
                return;
            }
            var cat = await _main.Api.GetAsync<CatalogDto>($"/api/peers/{peer.Id}/catalog");
            var shareOf = cat?.Shares.FirstOrDefault(s => s.Items.Any(i => i.Id == v.ItemId));
            var dto = shareOf?.Items.First(i => i.Id == v.ItemId);
            if (shareOf is null || dto is null)
            {
                Say("Not shared anymore", $"“{v.Name}” is no longer in {peer.Label}'s shares.", "warn", () => { BringOceanForward(); _main.SelectPeer(peer); });
                return;
            }
            BringOceanForward();
            if (dto.Lock is not null && !dto.Unlocked)
            {
                _main.SelectPeer(peer);
                _main.Toast("Unlock to watch", $"“{v.Name}” is protected. Unlock it here, then press Play.", "info");
                return;
            }
            _main.OpenItem(new ItemVm(dto, peer.Id, shareOf.Name, null), peer, null, at);
        }
        catch (Exception ex) { AppLog.Warn("Chat", $"couldn't open {v.Name}", ex); Say($"Couldn't open “{v.Name}”", ex.Message, "error"); }
    }

    /// <summary>Forgets a conversation on this PC (theirs keeps its copy): it leaves the list.</summary>
    public async Task DeleteAsync(ChatConversationVm conv)
    {
        var name = conv.Label;
        if (!await _main.Dialogs.ConfirmAsync("Delete this conversation?",
                $"Your messages with {name} are removed from this PC and the conversation leaves the list. {name} keeps their copy." + NotSentNote(conv),
                "Delete", danger: true)) return;
        try { await _main.Api.DeleteAsync($"/api/chat/{conv.PeerId}"); }
        catch (ApiException ex) when (ex.StatusCode == 404) { }
        catch (Exception ex) { _main.Error("Couldn't delete the conversation", ex); return; }
        if (Docked?.Conversation == conv) Docked = null;
        if (SelectedConversation == conv) SelectedConversation = null;
        if (WindowThread?.Conversation == conv) WindowThread = null;
        Conversations.Remove(conv);
        _threads.Remove(conv.PeerId);
        _convs.Remove(conv.PeerId);
        if (conv.Pinned) ChatPrefs.SetPinned(conv.PeerId, false);
        CloseNotice(conv.PeerId);
        ApplyToPeers();
    }

    /// <summary>Empties a conversation on this PC: the person stays in the list, the messages go (theirs keeps its copy).</summary>
    public async Task ClearAsync(ChatConversationVm conv)
    {
        var name = conv.Label;
        if (!await _main.Dialogs.ConfirmAsync("Clear the messages?",
                $"Every message with {name} is removed from this PC; the conversation stays, empty. {name} keeps their copy." + NotSentNote(conv),
                "Clear", danger: true)) return;
        try { await _main.Api.PostAsync($"/api/chat/{conv.PeerId}/clear"); }
        catch (ApiException ex) when (ex.StatusCode == 404) { }
        catch (Exception ex) { _main.Error("Couldn't clear the conversation", ex); return; }
        Cleared(conv.PeerId);
        ApplyToPeers();
    }

    private static string NotSentNote(ChatConversationVm conv) => conv.Waiting switch
    {
        0 => "",
        1 => "\n\n1 message of yours is still waiting for them: it won't be sent.",
        var n => $"\n\n{n} messages of yours are still waiting for them: they won't be sent.",
    };

    /// <summary>The service emptied it (here, or from the event): the list entry and an open conversation follow.</summary>
    private void Cleared(string peerId)
    {
        if (_convs.TryGetValue(peerId, out var c))
        {
            Unread = Math.Max(0, Unread - c.Unread);
            c.Unread = 0; c.Waiting = 0; c.Preview = "";
        }
        if (_threads.TryGetValue(peerId, out var t)) t.ClearAll();
        CloseNotice(peerId);
    }

    /// <summary>From a conversation's menu: where it was asked, the Messages window or Ocean's Messages page.</summary>
    [RelayCommand]
    private void OpenConversation(ChatConversationVm? conv)
    {
        if (conv is null) return;
        if (ChatWindowActive) ShowChatWindow?.Invoke(conv.PeerId);
        else Open(conv.PeerId);
    }

    [RelayCommand] private void OpenConversationInWindow(ChatConversationVm? conv) { if (conv is not null) ShowChatWindow?.Invoke(conv.PeerId); }

    [RelayCommand]
    private void ShowConversationPeer(ChatConversationVm? conv)
    {
        if (conv?.Peer is not { } p) return;
        BringOceanForward();
        _main.SelectPeer(p);
    }

    [RelayCommand] private void MarkConversationRead(ChatConversationVm? conv) { if (conv is { Unread: > 0 }) _ = MarkReadAsync(conv); }

    [RelayCommand] private Task ClearConversation(ChatConversationVm? conv) => conv is null ? Task.CompletedTask : ClearAsync(conv);
    [RelayCommand] private Task DeleteConversation(ChatConversationVm? conv) => conv is null ? Task.CompletedTask : DeleteAsync(conv);
    [RelayCommand] private void ToggleMuteConversation(ChatConversationVm? conv) { if (conv is not null) SetMuted(conv, !conv.Muted); }

    public void SetMuted(ChatConversationVm conv, bool muted)
    {
        conv.Muted = muted;
        ChatPrefs.SetMuted(conv.PeerId, muted);
        if (muted) CloseNotice(conv.PeerId);
    }

    // ------------------------------------------------------------------ search: the box on top, on the Messages page

    /// <summary>The words searched for (the box on top, while the Messages page shows; "": the list, not a search).</summary>
    [ObservableProperty] private string _query = "";
    /// <summary>"Searching…", "Nothing matches", a failure; "" over results.</summary>
    [ObservableProperty] private string _searchSummary = "";
    /// <summary>What a search found, in place of the list: headers (<see cref="ChatSearchHeader"/>), conversations by their name, then messages (<see cref="ChatHitVm"/>), newest first.</summary>
    public ObservableCollection<object> SearchResults { get; } = new();
    public bool Searching => Query.Trim().Length > 0;
    private CancellationTokenSource? _searchCts;

    partial void OnQueryChanged(string value)
    {
        OnPropertyChanged(nameof(Searching));
        OnPropertyChanged(nameof(ShowEmpty));
        _searchCts?.Cancel();
        var query = value.Trim();
        if (query.Length == 0) { SearchResults.Clear(); SearchSummary = ""; return; }
        var cts = _searchCts = new CancellationTokenSource();
        SearchSummary = "Searching…";
        _ = SearchAsync(query, cts.Token);
    }

    private async Task SearchAsync(string query, CancellationToken ct)
    {
        try
        {
            await Task.Delay(250, ct); // (typing: once it pauses)
            var hits = await _main.Api.GetAsync<List<ChatSearchHitDto>>($"/api/chat/search?q={Uri.EscapeDataString(query)}&limit={ChatSearch.MaxHits}") ?? new();
            if (ct.IsCancellationRequested) return;
            var words = ChatSearch.Words(query);
            var named = Conversations.Where(c => ChatSearch.HasAll(c.Label, words)).ToList();
            SearchResults.Clear();
            if (named.Count > 0)
            {
                SearchResults.Add(new ChatSearchHeader("Conversations"));
                foreach (var c in named) SearchResults.Add(c);
            }
            if (hits.Count > 0)
            {
                SearchResults.Add(new ChatSearchHeader(hits.Count >= ChatSearch.MaxHits ? $"Messages  ·  the newest {hits.Count}" : hits.Count == 1 ? "1 message" : $"{hits.Count} messages"));
                foreach (var h in hits) SearchResults.Add(new ChatHitVm(Conv(h.Message.PeerId, h.Name), h.Message, words));
            }
            SearchSummary = SearchResults.Count == 0 ? $"No messages match “{query}”" : "";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested) return;
            AppLog.Warn("Chat", "couldn't search the messages", ex);
            SearchSummary = "Couldn't search: " + ex.Message;
        }
    }

    /// <summary>A message found: its conversation opened there, at it (lit a moment).</summary>
    public void OpenHit(ChatHitVm hit)
    {
        var t = Thread(hit.Conversation.PeerId);
        if (!Conversations.Contains(t.Conversation)) ToTop(t.Conversation);
        SelectedConversation = t.Conversation;
        t.JumpTo(hit.Id);
    }

    // ------------------------------------------------------------------ pinned: on top of the list, whatever comes in

    [RelayCommand] private void TogglePinConversation(ChatConversationVm? conv) { if (conv is not null) SetPinned(conv, !conv.Pinned); }

    /// <summary>Pinned: first of the pinned ones, and stays there (new messages don't move it). Unpinned: back among the others, by its last message.</summary>
    public void SetPinned(ChatConversationVm conv, bool pinned)
    {
        if (conv.Pinned == pinned) return;
        conv.Pinned = pinned;
        ChatPrefs.SetPinned(conv.PeerId, pinned);
        if (pinned) { ToTop(conv); return; }
        var at = Conversations.IndexOf(conv);
        if (at < 0) return;
        var to = Conversations.Count(c => c != conv && (c.Pinned || c.LastAt > conv.LastAt));
        if (to != at) Conversations.Move(at, to);
    }

    /// <summary>Into the list as the newest: a pinned one at its place among the pinned, another first after them.</summary>
    private void ToTop(ChatConversationVm conv)
    {
        var rank = ChatPrefs.PinRank(conv.PeerId);
        var to = Conversations.Count(c => c != conv && c.Pinned && (!conv.Pinned || ChatPrefs.PinRank(c.PeerId) < rank));
        var at = Conversations.IndexOf(conv);
        if (at < 0) Conversations.Insert(to, conv);
        else if (at != to) Conversations.Move(at, to);
    }

    // ------------------------------------------------------------------ time, as a conversation list shows it

    public static string ListTime(DateTimeOffset t)
    {
        var local = t.ToLocalTime();
        var today = DateTime.Today;
        if (local.Date == today) return local.ToString("t", CultureInfo.CurrentCulture);
        if (local.Date == today.AddDays(-1)) return "Yesterday";
        if (local.Date > today.AddDays(-7)) return local.ToString("ddd", CultureInfo.CurrentCulture);
        return local.Year == today.Year ? local.ToString("d MMM", CultureInfo.CurrentCulture) : local.ToString("d MMM yyyy", CultureInfo.CurrentCulture);
    }

    public static string DayTitle(DateTime day)
    {
        var today = DateTime.Today;
        if (day == today) return "Today";
        if (day == today.AddDays(-1)) return "Yesterday";
        return day.Year == today.Year ? day.ToString("dddd, d MMMM", CultureInfo.CurrentCulture) : day.ToString("d MMMM yyyy", CultureInfo.CurrentCulture);
    }
}

/// <summary>One conversation in the list: who, the last message, unread and waiting counts.</summary>
public sealed partial class ChatConversationVm : ObservableObject
{
    private readonly DispatcherTimer _typing = new() { Interval = TimeSpan.FromSeconds(ChatLimits.TypingSeconds) };

    public string PeerId { get; }
    [ObservableProperty] private string _name;
    [ObservableProperty] private PeerVm? _peer;
    [ObservableProperty] private string _preview = "";
    [ObservableProperty] private DateTimeOffset _lastAt;
    [ObservableProperty] private int _unread;
    /// <summary>My messages still waiting for that PC.</summary>
    [ObservableProperty] private int _waiting;
    [ObservableProperty] private bool _muted;
    /// <summary>Kept on top of the list.</summary>
    [ObservableProperty] private bool _pinned;
    [ObservableProperty] private bool _typingNow;

    public ChatConversationVm(string peerId, string name, bool muted, bool pinned = false)
    {
        PeerId = peerId; _name = name; _muted = muted; _pinned = pinned;
        _typing.Tick += (_, _) => StopTyping();
    }

    public string Label => Peer?.Label ?? Name;
    public string Initials => Peer?.Initials ?? PeerVm.InitialsOf(Name, Name);
    public bool Online => Peer?.Online == true;
    public string WhenText => LastAt == default ? "" : ChatViewModel.ListTime(LastAt);
    public string PreviewText => TypingNow ? "typing…" : Preview.Length > 0 ? Preview : "No messages";
    public string MuteMenu => Muted ? "Unmute" : "Mute notifications";
    public string PinMenu => Pinned ? "Unpin" : "Pin to top";

    partial void OnNameChanged(string value) { OnPropertyChanged(nameof(Label)); OnPropertyChanged(nameof(Initials)); }
    partial void OnLastAtChanged(DateTimeOffset value) => OnPropertyChanged(nameof(WhenText));
    partial void OnPreviewChanged(string value) => OnPropertyChanged(nameof(PreviewText));
    partial void OnTypingNowChanged(bool value) => OnPropertyChanged(nameof(PreviewText));
    partial void OnMutedChanged(bool value) => OnPropertyChanged(nameof(MuteMenu));
    partial void OnPinnedChanged(bool value) => OnPropertyChanged(nameof(PinMenu));

    public void SetPeer(PeerVm? p)
    {
        if (Peer == p) return;
        if (Peer is not null) Peer.PropertyChanged -= OnPeerChanged;
        Peer = p;
        if (p is not null) p.PropertyChanged += OnPeerChanged;
        OnPropertyChanged(nameof(Label)); OnPropertyChanged(nameof(Initials)); OnPropertyChanged(nameof(Online));
    }

    private void OnPeerChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(PeerVm.Online)) OnPropertyChanged(nameof(Online));
        if (e.PropertyName is nameof(PeerVm.Label) or nameof(PeerVm.User) or nameof(PeerVm.Name)) { OnPropertyChanged(nameof(Label)); OnPropertyChanged(nameof(Initials)); }
    }

    public void Apply(ChatConversationDto dto)
    {
        if (dto.Name.Length > 0) Name = dto.Name;
        Unread = dto.Unread;
        Waiting = dto.Waiting;
        if (dto.Last is { } last) SetLast(last);
        else Preview = ""; // cleared: listed, empty
    }

    public void SetLast(ChatMessageDto m)
    {
        Preview = (m.Mine ? "You: " : "") + ChatViewModel.Preview(m);
        LastAt = m.SentAt;
    }

    public void ShowTyping() { TypingNow = true; _typing.Stop(); _typing.Start(); }
    public void StopTyping() { _typing.Stop(); TypingNow = false; }
}

/// <summary>A heading among a search's results ("Conversations", "12 messages").</summary>
public sealed record ChatSearchHeader(string Text);

/// <summary>A message a search found: whose, when, and the part of it that matched (the words found in bold).</summary>
public sealed class ChatHitVm
{
    public ChatConversationVm Conversation { get; }
    public string Id { get; }
    public string WhenText { get; }
    public string Who { get; }
    public string Before { get; } = "";
    public string Match { get; } = "";
    public string After { get; } = "";

    public ChatHitVm(ChatConversationVm conv, ChatMessageDto m, IReadOnlyList<string> words)
    {
        Conversation = conv; Id = m.Id;
        WhenText = ChatViewModel.ListTime(m.SentAt);
        Who = m.Mine ? "You: " : "";
        // the words if they matched, else the line the list shows (its file's or video's name)
        var text = m.Text.ReplaceLineEndings(" ");
        var (at, length) = First(text, words);
        if (at < 0) { text = ChatViewModel.Preview(m); (at, length) = First(text, words); }
        if (at < 0) { After = text; return; }
        // a long one: from a little before what matched, so it shows
        var start = 0;
        if (at > 24)
        {
            start = at - 18;
            var space = text.IndexOf(' ', start);
            if (space >= 0 && space < at) start = space + 1;
        }
        Before = (start > 0 ? "…" : "") + text[start..at];
        Match = text.Substring(at, length);
        After = text[(at + length)..];
    }

    /// <summary>The first of the words in the text: where, and how long.</summary>
    private static (int At, int Length) First(string text, IReadOnlyList<string> words)
    {
        var best = (-1, 0);
        foreach (var w in words)
        {
            var i = ChatSearch.Find(text, w, out var length);
            if (i >= 0 && (best.Item1 < 0 || i < best.Item1)) best = (i, length);
        }
        return best;
    }
}

/// <summary>An open conversation: its messages (the newest page, older ones on demand) and the box to write in.</summary>
public sealed partial class ChatThreadVm : ObservableObject
{
    private const int PageSize = 80;
    private readonly MainViewModel _main;
    private readonly ChatViewModel _chat;
    private readonly DispatcherTimer _typing = new() { Interval = TimeSpan.FromSeconds(ChatLimits.TypingSeconds) };
    private DateTime _typingSent;

    public ChatConversationVm Conversation { get; }
    public string PeerId => Conversation.PeerId;
    /// <summary>The page all conversations belong to.</summary>
    public ChatViewModel Chat => _chat;
    public ObservableCollection<ChatMessageVm> Messages { get; } = new();
    public bool Loaded { get; private set; }

    [ObservableProperty] private string _draft = "";
    /// <summary>A video waiting in the box, to go with the next message.</summary>
    [ObservableProperty] private ChatVideoDto? _attachment;
    /// <summary>A file of this PC waiting in the box (its full path), to be offered with the next message.</summary>
    [ObservableProperty] private string? _filePath;
    /// <summary>Picking what to share, and starting it: the button waits.</summary>
    [ObservableProperty] private bool _sharingScreen;
    [ObservableProperty] private bool _typingNow;
    [ObservableProperty] private bool _hasMore;
    [ObservableProperty] private bool _loading;
    /// <summary>The message the next one answers (Reply on it; null: none).</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsReplying), nameof(ReplyingTitle), nameof(ReplyingText), nameof(ReplyingSticker))]
    private ChatMessageVm? _replying;

    /// <summary>The view puts the cursor in the box.</summary>
    public event Action? FocusRequested;
    /// <summary>The view goes to the newest message (<c>true</c>: even if the reader had scrolled up).</summary>
    public event Action<bool>? ScrolledToEnd;
    /// <summary>Older messages were put above: the view keeps what was on screen where it was.</summary>
    public event Action? OlderInserted;
    /// <summary>A message to show (a search found it): the view goes to it and lights it a moment.</summary>
    public event Action<string>? JumpRequested;
    private string? _pendingJump;

    /// <summary>To message <paramref name="id"/>: now, by the view showing this conversation; else by the next one to show it.</summary>
    public void JumpTo(string id)
    {
        if (JumpRequested is { } jump) jump(id);
        else _pendingJump = id;
    }

    public string? TakePendingJump() { var id = _pendingJump; _pendingJump = null; return id; }

    public ChatThreadVm(MainViewModel main, ChatViewModel chat, ChatConversationVm conv)
    {
        _main = main; _chat = chat; Conversation = conv;
        _typing.Tick += (_, _) => { _typing.Stop(); TypingNow = false; };
        conv.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(ChatConversationVm.Online) or nameof(ChatConversationVm.Label)) { OnPropertyChanged(nameof(StatusText)); OnPropertyChanged(nameof(Placeholder)); }
            if (e.PropertyName is nameof(ChatConversationVm.Muted)) OnPropertyChanged(nameof(MuteMenu));
            if (e.PropertyName is nameof(ChatConversationVm.Pinned)) OnPropertyChanged(nameof(PinMenu));
        };
    }

    public string StatusText => TypingNow ? "typing…" : Conversation.Online ? "Online" : "Offline  ·  messages wait on this PC until they're back";
    public string Placeholder => $"Message {Conversation.Label}";
    public bool IsReplying => Replying is not null;
    public string ReplyingTitle => Replying is null ? "" : Replying.Mine ? "Replying to yourself" : $"Replying to {Conversation.Label}";
    public string ReplyingText => Replying?.QuoteLine ?? "";
    public string? ReplyingSticker => Replying?.Sticker;
    public string MuteMenu => Conversation.Muted ? "Unmute notifications" : "Mute notifications";
    public string PinMenu => Conversation.Pinned ? "Unpin" : "Pin to top";
    public string AttachmentText => Attachment is { } v ? (v.AtSeconds is { } at ? $"{v.Name}  ·  from {Format.Duration(TimeSpan.FromSeconds(at))}" : v.Name)
        : FilePath is { } p ? Path.GetFileName(p) + (FileSize(p) is { } size ? "  ·  " + Format.Bytes(size) : "")
        : "";
    /// <summary>The box's icon for what waits in it: a video or a file.</summary>
    public string AttachmentGlyph => FilePath is not null ? "" : "";
    public string AttachmentRemoveTip => FilePath is not null ? "Don't send the file" : "Don't send the video";
    public bool HasAttachment => Attachment is not null || FilePath is not null;
    public bool CanSend => Draft.Trim().Length > 0 || HasAttachment;
    public bool IsEmpty => Loaded && Messages.Count == 0;

    private static long? FileSize(string path) { try { return new FileInfo(path).Length; } catch { return null; } }

    partial void OnTypingNowChanged(bool value) => OnPropertyChanged(nameof(StatusText));
    partial void OnAttachmentChanged(ChatVideoDto? value)
    {
        if (value is not null) FilePath = null; // one thing goes with a message
        AttachmentChanged();
    }
    partial void OnFilePathChanged(string? value)
    {
        if (value is not null) Attachment = null;
        AttachmentChanged();
    }
    private void AttachmentChanged()
    {
        foreach (var p in new[] { nameof(AttachmentText), nameof(AttachmentGlyph), nameof(AttachmentRemoveTip), nameof(HasAttachment), nameof(CanSend) }) OnPropertyChanged(p);
    }

    partial void OnDraftChanged(string value)
    {
        OnPropertyChanged(nameof(CanSend));
        // "typing…" on their side: told at most every 3 s while I write, never kept
        if (value.Trim().Length == 0 || !Conversation.Online || DateTime.UtcNow - _typingSent < TimeSpan.FromSeconds(3)) return;
        _typingSent = DateTime.UtcNow;
        _ = TellTypingAsync();
    }

    private async Task TellTypingAsync()
    {
        try { await _main.Api.PostAsync($"/api/chat/{PeerId}/typing"); } catch { /* only a hint */ }
    }

    public void RequestFocus() => FocusRequested?.Invoke();

    public async Task EnsureLoadedAsync()
    {
        if (Loaded || Loading) return;
        await ReloadAsync();
    }

    public async Task ReloadAsync()
    {
        Loading = true;
        try
        {
            var list = await _main.Api.GetAsync<List<ChatMessageDto>>($"/api/chat/{PeerId}?limit={PageSize}") ?? new();
            Messages.Clear();
            foreach (var m in list) Messages.Add(new ChatMessageVm(_main, _chat, m));
            HasMore = list.Count >= PageSize;
            Loaded = true;
            Regroup();
            OnPropertyChanged(nameof(IsEmpty));
            ScrolledToEnd?.Invoke(true);
        }
        catch (Exception ex) { AppLog.Warn("Chat", "couldn't load a conversation", ex); }
        finally { Loading = false; }
    }

    [RelayCommand]
    private async Task LoadOlder()
    {
        if (Loading || Messages.Count == 0) return;
        Loading = true;
        try
        {
            var list = await _main.Api.GetAsync<List<ChatMessageDto>>($"/api/chat/{PeerId}?before={Messages[0].Id}&limit={PageSize}") ?? new();
            for (var i = 0; i < list.Count; i++) Messages.Insert(i, new ChatMessageVm(_main, _chat, list[i]));
            HasMore = list.Count >= PageSize;
            Regroup();
            OlderInserted?.Invoke();
        }
        catch (Exception ex) { _main.Error("Couldn't load earlier messages", ex); }
        finally { Loading = false; }
    }

    /// <summary>A message written here or arriving: added once (the answer to Send and its event may come in either order).</summary>
    public void Upsert(ChatMessageDto dto)
    {
        if (!Loaded) return; // read with the rest when it is opened
        if (TypingNow && !dto.Mine) { _typing.Stop(); TypingNow = false; }
        for (var i = Messages.Count - 1; i >= 0 && i >= Messages.Count - 50; i--)
            if (Messages[i].Id == dto.Id) { Messages[i].Apply(dto); return; }
        Messages.Add(new ChatMessageVm(_main, _chat, dto));
        Regroup();
        OnPropertyChanged(nameof(IsEmpty));
        ScrolledToEnd?.Invoke(dto.Mine);
    }

    /// <summary>A message changed (a reaction): wherever it is among those loaded.</summary>
    public void Update(ChatMessageDto dto)
    {
        foreach (var m in Messages) if (m.Id == dto.Id) { m.Apply(dto); return; }
    }

    /// <summary>Reply on a message: the next one answers it, and the cursor goes to the box.</summary>
    public void StartReply(ChatMessageVm m)
    {
        Replying = m;
        RequestFocus();
    }

    [RelayCommand] private void CancelReply() => Replying = null;

    /// <summary>A message by its id, loading earlier ones until it comes (a reply's quote was clicked); null: not here any more.</summary>
    public async Task<ChatMessageVm?> FindAsync(string id)
    {
        for (var pages = 0; pages < 25; pages++)
        {
            if (Messages.FirstOrDefault(m => m.Id == id) is { } found) return found;
            if (!HasMore || Loading) return null;
            await LoadOlderCommand.ExecuteAsync(null);
        }
        return null;
    }

    public void ApplyState(List<string> ids, string state, string? reason)
    {
        var set = ids.ToHashSet(StringComparer.Ordinal);
        foreach (var m in Messages) if (set.Contains(m.Id)) { m.State = state; m.Reason = reason; }
        Regroup();
    }

    public void MarkAllRead() { foreach (var m in Messages) m.Read = true; }

    /// <summary>Messages gone from this PC (mine that waited, taken back).</summary>
    public void Remove(IEnumerable<string> ids)
    {
        var set = ids.ToHashSet(StringComparer.Ordinal);
        foreach (var m in Messages.Where(x => set.Contains(x.Id)).ToList())
        {
            Messages.Remove(m);
            if (Replying == m) Replying = null;
        }
        Regroup();
        OnPropertyChanged(nameof(IsEmpty));
    }

    /// <summary>How many of mine wait for their PC; more than one: the line under them can take them all back.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(SeveralWaiting))] private int _waitingCount;
    public bool SeveralWaiting => WaitingCount > 1;

    /// <summary>
    /// One of mine that still waits: taken back, never sent. Its words (and its video) go back into the box when the
    /// box is empty, with what it answered, to be changed and sent again. A screen shared by it stops.
    /// </summary>
    public async Task UnsendAsync(ChatMessageVm m)
    {
        try { await _main.Api.DeleteAsync($"/api/chat/{PeerId}/messages/{m.Id}"); }
        catch (ApiException ex) when (ex.StatusCode == 404) { /* gone already */ }
        catch (Exception ex) { _chat.Fail("Couldn't take it back", ex); return; }
        Remove(new[] { m.Id });
        if ((m.HasText || m.HasVideo) && m.File is null && m.Screen is null && Draft.Trim().Length == 0 && Attachment is null && FilePath is null)
        {
            Draft = m.Text;
            Attachment = m.Video;
            if (m.ReplyTo is { } r) Replying = Messages.FirstOrDefault(x => x.Id == r.Id);
        }
        if (m.ScreenLive) await _main.Screen.StopAsync();
        RequestFocus();
    }

    /// <summary>All of mine that wait: taken back, never sent (one on its way right now goes on).</summary>
    [RelayCommand]
    private async Task UnsendAll()
    {
        var late = 0;
        foreach (var m in Messages.Where(x => x.IsWaiting).ToList())
        {
            try { await _main.Api.DeleteAsync($"/api/chat/{PeerId}/messages/{m.Id}"); }
            catch (ApiException ex) when (ex.StatusCode == 404) { }
            catch (ApiException ex) when (ex.StatusCode == 409) { late++; continue; }
            catch (Exception ex) { _chat.Fail("Couldn't take them back", ex); break; }
            Remove(new[] { m.Id });
            if (m.ScreenLive) await _main.Screen.StopAsync();
        }
        if (late > 0) _chat.Fail("Not all taken back", new InvalidOperationException(late == 1 ? "One was on its way to their PC already." : $"{late} were on their way to their PC already."));
    }

    /// <summary>Cleared on this PC: nothing left to show (what is being written stays in the box).</summary>
    public void ClearAll()
    {
        Replying = null;
        Messages.Clear();
        HasMore = false;
        OnPropertyChanged(nameof(IsEmpty));
    }

    public void ShowTyping() { TypingNow = true; _typing.Stop(); _typing.Start(); }

    /// <summary>
    /// Day lines; runs of messages by the same writer (within 5 minutes of each other): close together, joined at
    /// the corners, the time on the last; and the last of mine (where why mine wait shows).
    /// </summary>
    private void Regroup()
    {
        ChatMessageVm? prev = null;
        ChatMessageVm? lastMine = null;
        foreach (var m in Messages)
        {
            var day = m.SentAt.ToLocalTime().Date;
            var newDay = prev is null || prev.SentAt.ToLocalTime().Date != day;
            m.DayText = newDay ? ChatViewModel.DayTitle(day) : null;
            m.Grouped = !newDay && prev!.Mine == m.Mine && m.SentAt - prev.SentAt < TimeSpan.FromMinutes(5);
            if (prev is not null) prev.GroupEnds = !m.Grouped;
            if (m.Mine) lastMine = m;
            prev = m;
        }
        if (prev is not null) prev.GroupEnds = true;
        foreach (var m in Messages) m.IsLastMine = m == lastMine;
        WaitingCount = Messages.Count(m => m.IsWaiting);
    }

    [RelayCommand]
    private async Task Send()
    {
        var text = Draft.Trim();
        var video = Attachment;
        var file = FilePath;
        if (text.Length == 0 && video is null && file is null) return;
        if (text.Length > ChatLimits.MaxLength)
        {
            _main.Toast("Message too long", $"A message can be at most {ChatLimits.MaxLength:N0} characters; this one has {text.Length:N0}.", "warn");
            return;
        }
        var replying = Replying;
        Draft = ""; Attachment = null; FilePath = null; Replying = null;
        try
        {
            var m = await _main.Api.PostAsync<ChatMessageDto>($"/api/chat/{PeerId}", new ChatSendDto { Text = text, Video = video, FilePath = file, ReplyToId = replying?.Id });
            if (m is not null) Upsert(m);
        }
        catch (Exception ex)
        {
            // nothing is lost: what was written goes back in the box
            if (Draft.Length == 0) Draft = text;
            if (!HasAttachment) { Attachment = video; FilePath = file; }
            Replying ??= replying;
            _main.Error("Couldn't send the message", ex);
        }
    }

    /// <summary>A sticker goes at once, on its own (what is being written stays in the box).</summary>
    [RelayCommand]
    private async Task SendSticker(string? id)
    {
        if (Stickers.Find(id) is not { } sticker) return;
        ChatPrefs.UsedSticker(sticker.Id);
        var replying = Replying;
        Replying = null;
        try
        {
            var m = await _main.Api.PostAsync<ChatMessageDto>($"/api/chat/{PeerId}", new ChatSendDto { Sticker = sticker.Id, ReplyToId = replying?.Id });
            if (m is not null) Upsert(m);
        }
        catch (Exception ex) { Replying ??= replying; _main.Error("Couldn't send the sticker", ex); }
    }

    /// <summary>A file of this PC into the box (picked, or dropped on the conversation): it goes with the next message.</summary>
    public void AttachFile(string path)
    {
        FilePath = path;
        RequestFocus();
    }

    [RelayCommand]
    private void PickFile()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog { Title = $"Send a file to {Conversation.Label}", CheckFileExists = true };
        // (over the window it was asked from: Ocean's, or the Messages window)
        var owner = Application.Current?.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive) ?? Application.Current?.MainWindow;
        if (dlg.ShowDialog(owner) == true) AttachFile(dlg.FileName);
    }

    /// <summary>
    /// A screenshot into the box: an area of the screen under the mouse, dragged out by hand (saved in Pictures\Ocean,
    /// where the other PC downloads it from).
    /// </summary>
    [RelayCommand]
    private async Task Screenshot()
    {
        // (the menu it was chosen from fades out first: not in the picture)
        await Task.Delay(220);
        try
        {
            if (Views.SnipWindow.Take() is not { } shot) return;
            AttachFile(ChatImages.SavePng(shot, "Screenshot"));
        }
        catch (Exception ex) { _main.Error("Couldn't take the screenshot", ex); }
    }

    /// <summary>A picture (or a file) copied to the clipboard, pasted into the box: it goes with the next message.</summary>
    public void PasteFile()
    {
        try
        {
            if (ChatImages.Paste() is { } path) AttachFile(path);
        }
        catch (Exception ex) { _main.Error("Couldn't paste the picture", ex); }
    }

    /// <summary>My screen, shared with them: they are asked to watch, and the message's card opens it until I stop.</summary>
    [RelayCommand]
    private async Task ShareScreen()
    {
        if (SharingScreen) return;
        SharingScreen = true;
        try
        {
            var card = await _main.Screen.ShareInChatAsync(PeerId, Conversation.Label, Conversation.Online);
            if (card is null) return;
            var replying = Replying;
            Replying = null;
            var m = await _main.Api.PostAsync<ChatMessageDto>($"/api/chat/{PeerId}", new ChatSendDto { Screen = card, ReplyToId = replying?.Id });
            if (m is not null) Upsert(m);
        }
        catch (Exception ex) { _main.Error("Couldn't send the message", ex); }
        finally { SharingScreen = false; }
    }

    /// <summary>Sends without the box (a reply from the corner notice); replying means what came was read.</summary>
    public async Task SendDirectAsync(string text)
    {
        var m = await _main.Api.PostAsync<ChatMessageDto>($"/api/chat/{PeerId}", new ChatSendDto { Text = text });
        if (m is not null) Upsert(m);
        try { await _main.Api.PostAsync($"/api/chat/{PeerId}/read"); } catch { }
    }

    [RelayCommand] private void RemoveAttachment() { Attachment = null; FilePath = null; }
    [RelayCommand] private void ToggleMute() => _chat.SetMuted(Conversation, !Conversation.Muted);
    [RelayCommand] private void TogglePin() => _chat.SetPinned(Conversation, !Conversation.Pinned);
    [RelayCommand] private Task Clear() => _chat.ClearAsync(Conversation);
    [RelayCommand] private Task Delete() => _chat.DeleteAsync(Conversation);
    [RelayCommand] private void OpenPeer() { if (Conversation.Peer is { } p) { _chat.BringOceanForward(); _main.SelectPeer(p); } }
}

/// <summary>One message as a conversation shows it.</summary>
public sealed partial class ChatMessageVm : ObservableObject
{
    private readonly MainViewModel _main;
    private readonly ChatViewModel _chat;

    public string Id { get; }
    public string PeerId { get; }
    public bool Mine { get; }
    public string Text { get; private set; }
    public DateTimeOffset SentAt { get; }
    public ChatVideoDto? Video { get; }
    /// <summary>(A preview made later, for one sent before previews, takes its place: <see cref="AskPreviewAsync"/>.)</summary>
    public ChatFileDto? File { get; private set; }
    /// <summary>Mine, with a file: where it is on this PC.</summary>
    public string? FilePath { get; }
    public ChatScreenDto? Screen { get; }
    /// <summary>A sticker's id: shown big, moving, without a bubble (its emoji when this app doesn't have it).</summary>
    public string? Sticker { get; }

    [ObservableProperty] private string _state;
    [ObservableProperty] private string? _reason;
    [ObservableProperty] private bool _read;
    [ObservableProperty] private string? _dayText;
    /// <summary>Follows one by the same writer, close in time: close to it, joined at the corners.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Corners))] private bool _grouped;
    /// <summary>The last of a run by the same writer: its time shows (the others' under the mouse).</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Corners), nameof(ShowMeta))] private bool _groupEnds = true;
    [ObservableProperty] private bool _isLastMine;
    [ObservableProperty] private BitmapImage? _thumb;

    public ChatMessageVm(MainViewModel main, ChatViewModel chat, ChatMessageDto dto)
    {
        _main = main; _chat = chat;
        Id = dto.Id; PeerId = dto.PeerId; Mine = dto.Mine; Text = dto.Text; SentAt = dto.SentAt; Video = dto.Video;
        File = dto.File; FilePath = dto.FilePath; Screen = dto.Screen; Sticker = dto.Sticker; ReplyTo = dto.ReplyTo;
        _state = dto.State; _reason = dto.Reason; _read = dto.Read;
        _myReaction = dto.MyReaction; _theirReaction = dto.TheirReaction;
        if (Video is not null) _ = LoadThumbAsync();
        if (File is not null && !Mine) RefreshFile();
        if (HasMedia) _ = LoadMediaPreviewAsync();
        else if (Mine) _ = AskPreviewAsync();
    }

    public void Apply(ChatMessageDto dto)
    {
        State = dto.State; Reason = dto.Reason; Read = dto.Read;
        MyReaction = dto.MyReaction; TheirReaction = dto.TheirReaction;
    }

    // ------------------------------------------------------------------ replies

    /// <summary>The message this one answers, as quoted when it was written.</summary>
    public ChatReplyDto? ReplyTo { get; }
    public bool HasReply => ReplyTo is not null;
    public string ReplyWho => ReplyTo is null ? "" : ReplyTo.Mine ? "You" : _chat.LabelOf(PeerId);
    public string ReplyText => ReplyTo?.Text ?? "";
    public string? ReplySticker => ReplyTo?.Sticker;
    public bool ReplyHasSticker => Stickers.Find(ReplyTo?.Sticker) is not null;
    /// <summary>Lit a moment: the message a clicked quote answers.</summary>
    [ObservableProperty] private bool _flash;

    /// <summary>A line of it, as a reply quotes it: its words, else what it carries.</summary>
    public string QuoteLine
    {
        get
        {
            var t = Text.ReplaceLineEndings(" ").Trim();
            if (t.Length > 0) return t;
            return Video is { } v ? "Video: " + v.Name
                : File is { } f ? ChatViewModel.FileWord(f) + ": " + f.Name
                : Screen is { } s ? "Screen" + (s.Title.Length > 0 ? ": " + s.Title : "")
                : Sticker is not null ? "Sticker" : "";
        }
    }

    [RelayCommand] private void Reply() => _chat.Thread(PeerId).StartReply(this);

    // ------------------------------------------------------------------ reactions (one each: mine and theirs)

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasReactions), nameof(ReactionsText), nameof(ReactionTip))] private string? _myReaction;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasReactions), nameof(ReactionsText), nameof(ReactionTip))] private string? _theirReaction;

    /// <summary>The quick ones, under a message's React.</summary>
    public static IReadOnlyList<string> QuickReactions { get; } = new[] { "👍", "❤️", "😂", "😮", "😢", "🙏" };

    public bool HasReactions => MyReaction is not null || TheirReaction is not null;
    /// <summary>"❤️ 2" when both gave the same, else each one's.</summary>
    public string ReactionsText =>
        MyReaction is { } a && TheirReaction is { } b ? (a == b ? $"{a} 2" : $"{b} {a}") : MyReaction ?? TheirReaction ?? "";
    public string ReactionTip
    {
        get
        {
            var lines = new List<string>();
            if (TheirReaction is { } t) lines.Add($"{_chat.LabelOf(PeerId)}: {t}");
            if (MyReaction is { } m) lines.Add($"You: {m}  (click to take it back)");
            return string.Join("\n", lines);
        }
    }

    /// <summary>My reaction: this emoji, or (the one I gave already) none.</summary>
    [RelayCommand]
    private async Task React(string? emoji)
    {
        if (emoji is null) return;
        await SetReactionAsync(emoji == MyReaction ? null : emoji);
    }

    /// <summary>Mine, still waiting: taken back, never sent.</summary>
    [RelayCommand] private Task Unsend() => IsWaiting ? _chat.Thread(PeerId).UnsendAsync(this) : Task.CompletedTask;

    [RelayCommand] private Task TakeBackReaction() => MyReaction is null ? Task.CompletedTask : SetReactionAsync(null);

    private async Task SetReactionAsync(string? emoji)
    {
        var before = MyReaction;
        MyReaction = emoji; // (at once; the answer, or the event, says the same)
        try
        {
            var dto = await _main.Api.PostAsync<ChatMessageDto>($"/api/chat/{PeerId}/react", new ChatReactSendDto { Id = Id, Emoji = emoji });
            if (dto is not null) Apply(dto);
        }
        catch (Exception ex) { MyReaction = before; _main.Error("Couldn't react", ex); }
    }

    public bool HasText => Text.Length > 0;
    /// <summary>Words with an emoji in them: shown with the emoji in colour (then they can't be selected; Copy text copies them).</summary>
    public bool HasColorEmoji => _colorEmoji ??= HasText && ColorEmoji.HasAny(Text);
    private bool? _colorEmoji;
    /// <summary>Words without: in a box they can be selected in.</summary>
    public bool HasPlainText => HasText && !HasColorEmoji;
    /// <summary>Only an emoji or three, nothing with them: shown big.</summary>
    public bool OnlyEmoji => Video is null && File is null && Screen is null && EmojiSet.IsOnlyEmoji(Text);
    public bool HasSticker => Sticker is not null;
    /// <summary>This app has the sticker's pictures (an unknown one shows its emoji).</summary>
    public bool StickerKnown => Stickers.Find(Sticker) is not null;
    /// <summary>A sticker someone made (not the app's): it can become one of mine.</summary>
    public bool HasCustomSticker => Stickers.IsCustom(Sticker);
    public bool CanKeepSticker => HasCustomSticker && !Stickers.IsMine(Sticker);
    public bool CanDropSticker => HasCustomSticker && Stickers.IsMine(Sticker);
    /// <summary>Whether it is one of mine may have changed (its menu asks as it opens).</summary>
    public void RefreshStickerMine() { OnPropertyChanged(nameof(CanKeepSticker)); OnPropertyChanged(nameof(CanDropSticker)); }
    [RelayCommand] private Task KeepSticker() => Sticker is null ? Task.CompletedTask : _chat.KeepStickerAsync(Sticker);
    [RelayCommand] private Task DropSticker() => Sticker is null ? Task.CompletedTask : _chat.RemoveStickerAsync(Sticker);
    public bool StickerUnknown => HasSticker && !StickerKnown;
    public string StickerEmoji => Sticker is null ? "" : Stickers.EmojiOf(Sticker);
    public string StickerTip => Stickers.Find(Sticker)?.Name ?? "Sticker";
    public string TimeText => SentAt.ToLocalTime().ToString("t", CultureInfo.CurrentCulture);
    public string FullTime => SentAt.ToLocalTime().ToString("f", CultureInfo.CurrentCulture);
    public bool IsWaiting => Mine && State == ChatStates.Waiting;
    /// <summary>
    /// Under my last message, when it waits: why (mine go oldest first, so the waiting ones are the last of mine;
    /// one passed over, a card an old Ocean can't take, says why under the mouse on its clock).
    /// </summary>
    public bool ShowState => IsWaiting && IsLastMine;
    /// <summary>The time in the bubble (with mine's tick): on the last of a run, and on any of mine that waits.</summary>
    public bool ShowMeta => GroupEnds || IsWaiting;

    /// <summary>
    /// The bubble's corners: round, but where it joins the one before or after it by the same writer, small on the
    /// writer's side (mine on the right).
    /// </summary>
    public CornerRadius Corners
    {
        get
        {
            const double big = 15, small = 4;
            var top = Grouped ? small : big;
            var bottom = GroupEnds ? big : small;
            return Mine ? new CornerRadius(big, top, bottom, big) : new CornerRadius(top, big, big, bottom);
        }
    }
    public string StateText => State switch
    {
        ChatStates.Waiting => Reason switch
        {
            "offline" => "Waiting  ·  goes when they're online",
            "unreachable" => "Waiting  ·  can't reach their PC right now",
            "old" => HasCustomSticker ? "Waiting  ·  their Ocean needs an update to show stickers people made"
                : "Waiting  ·  their Ocean needs an update for messages",
            "bridge" => "Waiting  ·  they need the latest Ocean to get messages through the PC that connects you",
            _ => "Sending…",
        },
        ChatStates.Delivered => "Delivered",
        ChatStates.Seen => "Seen",
        _ => "",
    };

    partial void OnStateChanged(string value) { OnPropertyChanged(nameof(StateText)); OnPropertyChanged(nameof(IsWaiting)); OnPropertyChanged(nameof(ShowState)); OnPropertyChanged(nameof(ShowMeta)); }
    partial void OnReasonChanged(string? value) => OnPropertyChanged(nameof(StateText));
    partial void OnIsLastMineChanged(bool value) => OnPropertyChanged(nameof(ShowState));

    public bool HasVideo => Video is not null;
    public bool HasMoment => Video?.AtSeconds is not null;
    public string MomentText => Video?.AtSeconds is { } at ? "▶ " + Format.Duration(TimeSpan.FromSeconds(at)) : "";
    public string VideoDuration => Video?.DurationMs is { } ms and > 0 ? Format.Duration(ms) : "";
    public string VideoMeta
    {
        get
        {
            if (Video is not { } v) return "";
            var owner = v.OwnerId == _main.Status?.NodeId ? "Your shares" : _main.Peers.FirstOrDefault(p => p.Id == v.OwnerId)?.Label ?? "Another PC";
            return v.Size > 0 ? $"{owner}  ·  {Format.Bytes(v.Size)}" : owner;
        }
    }
    public string VideoTip => HasMoment ? $"Play from {MomentText[2..]}" : "Play";

    private async Task LoadThumbAsync()
    {
        if (Video is not { } v) return;
        try
        {
            var path = v.OwnerId == _main.Status?.NodeId ? _main.Api.LocalThumbPath(v.ItemId) : _main.Api.PeerThumbPath(v.OwnerId, v.ItemId);
            Thumb = await _main.Thumbs.GetAsync(path);
        }
        catch { /* the card shows without a picture */ }
    }

    [RelayCommand] private Task Play() => Video is null ? Task.CompletedTask : _chat.PlayAsync(Video);
    [RelayCommand] private void Copy() { try { Clipboard.SetText(Text); } catch { } }

    // ------------------------------------------------------------------ a file: theirs is downloaded from their PC, mine stays where it is

    private DownloadVm? _fileJob;
    /// <summary>Theirs: its download (the newest), if it was asked for.</summary>
    public DownloadVm? FileJob => _fileJob;
    public bool HasFile => File is not null;
    public string FileName => File?.Name ?? "";
    public string FileTip => Mine ? FilePath ?? FileName : FileName;
    /// <summary>Theirs, not here (yet, or it failed): Download.</summary>
    public bool FileCanDownload => !Mine && (_fileJob is null || _fileJob.CanRetry || (_fileJob.IsDone && !System.IO.File.Exists(_fileJob.Destination)));
    public bool FileComing => _fileJob?.IsActive == true;
    /// <summary>Mine, or theirs downloaded: Open and Show in folder.</summary>
    public bool FileHere => Mine || (_fileJob is { IsDone: true } j && System.IO.File.Exists(j.Destination));
    public bool FileShowBar => _fileJob?.ShowBar == true;
    public double FilePercent => _fileJob?.Percent ?? 0;
    public string FileLine
    {
        get
        {
            var size = File is { } f ? Format.Bytes(f.Size) : "";
            if (Mine) return size;
            return _fileJob switch
            {
                null => size,
                { IsDone: true } when FileHere => $"Downloaded  ·  {size}",
                { IsDone: true } => $"{size}  ·  moved or deleted on this PC",
                var j => j.StatusText,
            };
        }
    }

    /// <summary>The download behind the card: found again when the downloads change, followed while it comes.</summary>
    public void RefreshFile()
    {
        var itemId = ChatFiles.ItemId(Id);
        var job = _main.DownloadsVm.Jobs.FirstOrDefault(j => j.PeerId == PeerId && j.ItemId == itemId);
        if (!ReferenceEquals(job, _fileJob))
        {
            if (_fileJob is not null) _fileJob.PropertyChanged -= OnFileJobChanged;
            _fileJob = job;
            if (job is not null) job.PropertyChanged += OnFileJobChanged;
        }
        FileChanged();
    }

    private void OnFileJobChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e) => FileChanged();

    private void FileChanged()
    {
        foreach (var p in new[] { nameof(FileJob), nameof(FileCanDownload), nameof(FileComing), nameof(FileHere), nameof(FileShowBar), nameof(FilePercent), nameof(FileLine),
                                  nameof(MediaBadge), nameof(HasMediaBadge), nameof(MediaTip) })
            OnPropertyChanged(p);
        if (FileHere && !_previewAsked) _ = AskPreviewAsync();
    }

    [RelayCommand]
    private async Task DownloadFile()
    {
        if (File is null || Mine) return;
        try
        {
            var job = await _main.Api.PostAsync<DownloadJobDto>($"/api/chat/{PeerId}/file/{Id}/download", null);
            if (job is not null) _main.DownloadsVm.Upsert(job);
            RefreshFile();
        }
        catch (Exception ex) { _main.Error($"Couldn't download “{FileName}”", ex); }
    }

    [RelayCommand]
    private async Task CancelFile()
    {
        if (_fileJob is not { IsActive: true } j) return;
        try { await _main.Api.PostAsync($"/api/downloads/{j.Id}/cancel"); }
        catch (Exception ex) { _main.Error("Couldn't cancel", ex); }
    }

    private string? FileOnThisPc => Mine ? FilePath : _fileJob is { IsDone: true } j ? j.Destination : null;
    /// <summary>The file, when it's on this PC now (mine where it was, theirs downloaded).</summary>
    public string? LocalFile => FileOnThisPc is { } path && System.IO.File.Exists(path) ? path : null;

    /// <summary>
    /// The file on this PC: at once when it's here, else once its download is done (asked for now, unless it is under
    /// way). Its progress, as the card says it, goes to <paramref name="progress"/>. Throws an IOException saying why
    /// when it can't be had.
    /// </summary>
    public async Task<string> ArriveAsync(IProgress<string> progress, CancellationToken ct)
    {
        if (LocalFile is { } here) return here;
        if (Mine) throw new System.IO.IOException($"“{FileName}” was moved or deleted on this PC.");
        if (FileCanDownload) await DownloadFile();
        if (_fileJob is null) throw new System.IO.IOException($"“{FileName}” couldn't be downloaded.");
        var done = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Check()
        {
            if (LocalFile is { } path) done.TrySetResult(path);
            else if (_fileJob is not { IsActive: true })
                done.TrySetException(new System.IO.IOException(_fileJob is { IsDone: true }
                    ? $"“{FileName}” was downloaded, then moved or deleted on this PC."
                    : $"“{FileName}” couldn't be downloaded: {_fileJob?.StatusText ?? "it didn't start"}."));
            else progress.Report(FileLine);
        }
        void OnChanged(object? s, System.ComponentModel.PropertyChangedEventArgs e) { if (e.PropertyName == nameof(FileLine)) Check(); }
        PropertyChanged += OnChanged;
        try
        {
            using var stop = ct.Register(() => done.TrySetCanceled(ct));
            Check();
            return await done.Task;
        }
        finally { PropertyChanged -= OnChanged; }
    }

    [RelayCommand]
    private void OpenFile()
    {
        if (FileOnThisPc is not { } path || !System.IO.File.Exists(path)) { _main.Toast("Not there any more", $"“{FileName}” was moved or deleted on this PC.", "warn"); FileChanged(); return; }
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true }); }
        catch (Exception ex) { _main.Error($"Couldn't open “{FileName}”", ex); }
    }

    [RelayCommand]
    private void RevealFile()
    {
        if (FileOnThisPc is not { } path || !System.IO.File.Exists(path)) { _main.Toast("Not there any more", $"“{FileName}” was moved or deleted on this PC.", "warn"); FileChanged(); return; }
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true }); }
        catch { }
    }

    // ------------------------------------------------------------------ a picture or a video: its preview; a click, the viewer

    /// <summary>A picture or a video with a preview: shown by it (a click opens the viewer), not as a file card.</summary>
    public bool HasMedia => File is { Preview: not null, Kind: MediaKinds.Image or MediaKinds.Video };
    public bool HasFileCard => File is not null && !HasMedia;
    public bool IsVideoFile => HasMedia && File!.Kind == MediaKinds.Video;
    [ObservableProperty] private BitmapImage? _mediaPreview;

    private const double MediaMaxWidth = 300, MediaMaxHeight = 320, MediaMinWidth = 120, MediaMinHeight = 80;
    /// <summary>The preview's size in the message: its own shape within 300 × 320 (a small one at most twice its pixels).</summary>
    public double MediaWidth => MediaSize().W;
    public double MediaHeight => MediaSize().H;
    private (double W, double H) MediaSize()
    {
        double w = File?.Width ?? 4, h = File?.Height ?? 3;
        var scale = Math.Min(2, Math.Min(MediaMaxWidth / w, MediaMaxHeight / h));
        return (Math.Clamp(Math.Round(w * scale), MediaMinWidth, MediaMaxWidth), Math.Clamp(Math.Round(h * scale), MediaMinHeight, MediaMaxHeight));
    }
    public string MediaDuration => IsVideoFile && File!.DurationMs is { } ms and > 0 ? Format.Duration(ms) : "";
    /// <summary>On the preview's corner: theirs not here yet, its size (on Download); coming, how far (on Cancel).</summary>
    public string MediaBadge => !HasMedia || Mine || FileHere ? ""
        : FileComing ? (FileShowBar ? $"{FilePercent:0} %" : "Waiting…")
        : Format.Bytes(File!.Size);
    public bool HasMediaBadge => MediaBadge.Length > 0;
    public string MediaTip => $"{FileName}\n{FileLine}";

    private async Task LoadMediaPreviewAsync()
    {
        try { MediaPreview = await _main.Thumbs.GetAsync($"/api/chat/preview/{File!.Preview}", decodeWidth: 0); }
        catch { /* the frame shows without it */ }
    }

    [RelayCommand] private void OpenMedia() => _chat.OpenMedia(this);

    private bool _previewAsked;
    /// <summary>(A few at a time: a conversation full of older pictures doesn't ask for all of them at once.)</summary>
    private static readonly SemaphoreSlim PreviewGate = new(2);

    /// <summary>
    /// A picture or a video on this PC (mine, or theirs downloaded) whose message has no preview (sent before previews):
    /// the service makes one from the file, once, and keeps it with the message; it shows as a preview from then on.
    /// </summary>
    private async Task AskPreviewAsync()
    {
        if (_previewAsked || File is not { Preview: null } f || LocalFile is not { } path) return;
        if (MediaKinds.KindOf(f.Name) is not (MediaKinds.Image or MediaKinds.Video)) return;
        _previewAsked = true;
        await PreviewGate.WaitAsync();
        try
        {
            var dto = await _main.Api.PostAsync<ChatMessageDto>($"/api/chat/{PeerId}/messages/{Id}/preview", new ChatPreviewAskDto { Path = Mine ? null : path });
            if (dto?.File is not { Preview: not null } made) return;
            File = made;
            foreach (var p in new[] { nameof(File), nameof(HasMedia), nameof(HasFileCard), nameof(IsVideoFile), nameof(MediaWidth), nameof(MediaHeight),
                                      nameof(MediaDuration), nameof(MediaBadge), nameof(HasMediaBadge), nameof(MediaTip) })
                OnPropertyChanged(p);
            await LoadMediaPreviewAsync();
        }
        catch { /* (404: none to make) it stays a file card */ }
        finally { PreviewGate.Release(); }
    }

    // ------------------------------------------------------------------ a screen: mine while I share it, theirs to watch

    public bool HasScreen => Screen is not null;
    public string ScreenTitle => Screen is { Title.Length: > 0 } s ? s.Title : "Screen";
    /// <summary>Mine: what I share now is this one.</summary>
    public bool ScreenLive => Mine && Screen is { } s && _main.Screen.Mine?.SessionId == s.SessionId;
    public string ScreenHeading => Mine ? "You shared your screen" : "Shared their screen with you";
    public string ScreenLine => Mine ? (ScreenLive ? "Live  ·  they can watch until you stop" : "Ended") : "Watch while they share it";

    public void RefreshScreen()
    {
        OnPropertyChanged(nameof(ScreenLive)); OnPropertyChanged(nameof(ScreenLine));
    }

    [RelayCommand]
    private async Task WatchScreen()
    {
        if (Screen is null || Mine) return;
        await _main.Screen.WatchFromChatAsync(PeerId, Screen.SessionId);
    }

    [RelayCommand]
    private async Task StopScreen()
    {
        if (ScreenLive) await _main.Screen.StopAsync();
    }
}

/// <summary>
/// The corner notice for a message while Ocean's window is away: who, what (the last few), a box to reply without
/// opening Ocean, Open and Mute. It goes by itself after a while unless the mouse is on it or a reply is being written.
/// </summary>
public sealed partial class ChatNoticeVm : ObservableObject
{
    private static readonly TimeSpan ShownFor = TimeSpan.FromSeconds(14);
    private readonly ChatViewModel _chat;
    private readonly DispatcherTimer _timer = new() { Interval = ShownFor };
    private bool _hot;

    public ChatConversationVm Conversation { get; }
    /// <summary>The last three messages: words, or a sticker (the newest one big and moving, as in the conversation).</summary>
    public ObservableCollection<NoticeLine> Lines { get; } = new();
    [ObservableProperty] private string _reply = "";
    [ObservableProperty] private bool _sending;

    public event Action? CloseRequested;
    public event Action? Closed;
    public bool IsClosed { get; private set; }

    public ChatNoticeVm(ChatViewModel chat, ChatConversationVm conv, ChatMessageDto first)
    {
        _chat = chat; Conversation = conv;
        Push(first);
        _timer.Tick += (_, _) => { _timer.Stop(); if (!Hot) Close(); };
        _timer.Start();
    }

    public string Title => Conversation.Label;
    public string Placeholder => $"Reply to {Conversation.Label}";

    /// <summary>The mouse is on it, or a reply is being written: it stays.</summary>
    public bool Hot
    {
        get => _hot || Reply.Length > 0;
        set { _hot = value; if (!Hot) { _timer.Stop(); _timer.Start(); } }
    }

    public void Add(ChatMessageDto m)
    {
        Push(m);
        _timer.Stop(); _timer.Start();
    }

    /// <summary>
    /// One more line; three at most. A sticker this app has shows as itself: the newest big (96, as in the
    /// conversation) and moving, those before it small and still (a few in a row don't make a tower).
    /// </summary>
    private void Push(ChatMessageDto m)
    {
        var sticker = Stickers.Find(m.Sticker) is not null ? m.Sticker : null;
        if (sticker is not null) foreach (var l in Lines) l.Big = false;
        Lines.Add(new NoticeLine(sticker is null ? ChatViewModel.Preview(m) : "", sticker) { Big = sticker is not null });
        while (Lines.Count > 3) Lines.RemoveAt(0);
    }

    [RelayCommand]
    private async Task SendReply()
    {
        var text = Reply.Trim();
        if (text.Length == 0 || Sending) return;
        Sending = true;
        try
        {
            await _chat.Thread(Conversation.PeerId).SendDirectAsync(text);
            Reply = "";
            Close();
        }
        catch (Exception ex) { AppLog.Warn("Chat", "a reply from the notice failed", ex); }
        finally { Sending = false; }
    }

    [RelayCommand]
    private void Open()
    {
        Close();
        // where the reader reads messages: the Messages window if it is open, else Ocean's window
        if (_chat.ChatWindowOpen && _chat.ShowChatWindow is { } window) { window(Conversation.PeerId); return; }
        _chat.ShowWindow?.Invoke();
        _chat.Open(Conversation.PeerId);
    }

    [RelayCommand]
    private void Mute()
    {
        _chat.SetMuted(Conversation, true);
        Close();
    }

    [RelayCommand]
    public void Close()
    {
        if (IsClosed) return;
        IsClosed = true;
        _timer.Stop();
        CloseRequested?.Invoke();
        Closed?.Invoke();
    }
}

/// <summary>This Windows user's chat choices: muted and pinned conversations, recent emoji and stickers, the Messages window's place (%LocalAppData%\Ocean\chat.json).</summary>
public static class ChatPrefs
{
    private sealed class Data
    {
        public List<string> Muted { get; set; } = new();
        /// <summary>The conversations kept on top of the list (their peers), as they're listed: pinned last first.</summary>
        public List<string> Pinned { get; set; } = new();
        /// <summary>The emoji picked last, newest first.</summary>
        public List<string> RecentEmoji { get; set; } = new();
        /// <summary>The stickers sent last (their ids), newest first.</summary>
        public List<string> RecentStickers { get; set; } = new();
        /// <summary>Where the Messages window was, and its size: left, top, width, height.</summary>
        public double[]? Window { get; set; }
        /// <summary>The Messages window stays on top of the others.</summary>
        public bool WindowOnTop { get; set; }
        /// <summary>The shortcut that opens the Messages window from anywhere: on, and its keys (Ctrl + Alt + M at first).</summary>
        public bool ShortcutOn { get; set; } = true;
        public int ShortcutModifiers { get; set; } = (int)(System.Windows.Input.ModifierKeys.Control | System.Windows.Input.ModifierKeys.Alt);
        public string ShortcutKey { get; set; } = nameof(System.Windows.Input.Key.M);
    }
    private const int RecentEmojiCount = 16;

    private static readonly string FilePath =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Ocean", "chat.json");
    private static Data? _data;

    private static Data Load()
    {
        if (_data is not null) return _data;
        try { _data = File.Exists(FilePath) ? Json.Deserialize<Data>(File.ReadAllText(FilePath)) : null; } catch { _data = null; }
        return _data ??= new Data();
    }

    public static bool IsMuted(string peerId) => Load().Muted.Contains(peerId);

    public static void SetMuted(string peerId, bool muted)
    {
        var d = Load();
        d.Muted.Remove(peerId);
        if (muted) d.Muted.Add(peerId);
        Save(d);
    }

    public static bool IsPinned(string peerId) => Load().Pinned.Contains(peerId);
    public static IReadOnlyList<string> Pinned() => Load().Pinned.ToList();
    /// <summary>Its place among the pinned ones (0: on top; not pinned: after them all).</summary>
    public static int PinRank(string peerId) { var i = Load().Pinned.IndexOf(peerId); return i < 0 ? int.MaxValue : i; }

    public static void SetPinned(string peerId, bool pinned)
    {
        var d = Load();
        d.Pinned.Remove(peerId);
        if (pinned) d.Pinned.Insert(0, peerId);
        Save(d);
    }

    /// <summary>Where the Messages window was (null: it never was open).</summary>
    public static Rect? WindowPlace() => Load().Window is [var l, var t, var w, var h] && w > 0 && h > 0 ? new Rect(l, t, w, h) : null;
    public static void SaveWindowPlace(Rect r) { var d = Load(); d.Window = new[] { r.Left, r.Top, r.Width, r.Height }; Save(d); }
    public static bool WindowOnTop() => Load().WindowOnTop;
    public static void SetWindowOnTop(bool on) { var d = Load(); d.WindowOnTop = on; Save(d); }

    public static (bool On, System.Windows.Input.ModifierKeys Modifiers, System.Windows.Input.Key Key) Shortcut()
    {
        var d = Load();
        var key = Enum.TryParse<System.Windows.Input.Key>(d.ShortcutKey, out var k) ? k : System.Windows.Input.Key.M;
        return (d.ShortcutOn, (System.Windows.Input.ModifierKeys)d.ShortcutModifiers, key);
    }

    public static void SaveShortcut(bool on, System.Windows.Input.ModifierKeys modifiers, System.Windows.Input.Key key)
    {
        var d = Load();
        d.ShortcutOn = on; d.ShortcutModifiers = (int)modifiers; d.ShortcutKey = key.ToString();
        Save(d);
    }

    public static IReadOnlyList<string> RecentEmoji() => Load().RecentEmoji.ToList();
    public static IReadOnlyList<string> RecentStickers() => Load().RecentStickers.ToList();

    /// <summary>An emoji was picked: first among the ones used lately.</summary>
    public static void UsedEmoji(string emoji) { var d = Load(); Recent(d.RecentEmoji, emoji); Save(d); }

    /// <summary>A sticker was sent: first among the ones used lately.</summary>
    public static void UsedSticker(string id) { var d = Load(); Recent(d.RecentStickers, id); Save(d); }

    private static void Recent(List<string> list, string item)
    {
        list.Remove(item);
        list.Insert(0, item);
        if (list.Count > RecentEmojiCount) list.RemoveRange(RecentEmojiCount, list.Count - RecentEmojiCount);
    }

    private static void Save(Data d)
    {
        try { Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!); File.WriteAllText(FilePath, Json.Serialize(d)); }
        catch (Exception ex) { AppLog.Warn("Chat", "couldn't save the chat choices", ex); }
    }
}

/// <summary>A line of a message notice: its words, or a sticker (big while it is the newest sticker there).</summary>
public sealed partial class NoticeLine : ObservableObject
{
    public NoticeLine(string text, string? sticker) { Text = text; Sticker = sticker; }

    public string Text { get; }
    public string? Sticker { get; }
    public bool HasSticker => Sticker is not null;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(Moving))] private bool _big;

    /// <summary>Big, and Windows animates what's in windows (Settings › Accessibility › Animation effects): still otherwise.</summary>
    public bool Moving => Big && SystemParameters.ClientAreaAnimation;
}
