using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Ocean.Core.Protocol;

namespace Ocean.App.Services;

/// <summary>
/// Makes a sticker (<see cref="StickerFile"/>) from a picture or a GIF: PNG, JPEG (turned the way the camera held
/// it), GIF (every frame, at its own pace), BMP, TIFF, and whatever else Windows reads (WebP, HEIC with their
/// extensions; their first picture). Brought down to <see cref="StickerFile.MaxSide"/> a side, never up; a GIF too
/// big for <see cref="StickerFile.MaxBytes"/> then is made smaller, and keeps fewer frames, until it fits.
/// </summary>
public static class StickerMaker
{
    /// <summary>A file bigger than this isn't read at all.</summary>
    public const long MaxInput = 64L * 1024 * 1024;
    /// <summary>Pictures bigger than this many pixels (a frame) aren't read either (a 16000 × 16000 PNG is a gigabyte).</summary>
    private const long MaxPixels = 40_000_000;

    /// <summary>The picture formats the file dialog offers.</summary>
    public const string Filter = "Pictures and GIFs|*.png;*.gif;*.jpg;*.jpeg;*.jfif;*.bmp;*.webp;*.tif;*.tiff;*.heic;*.ico|All files|*.*";

    /// <summary>Tries, in order: a side's pixels and how many frames at most. The first that fits is it.</summary>
    private static readonly (int Side, int Frames)[] Attempts =
    {
        (160, 120), (160, 60), (128, 60), (128, 40), (112, 30), (96, 30), (96, 20), (80, 12),
    };

    /// <summary>The sticker made from the file at <paramref name="path"/>, or why not (off the UI thread).</summary>
    public static Task<(byte[]? File, string? Error)> MakeAsync(string path) => Task.Run(() => Make(path));

    public static (byte[]? File, string? Error) Make(string path)
    {
        byte[] input;
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists) return (null, "That file isn't there any more.");
            if (fi.Length > MaxInput) return (null, $"That file is too big (at most {MaxInput / (1024 * 1024)} MB).");
            input = File.ReadAllBytes(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return (null, "That file can't be read.");
        }

        List<(float[] Px, int Ms)> frames;
        int w, h;
        try
        {
            if (Frames(input, out w, out h) is not { } read) return (null, "That picture is too big to read.");
            frames = read;
        }
        catch (Exception ex) when (ex is NotSupportedException or FileFormatException or ArgumentException or InvalidOperationException
                                       or OverflowException or IOException or System.Runtime.InteropServices.COMException)
        {
            return (null, "That isn't a picture Ocean can read. Try a PNG, JPEG or GIF.");
        }
        if (frames.Count == 0) return (null, "That picture has nothing in it.");

        var pixels = frames.Select(f => f.Px).ToList();
        var times = frames.Select(f => f.Ms).ToList();
        foreach (var (side, most) in Attempts)
        {
            var file = Build(pixels, times, w, h, side, most);
            if (file.Length <= StickerFile.MaxBytes) return (file, null);
            if (frames.Count == 1 && side <= 96) break;
        }
        return (null, "That GIF is too big for a sticker, even made smaller. Try a shorter one.");
    }

    /// <summary>
    /// The file's pictures as premultiplied pixels (averaging them doesn't darken the edges of what's see-through),
    /// each brought down to twice a sticker's size at once (a big GIF never sits in memory whole): every frame of a
    /// GIF (at most <see cref="StickerFile.MaxFrames"/>, with their times); otherwise the first picture, turned
    /// upright. Null when it's too big to read.
    /// </summary>
    private static List<(float[] Px, int Ms)>? Frames(byte[] input, out int w, out int h)
    {
        w = h = 0;
        var list = new List<(float[], int)>();
        if (input.Length > 10 && input[0] == 'G' && input[1] == 'I' && input[2] == 'F')
        {
            // its size first, from its header: a GIF's every frame is that big here
            if ((long)(input[6] | input[7] << 8) * (input[8] | input[9] << 8) > MaxGifPixels) return null;
            using var ms = new MemoryStream(input, writable: false);
            foreach (var (frame, time) in Stickers.GifFrames(ms, firstOnly: false, keepAtMost: StickerFile.MaxFrames))
                list.Add((Working(frame, out w, out h), time));
            return list;
        }
        // a picture: its size and how it was held without reading it, then read already brought down (Windows' own scaler)
        var info = BitmapFrame.Create(new MemoryStream(input, writable: false), BitmapCreateOptions.PreservePixelFormat | BitmapCreateOptions.IgnoreColorProfile | BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
        int pw = info.PixelWidth, ph = info.PixelHeight;
        if (pw <= 0 || ph <= 0) return list;
        if ((long)pw * ph > MaxPixels) return null;
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.StreamSource = new MemoryStream(input, writable: false);
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
        if (Math.Max(pw, ph) > Working2) { if (pw >= ph) bmp.DecodePixelWidth = Working2; else bmp.DecodePixelHeight = Working2; }
        bmp.EndInit();
        BitmapSource upright = Upright(bmp, info.Metadata as BitmapMetadata);
        upright.Freeze();
        list.Add((Working(upright, out w, out h), 0));
        return list;
    }

    /// <summary>The size frames are worked at: twice the biggest sticker (each try then takes it down from there).</summary>
    private const int Working2 = StickerFile.MaxSide * 2;
    /// <summary>A GIF bigger than this isn't read (its frames are put together at full size).</summary>
    private const long MaxGifPixels = 6_000_000;

    /// <summary>A frame's premultiplied pixels at the working size (at most <see cref="Working2"/> a side).</summary>
    private static float[] Working(BitmapSource frame, out int w, out int h)
    {
        int fw = frame.PixelWidth, fh = frame.PixelHeight;
        var px = Premultiplied(frame, fw, fh);
        var scale = Math.Min(1.0, Working2 / (double)Math.Max(fw, fh));
        w = Math.Max(1, (int)Math.Round(fw * scale)); h = Math.Max(1, (int)Math.Round(fh * scale));
        return Resize(px, fw, fh, w, h);
    }

    /// <summary>A photo as the camera was held (EXIF orientation, 1–8).</summary>
    private static BitmapSource Upright(BitmapSource src, BitmapMetadata? md)
    {
        int o = 1;
        try { if (md?.GetQuery("/app1/ifd/{ushort=274}") is { } v) o = Convert.ToInt32(v); } catch { }
        if (o is < 2 or > 8) return src;
        var t = new TransformGroup();
        // 2, 4: mirrored (left-right, top-bottom); 5, 7: mirrored left-right, then turned
        if (o is 2 or 5 or 7) t.Children.Add(new ScaleTransform(-1, 1));
        if (o is 4) t.Children.Add(new ScaleTransform(1, -1));
        var angle = o switch { 3 => 180, 6 or 7 => 90, 5 or 8 => 270, _ => 0 };
        if (angle != 0) t.Children.Add(new RotateTransform(angle));
        return new TransformedBitmap(src, t);
    }

    /// <summary>A frame's pixels as premultiplied BGRA, in four floats each (the frames of a GIF all have the GIF's size).</summary>
    private static float[] Premultiplied(BitmapSource frame, int w, int h)
    {
        var conv = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
        var raw = new byte[w * h * 4];
        conv.CopyPixels(new Int32Rect(0, 0, Math.Min(w, conv.PixelWidth), Math.Min(h, conv.PixelHeight)), raw, w * 4, 0);
        var f = new float[raw.Length];
        for (var i = 0; i < raw.Length; i += 4)
        {
            var a = raw[i + 3] / 255f;
            f[i] = raw[i] * a; f[i + 1] = raw[i + 1] * a; f[i + 2] = raw[i + 2] * a; f[i + 3] = raw[i + 3];
        }
        return f;
    }

    /// <summary>One try: at most <paramref name="most"/> frames (neighbours merged, their times added), <paramref name="side"/> pixels a side.</summary>
    private static byte[] Build(List<float[]> pixels, List<int> times, int w, int h, int side, int most)
    {
        var keep = new List<(float[] Px, int Ms)>();
        var step = (int)Math.Ceiling(pixels.Count / (double)Math.Min(most, StickerFile.MaxFrames));
        for (var i = 0; i < pixels.Count; i += step)
            keep.Add((pixels[i], times.Skip(i).Take(step).Sum()));
        var scale = Math.Min(1.0, side / (double)Math.Max(w, h));
        int fw = Math.Max(1, (int)Math.Round(w * scale)), fh = Math.Max(1, (int)Math.Round(h * scale));
        int n = keep.Count, cols = (int)Math.Ceiling(Math.Sqrt(n)), rows = (n + cols - 1) / cols;
        int sw = cols * fw, sh = rows * fh;
        var sheet = new byte[sw * sh * 4];
        for (var k = 0; k < n; k++)
        {
            var small = Resize(keep[k].Px, w, h, fw, fh);
            int ox = k % cols * fw, oy = k / cols * fh;
            for (var y = 0; y < fh; y++)
                for (var x = 0; x < fw; x++)
                {
                    int s = (y * fw + x) * 4, d = ((oy + y) * sw + ox + x) * 4;
                    var a = small[s + 3];
                    if (a < 0.5f) continue; // (see-through: stays 0)
                    var inv = 255f / a;
                    sheet[d] = Byte(small[s] * inv); sheet[d + 1] = Byte(small[s + 1] * inv); sheet[d + 2] = Byte(small[s + 2] * inv); sheet[d + 3] = Byte(a);
                }
        }
        var bmp = BitmapSource.Create(sw, sh, 96, 96, PixelFormats.Bgra32, null, sheet, sw * 4);
        var enc = new PngBitmapEncoder { Interlace = PngInterlaceOption.Off };
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using var png = new MemoryStream();
        enc.Save(png);
        var delays = n == 1 ? new[] { 0 } : keep.Select(f => Math.Clamp(f.Ms, StickerFile.MinDelay, StickerFile.MaxDelay)).ToArray();
        return StickerFile.Write(fw, fh, cols, delays, png.ToArray());
    }

    private static byte Byte(float v) => (byte)Math.Clamp((int)(v + 0.5f), 0, 255);

    /// <summary>Area averaging (each new pixel the mean of what it covers): sharp and without the shimmer of skipping pixels.</summary>
    private static float[] Resize(float[] src, int sw, int sh, int dw, int dh)
    {
        if (sw == dw && sh == dh) return src;
        var mid = new float[dw * sh * 4];
        Pass(src, mid, sw, dw, sh, horizontal: true, sw);
        var dst = new float[dw * dh * 4];
        Pass(mid, dst, sh, dh, dw, horizontal: false, dw);
        return dst;
    }

    /// <summary>One direction of <see cref="Resize"/>: <paramref name="from"/> samples to <paramref name="to"/>, for each of <paramref name="lines"/> lines.</summary>
    private static void Pass(float[] src, float[] dst, int from, int to, int lines, bool horizontal, int srcWidth)
    {
        var ratio = from / (double)to;
        for (var o = 0; o < to; o++)
        {
            double start = o * ratio, end = (o + 1) * ratio;
            int i0 = (int)Math.Floor(start), i1 = Math.Min(from, (int)Math.Ceiling(end));
            for (var line = 0; line < lines; line++)
            {
                float b = 0, g = 0, r = 0, a = 0, total = 0;
                for (var i = i0; i < i1; i++)
                {
                    var wgt = (float)(Math.Min(end, i + 1) - Math.Max(start, i));
                    if (wgt <= 0) continue;
                    var s = (horizontal ? line * srcWidth + i : i * srcWidth + line) * 4;
                    b += src[s] * wgt; g += src[s + 1] * wgt; r += src[s + 2] * wgt; a += src[s + 3] * wgt; total += wgt;
                }
                var d = (horizontal ? line * to + o : o * srcWidth + line) * 4;
                if (total > 0) { dst[d] = b / total; dst[d + 1] = g / total; dst[d + 2] = r / total; dst[d + 3] = a / total; }
            }
        }
    }
}
