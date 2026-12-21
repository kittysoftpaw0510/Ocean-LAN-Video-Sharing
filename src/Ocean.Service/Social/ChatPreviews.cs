using Ocean.Core;
using Ocean.Core.Media;
using Ocean.Core.Protocol;

namespace Ocean.Service.Social;

/// <summary>
/// The previews of pictures and videos in messages (<see cref="ChatPreview"/>): small JPEGs in
/// <c>chat-previews\{hash}.jpg</c>, named by their content's hash. Mine are made from the file when I send it (the
/// Windows Shell's thumbnail, as the catalog's are); theirs come inside their message. One stays while a message
/// kept here shows it (<see cref="Prune"/>).
/// </summary>
public sealed class ChatPreviews : IDisposable
{
    /// <summary>A preview made from a file of this PC.</summary>
    public sealed record Made(string Kind, string Hash, int Width, int Height, long? DurationMs);

    /// <summary>A Shell thread of their own: the catalog's may be busy with a folder's thumbnails, and a message isn't held up by those.</summary>
    private readonly StaWorker _sta = new("Ocean.ChatPreviews");
    private readonly ILogger<ChatPreviews> _log;
    private readonly string _dir;
    private readonly object _pruning = new();

    public ChatPreviews(ILogger<ChatPreviews> log)
    {
        _log = log;
        _dir = Path.Combine(OceanDefaults.DataDir, "chat-previews");
        Directory.CreateDirectory(_dir);
    }

    public void Dispose() => _sta.Dispose();

    private string PathFor(string hash) => Path.Combine(_dir, hash + ".jpg");

    /// <summary>Where a preview is here, or null.</summary>
    public string? PathOf(string? hash) => ChatPreview.IsHash(hash) && File.Exists(PathFor(hash!)) ? PathFor(hash!) : null;

    public byte[]? Read(string? hash)
    {
        if (PathOf(hash) is not { } path) return null;
        try { return File.ReadAllBytes(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Keeps a preview (one that came in a message, or made here); its hash, or null when it isn't one.</summary>
    public string? Put(byte[]? jpeg)
    {
        if (!ChatPreview.LooksRight(jpeg)) return null;
        var hash = ChatPreview.Hash(jpeg!);
        var path = PathFor(hash);
        if (File.Exists(path)) return hash;
        try
        {
            var tmp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
            File.WriteAllBytes(tmp, jpeg!);
            File.Move(tmp, path, overwrite: true);
            return hash;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.LogWarning(ex, "chat: a preview not kept");
            return null;
        }
    }

    /// <summary>
    /// The preview of a picture or a video of this PC, kept here: null for any other file, or when Windows has no
    /// preview of it (it goes as a file card then). Gives up after a few seconds: the message isn't held up by it.
    /// </summary>
    public async Task<Made?> MakeAsync(string path, CancellationToken ct)
    {
        var kind = MediaKinds.KindOf(path);
        if (kind is not (MediaKinds.Image or MediaKinds.Video)) return null;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(8));
            var made = await _sta.RunAsync(() =>
            {
                // (a picture too detailed for the size at 80 goes at 60)
                var p = ShellMedia.Preview(path, ChatPreview.MaxSide, 80);
                if (p is { } first && first.Jpeg.Length > ChatPreview.MaxBytes) p = ShellMedia.Preview(path, ChatPreview.MaxSide, 60);
                long? duration = kind == MediaKinds.Video ? ShellMedia.ProbeFile(path).DurationMs : null;
                return (p, duration);
            }, cts.Token);
            if (made.p is not { } preview || Put(preview.Jpeg) is not { } hash) return null;
            return new Made(kind, hash, preview.Width, preview.Height, made.duration is > 0 ? made.duration : null);
        }
        catch (OperationCanceledException) { _log.LogInformation("chat: no preview of a {Kind} (too slow)", kind); return null; }
        catch (Exception ex) { _log.LogDebug(ex, "chat: no preview of a {Kind}", kind); return null; }
    }

    /// <summary>Deletes the previews no message kept here shows (<paramref name="keep"/>: the ones that do).</summary>
    public void Prune(IReadOnlyCollection<string> keep)
    {
        lock (_pruning)
        {
            try
            {
                var wanted = new HashSet<string>(keep, StringComparer.Ordinal);
                foreach (var f in Directory.EnumerateFiles(_dir))
                {
                    var name = Path.GetFileName(f);
                    var stale = name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)
                        ? DateTime.UtcNow - File.GetLastWriteTimeUtc(f) > TimeSpan.FromMinutes(10)
                        // (one put a moment ago, for a message not added yet, is left to the next time)
                        : !wanted.Contains(Path.GetFileNameWithoutExtension(name)) && DateTime.UtcNow - File.GetLastWriteTimeUtc(f) > TimeSpan.FromMinutes(10);
                    if (stale) { try { File.Delete(f); } catch { } }
                }
            }
            catch (Exception ex) { _log.LogDebug(ex, "chat: previews not pruned"); }
        }
    }
}
