using System.Collections.Concurrent;
using System.Net;
using Ocean.Core;
using Ocean.Core.Protocol;
using Ocean.Service.Discovery;
using Ocean.Service.Peers;
using Ocean.Service.State;

namespace Ocean.Service.Social;

/// <summary>
/// Stickers people made (<see cref="StickerFile"/>): the files, in <c>stickers\{hash}.ostk</c>, and the list of mine
/// (<c>stickers\mine.json</c>: the ones this PC's user added or kept from a message, to send). A file stays while it
/// is one of mine; the others (fetched for a message) are a cache that gives up its oldest past
/// <see cref="CacheBytes"/>, and is fetched again when a message shows it.
/// <para>
/// Any PC of the group may fetch a file it names (<c>GET /p/chat/sticker/{hash}</c>): the name is its content's
/// hash, which nobody guesses, and the picture went in a message anyway.
/// </para>
/// </summary>
public sealed class StickerStore
{
    /// <summary>Files fetched for messages, not mine: the oldest go past this.</summary>
    public const long CacheBytes = 64L * 1024 * 1024;

    private sealed class Entry
    {
        public string Hash { get; set; } = "";
        public string Name { get; set; } = "";
        public DateTimeOffset Added { get; set; }
    }

    private readonly PeerRegistry _registry;
    private readonly PeerClient _client;
    private readonly EventHub _events;
    private readonly ILogger<StickerStore> _log;
    private readonly string _dir;
    private readonly string _minePath;
    private readonly object _lock = new();
    private List<Entry> _mine = new();
    /// <summary>Fetches under way, one per file (a second asker waits for the same one).</summary>
    private readonly ConcurrentDictionary<string, Task<bool>> _fetching = new(StringComparer.Ordinal);
    /// <summary>When a file couldn't be had from anyone: not asked for again at once.</summary>
    private readonly ConcurrentDictionary<string, DateTimeOffset> _missed = new(StringComparer.Ordinal);
    /// <summary>
    /// Files a message shows that couldn't be had (from the PCs that may have them, since when): asked for again every
    /// minute while one of those PCs is online, and at once when one comes online; for a day at most.
    /// </summary>
    private readonly ConcurrentDictionary<string, (List<string> From, DateTimeOffset Since)> _wanted = new(StringComparer.Ordinal);
    private readonly Timer _retry;

    public StickerStore(PeerRegistry registry, PeerClient client, EventHub events, ILogger<StickerStore> log)
    {
        _registry = registry; _client = client; _events = events; _log = log;
        _dir = Path.Combine(OceanDefaults.DataDir, "stickers");
        _minePath = Path.Combine(_dir, "mine.json");
        Directory.CreateDirectory(_dir);
        try
        {
            if (File.Exists(_minePath))
                _mine = (Json.Deserialize<List<Entry>>(File.ReadAllText(_minePath)) ?? new())
                    .Where(e => StickerFile.IsHash(e.Hash) && File.Exists(PathFor(e.Hash))).DistinctBy(e => e.Hash).ToList();
        }
        catch (Exception ex) { _log.LogWarning(ex, "stickers: my list not read"); }
        _retry = new Timer(_ => RetryWanted(null), null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
        _registry.Changed += (p, change) => { if (change is PeerChange.Online) RetryWanted(p.Id); };
    }

    /// <summary>The files still wanted, from PCs online now (<paramref name="peerId"/>: only those it may have).</summary>
    private void RetryWanted(string? peerId)
    {
        foreach (var (hash, (from, since)) in _wanted)
        {
            if (DateTimeOffset.UtcNow - since > TimeSpan.FromDays(1) || Has(hash)) { _wanted.TryRemove(hash, out _); continue; }
            if (peerId is not null && !from.Contains(peerId)) continue;
            if (from.Any(id => _registry.TryGetOnline(id, out _))) _ = FetchAsync(hash, from, again: true);
        }
    }

    private string PathFor(string hash) => Path.Combine(_dir, hash + ".ostk");

    // ------------------------------------------------------------------ mine

    public List<StickerDto> Mine()
    {
        lock (_lock) return _mine.Select(e => new StickerDto { Id = StickerFile.IdOf(e.Hash), Name = e.Name, Added = e.Added }).ToList();
    }

    public bool IsMine(string hash) { lock (_lock) return _mine.Any(e => e.Hash == hash); }

    /// <summary>A sticker the app made from a picture: kept, and one of mine (first). Null when refused (<paramref name="error"/>).</summary>
    public StickerDto? Add(byte[] file, string? name, out string? error)
    {
        error = null;
        if (StickerFile.Read(file) is null) { error = "That isn't a sticker this Ocean can read."; return null; }
        var hash = StickerFile.Hash(file);
        lock (_lock)
        {
            if (!Store(hash, file)) { error = "The sticker couldn't be saved."; return null; }
            return MakeMine(hash, name, out error);
        }
    }

    /// <summary>A sticker that's here (from a message) becomes one of mine. False when it isn't here, or too many.</summary>
    public StickerDto? Keep(string hash, string? name, out string? error)
    {
        error = null;
        lock (_lock)
        {
            if (!StickerFile.IsHash(hash) || !File.Exists(PathFor(hash))) { error = "That sticker isn't on this PC."; return null; }
            return MakeMine(hash, name, out error);
        }
    }

    private StickerDto? MakeMine(string hash, string? name, out string? error)
    {
        error = null;
        var existing = _mine.FirstOrDefault(e => e.Hash == hash);
        if (existing is null && _mine.Count >= StickerFile.MaxMine)
        {
            error = $"You have {StickerFile.MaxMine} stickers already: remove some first.";
            return null;
        }
        var clean = CleanName(name);
        if (existing is null)
        {
            existing = new Entry { Hash = hash, Name = clean ?? "", Added = DateTimeOffset.UtcNow };
            _mine.Insert(0, existing);
        }
        else if (clean is not null) existing.Name = clean;
        SaveMine();
        _events.Publish("stickers");
        return new StickerDto { Id = StickerFile.IdOf(hash), Name = existing.Name, Added = existing.Added };
    }

    /// <summary>No longer one of mine (the file stays a while: messages show it).</summary>
    public bool Remove(string hash)
    {
        lock (_lock)
        {
            if (_mine.RemoveAll(e => e.Hash == hash) == 0) return false;
            SaveMine();
            try { File.SetLastWriteTimeUtc(PathFor(hash), DateTime.UtcNow); } catch { } // (the newest of the cache now)
        }
        _events.Publish("stickers");
        return true;
    }

    private static string? CleanName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var s = new string(name.Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (s.Length > StickerFile.MaxName) s = s[..StickerFile.MaxName].TrimEnd();
        return s.Length == 0 ? null : s;
    }

    private void SaveMine()
    {
        try { AtomicFile.Write(_minePath, Json.Serialize(_mine)); }
        catch (Exception ex) { _log.LogWarning(ex, "stickers: my list not saved"); }
    }

    // ------------------------------------------------------------------ files

    /// <summary>Where the file of a sticker is, when it is here (it counts as just used: the cache keeps it longest).</summary>
    public string? PathOf(string hash)
    {
        if (!StickerFile.IsHash(hash)) return null;
        var path = PathFor(hash);
        if (!File.Exists(path)) return null;
        try { File.SetLastWriteTimeUtc(path, DateTime.UtcNow); } catch { }
        return path;
    }

    public bool Has(string hash) => StickerFile.IsHash(hash) && File.Exists(PathFor(hash));

    /// <summary>Writes a file under its hash (under the lock). False when it couldn't.</summary>
    private bool Store(string hash, byte[] file)
    {
        var path = PathFor(hash);
        try
        {
            if (File.Exists(path)) { File.SetLastWriteTimeUtc(path, DateTime.UtcNow); return true; }
            AtomicFile.WriteBytes(path, file);
            return true;
        }
        catch (Exception ex) { _log.LogWarning(ex, "stickers: {Hash} not saved", hash[..12]); return false; }
    }

    /// <summary>
    /// Fetches a sticker's file from the first of <paramref name="from"/> (PCs whose messages show it) that has it, checked
    /// against its hash; "sticker" tells the app it's here. True when it is here (already, or now).
    /// </summary>
    public Task<bool> FetchAsync(string hash, IEnumerable<string> from, bool again = false)
    {
        if (!StickerFile.IsHash(hash)) return Task.FromResult(false);
        if (Has(hash)) return Task.FromResult(true);
        // (asked again and again by a message that shows it: not while it was missed a moment ago, unless the app asks)
        if (!again && _missed.TryGetValue(hash, out var at) && DateTimeOffset.UtcNow - at < TimeSpan.FromSeconds(30)) return Task.FromResult(false);
        var peers = from.Distinct().ToList();
        var mine = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = _fetching.GetOrAdd(hash, mine.Task);
        if (running != mine.Task) return running;
        _ = RunAsync(hash, peers, mine);
        return mine.Task;
    }

    private async Task RunAsync(string hash, List<string> sources, TaskCompletionSource<bool> done)
    {
        var ok = false;
        try
        {
            foreach (var peerId in sources)
            {
                if (!_registry.TryGetOnline(peerId, out var peer)) continue;
                var file = await FromAsync(peer, hash);
                if (file is null) continue;
                lock (_lock)
                {
                    ok = Store(hash, file);
                    if (ok) Prune();
                }
                if (!ok) break;
                _missed.TryRemove(hash, out _);
                _wanted.TryRemove(hash, out _);
                _log.LogDebug("stickers: {Hash} from {Peer}", hash[..12], peer.Name);
                _events.Publish("sticker", new { id = StickerFile.IdOf(hash) });
                break;
            }
            if (!ok)
            {
                _missed[hash] = DateTimeOffset.UtcNow;
                if (sources.Count > 0)
                    _wanted.AddOrUpdate(hash, (sources, DateTimeOffset.UtcNow), (_, old) => (old.From.Union(sources).ToList(), old.Since));
            }
        }
        catch (Exception ex) { _log.LogWarning(ex, "stickers: fetching {Hash} failed", hash[..12]); }
        finally
        {
            _fetching.TryRemove(hash, out _);
            done.TrySetResult(ok);
        }
    }

    private async Task<byte[]?> FromAsync(Peer peer, string hash)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            using var req = _client.Build(peer, HttpMethod.Get, "/p/chat/sticker/" + hash);
            using var resp = await _client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            if (!resp.IsSuccessStatusCode) return null;
            if (resp.Content.Headers.ContentLength > StickerFile.MaxBytes) return null;
            await using var s = await resp.Content.ReadAsStreamAsync(cts.Token);
            using var buf = new MemoryStream();
            var chunk = new byte[64 * 1024];
            int n;
            while ((n = await s.ReadAsync(chunk, cts.Token)) > 0)
            {
                buf.Write(chunk, 0, n);
                if (buf.Length > StickerFile.MaxBytes) return null;
            }
            var file = buf.ToArray();
            // only what the name says (the hash), and a sticker file at that
            if (StickerFile.Hash(file) != hash || StickerFile.Read(file) is null)
            {
                _log.LogWarning("stickers: {Peer} sent something else for {Hash}", peer.Name, hash[..12]);
                return null;
            }
            return file;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException or PeerUnavailableException)
        {
            _log.LogDebug("stickers: {Hash} not fetched from {Peer}: {Msg}", hash[..12], peer.Name, ex.Message);
            return null;
        }
    }

    /// <summary>The files that aren't mine, past <see cref="CacheBytes"/>: the ones shown longest ago go (under the lock).</summary>
    private void Prune()
    {
        try
        {
            var mine = _mine.Select(e => e.Hash).ToHashSet(StringComparer.Ordinal);
            var cache = new DirectoryInfo(_dir).GetFiles("*.ostk")
                .Where(f => !mine.Contains(Path.GetFileNameWithoutExtension(f.Name)))
                .OrderBy(f => f.LastWriteTimeUtc).ToList();
            var total = cache.Sum(f => f.Length);
            foreach (var f in cache)
            {
                if (total <= CacheBytes) break;
                total -= f.Length;
                try { f.Delete(); } catch { }
            }
        }
        catch (Exception ex) { _log.LogDebug(ex, "stickers: cache not pruned"); }
    }
}
