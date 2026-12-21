using System.Runtime.InteropServices;
using System.Text;
using Ocean.App.ViewModels;

namespace Ocean.App.Services;

/// <summary>
/// Finding stickers and emoji in the chat's picker by words. A sticker by its name ("Tears of joy"); an emoji by its
/// Unicode name ("face with tears of joy", from the ICU that Windows 10 1903 and later carry) and by the name of the
/// app's sticker of it. Every word typed must start a word of those (so "joy" finds 😂, "cat" 🐱); an emoji typed or
/// pasted finds itself.
/// </summary>
public static class PickerSearch
{
    private static readonly char[] Breaks = { ' ', '-', '_', ',', '.', ':', ';', '\'', '’', '(', ')', '/', '&' };

    /// <summary>The words of a search (or of a name), lower case.</summary>
    public static string[] Words(string text) => text.ToLowerInvariant().Split(Breaks, StringSplitOptions.RemoveEmptyEntries);

    public static bool Sticker(Stickers.Sticker s, string query, string[] words)
    {
        if (s.Emoji.Length > 0 && query.Contains(Bare(s.Emoji), StringComparison.Ordinal)) return true;
        return Matches($"{s.Name} {(s.Emoji.Length > 0 ? NameOf(s.Emoji) : "")}", words);
    }

    public static bool Emoji(string emoji, string query, string[] words)
    {
        if (query.Contains(Bare(emoji), StringComparison.Ordinal)) return true;
        return Matches($"{NameOf(emoji)} {StickerNames().GetValueOrDefault(Bare(emoji))}", words);
    }

    private static bool Matches(string haystack, string[] words)
    {
        if (words.Length == 0) return false;
        var hay = Words(haystack);
        return words.All(w => hay.Any(h => h.StartsWith(w, StringComparison.Ordinal)));
    }

    /// <summary>An emoji without its presentation selectors (❤️ and ❤ are one).</summary>
    private static string Bare(string emoji) => emoji.Replace("\uFE0F", "").Replace("\uFE0E", "");

    // ------------------------------------------------------------------ names

    private static Dictionary<string, string>? _stickerNames;
    /// <summary>The app's stickers' names, by the emoji each shows.</summary>
    private static Dictionary<string, string> StickerNames()
    {
        if (_stickerNames is not null) return _stickerNames;
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var s in Stickers.Groups.SelectMany(g => g.Items))
            if (s.Emoji.Length > 0) names.TryAdd(Bare(s.Emoji), s.Name);
        return _stickerNames = names;
    }

    private static readonly Dictionary<string, string> Names = new(StringComparer.Ordinal);
    private static bool _noIcu;

    /// <summary>An emoji's Unicode name, lower case ("" where Windows has no ICU): of each of its characters, but selectors, joiners and skin tones.</summary>
    public static string NameOf(string emoji)
    {
        if (Names.TryGetValue(emoji, out var known)) return known;
        var sb = new StringBuilder();
        if (!_noIcu)
        {
            try
            {
                var buffer = new byte[128];
                foreach (var rune in emoji.EnumerateRunes())
                {
                    if (rune.Value is 0xFE0F or 0xFE0E or 0x200D or (>= 0x1F3FB and <= 0x1F3FF)) continue;
                    var error = 0;
                    var length = u_charName(rune.Value, 0, buffer, buffer.Length, ref error);
                    if (error <= 0 && length > 0) sb.Append(' ').Append(Encoding.ASCII.GetString(buffer, 0, Math.Min(length, buffer.Length)));
                }
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { _noIcu = true; }
        }
        return Names[emoji] = sb.ToString().Trim().ToLowerInvariant();
    }

    /// <summary>ICU's u_charName (U_UNICODE_CHAR_NAME): Windows' own icu.dll.</summary>
    [DllImport("icu.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int u_charName(int code, int nameChoice, byte[] buffer, int bufferLength, ref int errorCode);
}
