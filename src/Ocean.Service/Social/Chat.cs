using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using Ocean.Core;
using Ocean.Core.Crypto;
using Ocean.Core.Media;
using Ocean.Core.Protocol;
using Ocean.Service.Discovery;
using Ocean.Service.Peers;
using Ocean.Service.State;

namespace Ocean.Service.Social;

/// <summary>
/// Chat with other PCs. Each conversation lives in <c>chat\{node}.json</c> on the two PCs that are in it and nowhere
/// else. A message is written here first (so it shows at once and survives a restart), then delivered with
/// <c>POST /p/chat</c>; while the other PC is offline, unreachable or runs an Ocean without chat, it waits and goes
/// when that changes (the PC comes back or is updated, or a retry every minute). Read receipts (<c>/p/chat/seen</c>)
/// and "typing…" (<c>/p/chat/typing</c>) travel the same way; read receipts only while the setting is on. A reply
/// carries a quote of the message it answers; a reaction (one emoji per person and message) goes with
/// <c>/p/chat/react</c> after the messages before it, and waits as they do.
/// </summary>
public sealed class Chat : IDisposable
{
    private sealed class Message
    {
        public string Id { get; set; } = "";
        public bool Mine { get; set; }
        public string Text { get; set; } = "";
        public DateTimeOffset SentAt { get; set; }
        /// <summary>When it was written or arrived here (this PC's clock): the order of the conversation.</summary>
        public DateTimeOffset At { get; set; }
        public ChatVideoDto? Video { get; set; }
        public ChatFileDto? File { get; set; }
        /// <summary>Mine, with a file: where it is on this PC (the other PC fetches it from there; never sent).</summary>
        public string? FilePath { get; set; }
        public ChatScreenDto? Screen { get; set; }
        public string? Sticker { get; set; }
        public string State { get; set; } = "";
        public string? Reason { get; set; }
        public bool Read { get; set; }
        /// <summary>The message it answers, quoted (Mine: from this PC's side).</summary>
        public ChatReplyDto? ReplyTo { get; set; }
        public string? MyReaction { get; set; }
        public string? TheirReaction { get; set; }
        /// <summary>My reaction (or taking it back) hasn't reached the other PC yet.</summary>
        public bool ReactionPending { get; set; }
    }

    private sealed class Conversation
    {
        public string PeerId { get; set; } = "";
        public string Name { get; set; } = "";
        public List<Message> Messages { get; set; } = new();
        /// <summary>The last message of theirs I told them I've seen (null: none yet).</summary>
        public string? SeenToldUpTo { get; set; }
        /// <summary>Emptied on this PC then (Clear): still listed, with nothing in it.</summary>
        public DateTimeOffset? ClearedAt { get; set; }
    }

    private readonly PeerRegistry _registry;
    private readonly PeerClient _client;
    private readonly PeerService _peers;
    private readonly ConfigStore _config;
    private readonly StickerStore _stickers;
    private readonly ChatPreviews _previews;
    private readonly EventHub _events;
    private readonly NodeIdentity _me;
    private readonly ILogger<Chat> _log;
    private readonly string _dir;
    private readonly object _lock = new();
    private readonly Dictionary<string, Conversation> _convs = new(StringComparer.Ordinal);
    private readonly HashSet<string> _dirty = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _sending = new(StringComparer.Ordinal);
    /// <summary>Per PC, the message of mine on its way there right now (under the lock): too late to take back.</summary>
    private readonly Dictionary<string, string> _inFlight = new(StringComparer.Ordinal);
    /// <summary>Per sender, when its last messages arrived (a burst limit).</summary>
    private readonly Dictionary<string, Queue<DateTimeOffset>> _arrivals = new(StringComparer.Ordinal);
    private readonly Timer _save;
    private readonly Timer _retry;

    public Chat(PeerRegistry registry, PeerClient client, PeerService peers, ConfigStore config, StickerStore stickers, ChatPreviews previews, EventHub events, NodeIdentity me, ILogger<Chat> log)
    {
        _registry = registry; _client = client; _peers = peers; _config = config; _stickers = stickers; _previews = previews; _events = events; _me = me; _log = log;
        _dir = Path.Combine(OceanDefaults.DataDir, "chat");
        Directory.CreateDirectory(_dir);
        Load();
        PrunePreviews();
        _save = new Timer(_ => Flush(), null, _dirty.Count > 0 ? 1000 : Timeout.Infinite, Timeout.Infinite);
        // what couldn't go (no answer, a refusal) is tried again now and then; a PC coming back is not waited for
        _retry = new Timer(_ => RetryAll(), null, TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(1));
        _registry.Changed += (p, change) =>
        {
            if (change is PeerChange.Added or PeerChange.Online or PeerChange.VersionChanged) _ = DeliverSoonAsync(p.Id);
            if (change is PeerChange.Online) FetchMissingStickers(p.Id);
            if (change is PeerChange.Added or PeerChange.Updated) Rename(p.Id);
        };
    }

    // ------------------------------------------------------------------ what the app reads

    public List<ChatConversationDto> Conversations()
    {
        lock (_lock)
            return _convs.Values.Where(c => c.Messages.Count > 0 || c.ClearedAt is not null)
                .OrderByDescending(c => c.Messages.Count > 0 ? c.Messages[^1].At : c.ClearedAt!.Value)
                .Select(c => new ChatConversationDto
                {
                    PeerId = c.PeerId, Name = c.Name, Last = c.Messages.Count > 0 ? Dto(c, c.Messages[^1]) : null,
                    Unread = c.Messages.Count(m => !m.Mine && !m.Read),
                    Waiting = c.Messages.Count(m => m.Mine && m.State == ChatStates.Waiting),
                }).ToList();
    }

    /// <summary>A conversation's messages, oldest first: the last <paramref name="limit"/> (before <paramref name="before"/>, a message id).</summary>
    public List<ChatMessageDto> Messages(string peerId, string? before, int limit)
    {
        lock (_lock)
        {
            if (!_convs.TryGetValue(peerId, out var c)) return new();
            var end = c.Messages.Count;
            if (before is not null) { var i = c.Messages.FindIndex(m => m.Id == before); if (i >= 0) end = i; }
            var start = Math.Max(0, end - Math.Clamp(limit, 1, 500));
            return c.Messages.Skip(start).Take(end - start).Select(m => Dto(c, m)).ToList();
        }
    }

    /// <summary>Every conversation's messages with all the words of <paramref name="query"/> (see <see cref="ChatSearch"/>), newest first.</summary>
    public List<ChatSearchHitDto> Search(string query, int limit)
    {
        var words = ChatSearch.Words(query);
        if (words.Length == 0) return new();
        lock (_lock)
            return _convs.Values
                .SelectMany(c => c.Messages.Where(m => ChatSearch.HasAll($"{m.Text}\n{m.File?.Name}\n{m.Video?.Name}\n{m.Screen?.Title}", words)).Select(m => (c, m)))
                .OrderByDescending(x => x.m.SentAt).Take(Math.Clamp(limit, 1, ChatSearch.MaxHits))
                .Select(x => new ChatSearchHitDto { Name = x.c.Name, Message = Dto(x.c, x.m) }).ToList();
    }

    public int UnreadTotal()
    {
        lock (_lock) return _convs.Values.Sum(c => c.Messages.Count(m => !m.Mine && !m.Read));
    }

    // ------------------------------------------------------------------ writing

    /// <summary>Cleans a message: line breaks kept, other control characters dropped, trimmed; null when empty or too long.</summary>
    public static string? Clean(string? text)
    {
        if (text is null) return null;
        var t = new string(text.Replace("\r\n", "\n").Where(c => c == '\n' || !char.IsControl(c)).ToArray()).Trim();
        while (t.Contains("\n\n\n")) t = t.Replace("\n\n\n", "\n\n");
        return t.Length > ChatLimits.MaxLength ? null : t;
    }

    private static ChatVideoDto? CleanVideo(ChatVideoDto? v)
    {
        if (v is null || v.OwnerId.Length is 0 or > 128 || v.ItemId.Length is 0 or > 64) return null;
        return new ChatVideoDto
        {
            OwnerId = v.OwnerId, ItemId = v.ItemId, Name = v.Name.Length > 260 ? v.Name[..260] : v.Name, Size = Math.Max(0, v.Size),
            DurationMs = v.DurationMs is > 0 ? v.DurationMs : null, AtSeconds = v.AtSeconds is { } at && at >= 0 ? Math.Round(at, 1) : null,
        };
    }

    private static ChatFileDto? CleanFile(ChatFileDto? f)
    {
        if (f is null) return null;
        // only a name: never a folder of the other PC's
        var name = Path.GetFileName(f.Name.Replace('/', '\\')).Trim();
        if (name.Length == 0) return null;
        // a picture or a video with its preview: shown as such (the preview itself is checked where it comes in)
        var media = f.Kind is MediaKinds.Image or MediaKinds.Video && ChatPreview.IsHash(f.Preview)
                    && f.Width is > 0 and <= ChatPreview.MaxSide && f.Height is > 0 and <= ChatPreview.MaxSide;
        return new ChatFileDto
        {
            Name = name.Length > 260 ? name[..260] : name, Size = Math.Max(0, f.Size),
            Kind = media ? f.Kind : null, Preview = media ? f.Preview : null, Width = media ? f.Width : null, Height = media ? f.Height : null,
            DurationMs = media && f.Kind == MediaKinds.Video && f.DurationMs is > 0 ? f.DurationMs : null,
        };
    }

    /// <summary>A file card without its preview (the preview isn't here to show).</summary>
    private static ChatFileDto Plain(ChatFileDto f) => new() { Name = f.Name, Size = f.Size };

    private static ChatScreenDto? CleanScreen(ChatScreenDto? s)
    {
        if (s is null || s.SessionId.Length is 0 or > 64) return null;
        return new ChatScreenDto { SessionId = s.SessionId, Title = s.Title.Length > 200 ? s.Title[..200] : s.Title };
    }

    /// <summary>A file, a screen or a sticker: an Ocean without them can't take the message (it waits for its update, and holds up nothing else).</summary>
    private static bool HasCard(Message m) => m.File is not null || m.Screen is not null || m.Sticker is not null;

    private static string? CleanSticker(string? id) => ChatLimits.IsStickerId(id) ? id : null;

    /// <summary>A quote from another PC: <paramref name="theirs"/> turns its "the sender's own" into this PC's "mine".</summary>
    private static ChatReplyDto? CleanReply(ChatReplyDto? r, bool theirs)
    {
        if (r is null || r.Id.Length is 0 or > 64) return null;
        var text = (Clean(r.Text) ?? "").ReplaceLineEndings(" ");
        return new ChatReplyDto
        {
            Id = r.Id, Mine = theirs ? !r.Mine : r.Mine, Sticker = CleanSticker(r.Sticker),
            Text = text.Length > ChatLimits.ReplyTextLength ? text[..ChatLimits.ReplyTextLength].TrimEnd() + "…" : text,
        };
    }

    /// <summary>A message, quoted by a reply: whose, and a line of it (its words, else what it carries).</summary>
    private static ChatReplyDto Quote(Message m)
    {
        var text = m.Text.ReplaceLineEndings(" ").Trim();
        if (text.Length == 0)
            text = m.Video is { } v ? "Video: " + v.Name
                : m.File is { } f ? (f.Preview is null ? "File: " : f.Kind == MediaKinds.Image ? "Picture: " : f.Kind == MediaKinds.Video ? "Video: " : "File: ") + f.Name
                : m.Screen is { } sc ? "Screen" + (sc.Title.Length > 0 ? ": " + sc.Title : "")
                : m.Sticker is not null ? "Sticker" : "";
        if (text.Length > ChatLimits.ReplyTextLength) text = text[..ChatLimits.ReplyTextLength].TrimEnd() + "…";
        return new ChatReplyDto { Id = m.Id, Mine = m.Mine, Text = text, Sticker = m.Sticker };
    }

    /// <summary>
    /// I write to <paramref name="peerId"/>: kept here, shown at once, delivered now or when that PC can take it.
    /// <paramref name="preview"/>: the file's, made from it (<see cref="ChatPreviews.MakeAsync"/>), for a picture or a video.
    /// </summary>
    public ChatMessageDto? Send(string peerId, ChatSendDto send, ChatPreviews.Made? preview, out string? error)
    {
        error = null;
        var text = Clean(send.Text);
        var video = CleanVideo(send.Video);
        var screen = CleanScreen(send.Screen);
        var sticker = CleanSticker(send.Sticker);
        if (send.Sticker is not null && sticker is null) { error = "That isn't a sticker."; return null; }
        // one someone made: the other PC fetches it from here, so it must be here
        if (StickerFile.HashOf(sticker) is { } own && !_stickers.Has(own)) { error = "That sticker isn't on this PC any more."; return null; }
        ChatFileDto? file = null;
        string? filePath = null;
        if (text is null) { error = $"A message can be at most {ChatLimits.MaxLength} characters."; return null; }
        if (!string.IsNullOrWhiteSpace(send.FilePath))
        {
            try
            {
                var fi = new FileInfo(send.FilePath);
                if (!fi.Exists) { error = Directory.Exists(send.FilePath) ? "Pick a file, not a folder." : "That file isn't there any more."; return null; }
                file = new ChatFileDto { Name = fi.Name, Size = fi.Length };
                if (preview is not null)
                {
                    file.Kind = preview.Kind; file.Preview = preview.Hash; file.Width = preview.Width; file.Height = preview.Height;
                    file.DurationMs = preview.DurationMs;
                }
                filePath = fi.FullName;
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
            {
                error = "That file can't be read."; return null;
            }
        }
        if ((video is not null ? 1 : 0) + (file is not null ? 1 : 0) + (screen is not null ? 1 : 0) + (sticker is not null ? 1 : 0) > 1) { error = "A message carries one video, file, screen or sticker."; return null; }
        if (sticker is not null && text.Length > 0) { error = "A sticker goes alone."; return null; }
        if (text.Length == 0 && video is null && file is null && screen is null && sticker is null) { error = "The message is empty."; return null; }
        if (peerId == _me.NodeId) { error = "That's this PC."; return null; }
        lock (_lock)
            if (!_convs.ContainsKey(peerId) && !_registry.TryGet(peerId, out _)) { error = "That PC isn't known here."; return null; }
        var now = DateTimeOffset.UtcNow;
        ChatMessageDto dto;
        string name;
        lock (_lock)
        {
            var c = Get(peerId);
            // (a reply to a message no longer here goes as a message alone)
            var answered = send.ReplyToId is { Length: > 0 } rid ? c.Messages.FirstOrDefault(x => x.Id == rid) : null;
            var m = new Message
            {
                Id = Guid.NewGuid().ToString("N")[..16], Mine = true, Text = text, SentAt = now, At = now, Video = video,
                File = file, FilePath = filePath, Screen = screen, Sticker = sticker, ReplyTo = answered is null ? null : Quote(answered),
                State = ChatStates.Waiting, Reason = _registry.TryGetOnline(peerId, out _) ? null : "offline",
            };
            Add(c, m);
            dto = Dto(c, m); name = c.Name;
        }
        _events.Publish("chat", new ChatEventDto { PeerId = peerId, Name = name, Message = dto, Unread = UnreadTotal() });
        _ = DeliverAsync(peerId);
        return dto;
    }

    /// <summary>
    /// My reaction to a message of the conversation (either one's): <paramref name="emoji"/>, or null to take mine back.
    /// Shown at once, sent after the messages before it (waits as they do).
    /// </summary>
    public ChatMessageDto? React(string peerId, string messageId, string? emoji, out string? error)
    {
        error = null;
        if (emoji is { Length: 0 }) emoji = null;
        if (emoji is not null && !ChatLimits.IsReaction(emoji)) { error = "A reaction is one emoji."; return null; }
        ChatMessageDto dto;
        lock (_lock)
        {
            if (!_convs.TryGetValue(peerId, out var c) || c.Messages.FirstOrDefault(m => m.Id == messageId) is not { } m) { error = "That message isn't here any more."; return null; }
            if (m.MyReaction == emoji) return Dto(c, m);
            m.MyReaction = emoji;
            m.ReactionPending = true;
            Dirty(peerId);
            dto = Dto(c, m);
        }
        _events.Publish("chatUpdate", new ChatEventDto { PeerId = peerId, Message = dto, Unread = UnreadTotal() });
        _ = DeliverAsync(peerId);
        return dto;
    }

    /// <summary>I've read the conversation: its messages count as read, and the other PC is told (read receipts on).</summary>
    public void MarkRead(string peerId)
    {
        var changed = false;
        lock (_lock)
        {
            if (!_convs.TryGetValue(peerId, out var c)) return;
            foreach (var m in c.Messages.Where(m => !m.Mine && !m.Read)) { m.Read = true; changed = true; }
            if (changed) Dirty(peerId);
        }
        if (changed) _events.Publish("chatRead", new ChatEventDto { PeerId = peerId, Unread = UnreadTotal() });
        _ = TellSeenAsync(peerId);
    }

    /// <summary>
    /// Empties a conversation on this PC; it stays in the list, and the other PC keeps its copy. Mine that still waited
    /// for that PC are dropped with the rest: they are not sent.
    /// </summary>
    public bool Clear(string peerId)
    {
        int count, dropped;
        lock (_lock)
        {
            if (!_convs.TryGetValue(peerId, out var c)) return false;
            count = c.Messages.Count;
            dropped = c.Messages.Count(m => m.Mine && m.State == ChatStates.Waiting);
            c.Messages.Clear();
            c.SeenToldUpTo = null;
            c.ClearedAt = DateTimeOffset.UtcNow;
            Dirty(peerId);
        }
        _log.LogInformation("chat: cleared a conversation ({Count} messages, {Dropped} not sent)", count, dropped);
        PrunePreviews();
        _events.Publish("chatCleared", new ChatEventDto { PeerId = peerId, Unread = UnreadTotal() });
        return true;
    }

    /// <summary>
    /// Takes back a message of mine that still waits for the other PC: gone from this PC, never sent. Refused once it
    /// is there, or while it is on its way (it may be there already).
    /// </summary>
    public bool Unsend(string peerId, string id, out string? error)
    {
        lock (_lock)
        {
            if (!_convs.TryGetValue(peerId, out var c) || c.Messages.FirstOrDefault(m => m.Id == id) is not { } m) { error = null; return false; }
            if (!m.Mine || m.State != ChatStates.Waiting) { error = "It has reached their PC already."; return false; }
            if (_inFlight.TryGetValue(peerId, out var going) && going == id) { error = "It is on its way to their PC right now."; return false; }
            c.Messages.Remove(m);
            Dirty(peerId);
        }
        _log.LogInformation("chat: a waiting message taken back");
        PrunePreviews();
        _events.Publish("chatRemoved", new ChatEventDto { PeerId = peerId, Ids = new() { id }, Unread = UnreadTotal() });
        error = null;
        return true;
    }

    /// <summary>Forgets a conversation on this PC (the other PC keeps its copy).</summary>
    public bool Delete(string peerId)
    {
        lock (_lock)
        {
            if (!_convs.Remove(peerId)) return false;
            _dirty.Remove(peerId);
        }
        try { File.Delete(PathOf(peerId)); } catch (Exception ex) { _log.LogWarning(ex, "chat: delete failed"); }
        PrunePreviews();
        _events.Publish("chatRead", new ChatEventDto { PeerId = peerId, Unread = UnreadTotal() });
        return true;
    }

    /// <summary>I'm typing to <paramref name="peerId"/>: told at once if it's there, never kept.</summary>
    public async Task TypingAsync(string peerId)
    {
        if (!_registry.TryGetOnline(peerId, out var peer)) return;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var req = _client.Build(peer, HttpMethod.Post, "/p/chat/typing");
            req.Content = JsonContent.Create(new { }, options: Json.Options);
            using var resp = await _client.SendAsync(req, HttpCompletionOption.ResponseContentRead, cts.Token);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException) { }
    }

    // ------------------------------------------------------------------ from other PCs

    /// <summary>
    /// Stickers people made that this PC's conversation with <paramref name="peerId"/> shows and that aren't here (that
    /// PC was offline when they were wanted, or they left the cache): fetched now that it is back.
    /// </summary>
    private void FetchMissingStickers(string peerId)
    {
        List<string> missing;
        lock (_lock)
            missing = _convs.TryGetValue(peerId, out var c)
                ? c.Messages.SelectMany(m => new[] { m.Sticker, m.ReplyTo?.Sticker }).Select(StickerFile.HashOf).OfType<string>()
                    .Distinct().Where(h => !_stickers.Has(h)).TakeLast(20).ToList()
                : new();
        foreach (var hash in missing) _ = _stickers.FetchAsync(hash, new[] { peerId }, again: true);
    }

    /// <summary>
    /// The PCs a sticker someone made can be fetched from: those whose conversations show it (in a message of theirs
    /// first, or quoted), the latest first.
    /// </summary>
    public List<string> StickerSources(string id)
    {
        lock (_lock)
            return _convs.Values
                .Select(c => (c.PeerId, Last: c.Messages.LastOrDefault(m => m.Sticker == id || m.ReplyTo?.Sticker == id), Theirs: c.Messages.Any(m => !m.Mine && m.Sticker == id)))
                .Where(x => x.Last is not null)
                .OrderByDescending(x => x.Theirs).ThenByDescending(x => x.Last!.At)
                .Select(x => x.PeerId).ToList();
    }

    /// <summary>A message from the calling PC. False when refused (too long, too many at once).</summary>
    public bool Receive(string fromId, string fromName, ChatWireDto wire, out string? error)
    {
        error = null;
        var text = Clean(wire.Text);
        var video = CleanVideo(wire.Video);
        var file = CleanFile(wire.File);
        // its preview comes inside it: kept when it is the one the file names, else the file shows as a card
        if (file?.Preview is { } want && !(ChatPreview.LooksRight(wire.Preview) && ChatPreview.Hash(wire.Preview!) == want && _previews.Put(wire.Preview) == want))
            file = Plain(file);
        var screen = CleanScreen(wire.Screen);
        var sticker = CleanSticker(wire.Sticker);
        if (wire.Id.Length is 0 or > 64) { error = "bad id"; return false; }
        if (text is null || (text.Length == 0 && video is null && file is null && screen is null && sticker is null)) { error = "empty or too long"; return false; }
        var now = DateTimeOffset.UtcNow;
        ChatMessageDto dto;
        string name;
        lock (_lock)
        {
            var c = Get(fromId, fromName);
            if (c.Messages.Any(m => m.Id == wire.Id && !m.Mine)) return true; // delivered twice (an answer lost on the way)
            if (!_arrivals.TryGetValue(fromId, out var times)) _arrivals[fromId] = times = new Queue<DateTimeOffset>();
            while (times.Count > 0 && now - times.Peek() > TimeSpan.FromSeconds(ChatLimits.BurstSeconds)) times.Dequeue();
            if (times.Count >= ChatLimits.Burst) { error = "too many messages at once"; return false; }
            times.Enqueue(now);
            // their clock may be off: never in the future here
            var m = new Message
            {
                Id = wire.Id, Text = text, SentAt = wire.SentAt > now ? now : wire.SentAt, At = now, Video = video, File = file, Screen = screen, Sticker = sticker,
                ReplyTo = CleanReply(wire.ReplyTo, theirs: true),
            };
            Add(c, m);
            dto = Dto(c, m); name = c.Name;
        }
        _log.LogInformation("chat: a message from {Name}", name);
        _events.Publish("chat", new ChatEventDto { PeerId = fromId, Name = name, Message = dto, Unread = UnreadTotal() });
        // a sticker someone made (or quoted): fetched now from the PC that sent it, while it's surely there
        foreach (var id in new[] { dto.Sticker, dto.ReplyTo?.Sticker })
            if (StickerFile.HashOf(id) is { } hash && !_stickers.Has(hash)) _ = _stickers.FetchAsync(hash, new[] { fromId });
        return true;
    }

    /// <summary>The calling PC's reaction to a message of our conversation (or taking it back). False when refused (too many at once).</summary>
    public bool ReceiveReaction(string fromId, ChatReactDto react)
    {
        var emoji = ChatLimits.IsReaction(react.Emoji) ? react.Emoji : null;
        var now = DateTimeOffset.UtcNow;
        ChatMessageDto dto;
        lock (_lock)
        {
            if (!_convs.TryGetValue(fromId, out var c) || c.Messages.FirstOrDefault(m => m.Id == react.Id) is not { } m) return true; // (cleared here: nothing to show it on)
            if (m.TheirReaction == emoji) return true;
            if (!_arrivals.TryGetValue(fromId, out var times)) _arrivals[fromId] = times = new Queue<DateTimeOffset>();
            while (times.Count > 0 && now - times.Peek() > TimeSpan.FromSeconds(ChatLimits.BurstSeconds)) times.Dequeue();
            if (times.Count >= ChatLimits.Burst) return false;
            times.Enqueue(now);
            m.TheirReaction = emoji;
            Dirty(fromId);
            dto = Dto(c, m);
        }
        _events.Publish("chatUpdate", new ChatEventDto { PeerId = fromId, Message = dto, Unread = UnreadTotal() });
        return true;
    }

    /// <summary>The calling PC has seen my messages up to <paramref name="upTo"/>.</summary>
    public void Seen(string fromId, string upTo)
    {
        List<string> ids;
        lock (_lock)
        {
            if (!_convs.TryGetValue(fromId, out var c)) return;
            var i = c.Messages.FindIndex(m => m.Mine && m.Id == upTo);
            if (i < 0) return;
            ids = new();
            for (var k = 0; k <= i; k++)
            {
                var m = c.Messages[k];
                if (!m.Mine || m.State == ChatStates.Seen) continue;
                m.State = ChatStates.Seen; m.Reason = null; ids.Add(m.Id);
            }
            if (ids.Count == 0) return;
            Dirty(fromId);
        }
        _events.Publish("chatState", new ChatEventDto { PeerId = fromId, Ids = ids, State = ChatStates.Seen });
    }

    /// <summary>The calling PC is typing to me.</summary>
    public void Typing(string fromId)
    {
        string name;
        lock (_lock) name = _convs.TryGetValue(fromId, out var c) ? c.Name : _peers.NameOf(fromId);
        _events.Publish("chatTyping", new ChatEventDto { PeerId = fromId, Name = name });
    }

    /// <summary>
    /// A file I offered <paramref name="callerId"/> in a message: where it is here and what it is called. Only that PC
    /// gets it, and only while the message is kept (cleared or deleted here: no longer offered).
    /// </summary>
    public (string Path, string Name)? OfferedFile(string callerId, string messageId)
    {
        lock (_lock)
            return _convs.TryGetValue(callerId, out var c) && c.Messages.FirstOrDefault(m => m.Mine && m.Id == messageId) is { File: { } f, FilePath: { } path }
                ? (path, f.Name) : null;
    }

    /// <summary>
    /// The file of a message that has no preview (sent before previews), to make one from: mine where I sent it from;
    /// theirs where the app says it was downloaded (<paramref name="downloaded"/>: of the size the message says). Null
    /// when there's no such message, it has a preview already, or the file isn't here.
    /// </summary>
    public string? PreviewSource(string peerId, string messageId, string? downloaded)
    {
        Message? m;
        lock (_lock) m = _convs.TryGetValue(peerId, out var c) ? c.Messages.FirstOrDefault(x => x.Id == messageId) : null;
        if (m?.File is not { Preview: null } f) return null;
        var path = m.Mine ? m.FilePath : downloaded;
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists || (!m.Mine && fi.Length != f.Size)) return null;
            return fi.FullName;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException) { return null; }
    }

    /// <summary>A preview made for a message that had none (<see cref="PreviewSource"/>): kept with it here; the message as it is now.</summary>
    public ChatMessageDto? AttachPreview(string peerId, string messageId, ChatPreviews.Made preview)
    {
        lock (_lock)
        {
            if (!_convs.TryGetValue(peerId, out var c) || c.Messages.FirstOrDefault(x => x.Id == messageId) is not { File: { } f } m) return null;
            if (f.Preview is null)
            {
                m.File = new ChatFileDto
                {
                    Name = f.Name, Size = f.Size, Kind = preview.Kind, Preview = preview.Hash, Width = preview.Width, Height = preview.Height,
                    DurationMs = preview.DurationMs,
                };
                Dirty(peerId);
            }
            return Dto(c, m);
        }
    }

    /// <summary>A file <paramref name="peerId"/> offered me in a message (to fetch it), or null.</summary>
    public ChatFileDto? TheirFile(string peerId, string messageId)
    {
        lock (_lock)
            return _convs.TryGetValue(peerId, out var c) ? c.Messages.FirstOrDefault(m => !m.Mine && m.Id == messageId)?.File : null;
    }

    /// <summary>The previews no message kept here shows any more go (in the background).</summary>
    private void PrunePreviews()
    {
        List<string> keep;
        lock (_lock) keep = _convs.Values.SelectMany(c => c.Messages).Select(m => m.File?.Preview).OfType<string>().Distinct().ToList();
        _ = Task.Run(() => _previews.Prune(keep));
    }

    /// <summary>The name of the PC a conversation is with, as last known.</summary>
    public string NameOf(string peerId)
    {
        lock (_lock) return _convs.TryGetValue(peerId, out var c) && c.Name.Length > 0 ? c.Name : _peers.NameOf(peerId);
    }

    // ------------------------------------------------------------------ delivery

    private async Task DeliverSoonAsync(string peerId)
    {
        await Task.Delay(TimeSpan.FromSeconds(2)); // (a PC that just appeared is still settling its addresses)
        await DeliverAsync(peerId);
        await TellSeenAsync(peerId);
    }

    private void RetryAll()
    {
        List<string> waiting;
        lock (_lock) waiting = _convs.Values.Where(c => c.Messages.Any(m => (m.Mine && m.State == ChatStates.Waiting) || m.ReactionPending)).Select(c => c.PeerId).ToList();
        foreach (var id in waiting) if (_registry.TryGetOnline(id, out _)) _ = DeliverAsync(id);
    }

    /// <summary>
    /// Sends what waits for <paramref name="peerId"/>, oldest first; stops at the first that can't go. A file or a
    /// screen an Ocean without them refuses waits for its update and is passed over: the words behind it still go.
    /// </summary>
    private async Task DeliverAsync(string peerId)
    {
        var gate = _sending.GetOrAdd(peerId, _ => new SemaphoreSlim(1, 1));
        if (!await gate.WaitAsync(0)) return; // already at it: what was added meanwhile goes in the same pass
        var allSent = false;
        try
        {
            var passed = new HashSet<string>(StringComparer.Ordinal);
            while (true)
            {
                Message? next;
                lock (_lock)
                {
                    next = _convs.TryGetValue(peerId, out var c) ? c.Messages.FirstOrDefault(m => m.Mine && m.State == ChatStates.Waiting && !passed.Contains(m.Id)) : null;
                    // on its way from now: it can't be taken back (Unsend) until it's known whether it got there
                    if (next is not null) _inFlight[peerId] = next.Id;
                }
                // the messages have gone (or wait for an update): then the reactions, to what is there by now
                if (next is null) { allSent = await ReactAllAsync(peerId, passed); return; }
                (bool Ok, string Reason) sent = (false, "unreachable");
                var nowDelivered = false;
                try { sent = await PostAsync(peerId, next); }
                finally
                {
                    // there: delivered in the same step as it stops being on its way, so it's never taken back once there
                    lock (_lock)
                    {
                        _inFlight.Remove(peerId);
                        // (a receipt may have beaten the answer: then it's seen already)
                        nowDelivered = sent.Ok && next.State == ChatStates.Waiting;
                        if (nowDelivered) { next.State = ChatStates.Delivered; next.Reason = null; Dirty(peerId); }
                    }
                }
                var (ok, reason) = sent;
                if (ok)
                {
                    if (nowDelivered) _events.Publish("chatState", new ChatEventDto { PeerId = peerId, Ids = new() { next.Id }, State = ChatStates.Delivered });
                    continue;
                }
                if (reason == "old" && HasCard(next)) { passed.Add(next.Id); SetState(peerId, next, ChatStates.Waiting, reason); continue; }
                // what waits behind it waits for the same reason
                List<Message> all;
                lock (_lock) all = _convs.TryGetValue(peerId, out var c2) ? c2.Messages.Where(m => m.Mine && m.State == ChatStates.Waiting && !passed.Contains(m.Id)).ToList() : new();
                foreach (var w in all) SetState(peerId, w, ChatStates.Waiting, reason);
                return;
            }
        }
        finally
        {
            gate.Release();
            // a reaction given while this pass was past them: another pass (only after one where everything went)
            bool more;
            lock (_lock) more = allSent && _convs.TryGetValue(peerId, out var c) && c.Messages.Any(m => m.ReactionPending);
            if (more) _ = DeliverAsync(peerId);
        }
    }

    /// <summary>
    /// My reactions the other PC hasn't had yet (not to a message of mine still waiting: that goes first). False when
    /// one couldn't go (offline, unreachable, an Ocean without reactions: they wait).
    /// </summary>
    private async Task<bool> ReactAllAsync(string peerId, HashSet<string> notThere)
    {
        while (true)
        {
            Message? m;
            lock (_lock) m = _convs.TryGetValue(peerId, out var c) ? c.Messages.FirstOrDefault(x => x.ReactionPending && !notThere.Contains(x.Id)) : null;
            if (m is null) return true;
            string? sent;
            lock (_lock) sent = m.MyReaction;
            if (!_registry.TryGetOnline(peerId, out var peer)) return false;
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                using var req = _client.Build(peer, HttpMethod.Post, "/p/chat/react");
                req.Content = JsonContent.Create(new ChatReactDto { Id = m.Id, Emoji = sent }, options: Json.Options);
                using var resp = await _client.SendAsync(req, HttpCompletionOption.ResponseContentRead, cts.Token);
                // (404: an Ocean without reactions; it is tried again when it is updated)
                if (!resp.IsSuccessStatusCode) return false;
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException or PeerUnavailableException) { return false; }
            lock (_lock)
            {
                // (changed again meanwhile: that goes next)
                if (m.MyReaction == sent) m.ReactionPending = false;
                Dirty(peerId);
            }
        }
    }

    private async Task<(bool Ok, string Reason)> PostAsync(string peerId, Message m)
    {
        if (!_registry.TryGetOnline(peerId, out var peer)) return (false, "offline");
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            // a file, a screen or a sticker goes where only an Ocean that shows them answers (an older one: 404, as without
            // chat); a sticker someone made, where only one that fetches it does
            using var req = _client.Build(peer, HttpMethod.Post, StickerFile.IsId(m.Sticker) ? "/p/chat/custom" : HasCard(m) ? "/p/chat/card" : "/p/chat");
            // a picture's or a video's preview goes inside (gone from here: the file goes as a card)
            var preview = m.File?.Preview is { } hash ? _previews.Read(hash) : null;
            var file = m.File is { Preview: not null } f && preview is null ? Plain(f) : m.File;
            req.Content = JsonContent.Create(new ChatWireDto
            {
                Id = m.Id, Text = m.Text, SentAt = m.SentAt, Video = m.Video, File = file, Preview = preview, Screen = m.Screen, Sticker = m.Sticker, ReplyTo = m.ReplyTo,
            }, options: Json.Options);
            using var resp = await _client.SendAsync(req, HttpCompletionOption.ResponseContentRead, cts.Token);
            if (resp.IsSuccessStatusCode) return (true, "");
            // an Ocean without chat (or without cards) answers 404: kept until it is updated (VersionChanged tries again)
            if (resp.StatusCode == HttpStatusCode.NotFound) return (false, "old");
            // reached through other PCs none of which passes messages on (400, "unsupported"), and its Ocean too old for
            // the name every bridge passes (Via.Tunneled): kept until it or a PC in between is updated (the retry every
            // minute tries again; a new version comes with its catalog)
            if (peer.Bridged && resp.StatusCode == HttpStatusCode.BadRequest) return (false, "bridge");
            _log.LogInformation("chat: {Peer} refused a message ({Status})", peer.Name, (int)resp.StatusCode);
            return (false, "unreachable");
        }
        catch (HttpRequestException ex) when (peer.Bridged && ex.StatusCode == HttpStatusCode.BadRequest)
        {
            // (the same, said by our side: every PC in between refused messages a moment ago)
            return (false, "bridge");
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException or PeerUnavailableException)
        {
            _log.LogDebug("chat: message for {Peer} not delivered yet: {Msg}", peer.Name, ex.Message);
            return (false, "unreachable");
        }
    }

    private void SetState(string peerId, Message m, string state, string? reason)
    {
        lock (_lock)
        {
            if (m.State == state && m.Reason == reason) return;
            if (m.State == ChatStates.Seen) return; // (a receipt may beat the answer to the message itself)
            m.State = state; m.Reason = reason;
            Dirty(peerId);
        }
        _events.Publish("chatState", new ChatEventDto { PeerId = peerId, Ids = new() { m.Id }, State = state, Reason = reason });
    }

    /// <summary>Tells the other PC up to which of its messages I've read (read receipts on, and something new to tell).</summary>
    private async Task TellSeenAsync(string peerId)
    {
        if (!_config.Current.ChatReadReceipts) return;
        string? upTo;
        lock (_lock)
        {
            if (!_convs.TryGetValue(peerId, out var c)) return;
            upTo = c.Messages.LastOrDefault(m => !m.Mine && m.Read)?.Id;
            if (upTo is null || upTo == c.SeenToldUpTo) return;
        }
        if (!_registry.TryGetOnline(peerId, out var peer)) return;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var req = _client.Build(peer, HttpMethod.Post, "/p/chat/seen");
            req.Content = JsonContent.Create(new ChatSeenDto { UpTo = upTo }, options: Json.Options);
            using var resp = await _client.SendAsync(req, HttpCompletionOption.ResponseContentRead, cts.Token);
            if (!resp.IsSuccessStatusCode) return;
            lock (_lock) if (_convs.TryGetValue(peerId, out var c)) { c.SeenToldUpTo = upTo; Dirty(peerId); }
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException or PeerUnavailableException) { }
    }

    // ------------------------------------------------------------------ keeping

    private Conversation Get(string peerId, string? name = null)
    {
        if (!_convs.TryGetValue(peerId, out var c))
            _convs[peerId] = c = new Conversation { PeerId = peerId };
        var known = _registry.TryGet(peerId, out _) ? _peers.NameOf(peerId) : null;
        var best = known ?? (string.IsNullOrWhiteSpace(name) ? null : name) ?? (c.Name.Length > 0 ? c.Name : NodeIdentity.ShortId(peerId));
        if (c.Name != best) { c.Name = best; Dirty(peerId); }
        return c;
    }

    private void Rename(string peerId)
    {
        lock (_lock) if (_convs.ContainsKey(peerId)) Get(peerId);
    }

    private void Add(Conversation c, Message m)
    {
        c.Messages.Add(m);
        if (c.Messages.Count > ChatLimits.MaxPerConversation) c.Messages.RemoveRange(0, c.Messages.Count - ChatLimits.MaxPerConversation);
        Dirty(c.PeerId);
    }

    private static ChatMessageDto Dto(Conversation c, Message m) => new()
    {
        Id = m.Id, PeerId = c.PeerId, Mine = m.Mine, Text = m.Text, SentAt = m.SentAt, Video = m.Video,
        File = m.File, FilePath = m.Mine ? m.FilePath : null, Screen = m.Screen, Sticker = m.Sticker,
        State = m.Mine ? m.State : "", Reason = m.Mine ? m.Reason : null, Read = !m.Mine && m.Read,
        ReplyTo = m.ReplyTo, MyReaction = m.MyReaction, TheirReaction = m.TheirReaction,
    };

    private string PathOf(string peerId) => Path.Combine(_dir, peerId[..Math.Min(64, peerId.Length)] + ".json");

    /// <summary>
    /// A conversation changed (under the lock): saved a second after the first change since the last save. Not a
    /// second after the last one: changes coming faster than that, for a while, would put the save off all along,
    /// and a crash or a power cut then would lose all of them.
    /// </summary>
    private void Dirty(string peerId)
    {
        var first = _dirty.Count == 0;
        _dirty.Add(peerId);
        if (first) _save?.Change(1000, Timeout.Infinite);
    }

    private void Flush()
    {
        List<(string Path, string Json)> writes;
        lock (_lock)
        {
            writes = _dirty.Where(_convs.ContainsKey).Select(id => (PathOf(id), Json.Serialize(_convs[id]))).ToList();
            _dirty.Clear();
        }
        foreach (var (path, json) in writes)
            try { AtomicFile.Write(path, json); }
            catch (Exception ex) { _log.LogWarning(ex, "chat: save failed"); }
    }

    private void Load()
    {
        foreach (var f in Directory.EnumerateFiles(_dir, "*.json"))
        {
            try
            {
                var c = Json.Deserialize<Conversation>(File.ReadAllText(f));
                if (c is null || c.PeerId.Length == 0) continue;
                // a message that was on its way when the service stopped: waiting again
                foreach (var m in c.Messages.Where(m => m.Mine && m.State.Length == 0)) m.State = ChatStates.Waiting;
                _convs[c.PeerId] = c;
            }
            catch (Exception ex) { _log.LogWarning(ex, "chat: could not read {File}", Path.GetFileName(f)); }
        }
    }

    public void Dispose()
    {
        _retry.Dispose();
        _save.Dispose();
        Flush();
    }
}
