using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;

namespace Ocean.App.Services;

/// <summary>
/// The chat's animated stickers: Google's Noto Emoji Animation (CC BY 4.0), built into the app
/// (<c>assets\stickers</c>, made by <c>scripts\make-stickers.ps1</c>). A message carries only a sticker's id
/// ("noto/1f602"): both PCs have the pictures. One a PC doesn't know shows as its emoji.
/// </summary>
public static class Stickers
{
    public const string Pack = "noto";
    public const string Credit = "Animated emoji: Noto Emoji Animation by Google, CC BY 4.0";

    public sealed record Sticker(string Id, string Code, string Name)
    {
        public string Emoji => EmojiOf(Id);
    }
    public sealed record Group(string Name, IReadOnlyList<Sticker> Items);

    private static IReadOnlyList<Group>? _groups;
    private static Dictionary<string, Sticker> _byId = new(StringComparer.Ordinal);
    /// <summary>Each sticker's first picture, kept: small (80 px), and the picker shows them all.</summary>
    private static readonly Dictionary<string, BitmapSource?> Stills = new(StringComparer.Ordinal);
    /// <summary>
    /// Each sticker's moving pictures (a few dozen 80 px frames, about a megabyte), shared while a message or the
    /// picker shows it moving and let go when none does: a hundred and fifty would weigh a lot, kept.
    /// </summary>
    private static readonly Dictionary<string, WeakReference<ObjectAnimationUsingKeyFrames>> Moving = new(StringComparer.Ordinal);

    public static IReadOnlyList<Group> Groups => _groups ??= Load();

    public static Sticker? Find(string? id)
    {
        _ = Groups;
        return id is not null && _byId.TryGetValue(id, out var s) ? s : null;
    }

    /// <summary>The emoji a sticker shows ("noto/1f602" → 😂): what a PC without the sticker shows instead.</summary>
    public static string EmojiOf(string id)
    {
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

    /// <summary>A sticker standing still: its first picture.</summary>
    public static BitmapSource? StillOf(string? id)
    {
        if (Find(id) is not { } s) return null;
        if (Stills.TryGetValue(s.Id, out var known)) return known;
        var made = Read(s, firstOnly: true)?.First;
        Stills[s.Id] = made;
        return made;
    }

    /// <summary>A sticker moving: all its pictures, as an animation that loops (null when it has just one).</summary>
    public static ObjectAnimationUsingKeyFrames? AnimationOf(string? id)
    {
        if (Find(id) is not { } s) return null;
        if (Moving.TryGetValue(s.Id, out var weak) && weak.TryGetTarget(out var alive)) return alive;
        var made = Read(s, firstOnly: false);
        if (made is null) return null;
        Stills.TryAdd(s.Id, made.First);
        if (made.Frames is { } frames) Moving[s.Id] = new WeakReference<ObjectAnimationUsingKeyFrames>(frames);
        return made.Frames;
    }

    private sealed record Animated(BitmapSource First, ObjectAnimationUsingKeyFrames? Frames);

    private static Animated? Read(Sticker s, bool firstOnly)
    {
        try { return Decode(new Uri($"pack://application:,,,/Assets/Stickers/{s.Code}.gif", UriKind.Absolute), firstOnly); }
        catch (Exception ex) { AppLog.Warn("Chat", $"couldn't read the sticker {s.Id}", ex); return null; }
    }

    /// <summary>
    /// A GIF's frames are pieces drawn over what was there (where, how long, and what is left after each). They are
    /// put together here into whole pictures, frozen, so every sticker of the kind shares them.
    /// </summary>
    private static Animated? Decode(Uri uri, bool firstOnly)
    {
        var res = Application.GetResourceStream(uri);
        if (res is null) return null;
        using var stream = res.Stream;
        var dec = new GifBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        if (dec.Frames.Count == 0) return null;
        int w = dec.Frames[0].PixelWidth, h = dec.Frames[0].PixelHeight;
        try
        {
            if (dec.Metadata?.GetQuery("/logscrdesc/Width") is { } lw) w = Convert.ToInt32(lw);
            if (dec.Metadata?.GetQuery("/logscrdesc/Height") is { } lh) h = Convert.ToInt32(lh);
        }
        catch (NotSupportedException) { }
        var canvas = new int[w * h];
        var keys = new ObjectAnimationUsingKeyFrames();
        BitmapSource? first = null;
        var at = TimeSpan.Zero;
        foreach (var frame in dec.Frames)
        {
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
            var shot = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, canvas, w * 4);
            shot.Freeze();
            first ??= shot;
            if (firstOnly) return new Animated(first, null);
            keys.KeyFrames.Add(new DiscreteObjectKeyFrame(shot, KeyTime.FromTimeSpan(at)));
            at += TimeSpan.FromMilliseconds((delay < 2 ? 10 : delay) * 10);
            if (disposal == 2)
                for (var y = top; y < Math.Min(h, top + fh); y++) Array.Clear(canvas, y * w + left, Math.Max(0, Math.Min(fw, w - left)));
            else if (before is not null) canvas = before;
        }
        if (keys.KeyFrames.Count < 2) return new Animated(first!, null);
        keys.Duration = new Duration(at);
        keys.RepeatBehavior = RepeatBehavior.Forever;
        keys.Freeze();
        return new Animated(first!, keys);
    }
}
