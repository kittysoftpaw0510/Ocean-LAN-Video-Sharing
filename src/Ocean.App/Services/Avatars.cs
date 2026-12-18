using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Ocean.App.Services;

/// <summary>
/// User pictures, mine and other PCs', as the app shows them (<see cref="Controls.AvatarView"/>). Each PC's
/// picture is named by a fingerprint its catalog carries; one is read from the service once per fingerprint (the
/// service keeps them on disk, a few KB each) and kept here, small, while the app runs. UI thread only.
/// </summary>
public static class Avatars
{
    /// <summary>
    /// Pixels a side the pictures are kept at here: their own size (about 150 KB each), for the big one the mouse
    /// shows (160 px). One bigger than it should be is brought down to it.
    /// </summary>
    private const int Decode = Ocean.Core.Protocol.AvatarLimits.Size;

    private static Func<ApiClient?> _api = () => null;
    private static string? _myId;
    private static readonly Dictionary<string, string> Hashes = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, ImageSource?> Images = new(StringComparer.Ordinal);
    private static readonly HashSet<string> Loading = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, DateTime> Missed = new(StringComparer.Ordinal); // not to be had: asked again after a minute

    /// <summary>A PC's picture changed, or arrived: the circles showing it look again.</summary>
    public static event Action<string>? Changed;

    public static void Init(Func<ApiClient?> api) => _api = api;

    /// <summary>"me" stands for this PC; so does its node id (my own notes carry it).</summary>
    private static string Key(string id) => id == _myId ? "me" : id;

    public static void SetMe(string nodeId, string? hash)
    {
        _myId = nodeId;
        Update("me", hash);
    }

    /// <summary>A PC's picture fingerprint, as its catalog says (null: none).</summary>
    public static void Update(string id, string? hash)
    {
        id = Key(id);
        Hashes.TryGetValue(id, out var before);
        if (before == hash) return;
        if (hash is null) Hashes.Remove(id); else Hashes[id] = hash;
        Changed?.Invoke(id);
        if (id == "me" && _myId is { } mine) Changed?.Invoke(mine);
    }

    /// <summary>The picture of this PC, when it has one and it's here; otherwise null, and it's fetched (<see cref="Changed"/> follows).</summary>
    public static ImageSource? Get(string? id)
    {
        if (string.IsNullOrEmpty(id)) return null;
        id = Key(id);
        if (!Hashes.TryGetValue(id, out var hash)) return null;
        var key = id + ":" + hash;
        if (Images.TryGetValue(key, out var img)) return img;
        if (Missed.TryGetValue(key, out var at) && DateTime.UtcNow - at < TimeSpan.FromMinutes(1)) return null;
        if (Loading.Add(key)) _ = LoadAsync(id, hash, key);
        return null;
    }

    /// <summary>My new picture, already here: shown at once, no round trip.</summary>
    public static void PutMine(string hash, byte[] jpeg)
    {
        Images["me:" + hash] = FromBytes(jpeg);
        Update("me", hash);
    }

    private static async Task LoadAsync(string id, string hash, string key)
    {
        try
        {
            var api = _api();
            if (api is null) return;
            var bytes = await api.GetBytesAsync(id == "me" ? $"/api/me/avatar?v={hash}" : $"/api/peers/{id}/avatar?v={hash}");
            if (bytes is null) { Missed[key] = DateTime.UtcNow; return; } // not here now (that PC offline, never fetched)
            // a picture that went away meanwhile is dropped (only the current ones are kept)
            foreach (var old in Images.Keys.Where(k => k.StartsWith(id + ":", StringComparison.Ordinal) && k != key).ToList()) Images.Remove(old);
            Images[key] = FromBytes(bytes);
            Missed.Remove(key);
            Changed?.Invoke(id);
            if (id == "me" && _myId is { } mine) Changed?.Invoke(mine);
        }
        catch (Exception ex) { AppLog.Warn("Avatars", $"picture of {id} not read", ex); }
        finally { Loading.Remove(key); }
    }

    private static ImageSource? FromBytes(byte[] bytes)
    {
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.DecodePixelWidth = Decode;
            bmp.StreamSource = new MemoryStream(bytes);
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch { return null; }
    }
}
