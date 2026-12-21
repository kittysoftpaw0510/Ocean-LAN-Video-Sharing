using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using Ocean.Core.Protocol;

namespace Ocean.App.Services;

/// <summary>
/// The chat's stickers. The app's own: Google's Noto Emoji Animation (CC BY 4.0), built into the app
/// (<c>assets\stickers</c>, made by <c>scripts\make-stickers.ps1</c>). A message carries only a sticker's id
/// ("noto/1f602"): both PCs have the pictures. One a PC doesn't know shows as its emoji.
/// <para>
/// And the ones people make from a picture or a GIF (<see cref="StickerFile"/>, made by <see cref="StickerMaker"/>):
/// "c/" and the hash of their file, which the service keeps (mine) or fetches from the PC that sent it (the ones
/// messages show), and the app reads from the service once and keeps a while. UI thread only.
/// </para>
/// </summary>
public static class Stickers
{
    public const string Pack = "noto";
    public const string Credit = "Animated emoji: Noto Emoji Animation by Google, CC BY 4.0";

    public sealed record Sticker(string Id, string Code, string Name)
    {
        public string Emoji => EmojiOf(Id);
        /// <summary>One someone made (not the app's).</summary>
        public bool Custom => IsCustom(Id);
        /// <summary>The picker's "make one" tile, first of mine.</summary>
        public bool IsAdd => Id == AddTile.Id;
    }
    /// <param name="Mine">My own: each can be taken out of the list there.</param>
    public sealed record Group(string Name, IReadOnlyList<Sticker> Items, bool Mine = false);

    private static IReadOnlyList<Group>? _groups;
    private static Dictionary<string, Sticker> _byId = new(StringComparer.Ordinal);
    /// <summary>
    /// Each sticker's first picture, kept: small (80 px for the app's, at most 160 for the others), and the picker
    /// shows them all.
    /// </summary>
    private static readonly Dictionary<string, BitmapSource?> Stills = new(StringComparer.Ordinal);
    /// <summary>
    /// Each sticker's moving pictures (a few dozen frames, about a megabyte; up to ten for a big one someone made),
    /// shared while a message or the picker shows it moving and let go when none does: a hundred and fifty would
    /// weigh a lot, kept.
    /// </summary>
    private static readonly Dictionary<string, WeakReference<ObjectAnimationUsingKeyFrames>> Moving = new(StringComparer.Ordinal);

    /// <summary>The app's stickers, by group.</summary>
    public static IReadOnlyList<Group> Groups => _groups ??= Load();

    /// <summary>A sticker by id: one of the app's, or one someone made (named as I named it, when it's one of mine).</summary>
    public static Sticker? Find(string? id)
    {
        _ = Groups;
        if (id is null) return null;
        if (_byId.TryGetValue(id, out var s)) return s;
        if (StickerFile.HashOf(id) is { } hash) return new Sticker(id, hash, MineName(id) is { Length: > 0 } name ? name : "Sticker");
        return null;
    }

    public static bool IsCustom(string? id) => StickerFile.IsId(id);

    /// <summary>The emoji a sticker shows ("noto/1f602" → 😂): what a PC without the sticker shows instead ("" for one someone made).</summary>
    public static string EmojiOf(string id)
    {
        if (IsCustom(id)) return "";
        var code = id[(id.IndexOf('/') + 1)..];
        try { return string.Concat(code.Split('_').Select(h => char.ConvertFromUtf32(Convert.ToInt32(h, 16)))); }
        catch { return ""; }
    }

    private static IReadOnlyList<Group> Load()
    {
        try
        {
            var res = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/Stickers/stickers.json", UriKind.Absolute));
            if (res is null) return Array.Empty<Group>();
            using var doc = JsonDocument.Parse(res.Stream);
            var groups = new List<Group>();
            var byId = new Dictionary<string, Sticker>(StringComparer.Ordinal);
            foreach (var g in doc.RootElement.GetProperty("groups").EnumerateArray())
            {
                var items = new List<Sticker>();
                foreach (var i in g.GetProperty("items").EnumerateArray())
                {
                    var code = i.GetProperty("id").GetString() ?? "";
                    var s = new Sticker($"{Pack}/{code}", code, i.GetProperty("name").GetString() ?? "");
                    items.Add(s);
                    byId[s.Id] = s;
                }
                groups.Add(new Group(g.GetProperty("name").GetString() ?? "", items));
            }
            _byId = byId;
            return groups;
        }
        catch (Exception ex) { AppLog.Warn("Chat", "couldn't read the stickers", ex); return Array.Empty<Group>(); }
    }

    /// <summary>A sticker standing still: its first picture (null: not here yet, for one someone made: <see cref="Arrived"/> follows).</summary>
    public static BitmapSource? StillOf(string? id)
    {
        if (Find(id) is not { } s) return null;
        if (Stills.TryGetValue(s.Id, out var known)) return known;
        if (s.Custom && !Files.ContainsKey(s.Id)) { Want(s.Id); return null; }
        var made = Read(s, firstOnly: true)?.First;
        Stills[s.Id] = made;
        return made;
    }

    /// <summary>A sticker moving: all its pictures, as an animation that loops (null when it has just one, or isn't here yet).</summary>
    public static ObjectAnimationUsingKeyFrames? AnimationOf(string? id)
    {
        if (Find(id) is not { } s) return null;
        if (Moving.TryGetValue(s.Id, out var weak) && weak.TryGetTarget(out var alive)) return alive;
        if (s.Custom && !Files.ContainsKey(s.Id)) { Want(s.Id); return null; }
        var made = Read(s, firstOnly: false);
        if (made is null) return null;
        Stills.TryAdd(s.Id, made.First);
        if (made.Frames is { } frames) Moving[s.Id] = new WeakReference<ObjectAnimationUsingKeyFrames>(frames);
        return made.Frames;
    }

    private sealed record Animated(BitmapSource First, ObjectAnimationUsingKeyFrames? Frames);

    private static Animated? Read(Sticker s, bool firstOnly)
    {
        try
        {
            if (s.Custom) return Files.TryGetValue(s.Id, out var file) ? DecodeCustom(file, firstOnly) : null;
            var res = Application.GetResourceStream(new Uri($"pack://application:,,,/Assets/Stickers/{s.Code}.gif", UriKind.Absolute));
            if (res is null) return null;
            using var stream = res.Stream;
            return Animate(GifFrames(stream, firstOnly).ToList());
        }
        catch (Exception ex) { AppLog.Warn("Chat", $"couldn't read the sticker {s.Id}", ex); return null; }
    }

    private static Animated? Animate(IReadOnlyList<(BitmapSource Frame, int Ms)> frames)
    {
        if (frames.Count == 0) return null;
        if (frames.Count == 1) return new Animated(frames[0].Frame, null);
        var keys = new ObjectAnimationUsingKeyFrames();
        var at = TimeSpan.Zero;
        foreach (var (frame, ms) in frames)
        {
            keys.KeyFrames.Add(new DiscreteObjectKeyFrame(frame, KeyTime.FromTimeSpan(at)));
            at += TimeSpan.FromMilliseconds(Math.Max(ms, StickerFile.MinDelay));
        }
        keys.Duration = new Duration(at);
        keys.RepeatBehavior = RepeatBehavior.Forever;
        keys.Freeze();
        return new Animated(frames[0].Frame, keys);
    }

    /// <summary>
    /// A GIF's frames as whole pictures, frozen, each with its time, one at a time (the stream stays open meanwhile).
    /// A GIF's frames are pieces drawn over what was there (where, how long, and what is left after each): they are
    /// put together here. With more than <paramref name="keepAtMost"/>, only every so many is given, with the time of
    /// the ones it stands for. Any thread.
    /// </summary>
    internal static IEnumerable<(BitmapSource Frame, int Ms)> GifFrames(Stream stream, bool firstOnly, int keepAtMost = int.MaxValue)
    {
        var dec = new GifBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        if (dec.Frames.Count == 0) yield break;
        var (w, h) = GifSize(dec);
        if (w <= 0 || h <= 0) yield break;
        var every = Math.Max(1, (int)Math.Ceiling(dec.Frames.Count / (double)Math.Max(1, keepAtMost)));
        var canvas = new int[w * h];
        BitmapSource? held = null;
        var heldMs = 0;
        for (var i = 0; i < dec.Frames.Count; i++)
        {
            var frame = dec.Frames[i];
            var md = frame.Metadata as BitmapMetadata;
            int Q(string query, int fallback)
            {
                try { return md?.GetQuery(query) is { } v ? Convert.ToInt32(v) : fallback; } catch { return fallback; }
            }
            int left = Q("/imgdesc/Left", 0), top = Q("/imgdesc/Top", 0), disposal = Q("/grctlext/Disposal", 0), delay = Q("/grctlext/Delay", 10);
            var before = disposal == 3 ? (int[])canvas.Clone() : null;
            var piece = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
            int fw = piece.PixelWidth, fh = piece.PixelHeight;
            var px = new int[fw * fh];
            piece.CopyPixels(px, fw * 4, 0);
            for (var y = 0; y < fh && top + y < h; y++)
                for (var x = 0; x < fw && left + x < w; x++)
                    if ((uint)px[y * fw + x] >> 24 != 0) canvas[(top + y) * w + left + x] = px[y * fw + x];
            if (i % every == 0)
            {
                if (held is not null) yield return (held, heldMs);
                held = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, canvas, w * 4);
                held.Freeze();
                heldMs = 0;
                if (firstOnly) { yield return (held, 100); yield break; }
            }
            // (as browsers do: a GIF that says "no time" or 10 ms means 100 ms)
            heldMs += (delay < 2 ? 10 : delay) * 10;
            if (disposal == 2)
                for (var y = top; y < Math.Min(h, top + fh); y++) Array.Clear(canvas, y * w + left, Math.Max(0, Math.Min(fw, w - left)));
            else if (before is not null) canvas = before;
        }
        if (held is not null) yield return (held, heldMs);
    }

    /// <summary>A GIF's size (its "logical screen": frames may be smaller pieces of it).</summary>
    private static (int W, int H) GifSize(GifBitmapDecoder dec)
    {
        int w = dec.Frames[0].PixelWidth, h = dec.Frames[0].PixelHeight;
        try
        {
            if (dec.Metadata?.GetQuery("/logscrdesc/Width") is { } lw) w = Convert.ToInt32(lw);
            if (dec.Metadata?.GetQuery("/logscrdesc/Height") is { } lh) h = Convert.ToInt32(lh);
        }
        catch (NotSupportedException) { }
        return (w, h);
    }

    // ------------------------------------------------------------------ stickers people made

    private static Func<ApiClient?> _api = () => null;

    public static void Init(Func<ApiClient?> api) => _api = api;

    /// <summary>The picker's tile that makes a sticker from a picture: first of mine.</summary>
    public static readonly Sticker AddTile = new("+add", "", "Make a sticker from a picture or GIF");

    /// <summary>My own, newest first, after <see cref="AddTile"/>: the picker's "My stickers".</summary>
    public static ObservableCollection<Sticker> Mine { get; } = new() { AddTile };

    public static Group MineGroup { get; } = new("My stickers", Mine, Mine: true);

    private static readonly Dictionary<string, string> MineNames = new(StringComparer.Ordinal);

    public static bool IsMine(string? id) => id is not null && MineNames.ContainsKey(id);
    private static string? MineName(string id) => MineNames.TryGetValue(id, out var n) ? n : null;

    /// <summary>The list of mine as the service has it (at the start, and when it says it changed).</summary>
    public static async Task<bool> RefreshMineAsync()
    {
        if (_api() is not { } api) return false;
        try
        {
            var list = await api.GetAsync<List<StickerDto>>("/api/stickers") ?? new();
            MineNames.Clear();
            foreach (var s in list) MineNames[s.Id] = s.Name;
            var wanted = list.Select(s => new Sticker(s.Id, s.Id[2..], s.Name.Length > 0 ? s.Name : "Sticker")).ToList();
            // (the tile stays first; the rest follow the service's list, with as few changes as can be)
            for (var i = Mine.Count - 1; i >= 1; i--) if (!wanted.Contains(Mine[i])) Mine.RemoveAt(i);
            for (var i = 0; i < wanted.Count; i++)
            {
                var at = Mine.IndexOf(wanted[i]);
                if (at == i + 1) continue;
                if (at > 0) Mine.Move(at, i + 1); else Mine.Insert(i + 1, wanted[i]);
            }
            return true;
        }
        catch (Exception ex) { AppLog.Warn("Chat", "couldn't read my stickers", ex); return false; }
    }

    /// <summary>A sticker made here becomes one of mine; its file is shown at once (no round trip).</summary>
    /// <param name="refresh">Mine read again after (several added together: once, after the last, with <see cref="RefreshMineAsync"/>).</param>
    public static async Task<StickerDto?> AddAsync(byte[] file, string name, bool refresh = true)
    {
        if (_api() is not { } api) return null;
        var added = await api.PostBytesAsync<StickerDto>("/api/stickers?name=" + Uri.EscapeDataString(name), file, "application/octet-stream");
        if (added is not null) { Put(added.Id, file); if (refresh) await RefreshMineAsync(); }
        return added;
    }

    /// <summary>One a message shows becomes one of mine.</summary>
    public static async Task KeepAsync(string id)
    {
        if (_api() is not { } api || StickerFile.HashOf(id) is not { } hash) return;
        await api.PostAsync<StickerDto>($"/api/stickers/{hash}/keep", null);
        await RefreshMineAsync();
    }

    /// <summary>No longer one of mine (messages still show it).</summary>
    public static async Task RemoveAsync(string id)
    {
        if (_api() is not { } api || StickerFile.HashOf(id) is not { } hash) return;
        await api.DeleteAsync($"/api/stickers/{hash}");
        await RefreshMineAsync();
    }

    /// <summary>Files read from the service, kept up to <see cref="FilesCap"/> (the ones read longest ago go first).</summary>
    private static readonly Dictionary<string, byte[]> Files = new(StringComparer.Ordinal);
    private static readonly LinkedList<string> FileOrder = new();
    private static long _fileBytes;
    private const long FilesCap = 48L * 1024 * 1024;
    private static readonly HashSet<string> Loading = new(StringComparer.Ordinal);
    /// <summary>Not to be had a moment ago (the PC that has it offline): asked again after half a minute.</summary>
    private static readonly Dictionary<string, DateTime> Missed = new(StringComparer.Ordinal);

    /// <summary>A sticker someone made is here now, or couldn't be had (<see cref="IsMissing"/>): what shows it looks again.</summary>
    public static event Action<string>? Arrived;

    /// <summary>It couldn't be had a moment ago: its place shows that (it's asked for again later).</summary>
    public static bool IsMissing(string? id) => id is not null && Missed.TryGetValue(id, out var at) && DateTime.UtcNow - at < TimeSpan.FromSeconds(30);

    /// <summary>The service has it now (it fetched it for a message): read at once if it was missing.</summary>
    public static void Here(string id)
    {
        if (!IsCustom(id) || Files.ContainsKey(id)) return;
        Missed.Remove(id);
        Want(id);
    }

    private static void Want(string id)
    {
        if (Files.ContainsKey(id) || IsMissing(id) || !Loading.Add(id)) return;
        _ = LoadAsync(id);
    }

    private static async Task LoadAsync(string id)
    {
        try
        {
            var bytes = _api() is { } api ? await api.GetBytesAsync("/api/stickers/" + id[2..]) : null;
            // (the service checked it; checked here too: what is shown is what the name says)
            if (bytes is null || StickerFile.Read(bytes) is null || StickerFile.Hash(bytes) != id[2..]) Missed[id] = DateTime.UtcNow;
            else { Missed.Remove(id); Put(id, bytes); }
        }
        catch (Exception ex) { Missed[id] = DateTime.UtcNow; AppLog.Warn("Chat", $"sticker {id[..10]} not read", ex); }
        finally { Loading.Remove(id); }
        Arrived?.Invoke(id);
    }

    private static void Put(string id, byte[] file)
    {
        if (Files.TryGetValue(id, out var old)) { _fileBytes -= old.Length; FileOrder.Remove(id); }
        Files[id] = file;
        FileOrder.AddLast(id);
        _fileBytes += file.Length;
        while (_fileBytes > FilesCap && FileOrder.First is { } first && first.Value != id)
        {
            _fileBytes -= Files[first.Value].Length;
            Files.Remove(first.Value);
            FileOrder.RemoveFirst();
        }
    }

    /// <summary>A sticker file's frames: cut from its sheet, each its own picture (the sheet isn't kept).</summary>
    private static Animated? DecodeCustom(byte[] file, bool firstOnly)
    {
        if (StickerFile.Read(file) is not { } info) return null;
        using var ms = new MemoryStream(file, info.PngOffset, file.Length - info.PngOffset, writable: false);
        var dec = new PngBitmapDecoder(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        if (dec.Frames.Count == 0) return null;
        var sheet = new FormatConvertedBitmap(dec.Frames[0], PixelFormats.Bgra32, null, 0);
        int w = info.Width, h = info.Height;
        if (sheet.PixelWidth < info.Columns * w || sheet.PixelHeight < info.Rows * h) return null;
        var px = new int[w * h];
        var frames = new List<(BitmapSource, int)>();
        for (var i = 0; i < (firstOnly ? 1 : info.Count); i++)
        {
            sheet.CopyPixels(new Int32Rect(i % info.Columns * w, i / info.Columns * h, w, h), px, w * 4, 0);
            var frame = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, px, w * 4);
            frame.Freeze();
            frames.Add((frame, info.Delays[i]));
        }
        return Animate(frames);
    }
}
