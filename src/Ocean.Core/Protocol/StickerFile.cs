using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Ocean.Core.Protocol;

/// <summary>
/// A sticker someone made from a picture of their own. Its id is <c>c/</c> and the SHA-256 of its file, so the same
/// picture has the same id on every PC, nobody can pass another picture off under it, and a PC checks what it
/// fetched against it. A message carries only the id; a PC without the file fetches it once from the PC that sent it
/// (<c>/p/chat/sticker/{hash}</c>) and keeps it.
/// <para>
/// The file, made by the app (any picture or GIF, brought down to <see cref="MaxSide"/> and
/// <see cref="MaxBytes"/>): "OSTK", a format byte (1), the frame width and height, the number of frames, how many
/// frames a row of the sheet holds (16-bit little-endian each), each frame's time in milliseconds (16-bit each), then
/// one PNG with every frame on it, row by row. A sticker that doesn't move has one frame.
/// </para>
/// </summary>
public static class StickerFile
{
    public const string Prefix = "c/";
    /// <summary>Pixels on the longer side of a frame: sharp at the size messages show stickers (96) on a 150 % screen.</summary>
    public const int MaxSide = 160;
    public const int MaxFrames = 120;
    public const int MaxBytes = 1024 * 1024;
    /// <summary>A frame's time, for a sticker that moves (milliseconds).</summary>
    public const int MinDelay = 20, MaxDelay = 10_000;
    /// <summary>How many stickers one person keeps as theirs.</summary>
    public const int MaxMine = 300;
    /// <summary>A name a person gives one of theirs (never sent: the file has no name in it).</summary>
    public const int MaxName = 60;

    private const byte Format = 1;
    private const int Head = 4 + 1 + 2 + 2 + 2 + 2;
    private static ReadOnlySpan<byte> Magic => "OSTK"u8;
    private static ReadOnlySpan<byte> IendChunk => new byte[] { 0, 0, 0, 0, 0x49, 0x45, 0x4E, 0x44, 0xAE, 0x42, 0x60, 0x82 };
    private static ReadOnlySpan<byte> PngSignature => new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };

    /// <summary>What a file holds: the frames' size, how the sheet is laid out, each frame's time, where the PNG starts.</summary>
    public sealed record Info(int Width, int Height, int Columns, IReadOnlyList<int> Delays, int PngOffset)
    {
        public int Count => Delays.Count;
        public int Rows => (Count + Columns - 1) / Columns;
    }

    /// <summary>A custom sticker's id: <c>c/</c> and 64 lowercase hex digits.</summary>
    public static bool IsId(string? id) => id is { Length: 66 } && id.StartsWith(Prefix, StringComparison.Ordinal) && IsHash(id.AsSpan(2));

    public static bool IsHash(ReadOnlySpan<char> hash)
    {
        if (hash.Length != 64) return false;
        foreach (var c in hash) if (c is not ((>= '0' and <= '9') or (>= 'a' and <= 'f'))) return false;
        return true;
    }

    public static string? HashOf(string? id) => IsId(id) ? id![2..] : null;
    public static string IdOf(string hash) => Prefix + hash;
    public static string Hash(ReadOnlySpan<byte> file) => Convert.ToHexString(SHA256.HashData(file)).ToLowerInvariant();

    /// <summary>The file's layout when it is a sticker file within the limits (the PNG's own size checked too); otherwise null.</summary>
    public static Info? Read(ReadOnlySpan<byte> b)
    {
        if (b.Length < Head + PngSignature.Length + 16 || b.Length > MaxBytes || !b[..4].SequenceEqual(Magic) || b[4] != Format) return null;
        int w = BinaryPrimitives.ReadUInt16LittleEndian(b[5..]), h = BinaryPrimitives.ReadUInt16LittleEndian(b[7..]);
        int n = BinaryPrimitives.ReadUInt16LittleEndian(b[9..]), cols = BinaryPrimitives.ReadUInt16LittleEndian(b[11..]);
        if (w is < 1 or > MaxSide || h is < 1 or > MaxSide || n is < 1 or > MaxFrames || cols < 1 || cols > n) return null;
        var png = Head + 2 * n;
        if (b.Length < png + PngSignature.Length + 16) return null;
        var delays = new int[n];
        for (var i = 0; i < n; i++)
        {
            delays[i] = BinaryPrimitives.ReadUInt16LittleEndian(b[(Head + 2 * i)..]);
            if (n > 1 && delays[i] is < MinDelay or > MaxDelay) return null;
        }
        // the PNG: its signature, then its first chunk, IHDR, says its size; the sheet's, nothing bigger
        var p = b[png..];
        if (!p[..8].SequenceEqual(PngSignature) || !p[12..16].SequenceEqual("IHDR"u8)) return null;
        // and its last chunk, IEND: a file cut short is not one
        if (p.Length < 8 + 25 + 12 || !p[^12..].SequenceEqual(IendChunk)) return null;
        var info = new Info(w, h, cols, delays, png);
        if (BinaryPrimitives.ReadUInt32BigEndian(p[16..]) != (uint)(cols * w) || BinaryPrimitives.ReadUInt32BigEndian(p[20..]) != (uint)(info.Rows * h)) return null;
        return info;
    }

    /// <summary>A sticker file from its frames' size, the sheet's columns, each frame's time and the sheet (a PNG).</summary>
    public static byte[] Write(int width, int height, int columns, IReadOnlyList<int> delays, ReadOnlySpan<byte> png)
    {
        var b = new byte[Head + 2 * delays.Count + png.Length];
        Magic.CopyTo(b);
        b[4] = Format;
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(5), (ushort)width);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(7), (ushort)height);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(9), (ushort)delays.Count);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(11), (ushort)columns);
        for (var i = 0; i < delays.Count; i++) BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(Head + 2 * i), (ushort)Math.Clamp(delays[i], 0, ushort.MaxValue));
        png.CopyTo(b.AsSpan(Head + 2 * delays.Count));
        return b;
    }
}

/// <summary>One of my own stickers (<c>GET /api/stickers</c>), newest first.</summary>
public sealed class StickerDto
{
    /// <summary><c>c/</c> and its hash (<see cref="StickerFile"/>).</summary>
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public DateTimeOffset Added { get; set; }
}
