using Ocean.Core.Media;
using Ocean.Core.Protocol;
using Ocean.Service.Downloads;

namespace Ocean.Service.Peers;

/// <summary>
/// Buffers ahead of the player, as a browser does with a video on the web: while a video from another PC is open,
/// the 30 s from the playhead on are fetched into the stream cache and topped up as it plays (also while paused);
/// a seek starts again from there. The player then reads from the disk; its own requests wait for blocks being
/// fetched instead of fetching them twice, and fetch nothing beyond the window either (<see cref="AllowAsync"/>):
/// at 10:40 with 30 s it is 10:40 to 11:10 that is loaded, at 10:45 up to 11:15, and no further. The app tells
/// where the playhead is about once a second, and gets back how far it is loaded beyond it, for the seek bar. When
/// the player closes (or opens another video, or stops telling for 15 s), reading ahead stops and the video leaves
/// the cache at once: the cache only holds what is being watched. Nothing is read ahead with the stream cache off.
/// <para>
/// Everything goes from the playhead's byte, read off the file's own index (<see cref="TimeIndex"/>: an MP4's sample
/// table, a Matroska file's cues; its average bit rate for others). Not from where the player reads: the in-app
/// player reads in bursts, at first many times faster than it plays (and asks again later for what it had read),
/// so that place said nothing steady about what is loaded ahead of the picture.
/// </para>
/// </summary>
public sealed class ReadAhead : IDisposable
{
    /// <summary>Loaded ahead of the playhead (its bytes from the index: few for a still screen, many for a busy one).</summary>
    private const double AheadSeconds = 30;
    private const long MinAhead = 2L * 1024 * 1024, MaxAhead = 128L * 1024 * 1024, UnknownRate = 8L * 1024 * 1024;
    private static readonly TimeSpan Idle = TimeSpan.FromSeconds(15);
    /// <summary>What stays behind the playhead (seeking back that far is instant; further back comes again).</summary>
    private const double BehindSeconds = 60;
    private const long MinBehind = 8L * 1024 * 1024, MaxBehind = 256L * 1024 * 1024;
    /// <summary>Playing, yet the playhead still and the player waiting at the window's end this long: it is short.</summary>
    private static readonly TimeSpan StuckAfter = TimeSpan.FromSeconds(1.5);
    /// <summary>How long Ocean's player waits for the first word of where it is (see <see cref="AllowAsync"/>).</summary>
    private static readonly TimeSpan FirstWordWait = TimeSpan.FromSeconds(5);
    private DateTime _untoldAt = DateTime.MinValue;

    private sealed class Session
    {
        public required string PeerId;
        public required ItemDto Item;
        /// <summary>Time ↔ byte: the average bit rate's line until the file's own index is read.</summary>
        public required TimeIndex Map;
        /// <summary>The playhead as last told (seconds), and its byte.</summary>
        public double Seconds;
        public long Playhead;
        public DateTime Touched = DateTime.UtcNow;
        /// <summary>The last byte the player was sent (-1: none since the last seek), and when.</summary>
        public long PlayerAt = -1;
        public DateTime PlayerAtTime;
        public double LastSeconds = -1;
        /// <summary>Playing or paused, as the app tells (null: an older app, whose player isn't held to the window).</summary>
        public bool? Playing;
        /// <summary>When the playhead last moved, and when playing last began (after a pause, it hasn't moved yet).</summary>
        public DateTime MovedAt = DateTime.UtcNow, PlayingSince = DateTime.UtcNow;
        /// <summary>
        /// With the file's index: bytes the window was found short by, where the player had to read to go on (its
        /// sound stored far from its picture): the window reaches that much further, until the next seek.
        /// </summary>
        public long Slack;
        /// <summary>
        /// Without it: where the playhead's byte was found (the player stuck there, needing it to go on), and the
        /// bytes a second of the video took on the way. The playhead's byte and the window are reckoned from there
        /// until the next seek, not from the average bit rate (FoundAt &lt; 0: nothing found).
        /// </summary>
        public double FoundAt = -1, FoundRate;
        public long FoundByte;
        public DateTime LastTold, SeekedAt = DateTime.MinValue;
        public readonly StreamCache.AheadMark Mark = new();
        public readonly CancellationTokenSource Cts = new();
    }

    private readonly PeerService _peers;
    private readonly StreamCache _cache;
    private readonly DownloadManager _downloads;
    private readonly ILogger<ReadAhead> _log;
    private readonly object _lock = new();
    private Session? _s;
    // the indexes of the last videos watched (a few KB each): opening one again doesn't read it again
    private readonly Dictionary<string, TimeIndex> _indexes = new();
    private readonly Queue<string> _indexOrder = new();

    public ReadAhead(PeerService peers, StreamCache cache, DownloadManager downloads, ILogger<ReadAhead> log)
    {
        _peers = peers; _cache = cache; _downloads = downloads; _log = log;
    }

    /// <summary>The player is at <paramref name="seconds"/> in this video: read ahead from there; what is loaded now.</summary>
    public BufferDto Touch(string peerId, string itemId, double seconds, bool? playing = null)
    {
        var item = _peers.FindItem(peerId, itemId);
        if (item is not { Size: > 0 } || item.Lock is not null && !item.Unlocked) return new BufferDto();
        // on this PC already (my own copy, a finished download): all of it
        if (_peers.OwnCopyPath(item) is not null || _downloads.CompletedCopy(peerId, item.Id, item.Size) is not null)
            return new BufferDto { Size = item.Size, Ranges = new() { new[] { 0L, item.Size - 1 } }, Local = true };
        if (!_cache.Enabled) return new BufferDto { Size = item.Size };
        Session? old = null, s;
        lock (_lock)
        {
            if (_s is { } cur && cur.PeerId == peerId && cur.Item.Id == item.Id && cur.Item.Size == item.Size && !cur.Cts.IsCancellationRequested) s = cur;
            else
            {
                old = _s;
                var map = Known(item) ?? TimeIndex.Linear(item.Size, (item.DurationMs ?? 0) / 1000.0);
                _s = s = new Session { PeerId = peerId, Item = item, Map = map };
            }
            var now = DateTime.UtcNow;
            s.Touched = now;
            // a seek: back, or further on than playing (up to twice as fast) could have gone; where the player read
            // before counts no more
            if (s.LastSeconds >= 0)
            {
                var played = (now - s.LastTold).TotalSeconds;
                if (seconds < s.LastSeconds - 4 || seconds > s.LastSeconds + played * 2 + 4)
                {
                    s.SeekedAt = now; s.PlayerAt = -1;
                    Interlocked.Exchange(ref s.Slack, 0); s.FoundAt = -1;
                }
            }
            if (Math.Abs(seconds - s.LastSeconds) > 0.05) s.MovedAt = now;
            if (playing == true && s.Playing != true) s.PlayingSince = now;
            s.Playing = playing;
            s.LastSeconds = seconds; s.LastTold = now;
            s.Seconds = Math.Max(0, seconds);
            SetPlayhead(s);
        }
        if (old is not null) Stop(old);
        Start(s); // (once per session)
        _cache.Keep(peerId, item); // (while it is open, a long pause doesn't let it expire)
        var runs = _cache.Cached(peerId, item);
        return new BufferDto { Size = item.Size, Ranges = runs.Select(r => new[] { r.From, r.To }).ToList(), AheadSeconds = Loaded(s, runs) };
    }

    /// <summary>The byte at <paramref name="seconds"/>: from the file's index; without it, from where the playhead's byte was found, else the average's guess. Under <see cref="_lock"/>.</summary>
    private static long ByteAt(Session s, double seconds)
        => !s.Map.Exact && s.FoundAt >= 0 && seconds >= s.FoundAt ? s.FoundByte + (long)(s.FoundRate * (seconds - s.FoundAt)) : s.Map.ByteAt(seconds);

    /// <summary>The time at byte <paramref name="b"/>, the other way round. Under <see cref="_lock"/>.</summary>
    private static double SecondsAt(Session s, long b)
        => !s.Map.Exact && s.FoundAt >= 0 && b >= s.FoundByte ? s.FoundAt + (b - s.FoundByte) / s.FoundRate : s.Map.SecondsAt(b);

    /// <summary>
    /// The playhead's byte, from its time. Without the file's index never beyond where the player reads (it reads
    /// ahead of the picture, so the picture's byte is behind that). Under <see cref="_lock"/>.
    /// </summary>
    private static void SetPlayhead(Session s)
    {
        var at = ByteAt(s, s.Seconds);
        if (!s.Map.Exact && s.PlayerAt >= 0) at = Math.Min(at, s.PlayerAt);
        Interlocked.Exchange(ref s.Playhead, Math.Clamp(at, 0, s.Item.Size - 1));
    }

    /// <summary>
    /// How far beyond the playhead it is loaded, in seconds of the video: the cached run from the playhead's byte (or
    /// from where the player reads, when that byte is only a guess and off), its end read back as a time.
    /// </summary>
    private double Loaded(Session s, List<(long From, long To)> runs)
    {
        lock (_lock)
        {
            var size = s.Item.Size;
            var map = s.Map;
            var at = Interlocked.Read(ref s.Playhead);
            var run = RunAt(runs, at);
            var player = Interlocked.Read(ref s.PlayerAt);
            if (run is null && !map.Exact && player >= 0) run = RunAt(runs, player);
            if (run is not { } r) return 0;
            var end = map.Duration > 0 ? map.Duration : 0;
            if (r.To >= size - 1 && end > 0) return Math.Max(0, end - s.Seconds); // (to its very end: all the rest of it)
            return Math.Max(0, SecondsAt(s, r.To + 1) - s.Seconds);
        }
    }

    private static (long From, long To)? RunAt(List<(long From, long To)> runs, long at)
    {
        foreach (var r in runs) if (r.From <= at && r.To + 1 >= at) return r;
        return null;
    }

    /// <summary>The player was sent bytes of this video up to <paramref name="position"/>.</summary>
    public void PlayerRead(string peerId, string itemId, long position)
    {
        lock (_lock)
        {
            if (_s is not { } s || s.PeerId != peerId || s.Item.Id != itemId) return;
            s.PlayerAt = position; s.PlayerAtTime = DateTime.UtcNow;
        }
    }

    /// <summary>
    /// What should be here now: from the playhead (or a little before it, where the player reads) to the end of the
    /// window. Without the file's index the playhead's byte is the average's guess: then it goes from where the
    /// player reads, within the window still when the player is held to it (it reads only so far itself).
    /// </summary>
    private (long From, long To) Want(Session s)
    {
        var size = s.Item.Size;
        var map = s.Map;
        var at = Interlocked.Read(ref s.Playhead);
        var player = Interlocked.Read(ref s.PlayerAt);
        var window = Window(s);
        long from, to;
        if (map.Exact)
        {
            // (the player a little behind the picture asks for that part first; far away it is a read from before a seek)
            from = player >= 0 && player < at && at - player <= window ? player : at;
            to = WindowEnd(s);
        }
        else
        {
            // (the guess of the playhead's byte can be minutes off: where the player reads is surer)
            from = player >= 0 ? player : at;
            to = from + window;
            bool held; lock (_lock) held = s.Playing is not null;
            if (held) to = Math.Min(to, WindowEnd(s)); // (else the player, reading what is here, pulls it on and on)
        }
        return (Math.Clamp(from, 0, size - 1), Math.Min(to, size - 1));
    }

    /// <summary>The window's last byte: the playhead's, 30 s on (and any slack the player was found to need).</summary>
    private long WindowEnd(Session s)
        => Math.Min(s.Item.Size - 1, Interlocked.Read(ref s.Playhead) + Interlocked.Read(ref s.Slack) + Window(s));

    /// <summary>
    /// For the in-app player's own request (from <paramref name="start"/>), before it fetches from
    /// <paramref name="pos"/> what isn't here: waits until that is within the window, and returns how far it may
    /// fetch now. So the player too loads only from the playhead to the window's end (a browser's player waits
    /// the same way), and goes on as the playhead does; paused, it waits. A request that starts well beyond the
    /// window (a seek not told yet, the file's index at its end) has one window from where it starts at once.
    /// Should the player be stuck while playing (what it needs to go on lies beyond the window: the index only a
    /// guess, sound stored far from the picture), the window reaches as far as that, until the next seek.
    /// <see cref="long.MaxValue"/>: not held (no player telling where it is, or an older app). Ocean's own player
    /// (<paramref name="told"/>) asks before the app has told where its playhead is (they set out together): it
    /// waits for that, a few seconds at most, instead of fetching meanwhile as fast as the network goes.
    /// </summary>
    public async Task<long> AllowAsync(string peerId, ItemDto item, long start, long pos, bool told, CancellationToken ct)
    {
        var size = item.Size;
        var tail = Math.Clamp(size / 50, StreamCache.BlockSize, 16L * StreamCache.BlockSize);
        DateTime waitedSince = DateTime.MinValue, toldSince = DateTime.MinValue;
        while (true)
        {
            Session? s;
            lock (_lock) s = _s is { } cur && cur.PeerId == peerId && cur.Item.Id == item.Id && cur.Item.Size == size
                && cur.Playing is not null && !cur.Cts.IsCancellationRequested ? cur : null;
            if (s is null)
            {
                var now0 = DateTime.UtcNow;
                if (toldSince == DateTime.MinValue) toldSince = now0;
                if (!told || now0 - toldSince > FirstWordWait || now0 - _untoldAt < TimeSpan.FromMinutes(1))
                {
                    if (told && now0 - _untoldAt >= TimeSpan.FromMinutes(1))
                    {
                        _untoldAt = now0; // (the app said nothing: not waited for again for a while)
                        _log.LogInformation("{Name}: the player's app hasn't told where it is: its requests aren't held", item.Name);
                    }
                    return long.MaxValue;
                }
                await Task.Delay(50, ct);
                continue;
            }
            var end = WindowEnd(s);
            if (start >= size - tail) end = size - 1;                                       // (its index, at the end)
            else if (start > end + 2 * StreamCache.BlockSize) end = Math.Min(size - 1, start + Window(s)); // (a jump)
            if (pos <= end) return end;
            var now = DateTime.UtcNow;
            if (waitedSince == DateTime.MinValue) waitedSince = now;
            bool stuck; lock (_lock) stuck = s.Playing == true && now - (s.MovedAt > s.PlayingSince ? s.MovedAt : s.PlayingSince) > StuckAfter && now - waitedSince > StuckAfter;
            if (stuck && Found(s, pos)) continue;
            await Task.Delay(100, ct);
        }
    }

    /// <summary>
    /// The player, playing, has been stuck at <paramref name="pos"/> (waiting at the window's end while the playhead
    /// stood still): it needs that byte to go on, so the window falls short. With the file's index, it reaches that
    /// much further (the sound stored far from the picture); without it, that is where the playhead's byte is, and
    /// the bytes a second took since the last such place (or the start) say how far the window reaches from it.
    /// False: nothing to learn (the window already reaches it).
    /// </summary>
    private bool Found(Session s, long pos)
    {
        var item = s.Item;
        string what;
        lock (_lock)
        {
            var at = Interlocked.Read(ref s.Playhead);
            if (s.Map.Exact)
            {
                var slack = pos - at;
                if (slack <= Interlocked.Read(ref s.Slack)) return false;
                Interlocked.Exchange(ref s.Slack, slack);
                what = $"the window reaches {slack / (1024.0 * 1024):0.0} MB further";
            }
            else
            {
                var sec = s.Seconds;
                var average = s.Map.Duration > 0 ? item.Size / s.Map.Duration : UnknownRate / AheadSeconds;
                var (fromSec, fromByte) = s.FoundAt >= 0 && s.FoundAt < sec - 1 ? (s.FoundAt, s.FoundByte) : (0.0, 0L);
                var rate = sec - fromSec > 1 ? (pos - fromByte) / (sec - fromSec) : average;
                if (s.FoundAt >= 0 && Math.Abs(sec - s.FoundAt) <= 1 && pos <= s.FoundByte) return false;
                s.FoundAt = sec; s.FoundByte = pos; s.FoundRate = Math.Max(rate, Math.Max(average, 1));
                SetPlayhead(s);
                what = $"its byte at {sec:0} s is {pos / (1024.0 * 1024):0.0} MB, {s.FoundRate * 8 / 1e6:0.0} Mbit/s there";
            }
        }
        _log.LogInformation("{Name}: the player needs more than the window to go on: {What}", item.Name, what);
        return true;
    }

    /// <summary>30 s of the video in bytes where it plays (its average bit rate without its index), within limits.</summary>
    private long Window(Session s)
    {
        var map = s.Map;
        long want;
        lock (_lock)
        {
            var seconds = s.Seconds;
            want = map.Duration > 0 || s.FoundAt >= 0 ? ByteAt(s, seconds + AheadSeconds) - ByteAt(s, seconds) : UnknownRate;
            if (!map.Exact && map.Duration <= 0 && s.FoundAt < 0) want = UnknownRate; // (its length unknown: no bit rate to go by)
        }
        // (never more than a tenth of the cache: what was watched before stays)
        return Math.Clamp(want, MinAhead, Math.Max(MinAhead, Math.Min(MaxAhead, _cache.Capacity / 10)));
    }

    private TimeIndex? Known(ItemDto item)
    {
        lock (_indexes) return _indexes.GetValueOrDefault(IndexKey(item));
    }

    private static string IndexKey(ItemDto item) => $"{item.Id}|{item.Size}|{item.ModifiedAt.UtcTicks}";

    /// <summary>Reads the file's own index (through the cache: the player has usually just read it) once per video.</summary>
    private async Task IndexAsync(Session s)
    {
        if (s.Map.Exact) return;
        var item = s.Item;
        try
        {
            var ix = await TimeIndex.ReadAsync(item.Size, (item.DurationMs ?? 0) / 1000.0,
                (off, count, ct) => _cache.ReadAsync(s.PeerId, item, off, count, ct), s.Cts.Token);
            if (ix is null) { _log.LogDebug("{Name}: no index in the file, the average bit rate is used", item.Name); return; }
            lock (_indexes)
            {
                var key = IndexKey(item);
                if (_indexes.TryAdd(key, ix)) { _indexOrder.Enqueue(key); while (_indexOrder.Count > 8) _indexes.Remove(_indexOrder.Dequeue()); }
            }
            lock (_lock) { s.Map = ix; SetPlayhead(s); }
            _log.LogDebug("{Name}: index read ({Points} points)", item.Name, ix.Count);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { _log.LogDebug("{Name}: index: {Msg}", item.Name, ex.Message); }
    }

    private readonly HashSet<Session> _running = new();

    /// <summary>The player closed this video (or opened another): reading ahead stops and the video leaves the cache now.</summary>
    public void Close(string peerId, string itemId)
    {
        Session? s;
        lock (_lock) { s = _s is { } cur && cur.PeerId == peerId && cur.Item.Id == itemId ? cur : null; if (s is not null) _s = null; }
        if (s is not null) Stop(s);
        else if (_peers.FindItem(peerId, itemId) is { } item) Forget(peerId, item);
    }

    private void Forget(string peerId, ItemDto item)
    {
        var bytes = _cache.Cached(peerId, item).Sum(r => r.To - r.From + 1);
        _cache.Forget(peerId, item.Id); // (still read by something, a download or a bridge: when that ends)
        if (bytes > 0) _log.LogInformation("{Name} left the cache ({MB:0} MB)", item.Name, bytes / (1024.0 * 1024));
    }

    private void Start(Session s)
    {
        lock (_lock) { if (!_running.Add(s)) return; }
        _cache.SetAhead(s.PeerId, s.Item, s.Mark);
        _ = Task.Run(() => IndexAsync(s));
        _ = Task.Run(() => RunAsync(s));
    }

    private static void Stop(Session s)
    {
        try { s.Cts.Cancel(); } catch { }
    }

    private async Task RunAsync(Session s)
    {
        var ct = s.Cts.Token;
        var item = s.Item;
        var fetched = 0L;
        var trimmedAt = DateTime.MinValue; var trimmed = 0L;
        // every few seconds: what is more than a minute behind the playhead goes (and, in a video bigger than the
        // cache's room, what is furthest ahead). What the player read beyond the playhead stays: it asks for it again.
        void TrimNow()
        {
            if (DateTime.UtcNow - trimmedAt < TimeSpan.FromSeconds(5)) return;
            trimmedAt = DateTime.UtcNow;
            var map = s.Map;
            var at = Interlocked.Read(ref s.Playhead);
            double seconds; lock (_lock) seconds = s.Seconds;
            var (from, to) = Want(s);
            var behind = map.Exact && map.Duration > 0 ? at - map.ByteAt(seconds - BehindSeconds)
                       : map.Duration > 0 ? (long)(item.Size / map.Duration * BehindSeconds) : 32L * 1024 * 1024;
            behind = Math.Clamp(behind, MinBehind, MaxBehind);
            var keepFrom = Math.Min(from, at) - behind;
            // what lies ahead stays (it is watched next: letting it go only fetched it again), as far as most of the
            // cache's room: beyond that what is furthest goes
            var room = Math.Max(behind + 2 * Window(s), _cache.Capacity * 8 / 10);
            trimmed += _cache.Trim(s.PeerId, item, keepFrom, Math.Max(keepFrom + room, to + StreamCache.BlockSize));
        }
        _log.LogInformation("reading ahead of the player: {Name} from {Peer}", item.Name, _peers.NameOf(s.PeerId));
        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (DateTime.UtcNow - s.Touched > Idle) break;   // the player stopped telling: closed
                TrimNow();
                // the first part not here between the playhead and 30 s beyond it: from there one request follows it
                var (want, upTo) = Want(s);
                var next = _cache.FirstMissing(s.PeerId, item, want, upTo);
                if (next is not { } from || !_peers.IsOnline(s.PeerId))
                {
                    try { await Task.Delay(300, ct); } catch (OperationCanceledException) { break; }
                    continue;
                }
                try
                {
                    var reached = await _cache.FollowAsync(s.PeerId, item, from, p =>
                    {
                        TrimNow(); // (while it follows: the following can last the whole video)
                        var (f, t) = Want(s);
                        // a jump elsewhere (a seek): start again from there
                        if (f > p + Window(s) || t < p - StreamCache.BlockSize) return -1;
                        return t;
                    }, s.Mark, ct);
                    fetched += Math.Max(0, reached - from);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch (PeerStatusException ex) when (ex.Status is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.Gone)
                {
                    _log.LogInformation("reading ahead of {Name} stopped: {Why}", item.Name, ex.Message);
                    break;
                }
                catch (Exception ex)
                {
                    _log.LogDebug("reading ahead of {Name}: {Msg}", item.Name, ex.Message);
                    try { await Task.Delay(2000, ct); } catch (OperationCanceledException) { break; }
                }
            }
        }
        finally
        {
            _cache.SetAhead(s.PeerId, item, null);
            lock (_lock) { _running.Remove(s); if (ReferenceEquals(_s, s)) _s = null; }
            s.Cts.Cancel();
            _log.LogInformation("reading ahead of {Name} ended ({MB:0} MB read ahead, {Trimmed:0} MB let go while playing)", item.Name, fetched / (1024.0 * 1024), trimmed / (1024.0 * 1024));
            // watched: the video leaves the cache (nothing of it is kept on this PC)
            Forget(s.PeerId, item);
        }
    }

    public void Dispose() { lock (_lock) if (_s is { } s) Stop(s); }
}
