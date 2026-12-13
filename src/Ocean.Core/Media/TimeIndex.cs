using System.Buffers.Binary;

namespace Ocean.Core.Media;

/// <summary>
/// Where a time of a video is in its file, and back. A video's bytes don't follow its time evenly (a still screen
/// costs little, a busy one a lot), so a guess from the average bit rate can be minutes off. The file's own index
/// says exactly: an MP4 / MOV's sample table (where each chunk of the video track starts, and when), a Matroska /
/// WebM file's cues (where each cluster with a key frame starts, and when). Between two of its points it is
/// interpolated. Any other file, or one without an index, gets the straight line of its average bit rate
/// (<see cref="Linear"/>). At most a few thousand points are kept (some 50 KB for a film).
/// </summary>
public sealed class TimeIndex
{
    private const int MaxPoints = 4096;
    private const int MaxMoov = 64 * 1024 * 1024, MaxCues = 16 * 1024 * 1024;

    private readonly double[] _sec;
    private readonly long[] _byte;

    /// <summary>From the file's own index (not the average bit rate).</summary>
    public bool Exact { get; }
    public long Size { get; }
    public double Duration { get; }
    public int Count => _sec.Length;

    private TimeIndex(double[] sec, long[] bytes, long size, double duration, bool exact)
    {
        _sec = sec; _byte = bytes; Size = size; Duration = duration; Exact = exact;
    }

    /// <summary>The average bit rate's straight line: time 0 at byte 0, the end at the last byte.</summary>
    public static TimeIndex Linear(long size, double duration)
        => new(new[] { 0.0, Math.Max(0.001, duration) }, new[] { 0L, Math.Max(1, size) }, size, duration, false);

    /// <summary>The byte where <paramref name="seconds"/> of the video are.</summary>
    public long ByteAt(double seconds)
    {
        if (seconds <= _sec[0]) return _byte[0];
        if (seconds >= _sec[^1]) return _byte[^1];
        var i = Array.BinarySearch(_sec, seconds);
        if (i >= 0) return _byte[i];
        i = ~i - 1; // _sec[i] < seconds < _sec[i + 1]
        var f = (seconds - _sec[i]) / (_sec[i + 1] - _sec[i]);
        return _byte[i] + (long)(f * (_byte[i + 1] - _byte[i]));
    }

    /// <summary>The time of the video at byte <paramref name="position"/> of its file.</summary>
    public double SecondsAt(long position)
    {
        if (position <= _byte[0]) return _sec[0];
        if (position >= _byte[^1]) return position >= Size - 1 ? Math.Max(Duration, _sec[^1]) : _sec[^1];
        var i = Array.BinarySearch(_byte, position);
        if (i >= 0) return _sec[i];
        i = ~i - 1;
        var f = (double)(position - _byte[i]) / (_byte[i + 1] - _byte[i]);
        return _sec[i] + f * (_sec[i + 1] - _sec[i]);
    }

    /// <summary>
    /// The exact index of an MP4 / MOV or Matroska / WebM file, or null (another kind of file, no index, a broken
    /// one). <paramref name="read"/> gives bytes of the file (offset, count; fewer at its end; null when it can't).
    /// Reads only the index: a few small pieces and the sample table or the cues.
    /// </summary>
    public static async Task<TimeIndex?> ReadAsync(long size, double duration, Func<long, int, CancellationToken, Task<byte[]?>> read, CancellationToken ct = default)
    {
        if (size < 64) return null;
        try
        {
            var head = await read(0, 16, ct);
            if (head is not { Length: >= 12 }) return null;
            List<(double Sec, long Byte)>? points = null;
            if (head[0] == 0x1A && head[1] == 0x45 && head[2] == 0xDF && head[3] == 0xA3) points = await MatroskaAsync(size, read, ct);
            else if (IsBox(head.AsSpan(4, 4))) points = await Mp4Async(size, read, ct);
            return points is null ? null : Build(points, size, duration);
        }
        catch (OperationCanceledException) { throw; }
        catch { return null; } // (a damaged file: no index, the average then)
    }

    private static TimeIndex? Build(List<(double Sec, long Byte)> raw, long size, double duration)
    {
        raw.Sort((a, b) => a.Byte != b.Byte ? a.Byte.CompareTo(b.Byte) : a.Sec.CompareTo(b.Sec));
        var keep = new List<(double Sec, long Byte)>(Math.Min(raw.Count, MaxPoints) + 2);
        foreach (var p in raw)
        {
            if (p.Byte < 0 || p.Byte >= size || p.Sec < 0 || double.IsNaN(p.Sec)) continue;
            // both go forward (a stray point that doesn't is left out)
            if (keep.Count > 0 && (p.Sec <= keep[^1].Sec || p.Byte <= keep[^1].Byte)) continue;
            keep.Add(p);
        }
        if (keep.Count < 2) return null;
        // a long video: every n-th point (still one every second or two of a film)
        if (keep.Count > MaxPoints)
        {
            var step = (keep.Count + MaxPoints - 1) / MaxPoints;
            var thin = new List<(double, long)>(MaxPoints + 1);
            for (var i = 0; i < keep.Count; i += step) thin.Add(keep[i]);
            if (thin[^1] != keep[^1]) thin.Add(keep[^1]);
            keep = thin;
        }
        // the end of the video at the end of its data
        var end = Math.Max(duration, keep[^1].Sec);
        if (end > keep[^1].Sec && size - 1 > keep[^1].Byte) keep.Add((end, size - 1));
        return new TimeIndex(keep.Select(p => p.Sec).ToArray(), keep.Select(p => p.Byte).ToArray(), size, end, true);
    }

    // ------------------------------------------------------------------ MP4 / MOV

    private static bool IsBox(ReadOnlySpan<byte> type)
    {
        foreach (var b in type) if (b < 0x20 || b > 0x7E) return false;
        var t = System.Text.Encoding.ASCII.GetString(type);
        return t is "ftyp" or "moov" or "mdat" or "free" or "skip" or "wide" or "pnot" or "uuid";
    }

    private static async Task<List<(double, long)>?> Mp4Async(long size, Func<long, int, CancellationToken, Task<byte[]?>> read, CancellationToken ct)
    {
        // the top-level boxes, one header each, to the movie box (at the start of a file made for the web, else after the data)
        long pos = 0;
        for (var n = 0; n < 64 && pos + 8 <= size; n++)
        {
            var h = await read(pos, 16, ct);
            if (h is not { Length: >= 8 }) return null;
            long len = BinaryPrimitives.ReadUInt32BigEndian(h);
            var type = System.Text.Encoding.ASCII.GetString(h, 4, 4);
            var hdr = 8;
            if (len == 1) { if (h.Length < 16) return null; len = (long)BinaryPrimitives.ReadUInt64BigEndian(h.AsSpan(8)); hdr = 16; }
            else if (len == 0) len = size - pos;
            if (len < hdr) return null;
            if (type == "moov")
            {
                if (len > MaxMoov) return null;
                var moov = await read(pos, (int)len, ct);
                return moov is { } m && m.Length == len ? Moov(m, hdr) : null;
            }
            pos += len;
        }
        return null;
    }

    /// <summary>The children of a box: (type, start of its content, end).</summary>
    private static IEnumerable<(string Type, int Start, int End)> Boxes(byte[] b, int start, int end)
    {
        var p = start;
        while (p + 8 <= end)
        {
            long len = BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(p));
            var type = System.Text.Encoding.ASCII.GetString(b, p + 4, 4);
            var hdr = 8;
            if (len == 1) { if (p + 16 > end) yield break; len = (long)BinaryPrimitives.ReadUInt64BigEndian(b.AsSpan(p + 8)); hdr = 16; }
            else if (len == 0) len = end - p;
            if (len < hdr || p + len > end) yield break;
            yield return (type, p + hdr, (int)(p + len));
            p += (int)len;
        }
    }

    private static (int Start, int End)? Child(byte[] b, (int Start, int End) box, string type)
    {
        foreach (var c in Boxes(b, box.Start, box.End)) if (c.Type == type) return (c.Start, c.End);
        return null;
    }

    private static List<(double, long)>? Moov(byte[] m, int hdr)
    {
        List<(double, long)>? sound = null;
        foreach (var trak in Boxes(m, hdr, m.Length).Where(x => x.Type == "trak"))
        {
            if (Child(m, (trak.Start, trak.End), "mdia") is not { } mdia) continue;
            if (Child(m, mdia, "hdlr") is not { } hdlr || hdlr.End - hdlr.Start < 12) continue;
            var handler = System.Text.Encoding.ASCII.GetString(m, hdlr.Start + 8, 4);
            if (handler is not ("vide" or "soun")) continue;
            if (Child(m, mdia, "mdhd") is not { } mdhd) continue;
            var timescale = BinaryPrimitives.ReadUInt32BigEndian(m.AsSpan(mdhd.Start + (m[mdhd.Start] == 1 ? 20 : 12)));
            if (timescale == 0) continue;
            if (Child(m, mdia, "minf") is not { } minf || Child(m, minf, "stbl") is not { } stbl) continue;
            var points = Track(m, stbl, timescale);
            if (points is null) continue;
            if (handler == "vide") return points; // (the picture's track; a song has only its sound)
            sound ??= points;
        }
        return sound;
    }

    /// <summary>Where each chunk of a track starts in the file, and the time of its first sample.</summary>
    private static List<(double, long)>? Track(byte[] m, (int Start, int End) stbl, uint timescale)
    {
        if (Child(m, stbl, "stts") is not { } stts || Child(m, stbl, "stsc") is not { } stsc) return null;
        long[] offsets;
        if (Child(m, stbl, "stco") is { } stco)
        {
            var n = (int)Math.Min(BinaryPrimitives.ReadUInt32BigEndian(m.AsSpan(stco.Start + 4)), (uint)((stco.End - stco.Start - 8) / 4));
            offsets = new long[n];
            for (var i = 0; i < n; i++) offsets[i] = BinaryPrimitives.ReadUInt32BigEndian(m.AsSpan(stco.Start + 8 + i * 4));
        }
        else if (Child(m, stbl, "co64") is { } co64)
        {
            var n = (int)Math.Min(BinaryPrimitives.ReadUInt32BigEndian(m.AsSpan(co64.Start + 4)), (uint)((co64.End - co64.Start - 8) / 8));
            offsets = new long[n];
            for (var i = 0; i < n; i++) offsets[i] = (long)BinaryPrimitives.ReadUInt64BigEndian(m.AsSpan(co64.Start + 8 + i * 8));
        }
        else return null;
        if (offsets.Length == 0) return null;

        // samples per chunk: runs (first chunk, from 1; samples in each)
        var scN = (int)Math.Min(BinaryPrimitives.ReadUInt32BigEndian(m.AsSpan(stsc.Start + 4)), (uint)((stsc.End - stsc.Start - 8) / 12));
        var runs = new (long First, long Samples)[scN];
        for (var i = 0; i < scN; i++)
            runs[i] = (BinaryPrimitives.ReadUInt32BigEndian(m.AsSpan(stsc.Start + 8 + i * 12)), BinaryPrimitives.ReadUInt32BigEndian(m.AsSpan(stsc.Start + 12 + i * 12)));
        // sample durations: runs (count, length)
        var stN = (int)Math.Min(BinaryPrimitives.ReadUInt32BigEndian(m.AsSpan(stts.Start + 4)), (uint)((stts.End - stts.Start - 8) / 8));
        var times = new (long Count, long Delta)[stN];
        for (var i = 0; i < stN; i++)
            times[i] = (BinaryPrimitives.ReadUInt32BigEndian(m.AsSpan(stts.Start + 8 + i * 8)), BinaryPrimitives.ReadUInt32BigEndian(m.AsSpan(stts.Start + 12 + i * 8)));
        if (scN == 0 || stN == 0) return null;

        var points = new List<(double, long)>(offsets.Length);
        int run = 0, t = 0;
        long sample = 0, tLeft = times[0].Count, tick = 0;
        for (var c = 0; c < offsets.Length; c++)
        {
            while (run + 1 < runs.Length && c + 1 >= runs[run + 1].First) run++;
            points.Add(((double)tick / timescale, offsets[c]));
            // on past this chunk's samples
            var n = runs[run].Samples;
            sample += n;
            while (n > 0 && t < times.Length)
            {
                var step = Math.Min(n, tLeft);
                tick += step * times[t].Delta; n -= step; tLeft -= step;
                if (tLeft == 0 && ++t < times.Length) tLeft = times[t].Count;
            }
        }
        return points;
    }

    // ------------------------------------------------------------------ Matroska / WebM

    private const uint EbmlId = 0x1A45DFA3, SegmentId = 0x18538067, SeekHeadId = 0x114D9B74, SeekId = 0x4DBB, SeekIdId = 0x53AB,
        SeekPositionId = 0x53AC, InfoId = 0x1549A966, TimecodeScaleId = 0x2AD7B1, CuesId = 0x1C53BB6B, CuePointId = 0xBB,
        CueTimeId = 0xB3, CueTrackPositionsId = 0xB7, CueClusterPositionId = 0xF1, ClusterId = 0x1F43B675;

    /// <summary>An element's id (its length marker kept, as ids are written) at <paramref name="p"/>; false past the end.</summary>
    private static bool Id(byte[] b, ref int p, int end, out uint id)
    {
        id = 0;
        if (p >= end) return false;
        var first = b[p];
        var len = first >= 0x80 ? 1 : first >= 0x40 ? 2 : first >= 0x20 ? 3 : first >= 0x10 ? 4 : 0;
        if (len == 0 || p + len > end) return false;
        for (var i = 0; i < len; i++) id = id << 8 | b[p + i];
        p += len;
        return true;
    }

    /// <summary>An element's size at <paramref name="p"/> (-1: unknown, the element runs on).</summary>
    private static bool VSize(byte[] b, ref int p, int end, out long size)
    {
        size = 0;
        if (p >= end) return false;
        var first = b[p];
        var len = 1;
        while (len <= 8 && (first & (0x80 >> (len - 1))) == 0) len++;
        if (len > 8 || p + len > end) return false;
        long v = first & (0xFF >> len);
        var allOnes = v == (0xFF >> len);
        for (var i = 1; i < len; i++) { v = v << 8 | b[p + i]; allOnes &= b[p + i] == 0xFF; }
        p += len;
        size = allOnes ? -1 : v;
        return true;
    }

    private static ulong UInt(byte[] b, int p, long len)
    {
        ulong v = 0;
        for (var i = 0; i < len && i < 8; i++) v = v << 8 | b[p + i];
        return v;
    }

    /// <summary>The elements in [start, end): (id, start of its content, end); one of unknown size ends the list.</summary>
    private static IEnumerable<(uint Id, int Start, int End)> Elements(byte[] b, int start, int end)
    {
        var p = start;
        while (p < end)
        {
            if (!Id(b, ref p, end, out var id) || !VSize(b, ref p, end, out var size)) yield break;
            if (size < 0) { yield return (id, p, end); yield break; }
            if (p + size > end) { yield return (id, p, end); yield break; } // (cut off by what was read)
            yield return (id, p, (int)(p + size));
            p += (int)size;
        }
    }

    private static async Task<List<(double, long)>?> MatroskaAsync(long size, Func<long, int, CancellationToken, Task<byte[]?>> read, CancellationToken ct)
    {
        var head = await read(0, (int)Math.Min(size, 64 * 1024), ct);
        if (head is null) return null;
        int p = 0, end = head.Length;
        // the EBML header, then the segment: positions inside it count from where its content starts
        if (!Id(head, ref p, end, out var id) || id != EbmlId || !VSize(head, ref p, end, out var hs) || hs < 0) return null;
        p += (int)hs;
        if (!Id(head, ref p, end, out id) || id != SegmentId || !VSize(head, ref p, end, out _)) return null;
        long segment = p;
        long cues = -1, info = -1;
        (int Start, int End)? cuesHere = null;
        ulong scale = 1_000_000; // (ns per tick: the usual, a millisecond)
        var scaleFound = false;
        foreach (var e in Elements(head, p, end))
        {
            if (e.Id == ClusterId) break;
            if (e.Id == SeekHeadId)
                foreach (var seek in Elements(head, e.Start, e.End).Where(x => x.Id == SeekId))
                {
                    uint target = 0; long at = -1;
                    foreach (var f in Elements(head, seek.Start, seek.End))
                        if (f.Id == SeekIdId) target = (uint)UInt(head, f.Start, f.End - f.Start);
                        else if (f.Id == SeekPositionId) at = (long)UInt(head, f.Start, f.End - f.Start);
                    if (target == CuesId) cues = at; else if (target == InfoId) info = at;
                }
            else if (e.Id == InfoId) scaleFound = Scale(head, e.Start, e.End, ref scale);
            else if (e.Id == CuesId && e.End < end) cuesHere = (e.Start, e.End); // (the cues before the clusters, all in what was read)
        }
        if (!scaleFound && info >= 0 && segment + info < size)
        {
            var ib = await read(segment + info, 4096, ct);
            if (ib is not null) foreach (var e in Elements(ib, 0, ib.Length).Take(1)) if (e.Id == InfoId) Scale(ib, e.Start, e.End, ref scale);
        }
        if (cuesHere is { } here) return Cues(head, here.Start, here.End, scale, segment);
        if (cues < 0 || segment + cues >= size) return null;
        // the cues element (after the clusters, as usual): its header, then all of it
        var ch = await read(segment + cues, 16, ct);
        if (ch is null) return null;
        var q = 0;
        if (!Id(ch, ref q, ch.Length, out id) || id != CuesId || !VSize(ch, ref q, ch.Length, out var cs) || cs <= 0 || cs > MaxCues) return null;
        var cb = await read(segment + cues + q, (int)cs, ct);
        return cb is null ? null : Cues(cb, 0, cb.Length, scale, segment);
    }

    /// <summary>The cue points: the time of each, and where its cluster starts in the file.</summary>
    private static List<(double, long)> Cues(byte[] b, int start, int end, ulong scale, long segment)
    {
        var points = new List<(double, long)>();
        foreach (var cp in Elements(b, start, end).Where(x => x.Id == CuePointId))
        {
            ulong time = 0; long cluster = -1;
            foreach (var f in Elements(b, cp.Start, cp.End))
                if (f.Id == CueTimeId) time = UInt(b, f.Start, f.End - f.Start);
                else if (f.Id == CueTrackPositionsId && cluster < 0)
                    foreach (var g in Elements(b, f.Start, f.End))
                        if (g.Id == CueClusterPositionId) cluster = (long)UInt(b, g.Start, g.End - g.Start);
            if (cluster >= 0) points.Add((time * (double)scale / 1e9, segment + cluster));
        }
        return points;
    }

    private static bool Scale(byte[] b, int start, int end, ref ulong scale)
    {
        foreach (var f in Elements(b, start, end))
            if (f.Id == TimecodeScaleId) { var v = UInt(b, f.Start, f.End - f.Start); if (v > 0) scale = v; return true; }
        return false;
    }
}
