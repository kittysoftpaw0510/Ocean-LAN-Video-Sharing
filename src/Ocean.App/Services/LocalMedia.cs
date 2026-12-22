using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace Ocean.App.Services;

/// <summary>
/// Files of this PC that the built-in player (MediaElement) can decode but won't open from disk: a WebM (VP8 / VP9
/// with Opus or Vorbis) fails from a path, from a file:// address and from a share, because Windows has nothing
/// registered for the ".webm" name, yet plays when the very same bytes come over http. So such a file is handed to the
/// player as an address on this PC's loopback, served from here: only to this PC, only the files the player was given,
/// each under an address nobody can guess, with byte ranges so seeking works.
/// </summary>
public static class LocalMedia
{
    private static readonly HashSet<string> OverHttp = new(StringComparer.OrdinalIgnoreCase) { ".webm" };
    private const int MaxFiles = 32;

    private static readonly object Gate = new();
    private static readonly ConcurrentDictionary<string, string> Files = new(StringComparer.Ordinal);
    private static readonly Queue<string> Order = new();
    private static readonly Dictionary<string, string> IdOfPath = new(StringComparer.OrdinalIgnoreCase);
    private static TcpListener? _listener;
    private static int _port;

    /// <summary>What the player should open for this path: the path itself, or a loopback address serving it.</summary>
    public static string PlayableUrl(string path)
    {
        if (!OverHttp.Contains(Path.GetExtension(path)) || !File.Exists(path)) return path;
        try
        {
            lock (Gate)
            {
                Start();
                if (!IdOfPath.TryGetValue(path, out var id))
                {
                    id = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
                    IdOfPath[path] = id; Files[id] = path; Order.Enqueue(id);
                    while (Order.Count > MaxFiles)
                        if (Files.TryRemove(Order.Dequeue(), out var gone)) IdOfPath.Remove(gone);
                }
                return $"http://127.0.0.1:{_port}/{id}/{Uri.EscapeDataString(Path.GetFileName(path))}";
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn("Player", "local media server", ex);
            return path;
        }
    }

    private static void Start()
    {
        if (_listener is not null) return;
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        _port = ((IPEndPoint)l.LocalEndpoint).Port;
        _listener = l;
        AppLog.Info("Player", $"local media server on port {_port}");
        _ = Task.Run(async () =>
        {
            while (true)
            {
                TcpClient c;
                try { c = await l.AcceptTcpClientAsync(); }
                catch (Exception ex) { AppLog.Warn("Player", "local media server stopped", ex); lock (Gate) _listener = null; return; }
                _ = Task.Run(() => ServeAsync(c));
            }
        });
    }

    private static async Task ServeAsync(TcpClient client)
    {
        using var _ = client;
        client.NoDelay = true;
        try
        {
            var net = client.GetStream();
            while (true)
            {
                var head = await ReadHeadAsync(net);
                if (head is null) return;
                var lines = head.Split("\r\n");
                var parts = lines[0].Split(' ');
                if (parts.Length < 3) return;
                string method = parts[0], target = parts[1];
                string? range = null; var close = parts[2] == "HTTP/1.0";
                foreach (var line in lines.Skip(1))
                {
                    var colon = line.IndexOf(':');
                    if (colon <= 0) continue;
                    var name = line[..colon].Trim(); var value = line[(colon + 1)..].Trim();
                    if (name.Equals("Range", StringComparison.OrdinalIgnoreCase)) range = value;
                    else if (name.Equals("Connection", StringComparison.OrdinalIgnoreCase)) close = value.Equals("close", StringComparison.OrdinalIgnoreCase);
                }
                if (!await AnswerAsync(net, method, target, range, close) || close) return;
            }
        }
        catch { } // the player let go of the connection (a seek, a close): nothing to do
    }

    /// <summary>One request; false when the connection can't be used for another.</summary>
    private static async Task<bool> AnswerAsync(NetworkStream net, string method, string target, string? range, bool close)
    {
        var isHead = method == "HEAD";
        if (method != "GET" && !isHead) { await WriteHeadAsync(net, "405 Method Not Allowed", 0, null, null, close); return true; }
        var id = target.TrimStart('/').Split('/', '?')[0];
        if (!Files.TryGetValue(id, out var path)) { await WriteHeadAsync(net, "404 Not Found", 0, null, null, close); return true; }

        FileStream file;
        try { file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.Asynchronous | FileOptions.SequentialScan); }
        catch { await WriteHeadAsync(net, "404 Not Found", 0, null, null, close); return true; }
        await using (file)
        {
            var size = file.Length;
            long from = 0, to = size - 1;
            var partial = false;
            if (range is not null && range.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase) && !range.Contains(','))
            {
                var spec = range[6..].Split('-');
                if (spec.Length == 2)
                {
                    var hasFrom = long.TryParse(spec[0], out var a);
                    var hasTo = long.TryParse(spec[1], out var b);
                    if (hasFrom) { from = a; if (hasTo) to = Math.Min(b, size - 1); partial = true; }
                    else if (hasTo) { from = Math.Max(0, size - b); partial = true; } // the last b bytes
                    if (partial && (from >= size || from > to))
                    {
                        await WriteHeadAsync(net, "416 Range Not Satisfiable", 0, null, $"Content-Range: bytes */{size}\r\n", close);
                        return true;
                    }
                }
            }
            var length = Math.Max(0, to - from + 1);
            await WriteHeadAsync(net, partial ? "206 Partial Content" : "200 OK", length, "video/webm",
                partial ? $"Content-Range: bytes {from}-{to}/{size}\r\n" : null, close);
            if (isHead || length == 0) return true;
            file.Position = from;
            var buffer = new byte[256 * 1024];
            var left = length;
            while (left > 0)
            {
                var n = await file.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, left)));
                if (n <= 0) return false; // the file got shorter: the length promised can't be kept
                await net.WriteAsync(buffer.AsMemory(0, n));
                left -= n;
            }
            return true;
        }
    }

    private static Task WriteHeadAsync(NetworkStream net, string status, long length, string? type, string? extra, bool close)
    {
        var sb = new StringBuilder();
        sb.Append("HTTP/1.1 ").Append(status).Append("\r\n");
        if (type is not null) sb.Append("Content-Type: ").Append(type).Append("\r\n");
        sb.Append("Content-Length: ").Append(length).Append("\r\n");
        sb.Append("Accept-Ranges: bytes\r\n");
        sb.Append("Cache-Control: no-store\r\n");
        if (extra is not null) sb.Append(extra);
        sb.Append(close ? "Connection: close\r\n" : "Connection: keep-alive\r\n");
        sb.Append("\r\n");
        return net.WriteAsync(Encoding.ASCII.GetBytes(sb.ToString())).AsTask();
    }

    /// <summary>The request line and headers, up to the empty line; null when the connection ended first.</summary>
    private static async Task<string?> ReadHeadAsync(NetworkStream net)
    {
        var bytes = new List<byte>(512);
        var one = new byte[1];
        while (bytes.Count < 16 * 1024)
        {
            if (await net.ReadAsync(one) == 0) return null;
            bytes.Add(one[0]);
            var n = bytes.Count;
            if (n >= 4 && bytes[n - 4] == '\r' && bytes[n - 3] == '\n' && bytes[n - 2] == '\r' && bytes[n - 1] == '\n')
                return Encoding.ASCII.GetString(bytes.ToArray(), 0, n - 4);
        }
        return null;
    }
}
