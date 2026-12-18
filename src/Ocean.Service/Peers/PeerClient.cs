using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using Ocean.Core;
using Ocean.Core.Crypto;
using Ocean.Core.Protocol;
using Ocean.Service.Discovery;
using Ocean.Service.State;

namespace Ocean.Service.Peers;

/// <summary>
/// HTTPS client for talking to other nodes.
/// - Mutual TLS: we present our node certificate; the server must present the key its node id was derived from
///   (one connection pool per peer, so the pin is simply "this peer's id").
/// - Multi-homed peers: a PC is often heard on several adapters (Ethernet, Wi-Fi, VPN/virtual switches). Requests
///   go to the last address that worked and fail over to the others with a short connect timeout.
/// - Adds the shared-secret proof and the caller's grant tokens to every request.
/// - Nodes we have no network path to are reached through the node that can reach them (see <see cref="Via"/>).
/// </summary>
public sealed class PeerClient : IDisposable
{
    private static readonly HttpRequestOptionsKey<Peer> PeerKey = new("ocean.peer");
    private static readonly HttpRequestOptionsKey<string> PathKey = new("ocean.path");

    private readonly NodeIdentity _identity;
    private readonly ConfigStore _config;
    private readonly ILogger<PeerClient> _log;
    private readonly ConcurrentDictionary<string, HttpClient> _clients = new();
    private readonly Net.RelayHub _relay;
    private readonly PeerRegistry _registry;
    /// <summary>A bridge that failed for a node is left alone for a while: (node, bridge) → until.</summary>
    private readonly ConcurrentDictionary<(string Node, string Bridge), DateTimeOffset> _avoid = new();
    /// <summary>The bridge a transfer is using, by node and path, so a video keeps its bridge while it plays.</summary>
    private readonly ConcurrentDictionary<string, (string Bridge, DateTimeOffset Used)> _sticky = new();
    private static readonly TimeSpan StickyFor = TimeSpan.FromMinutes(2);
    /// <summary>When a bridge last passed a request on to a node: (node, bridge) → when. Those go first.</summary>
    private readonly ConcurrentDictionary<(string Node, string Bridge), DateTimeOffset> _worked = new();
    private static readonly TimeSpan WorkedFor = TimeSpan.FromMinutes(10);
    /// <summary>How long a bridge may take to begin its answer while another bridge could still be asked.</summary>
    private static readonly TimeSpan AnswerWithin = TimeSpan.FromSeconds(10);

    /// <summary>
    /// A bridge answered that it can't reach that node now (bridge id, node id): its list of the nodes it hears no
    /// longer has it, though ours of its list still did (a quiet bridge says its list changed only with its next
    /// beacon, minutes on). <see cref="Net.MeshService"/> drops that route and asks the bridge again at once.
    /// </summary>
    public event Action<string, string>? BridgeLost;

    /// <summary>Set by the peer service: the Ocean version a node runs, as last seen (null: not known). Bridges on the
    /// newest one are asked first.</summary>
    public Func<string, Version?>? VersionOf { get; set; }

    public PeerClient(NodeIdentity identity, ConfigStore config, Net.RelayHub relay, PeerRegistry registry, ILogger<PeerClient> log)
    {
        _identity = identity; _config = config; _relay = relay; _registry = registry; _log = log;
    }

    private HttpClient ClientFor(string peerId) => _clients.GetOrAdd(peerId, id =>
    {
        var handler = new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(4),
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            // catalogs come compressed (videos never are)
            AutomaticDecompression = System.Net.DecompressionMethods.GZip | System.Net.DecompressionMethods.Brotli,
            SslOptions = new SslClientAuthenticationOptions
            {
                ClientCertificates = new X509CertificateCollection { _identity.Certificate },
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                RemoteCertificateValidationCallback = (_, cert, _, _) => Pinned(cert, id),
            },
        };
        handler.ConnectCallback = Net.LanOnly.ConnectAsync; // local network only (blocking sockets in classic mode)
        var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Ocean/" + OceanDefaults.AppVersion);
        return client;
    });

    /// <summary>Key pinning: the server must prove possession of the key its node id was derived from.</summary>
    private bool Pinned(X509Certificate? cert, string expectedId)
    {
        if (cert is null) return false;
        using var c2 = new X509Certificate2(cert);
        var actual = NodeIdentity.ComputeNodeId(c2);
        var ok = string.Equals(actual, expectedId, StringComparison.Ordinal);
        if (!ok) _log.LogWarning("tls: key mismatch: expected {Expected}, got {Actual}", NodeIdentity.ShortId(expectedId), actual is null ? "?" : NodeIdentity.ShortId(actual));
        return ok;
    }

    // (developers) OCEAN_TEST_OLD_KINDS: 1 = say nothing, as an Ocean from before the kinds does (it gets the videos);
    // 2 = say what 1.6.4 said (it gets videos, music, pictures and PDFs, not the other files)
    private static readonly string? KindsSaid = Environment.GetEnvironmentVariable("OCEAN_TEST_OLD_KINDS") switch
    {
        "1" => null,
        "2" => "video,audio,image,pdf",
        _ => string.Join(",", Ocean.Core.Media.MediaKinds.All),
    };

    public HttpRequestMessage Build(Peer peer, HttpMethod method, string path, IReadOnlyDictionary<string, string>? grants = null)
    {
        var cfg = _config.Current;
        var req = new HttpRequestMessage(method, peer.BaseUrl + path);
        req.Options.Set(PeerKey, peer);
        req.Options.Set(PathKey, path);
        req.Headers.TryAddWithoutValidation("X-Ocean-Realm", Realm.Proof(cfg.Secret, _identity.NodeId, peer.Id));
        req.Headers.TryAddWithoutValidation("X-Ocean-Name", Ascii(cfg.NodeName));
        req.Headers.TryAddWithoutValidation("X-Ocean-User", Ascii(cfg.UserName));
        req.Headers.TryAddWithoutValidation("X-Ocean-Host", Ascii(Ocean.Core.OceanDefaults.MachineName));
        // which kinds of file this Ocean knows (an owner tells it only about those)
        if (KindsSaid is not null) req.Headers.TryAddWithoutValidation(PeerHeaders.Kinds, KindsSaid);
        if (grants is { Count: > 0 })
            req.Headers.TryAddWithoutValidation("X-Ocean-Grants", string.Join(';', grants.Select(kv => kv.Key + "=" + kv.Value)));
        return req;
    }

    /// <summary>Headers must be ASCII; non-ASCII names are sent percent-encoded (UTF-8).</summary>
    public static string Ascii(string s) => Uri.EscapeDataString(s);

    public static string FromAscii(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        try { return Uri.UnescapeDataString(s); } catch { return s; }
    }

    /// <summary>
    /// A node could not be reached directly. Discovery then asks it "are you there?" over UDP: no answer means it is
    /// gone (between quiet heartbeats nothing else would notice for minutes); an answer means only its firewall is in
    /// the way, and the reverse connection takes over.
    /// </summary>
    public event Action<Peer>? DirectFailed;

    /// <summary>
    /// Sends the request: directly (trying each known address), or, when the node cannot be reached directly
    /// (typically because its firewall blocks incoming connections), through a reverse connection it opens to us.
    /// </summary>
    public async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, HttpCompletionOption option, CancellationToken ct)
    {
        if (!req.Options.TryGetValue(PeerKey, out var peer) || !req.Options.TryGetValue(PathKey, out var path))
            throw new InvalidOperationException("Request was not built with PeerClient.Build");
        var relayable = !path.StartsWith("/p/relay", StringComparison.Ordinal);

        // No network path to it: through a node that can reach it.
        if (peer.Bridged) return await SendViaAsync(peer, req, path, option, ct);

        // A request for a bridge waits for its reverse connection only when that link is already up: a bridge that
        // has gone quiet must fail fast so the next bridge gets the request.
        var toBridge = path.StartsWith(Via.Prefix, StringComparison.Ordinal);
        var reverseOk = !toBridge || _relay.IsConnected(peer.Id);

        // Already known to need the reverse connection: use it, and only retry the direct route now and then.
        if (relayable && reverseOk && peer.PreferRelay && DateTimeOffset.UtcNow < peer.DirectRetryAt)
            return await _relay.SendAsync(peer.Id, req, ct);

        try
        {
            var resp = await SendDirectAsync(peer, req, path, option, ct);
            if (peer.PreferRelay) { peer.PreferRelay = false; _log.LogInformation("{Peer} is reachable directly again", peer.Name); }
            return resp;
        }
        catch (Exception ex) when (relayable && reverseOk && !ct.IsCancellationRequested
                                   && (ex is TaskCanceledException || (ex is HttpRequestException h && IsUnreachable(h))))
        {
            if (!peer.PreferRelay)
                _log.LogInformation("{Peer} can't be reached directly ({Msg}); using a reverse connection", peer.Name, ex.InnerException?.Message ?? ex.Message);
            DirectFailed?.Invoke(peer);
            peer.PreferRelay = true;
            peer.DirectRetryAt = DateTimeOffset.UtcNow.AddMinutes(2);
            return await _relay.SendAsync(peer.Id, req, ct);
        }
    }

    /// <summary>
    /// Sends the request to a bridge as "/p/via/{peer}{path}"; that node passes it on. The least busy bridge is used
    /// (a video keeps its bridge while it plays, so seeking stays smooth); one that fails is skipped for a while and
    /// the request goes to the next one right away. Our own requests are signed as ours; a request we only pass on
    /// keeps its origin's signature.
    /// </summary>
    private async Task<HttpResponseMessage> SendViaAsync(Peer peer, HttpRequestMessage req, string path, HttpCompletionOption option, CancellationToken ct)
    {
        // A message goes under a name every bridge passes, also one of an Ocean that refuses /p/chat, when the PC
        // on the far side knows that name (its version comes with its catalog)
        if (Via.Tunneled(path) is { } tunneled && VersionOf?.Invoke(peer.Id) is { } far && far >= Via.TunnelSince) path = tunneled;
        if (!Via.IsRelayable(path)) throw new HttpRequestException($"{peer.Name} can only be reached through another PC", null, HttpStatusCode.ServiceUnavailable);
        var now = DateTimeOffset.UtcNow;
        var q = path.IndexOf('?');
        var key = peer.Id + "|" + (q < 0 ? path : path[..q]);
        foreach (var kv in _sticky) if (now - kv.Value.Used > StickyFor) _sticky.TryRemove(kv.Key, out _);
        foreach (var kv in _avoid) if (now > kv.Value) _avoid.TryRemove(kv.Key, out _);
        foreach (var kv in _worked) if (now - kv.Value > WorkedFor) _worked.TryRemove(kv.Key, out _);

        // one that passed requests on to it lately first (others may list it and yet not reach it: those lists can be
        // minutes old), then the least busy, counting what we started ourselves lately (a bridge's own count lags)
        var mine = _sticky.Values.Where(v => now - v.Used < TimeSpan.FromSeconds(30)).GroupBy(v => v.Bridge).ToDictionary(g => g.Key, g => g.Count());
        var kind = Kind(path);
        // a bridge that failed a moment ago comes last, not never: with one bridge (often the only way) a single
        // hiccup must not cut the PC off for half a minute; with several, the others are tried first. (One that
        // can't pass this kind of request at all, an older Ocean, stays out.)
        var able = peer.LiveBridges().Where(b => !_avoid.ContainsKey((peer.Id, b.Id + "|" + kind))).ToList();
        // the newest Ocean first (it passes on every kind of request, and has the fixes for routes it lost: an older
        // one may still say it reaches a PC it can't), then one that worked lately, then the least busy
        var versions = able.ToDictionary(b => b.Id, b => VersionOf?.Invoke(b.Id) ?? new Version(0, 0));
        var bridges = able.Where(b => !_avoid.ContainsKey((peer.Id, b.Id)))
            .OrderByDescending(b => versions[b.Id])
            .ThenByDescending(b => _worked.ContainsKey((peer.Id, b.Id)))
            .ThenBy(b => b.Load + mine.GetValueOrDefault(b.Id)).ThenByDescending(b => b.Confirmed)
            .Concat(able.Where(b => _avoid.ContainsKey((peer.Id, b.Id))).OrderBy(b => _avoid.TryGetValue((peer.Id, b.Id), out var until) ? until : now))
            .ToList();
        // (the bridge this kind of request used last goes first, unless it failed a moment ago: then it stays last; or
        // a newer Ocean has become available as a bridge meanwhile)
        if (_sticky.TryGetValue(key, out var s) && !_avoid.ContainsKey((peer.Id, s.Bridge)) && bridges.FirstOrDefault(b => b.Id == s.Bridge) is { } same
            && versions[same.Id] >= versions[bridges[0].Id])
        {
            bridges.Remove(same);
            bridges.Insert(0, same);
        }
        // every PC in between refused this kind of request a moment ago (each runs an Ocean that can't pass it on):
        // said as such, not as "unreachable" (a message then says what would get it through)
        if (bridges.Count == 0 && peer.LiveBridges().Count > 0 && peer.LiveBridges().All(b => _avoid.ContainsKey((peer.Id, b.Id + "|" + kind))))
            throw new HttpRequestException($"{peer.Name} can't be reached for this: the PCs in between run an Ocean that can't pass it on", null, HttpStatusCode.BadRequest);
        if (bridges.Count == 0)
            throw new HttpRequestException($"{peer.Name} can't be reached right now: no PC in between is available", null, HttpStatusCode.ServiceUnavailable);

        var signed = req.Headers.Contains(Via.OriginHeader) ? null : Via.Sign(_identity, peer.Id, req.Method.Method, path).ToList();
        Exception? lastError = null;
        HttpResponseMessage? lastResponse = null;
        var tries = bridges.Take(8).ToList();
        for (var i = 0; i < tries.Count; i++)
        {
            var bridge = tries[i];
            if (!_registry.TryGetOnline(bridge.Id, out var via) || via.Bridged) continue; // one PC in between at most
            var outer = Build(via, req.Method, Via.Prefix + peer.Id + path);
            // the far node sees the origin's names, grants and range; the bridge adds its own proof of the secret
            foreach (var h in req.Headers)
            {
                if (h.Key.Equals("X-Ocean-Realm", StringComparison.OrdinalIgnoreCase)) continue;
                outer.Headers.Remove(h.Key);
                outer.Headers.TryAddWithoutValidation(h.Key, h.Value);
            }
            if (signed is not null) foreach (var (k, v) in signed) outer.Headers.TryAddWithoutValidation(k, v);
            outer.Content = req.Content;
            _sticky[key] = (bridge.Id, DateTimeOffset.UtcNow);
            _log.LogDebug("{Peer}: {Path} via {Bridge} (load {Load})", peer.Name, key[65..], bridge.Name, bridge.Load + mine.GetValueOrDefault(bridge.Id));

            // A bridge that doesn't begin to answer within AnswerWithin while another one could be asked: the next one.
            // (An older Ocean that lost its own way to the PC still says it hears it, and holds the request 25 s for a
            // reverse connection that never comes: longer than a catalog request waits.) Live streams and the last
            // bridge wait as long as the caller does.
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
            if (i < tries.Count - 1 && !Via.IsLive(path)) attempt.CancelAfter(AnswerWithin);
            HttpResponseMessage resp;
            try
            {
                resp = await SendAsync(outer, option, attempt.Token);
                attempt.CancelAfter(Timeout.InfiniteTimeSpan); // answered: the body is read with the caller's own token
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is OperationCanceledException or HttpRequestException)
            {
                var slow = ex is OperationCanceledException && attempt.IsCancellationRequested;
                var why = slow ? $"no answer within {AnswerWithin.TotalSeconds:0} s" : ex.InnerException?.Message ?? ex.Message;
                lastError = slow ? new HttpRequestException(why, ex, HttpStatusCode.GatewayTimeout) : ex;
                _worked.TryRemove((peer.Id, bridge.Id), out _);
                Avoid(peer, bridge, TimeSpan.FromSeconds(30), why);
                continue;
            }
            var fault = resp.Headers.TryGetValues(Via.ErrorHeader, out var f) ? f.FirstOrDefault() : null;
            // A bridge on an older Ocean refuses request types it doesn't know (multicast, lighter copies) with a bare
            // 400 and no body; Ocean's own 400 answers always carry one. That bridge simply can't help with this kind
            // of request: ask the next one.
            if (fault is null && resp.StatusCode == HttpStatusCode.BadRequest && resp.Content.Headers.ContentLength is null or 0) fault = "unsupported";
            if (fault is null) { _worked[(peer.Id, bridge.Id)] = DateTimeOffset.UtcNow; return resp; }
            // the bridge's own failure (not the far node's answer): try the next one
            lastResponse?.Dispose();
            lastResponse = resp;
            if (fault == "unsupported")
            {
                _avoid[(peer.Id, bridge.Id + "|" + kind)] = DateTimeOffset.UtcNow + TimeSpan.FromMinutes(10);
                _log.LogInformation("{Peer}: {Bridge} can't pass on {Kind} requests (an older Ocean); trying another bridge", peer.Name, bridge.Name, kind);
                continue;
            }
            _worked.TryRemove((peer.Id, bridge.Id), out _);
            Avoid(peer, bridge, fault switch { "busy" => TimeSpan.FromSeconds(15), "off" => TimeSpan.FromMinutes(10), _ => TimeSpan.FromSeconds(30) }, fault);
            if (fault == "unreachable") BridgeLost?.Invoke(bridge.Id, peer.Id);
        }
        _sticky.TryRemove(key, out _);
        // every bridge failed: the last answer (e.g. "busy", which a download waits on) or the last error
        if (lastResponse is not null) return lastResponse;
        throw lastError ?? new HttpRequestException($"{peer.Name} can't be reached right now: no PC in between is available", null, HttpStatusCode.ServiceUnavailable);
    }

    /// <summary>
    /// A stream to <paramref name="peer"/> through a bridge went quiet, or its answer never began: that bridge is
    /// probably gone (switched off, off the network: nothing is closed, it just goes silent, and it may be heard for
    /// a while yet). It is skipped for that PC for 30 s, so the stream opens again through another one at once.
    /// </summary>
    public void Stalled(Peer peer, string path)
    {
        if (!peer.Bridged) return;
        var q = path.IndexOf('?');
        if (!_sticky.TryRemove(peer.Id + "|" + (q < 0 ? path : path[..q]), out var s)) return;
        _avoid[(peer.Id, s.Bridge)] = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(30);
        _log.LogInformation("{Peer}: the PC in between went quiet ({Path}); trying another one", peer.Name, q < 0 ? path : path[..q]);
    }

    /// <summary>The kind of request ("/p/cast", "/p/stream", …): a bridge may support some kinds and not others.</summary>
    private static string Kind(string path)
    {
        var second = path.IndexOf('/', 3);
        var end = second < 0 ? path.IndexOfAny(new[] { '?' }) : second;
        return end < 0 ? path : path[..end];
    }

    private void Avoid(Peer peer, BridgeRoute bridge, TimeSpan howLong, string why)
    {
        _avoid[(peer.Id, bridge.Id)] = DateTimeOffset.UtcNow + howLong;
        _log.LogInformation("{Peer}: {Bridge} could not pass the request on ({Why}); trying another bridge", peer.Name, bridge.Name, why);
    }

    private async Task<HttpResponseMessage> SendDirectAsync(Peer peer, HttpRequestMessage req, string path, HttpCompletionOption option, CancellationToken ct)
    {
        var client = ClientFor(peer.Id);
        var candidates = peer.Candidates();
        Exception? last = null;
        for (var i = 0; i < Math.Max(1, candidates.Count); i++)
        {
            ct.ThrowIfCancellationRequested();
            var attempt = Clone(req, (candidates.Count > 0 ? peer.UrlFor(candidates[i]) : peer.BaseUrl) + path);
            try
            {
                var resp = await client.SendAsync(attempt, option, ct);
                if (candidates.Count > 0) peer.Preferred = candidates[i];
                return resp;
            }
            catch (HttpRequestException ex) when (IsUnreachable(ex))
            {
                last = ex;
                _log.LogDebug("peer {Peer} not reachable at {Addr} ({Msg})", peer.Name, i < candidates.Count ? candidates[i] : null, ex.InnerException?.Message ?? ex.Message);
                if (i < candidates.Count && Equals(peer.Preferred, candidates[i])) peer.Preferred = null;
            }
            catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
            {
                last = ex; // connect timeout
                if (i < candidates.Count && Equals(peer.Preferred, candidates[i])) peer.Preferred = null;
            }
        }
        throw last ?? new HttpRequestException("No address for peer");
    }

    private static bool IsUnreachable(HttpRequestException ex)
        => ex.HttpRequestError is HttpRequestError.ConnectionError or HttpRequestError.SecureConnectionError
           || ex.InnerException is SocketException or AuthenticationException;

    private static HttpRequestMessage Clone(HttpRequestMessage src, string url)
    {
        var copy = new HttpRequestMessage(src.Method, url) { Content = src.Content, Version = src.Version };
        foreach (var h in src.Headers) copy.Headers.TryAddWithoutValidation(h.Key, h.Value);
        foreach (var o in src.Options) ((IDictionary<string, object?>)copy.Options)[o.Key] = o.Value;
        return copy;
    }

    public void Dispose()
    {
        foreach (var c in _clients.Values) c.Dispose();
    }
}
