using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Media;

namespace Ocean.App.Services;

/// <summary>
/// Emoji in colour, as Windows draws them. WPF draws Segoe UI Emoji in one colour (it doesn't read the font's colour
/// layers), so they are drawn here from the font itself: its COLR table says, for a colour emoji's glyph, which
/// glyphs to lay on each other in which of its CPAL palette's colours (COLR version 0: Windows 10's font has only
/// that; Windows 11's keeps it beside its newer version). A sequence (a skin tone, a ZWJ one such as ❤️‍🔥, a keycap)
/// is joined into one glyph by the font's ligatures (GSUB, type 4), with its variation selector and, failing that,
/// without it; one the font doesn't join (a family, a country flag: Windows has none) is drawn as its colour parts
/// side by side, as Windows does. What isn't an emoji, or isn't in the font, is left to the text (null).
/// UI thread only (the pictures themselves are frozen).
/// </summary>
public static class ColorEmoji
{
    /// <summary>Size the glyphs are laid out at (the pictures are drawings: they scale).</summary>
    private const double Em = 64;

    private static bool _loaded;
    private static GlyphTypeface? _face;
    /// <summary>Colour glyph → its layers (glyph, colour; null: the text's colour).</summary>
    private static Dictionary<ushort, (ushort Glyph, Color? Color)[]> _layers = new();
    /// <summary>Per ligature lookup, in the font's order: first glyph → (the glyphs after it, the glyph they become).</summary>
    private static List<Dictionary<ushort, List<(ushort[] After, ushort Lig)>>> _ligatures = new();
    private static readonly Dictionary<string, ImageSource?> Cache = new(StringComparer.Ordinal);
    /// <summary>Every colour picture shares one box (a face's, as the font sets it): they line up with each other and the text.</summary>
    private static Rect _box;
    private static readonly Color TextColor = Color.FromRgb(0xE8, 0xEE, 0xF8);

    /// <summary>The colour picture of one emoji (a text element: "😀", "❤️", "👍🏽"), or null when it isn't one this can draw.</summary>
    public static ImageSource? Get(string? emoji)
    {
        if (string.IsNullOrEmpty(emoji) || !LooksLikeEmoji(emoji)) return null;
        if (Cache.TryGetValue(emoji, out var hit)) return hit;
        ImageSource? img = null;
        try { img = Draw(emoji); }
        catch (Exception ex) { AppLog.Warn("Emoji", $"couldn't draw {emoji}", ex); }
        Cache[emoji] = img;
        return img;
    }

    /// <summary>Whether <paramref name="text"/> has an emoji this draws in colour.</summary>
    public static bool HasAny(string? text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        var maybe = false;
        foreach (var ch in text) if (ch >= 0x2300) { maybe = true; break; }
        return maybe && Split(text).Any(p => p.Emoji is not null);
    }

    /// <summary>The text in pieces: words as they are (Emoji null), and each emoji this draws on its own.</summary>
    public static IEnumerable<(string Text, ImageSource? Emoji)> Split(string text)
    {
        var words = new StringBuilder();
        var e = StringInfo.GetTextElementEnumerator(text);
        while (e.MoveNext())
        {
            var element = (string)e.Current;
            if (Get(element) is { } img)
            {
                if (words.Length > 0) { yield return (words.ToString(), null); words.Clear(); }
                yield return (element, img);
            }
            else words.Append(element);
        }
        if (words.Length > 0) yield return (words.ToString(), null);
    }

    /// <summary>
    /// What the text shows as an emoji: anything from U+1F000 on; what comes with the emoji variation selector, a ZWJ,
    /// a keycap or a skin tone; and the few older symbols shown as emoji by default (☕, ⚽, ✅...). Others (©, ↔, ♥
    /// without the selector) stay text, as they look in any other app.
    /// </summary>
    private static bool LooksLikeEmoji(string element)
    {
        var first = char.ConvertToUtf32(element, 0);
        if (first >= 0x1F000) return true;
        foreach (var ch in element) if (ch is '\uFE0F' or '\u200D' or '\u20E3') return true;
        return DefaultEmoji(first);
    }

    private static bool DefaultEmoji(int c) => c switch
    {
        >= 0x231A and <= 0x231B or >= 0x23E9 and <= 0x23EC or 0x23F0 or 0x23F3 or >= 0x25FD and <= 0x25FE
            or >= 0x2614 and <= 0x2615 or >= 0x2648 and <= 0x2653 or 0x267F or 0x2693 or 0x26A1 or >= 0x26AA and <= 0x26AB
            or >= 0x26BD and <= 0x26BE or >= 0x26C4 and <= 0x26C5 or 0x26CE or 0x26D4 or 0x26EA or >= 0x26F2 and <= 0x26F3
            or 0x26F5 or 0x26FA or 0x26FD or 0x2705 or >= 0x270A and <= 0x270B or 0x2728 or 0x274C or 0x274E
            or >= 0x2753 and <= 0x2755 or 0x2757 or >= 0x2795 and <= 0x2797 or 0x27B0 or 0x27BF or >= 0x2B1B and <= 0x2B1C
            or 0x2B50 or 0x2B55 => true,
        _ => false,
    };

    private static ImageSource? Draw(string emoji)
    {
        Load();
        if (_face is null) return null;
        var glyphs = new List<ushort>();
        if (One(emoji) is { } joined) glyphs.Add(joined);
        else
        {
            // not joined by the font (a family, a country flag): each emoji in it on its own, side by side, as
            // Windows shows one it can't join (the font's pieces for joining are made to overlap: not those)
            foreach (var part in emoji.Split('\u200D'))
            {
                if (part.Length == 0) continue;
                if (One(part) is { } g) { glyphs.Add(g); continue; }
                // (a flag: its two letters, each in colour)
                var each = Join(part, keepSelector: false);
                if (each is null) return null;
                glyphs.AddRange(each);
            }
            if (glyphs.Count == 0 || glyphs.Any(g => !_layers.ContainsKey(g))) return null;
        }

        var group = new DrawingGroup();
        for (var i = 0; i < glyphs.Count; i++)
        {
            var g = glyphs[i];
            var origin = new Point(i * _box.Width, 0); // the baseline at 0, as the box was measured; one box each
            foreach (var (layer, color) in _layers[g])
            {
                var run = new GlyphRun(_face, 0, false, Em, 1f, new[] { layer }, origin, new[] { _face.AdvanceWidths[g] * Em }, null, null, null, null, null, null);
                var brush = new SolidColorBrush(color ?? TextColor);
                brush.Freeze();
                group.Children.Add(new GlyphRunDrawing(brush, run));
            }
        }
        // one box for all (the drawing's own bounds would be each emoji's ink, and they wouldn't line up)
        var box = new Rect(_box.X, _box.Y, _box.Width * glyphs.Count, _box.Height);
        group.ClipGeometry = new RectangleGeometry(box);
        group.Children.Insert(0, new GeometryDrawing(Brushes.Transparent, null, new RectangleGeometry(box)));
        var img = new DrawingImage(group);
        img.Freeze();
        return img;
    }

    /// <summary>The one colour glyph the font joins a sequence into (with its variation selector, else without), or none.</summary>
    private static ushort? One(string emoji)
    {
        foreach (var keep in new[] { true, false })
        {
            var glyphs = Join(emoji, keep);
            if (glyphs is null) return null;
            if (_face!.CharacterToGlyphMap.TryGetValue(0xFE0F, out var vs)) glyphs.RemoveAll(g => g == vs);
            if (glyphs.Count == 1 && _layers.ContainsKey(glyphs[0])) return glyphs[0];
        }
        return null;
    }

    /// <summary>The glyphs of a sequence after the font's ligatures (null: a character the font hasn't).</summary>
    private static List<ushort>? Join(string emoji, bool keepSelector)
    {
        var map = _face!.CharacterToGlyphMap;
        var glyphs = new List<ushort>();
        foreach (var rune in emoji.EnumerateRunes())
        {
            if (!keepSelector && rune.Value == 0xFE0F) continue;
            if (!map.TryGetValue(rune.Value, out var g)) { if (rune.Value is 0xFE0F or 0xFE0E) continue; return null; }
            glyphs.Add(g);
        }
        foreach (var lookup in _ligatures)
        {
            for (var i = 0; i < glyphs.Count; i++)
            {
                if (!lookup.TryGetValue(glyphs[i], out var ligs)) continue;
                foreach (var (rest, lig) in ligs)
                {
                    if (i + 1 + rest.Length > glyphs.Count) continue;
                    var match = true;
                    for (var k = 0; k < rest.Length && match; k++) match = glyphs[i + 1 + k] == rest[k];
                    if (!match) continue;
                    glyphs.RemoveRange(i, rest.Length + 1);
                    glyphs.Insert(i, lig);
                    break;
                }
            }
        }
        return glyphs;
    }

    // ------------------------------------------------------------------ the font

    private static void Load()
    {
        if (_loaded) return;
        _loaded = true;
        try
        {
            var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), "seguiemj.ttf");
            if (!File.Exists(path)) { AppLog.Info("Emoji", "no Segoe UI Emoji on this PC: emoji stay as text"); return; }
            var face = new GlyphTypeface(new Uri(path));
            byte[] d;
            using (var s = face.GetFontStream()) { using var ms = new MemoryStream(); s.CopyTo(ms); d = ms.ToArray(); }
            var tables = Tables(d);
            if (!tables.TryGetValue("COLR", out var colr) || !tables.TryGetValue("CPAL", out var cpal)) { AppLog.Info("Emoji", "Segoe UI Emoji has no colour layers here: emoji stay as text"); return; }

            // CPAL: palette 0
            var cpalArray = cpal + U32(d, cpal + 8);
            var first = U16(d, cpal + 12);
            Color? PaletteColor(ushort i)
            {
                if (i == 0xFFFF) return null;
                var o = cpalArray + (first + i) * 4;
                return Color.FromArgb(d[o + 3], d[o + 2], d[o + 1], d[o]);
            }
            // COLR version 0: base glyph records, layer records
            var bases = colr + U32(d, colr + 4);
            var layerAt = colr + U32(d, colr + 8);
            var layers = new Dictionary<ushort, (ushort, Color?)[]>();
            for (var i = 0; i < U16(d, colr + 2); i++)
            {
                var b = bases + 6 * i;
                var firstLayer = U16(d, b + 2);
                var count = U16(d, b + 4);
                var list = new (ushort, Color?)[count];
                for (var k = 0; k < count; k++)
                {
                    var l = layerAt + 4 * (firstLayer + k);
                    list[k] = (U16(d, l), PaletteColor(U16(d, l + 2)));
                }
                layers[U16(d, b)] = list;
            }
            var ligatures = tables.TryGetValue("GSUB", out var gsub) ? Ligatures(d, gsub) : new();

            // the box: a plain face's (😀), square, around its ink
            // (the baseline at 0: what's above it is negative)
            var em = new Rect(0, -face.Baseline * Em, Em, face.Height * Em);
            if (face.CharacterToGlyphMap.TryGetValue(0x1F600, out var grin) && layers.TryGetValue(grin, out var grinLayers))
            {
                var ink = Rect.Empty;
                foreach (var (g, _) in grinLayers)
                    ink.Union(new GlyphRun(face, 0, false, Em, 1f, new[] { g }, new Point(0, 0), new[] { face.AdvanceWidths[g] * Em }, null, null, null, null, null, null).ComputeInkBoundingBox());
                if (!ink.IsEmpty)
                {
                    var side = Math.Max(ink.Width, ink.Height) * 1.08;
                    var cx = ink.X + ink.Width / 2; var cy = ink.Y + ink.Height / 2;
                    em = new Rect(cx - side / 2, cy - side / 2, side, side);
                }
            }
            _box = em;
            _layers = layers;
            _ligatures = ligatures;
            _face = face;
        }
        catch (Exception ex) { AppLog.Warn("Emoji", "Segoe UI Emoji's colours couldn't be read: emoji stay as text", ex); }
    }

    private static Dictionary<string, int> Tables(byte[] d)
    {
        var t = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < U16(d, 4); i++)
        {
            var r = 12 + 16 * i;
            t[Encoding.ASCII.GetString(d, r, 4)] = U32(d, r + 8);
        }
        return t;
    }

    /// <summary>GSUB's ligature lookups (type 4, also inside type 7 extensions), in the font's order.</summary>
    private static List<Dictionary<ushort, List<(ushort[] After, ushort Lig)>>> Ligatures(byte[] d, int gsub)
    {
        var result = new List<Dictionary<ushort, List<(ushort[], ushort)>>>();
        var list = gsub + U16(d, gsub + 8);
        for (var i = 0; i < U16(d, list); i++)
        {
            var lookup = list + U16(d, list + 2 + 2 * i);
            var type = U16(d, lookup);
            var table = new Dictionary<ushort, List<(ushort[], ushort)>>();
            for (var s = 0; s < U16(d, lookup + 4); s++)
            {
                var sub = lookup + U16(d, lookup + 6 + 2 * s);
                var subType = type;
                if (type == 7) { subType = U16(d, sub + 2); sub += U32(d, sub + 4); }
                if (subType != 4 || U16(d, sub) != 1) continue;
                var covered = Coverage(d, sub + U16(d, sub + 2));
                var sets = U16(d, sub + 4);
                for (var k = 0; k < sets && k < covered.Count; k++)
                {
                    var set = sub + U16(d, sub + 6 + 2 * k);
                    if (!table.TryGetValue(covered[k], out var ligs)) table[covered[k]] = ligs = new();
                    for (var l = 0; l < U16(d, set); l++)
                    {
                        var lig = set + U16(d, set + 2 + 2 * l);
                        var parts = U16(d, lig + 2);
                        var rest = new ushort[Math.Max(0, parts - 1)];
                        for (var p = 0; p < rest.Length; p++) rest[p] = U16(d, lig + 4 + 2 * p);
                        ligs.Add((rest, U16(d, lig)));
                    }
                }
            }
            if (table.Count > 0) result.Add(table);
        }
        return result;
    }

    private static List<ushort> Coverage(byte[] d, int at)
    {
        var glyphs = new List<ushort>();
        if (U16(d, at) == 1)
            for (var i = 0; i < U16(d, at + 2); i++) glyphs.Add(U16(d, at + 4 + 2 * i));
        else
            for (var r = 0; r < U16(d, at + 2); r++)
                for (int g = U16(d, at + 4 + 6 * r), end = U16(d, at + 6 + 6 * r); g <= end; g++) glyphs.Add((ushort)g);
        return glyphs;
    }

    private static ushort U16(byte[] d, int o) => (ushort)(d[o] << 8 | d[o + 1]);
    private static int U32(byte[] d, int o) => d[o] << 24 | d[o + 1] << 16 | d[o + 2] << 8 | d[o + 3]; // (offsets in a font: well under 2 GB)
}
