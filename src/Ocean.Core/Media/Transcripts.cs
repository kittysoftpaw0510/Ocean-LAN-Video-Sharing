using System.Globalization;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace Ocean.Core.Media;

/// <summary>One line of a transcript: shown from <see cref="Start"/> to <see cref="End"/> (seconds). An untimed
/// transcript (a plain text file) has Start = End = -1 and is only read, never shown over the picture.</summary>
public sealed record Cue(double Start, double End, string Text)
{
    public bool Timed => Start >= 0;
}

/// <summary>
/// Transcripts (subtitles, captions, lyrics) kept beside a video or a song under the same name: "Talk.srt",
/// "Talk.en.vtt", "Talk.English.forced.ass", "Song.lrc", "Talk.txt". The owner's catalog lists them with the
/// video; the player shows the timed ones over the picture and all of them in its transcript panel.
/// </summary>
public static class Transcripts
{
    /// <summary>The formats understood: SubRip, WebVTT, (Advanced) SubStation, YouTube's SBV, lyrics, plain text.</summary>
    public static readonly string[] Extensions = { ".srt", ".vtt", ".ass", ".ssa", ".sbv", ".lrc", ".txt" };
    /// <summary>Bigger than any real transcript (a feature film's is ~100 KB): what's bigger isn't one.</summary>
    public const long MaxBytes = 4 << 20;
    /// <summary>Tracks one video lists at most.</summary>
    public const int MaxPerItem = 12;
    private const int MaxCues = 50_000;

    public static bool Is(string path) => Extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    /// <summary>Its lines have times (everything but a plain text file).</summary>
    public static bool IsTimed(string path) => !string.Equals(Path.GetExtension(path), ".txt", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether <paramref name="transcript"/> belongs to <paramref name="media"/> (both file names, same folder): null
    /// when it doesn't; otherwise what its name adds ("" for "Talk.srt", "en.forced" for "Talk.en.forced.srt").
    /// </summary>
    public static string? Tag(string media, string transcript)
    {
        var b = Path.GetFileNameWithoutExtension(media);
        var t = Path.GetFileNameWithoutExtension(transcript);
        if (b.Length == 0) return null;
        if (string.Equals(t, b, StringComparison.OrdinalIgnoreCase)) return "";
        if (t.Length > b.Length + 1 && t.StartsWith(b, StringComparison.OrdinalIgnoreCase) && t[b.Length] is '.' or '_' or '-' or ' ')
            return t[(b.Length + 1)..].Trim();
        return null;
    }

    /// <summary>What people read in the menu: "English", "English (forced)", "Commentary"; "Transcript" for no tag.</summary>
    public static string Label(string tag, string fileName)
    {
        var ext = Path.GetExtension(fileName).TrimStart('.').ToLowerInvariant();
        if (tag.Length == 0) return ext == "lrc" ? "Lyrics" : "Transcript";
        string? lang = null;
        var rest = new List<string>();
        foreach (var part in tag.Split(new[] { '.', '_', ' ' }, StringSplitOptions.RemoveEmptyEntries))
        {
            if (lang is null && Language(part) is { } l) lang = l;
            else rest.Add(Flag(part));
        }
        if (lang is null) return string.Join(' ', rest);
        return rest.Count == 0 ? lang : $"{lang} ({string.Join(", ", rest)})";
    }

    private static string Flag(string part) => part.ToLowerInvariant() switch
    {
        "forced" => "forced",
        "sdh" or "cc" or "hi" => "for the hard of hearing",
        "default" => "default",
        _ => part,
    };

    private static readonly Lazy<Dictionary<string, string>> Languages = new(() =>
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in CultureInfo.GetCultures(CultureTypes.AllCultures))
        {
            if (c.Name.Length == 0) continue;
            var name = c.EnglishName;
            map.TryAdd(c.Name, name);
            if (c.IsNeutralCulture)
            {
                map.TryAdd(c.ThreeLetterISOLanguageName, name);
                map.TryAdd(c.EnglishName, name);
                if (c.NativeName.Length > 0) map.TryAdd(c.NativeName, name);
            }
        }
        // the bibliographic codes some files use
        foreach (var (code, iso) in new[] { ("chi", "zh"), ("ger", "de"), ("fre", "fr"), ("dut", "nl"), ("gre", "el"), ("per", "fa"), ("cze", "cs"), ("rum", "ro"), ("slo", "sk"), ("alb", "sq"), ("arm", "hy"), ("baq", "eu"), ("bur", "my"), ("geo", "ka"), ("ice", "is"), ("mac", "mk"), ("mao", "mi"), ("may", "ms"), ("tib", "bo"), ("wel", "cy") })
            if (map.TryGetValue(iso, out var n)) map.TryAdd(code, n);
        return map;
    });

    /// <summary>The language a part of the name stands for ("en", "eng", "pt-BR", "English", "Deutsch"), or null.</summary>
    public static string? Language(string part)
    {
        if (part.Length < 2 || part.Length > 24) return null;
        return Languages.Value.TryGetValue(part, out var name) ? name : null;
    }

    // ------------------------------------------------------------------ text

    /// <summary>
    /// The file's text: Unicode when it says so (a byte order mark) or is valid UTF-8; otherwise the encoding this PC
    /// uses for programs that aren't Unicode (where the file most likely was made: subtitles often are in it).
    /// </summary>
    public static string Decode(byte[] bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF) return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE) return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF) return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        // UTF-16 without a mark: every other byte is zero in Latin text
        if (bytes.Length >= 8)
        {
            int odd = 0, even = 0, n = Math.Min(bytes.Length & ~1, 2000);
            for (var i = 0; i < n; i += 2) { if (bytes[i] == 0) even++; if (bytes[i + 1] == 0) odd++; }
            if (odd > n / 4 && even == 0) return Encoding.Unicode.GetString(bytes);
            if (even > n / 4 && odd == 0) return Encoding.BigEndianUnicode.GetString(bytes);
        }
        try { return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes); }
        catch (DecoderFallbackException) { }
        return Ansi().GetString(bytes);
    }

    private static Encoding Ansi()
    {
        try
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            var cp = OperatingSystem.IsWindows() ? (int)GetACP() : 1252;
            return Encoding.GetEncoding(cp == 65001 ? 1252 : cp);
        }
        catch { return Encoding.Latin1; }
    }

    [DllImport("kernel32.dll")]
    private static extern uint GetACP();

    // ------------------------------------------------------------------ parsing

    /// <summary>The lines of a transcript, in order of time (a plain text file: its paragraphs, untimed).</summary>
    public static List<Cue> Parse(string text, string fileName)
    {
        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var cues = ext switch
        {
            ".ass" or ".ssa" => ParseAss(lines),
            ".lrc" => ParseLrc(lines),
            ".txt" => ParsePlain(lines),
            _ => ParseTimed(lines),
        };
        if (cues.Count > 0 && cues[0].Timed)
        {
            cues.Sort((a, b) => a.Start != b.Start ? a.Start.CompareTo(b.Start) : a.End.CompareTo(b.End));
            // a line said without an end (lyrics) lasts until the next one (10 s at most)
            for (var i = 0; i < cues.Count; i++)
                if (cues[i].End <= cues[i].Start)
                {
                    var next = i + 1 < cues.Count ? cues[i + 1].Start : cues[i].Start + 5;
                    cues[i] = cues[i] with { End = Math.Min(next > cues[i].Start ? next : cues[i].Start + 5, cues[i].Start + 10) };
                }
            cues.RemoveAll(x => x.Text.Length == 0);
        }
        return cues;
    }

    // SubRip, WebVTT and SBV: "times" line, then text lines up to a blank line
    private static readonly Regex TimesLine = new(@"^\s*(?<a>(\d+:)?\d{1,2}:\d{1,2}([.,]\d{1,3})?)\s*(-->|,)\s*(?<b>(\d+:)?\d{1,2}:\d{1,2}([.,]\d{1,3})?)", RegexOptions.Compiled);

    private static List<Cue> ParseTimed(string[] lines)
    {
        var cues = new List<Cue>();
        for (var i = 0; i < lines.Length && cues.Count < MaxCues; i++)
        {
            var m = TimesLine.Match(lines[i]);
            if (!m.Success || (!lines[i].Contains("-->") && !IsSbvLine(lines[i]))) continue;
            var start = Time(m.Groups["a"].Value);
            var end = Time(m.Groups["b"].Value);
            var text = new StringBuilder();
            while (i + 1 < lines.Length && lines[i + 1].Trim().Length > 0 && !IsTimes(lines, i + 1)
                   && !(IsIndex(lines[i + 1]) && i + 2 < lines.Length && IsTimes(lines, i + 2))) // the next cue's number, its blank line missing
            {
                i++;
                if (text.Length > 0) text.Append('\n');
                text.Append(lines[i].Trim());
            }
            var clean = Clean(text.ToString());
            if (start >= 0 && clean.Length > 0) cues.Add(new Cue(start, Math.Max(end, start), clean));
        }
        return cues;
    }

    private static bool IsTimes(string[] lines, int i) => lines[i].Contains("-->") && TimesLine.IsMatch(lines[i]);
    private static bool IsIndex(string line) => line.Trim() is { Length: > 0 and < 8 } t && t.All(char.IsAsciiDigit);

    private static bool IsSbvLine(string line) => Regex.IsMatch(line, @"^\s*\d+:\d{1,2}:\d{1,2}\.\d{1,3},\d+:\d{1,2}:\d{1,2}\.\d{1,3}\s*$");

    /// <summary>"01:02:03,456", "02:03.456", "1:02:03.45" → seconds; -1 when it isn't a time.</summary>
    private static double Time(string s)
    {
        var parts = s.Trim().Replace(',', '.').Split(':');
        if (parts.Length is < 2 or > 3) return -1;
        double total = 0;
        for (var k = 0; k < parts.Length; k++)
        {
            if (!double.TryParse(parts[k], NumberStyles.Float, CultureInfo.InvariantCulture, out var v) || v < 0) return -1;
            total = total * 60 + v;
        }
        return total;
    }

    private static readonly Regex Tags = new(@"<[^>]{0,200}>|\{\\[^}]{0,500}\}", RegexOptions.Compiled);

    /// <summary>The words alone: no styling tags ("&lt;i&gt;", "{\an8}"), entities read, blank lines dropped.</summary>
    private static string Clean(string s)
    {
        s = Tags.Replace(s, "");
        if (s.Contains('&')) s = WebUtility.HtmlDecode(s);
        var lines = s.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0);
        return string.Join('\n', lines);
    }

    private static List<Cue> ParseAss(string[] lines)
    {
        var cues = new List<Cue>();
        int iStart = 1, iEnd = 2, iText = 9, fields = 10; // the standard order, unless a Format line says otherwise
        var inEvents = false;
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.StartsWith('[')) { inEvents = line.Equals("[Events]", StringComparison.OrdinalIgnoreCase); continue; }
            if (!inEvents) continue;
            if (line.StartsWith("Format:", StringComparison.OrdinalIgnoreCase))
            {
                var names = line[7..].Split(',').Select(n => n.Trim().ToLowerInvariant()).ToList();
                fields = names.Count;
                iStart = names.IndexOf("start"); iEnd = names.IndexOf("end"); iText = names.IndexOf("text");
                if (iStart < 0 || iEnd < 0 || iText != fields - 1) { iStart = 1; iEnd = 2; iText = 9; fields = 10; }
                continue;
            }
            if (!line.StartsWith("Dialogue:", StringComparison.OrdinalIgnoreCase) || cues.Count >= MaxCues) continue;
            var parts = line[9..].Split(',', fields);
            if (parts.Length < fields) continue;
            var text = parts[iText];
            if (Regex.IsMatch(text, @"\{[^}]*\\p[1-9]")) continue; // a drawing, not words
            text = text.Replace("\\N", "\n").Replace("\\n", "\n").Replace("\\h", " ");
            var clean = Clean(text);
            var start = Time(parts[iStart]);
            var end = Time(parts[iEnd]);
            if (start >= 0 && clean.Length > 0) cues.Add(new Cue(start, Math.Max(end, start), clean));
        }
        return cues;
    }

    private static readonly Regex LrcStamp = new(@"\[(\d{1,3}):(\d{1,2}(?:[.:]\d{1,3})?)\]", RegexOptions.Compiled);

    private static List<Cue> ParseLrc(string[] lines)
    {
        var cues = new List<Cue>();
        double offset = 0;
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            var off = Regex.Match(line, @"^\[offset:\s*([+-]?\d+)\]", RegexOptions.IgnoreCase);
            if (off.Success) { offset = int.Parse(off.Groups[1].Value, CultureInfo.InvariantCulture) / 1000.0; continue; }
            var stamps = new List<double>();
            var at = 0;
            Match m;
            while ((m = LrcStamp.Match(line, at)).Success && m.Index == at)
            {
                var sec = m.Groups[2].Value.Replace(':', '.');
                if (double.TryParse(sec, NumberStyles.Float, CultureInfo.InvariantCulture, out var s))
                    stamps.Add(int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) * 60 + s);
                at = m.Index + m.Length;
            }
            if (stamps.Count == 0) continue;
            // (an empty line is a pause: the one before ends there; dropped once the ends are known)
            var text = Clean(Regex.Replace(line[at..], @"<\d{1,3}:\d{1,2}(?:[.:]\d{1,3})?>", "")); // word-by-word stamps
            // (a positive offset shows the lines earlier)
            foreach (var s in stamps) if (cues.Count < MaxCues) cues.Add(new Cue(Math.Max(0, s - offset), 0, text));
        }
        return cues;
    }

    private static List<Cue> ParsePlain(string[] lines)
    {
        var cues = new List<Cue>();
        var para = new StringBuilder();
        void Flush()
        {
            if (para.Length > 0 && cues.Count < MaxCues) cues.Add(new Cue(-1, -1, para.ToString()));
            para.Clear();
        }
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0) { Flush(); continue; }
            if (para.Length > 0) para.Append('\n');
            para.Append(line);
        }
        Flush();
        return cues;
    }

    /// <summary>What is being said at <paramref name="seconds"/> (several lines at once joined), or "" for nothing.</summary>
    public static string At(IReadOnlyList<Cue> cues, double seconds)
    {
        if (cues.Count == 0 || !cues[0].Timed) return "";
        // the last line that started by now, then back over the ones still running with it
        int lo = 0, hi = cues.Count - 1, last = -1;
        while (lo <= hi)
        {
            var mid = (lo + hi) / 2;
            if (cues[mid].Start <= seconds) { last = mid; lo = mid + 1; } else hi = mid - 1;
        }
        if (last < 0) return "";
        var shown = new List<string>(2);
        for (var i = last; i >= 0 && i > last - 16; i--)
            if (cues[i].End > seconds && !shown.Contains(cues[i].Text)) shown.Insert(0, cues[i].Text);
        return string.Join('\n', shown);
    }

    /// <summary>The line being said at <paramref name="seconds"/>, or the last one before it (-1 before the first).</summary>
    public static int IndexAt(IReadOnlyList<Cue> cues, double seconds)
    {
        if (cues.Count == 0 || !cues[0].Timed) return -1;
        int lo = 0, hi = cues.Count - 1, last = -1;
        while (lo <= hi)
        {
            var mid = (lo + hi) / 2;
            if (cues[mid].Start <= seconds + 0.05) { last = mid; lo = mid + 1; } else hi = mid - 1;
        }
        return last;
    }
}
