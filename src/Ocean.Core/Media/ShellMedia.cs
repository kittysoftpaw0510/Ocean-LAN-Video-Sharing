using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Ocean.Core.Media;

/// <summary>
/// Thumbnails and media properties through the Windows Shell (the same providers Explorer uses).
/// Lightweight: no bundled codecs, uses whatever thumbnail/property handlers the OS has.
/// </summary>
public static class ShellMedia
{
    public readonly record struct Probe(long? DurationMs, int? Width, int? Height, int? Pages = null);

    /// <summary>Returns a JPEG thumbnail or null if the shell has no provider for this file.</summary>
    public static byte[]? Thumbnail(string path, int width = 320, int height = 180, int quality = 78)
    {
        IntPtr hbmp = IntPtr.Zero;
        try
        {
            var iid = typeof(IShellItemImageFactory).GUID;
            SHCreateItemFromParsingName(path, IntPtr.Zero, ref iid, out var obj);
            if (obj is not IShellItemImageFactory factory) return null;
            var flags = SIIGBF_THUMBNAILONLY | SIIGBF_BIGGERSIZEOK;
            var hr = factory.GetImage(new SIZE { cx = width, cy = height }, flags, out hbmp);
            if (hr != 0 || hbmp == IntPtr.Zero) return null;

            BitmapSource source = Imaging.CreateBitmapSourceFromHBitmap(hbmp, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            var scale = Math.Min((double)width / source.PixelWidth, (double)height / source.PixelHeight);
            if (Math.Abs(scale - 1) > 0.01)
                source = new TransformedBitmap(source, new ScaleTransform(scale, scale));
            if (source.Format.BitsPerPixel == 32)
                source = new FormatConvertedBitmap(source, PixelFormats.Bgr24, null, 0);

            var encoder = new JpegBitmapEncoder { QualityLevel = quality };
            encoder.Frames.Add(BitmapFrame.Create(source));
            using var ms = new MemoryStream();
            encoder.Save(ms);
            return ms.ToArray();
        }
        catch
        {
            return null;
        }
        finally
        {
            if (hbmp != IntPtr.Zero) DeleteObject(hbmp);
        }
    }

    /// <summary>The colour a preview's transparent parts get (a JPEG has none): the dark of the card it shows on.</summary>
    private static readonly (byte R, byte G, byte B) Backdrop = (0x0B, 0x14, 0x24);

    /// <summary>Pictures that may be see-through: read by WPF first, which keeps that (the Shell's thumbnail turns it black).</summary>
    private static readonly HashSet<string> SeeThrough = new(StringComparer.OrdinalIgnoreCase) { ".png", ".gif", ".webp", ".ico", ".bmp", ".tif", ".tiff" };

    /// <summary>
    /// A picture's or a video's preview (for a message): a JPEG at most <paramref name="maxSide"/> pixels a side, never
    /// larger than the picture, and its pixels; null when Windows has none. Most come from the Shell's thumbnail; a
    /// picture that may be see-through, or has no Shell thumbnail here, is read with WPF's decoders. See-through parts
    /// are laid over <see cref="Backdrop"/>.
    /// </summary>
    public static (byte[] Jpeg, int Width, int Height)? Preview(string path, int maxSide, int quality = 80)
    {
        IntPtr hbmp = IntPtr.Zero;
        try
        {
            var isImage = MediaKinds.KindOf(path) == MediaKinds.Image;
            BitmapSource? source = null;
            if (isImage && SeeThrough.Contains(Path.GetExtension(path)))
            {
                try { source = Decode(path, maxSide); } catch { source = null; }
            }
            if (source is null)
            try
            {
                var iid = typeof(IShellItemImageFactory).GUID;
                SHCreateItemFromParsingName(path, IntPtr.Zero, ref iid, out var obj);
                if (obj is IShellItemImageFactory factory
                    && factory.GetImage(new SIZE { cx = maxSide, cy = maxSide }, SIIGBF_THUMBNAILONLY | SIIGBF_BIGGERSIZEOK, out hbmp) == 0 && hbmp != IntPtr.Zero)
                    source = Imaging.CreateBitmapSourceFromHBitmap(hbmp, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            }
            catch { source = null; }
            if (source is null && isImage) source = Decode(path, maxSide);
            if (source is null || source.PixelWidth < 1 || source.PixelHeight < 1) return null;

            var scale = Math.Min(1.0, (double)maxSide / Math.Max(source.PixelWidth, source.PixelHeight));
            if (scale < 0.99) source = new TransformedBitmap(source, new ScaleTransform(scale, scale));
            source = OverBackdrop(source);
            var encoder = new JpegBitmapEncoder { QualityLevel = quality };
            encoder.Frames.Add(BitmapFrame.Create(source));
            using var ms = new MemoryStream();
            encoder.Save(ms);
            return (ms.ToArray(), source.PixelWidth, source.PixelHeight);
        }
        catch
        {
            return null;
        }
        finally
        {
            if (hbmp != IntPtr.Zero) DeleteObject(hbmp);
        }
    }

    /// <summary>A picture without its see-through parts: laid over <see cref="Backdrop"/> (by hand: no WPF rendering, which a service may not have).</summary>
    private static BitmapSource OverBackdrop(BitmapSource source)
    {
        var pre = source.Format == PixelFormats.Pbgra32 ? source : new FormatConvertedBitmap(source, PixelFormats.Pbgra32, null, 0);
        int w = pre.PixelWidth, h = pre.PixelHeight, stride = w * 4;
        var px = new byte[stride * h];
        pre.CopyPixels(px, stride, 0);
        for (var i = 0; i < px.Length; i += 4)
        {
            var rest = 255 - px[i + 3]; // (premultiplied: the backdrop shows through by what the pixel lacks)
            if (rest == 0) continue;
            px[i] = (byte)(px[i] + Backdrop.B * rest / 255);
            px[i + 1] = (byte)(px[i + 1] + Backdrop.G * rest / 255);
            px[i + 2] = (byte)(px[i + 2] + Backdrop.R * rest / 255);
            px[i + 3] = 255;
        }
        var flat = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgr32, null, px, stride);
        return new FormatConvertedBitmap(flat, PixelFormats.Bgr24, null, 0);
    }

    /// <summary>A picture read whole by WPF, brought down to about <paramref name="maxSide"/> as it is decoded.</summary>
    private static BitmapSource? Decode(string path, int maxSide)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var frame = BitmapDecoder.Create(fs, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None).Frames[0];
        var wide = frame.PixelWidth >= frame.PixelHeight;
        fs.Position = 0;
        var img = new BitmapImage();
        img.BeginInit();
        img.StreamSource = fs;
        img.CacheOption = BitmapCacheOption.OnLoad;
        if (Math.Max(frame.PixelWidth, frame.PixelHeight) > maxSide) { if (wide) img.DecodePixelWidth = maxSide; else img.DecodePixelHeight = maxSide; }
        img.EndInit();
        img.Freeze();
        return img;
    }

    public static Probe ProbeFile(string path)
    {
        try
        {
            var iid = typeof(IShellItem2).GUID;
            SHCreateItemFromParsingName(path, IntPtr.Zero, ref iid, out var obj);
            if (obj is not IShellItem2 item) return default;
            long? duration = null; int? w = null; int? h = null;
            var kDur = PKEY_Media_Duration;
            if (item.GetUInt64(ref kDur, out var d) == 0 && d > 0) duration = (long)(d / 10_000UL);
            var kW = PKEY_Video_FrameWidth;
            if (item.GetUInt32(ref kW, out var fw) == 0 && fw > 0) w = (int)fw;
            var kH = PKEY_Video_FrameHeight;
            if (item.GetUInt32(ref kH, out var fh) == 0 && fh > 0) h = (int)fh;
            // a picture: its own size properties
            if (w is null || h is null)
            {
                var kIW = PKEY_Image_HorizontalSize; var kIH = PKEY_Image_VerticalSize;
                if (item.GetUInt32(ref kIW, out var iw) == 0 && iw > 0 && item.GetUInt32(ref kIH, out var ih) == 0 && ih > 0) { w = (int)iw; h = (int)ih; }
            }
            return new Probe(duration, w, h);
        }
        catch
        {
            return default;
        }
    }

    // --- interop -----------------------------------------------------------------

    private const int SIIGBF_THUMBNAILONLY = 0x8;
    private const int SIIGBF_BIGGERSIZEOK = 0x1;

    private static PROPERTYKEY PKEY_Media_Duration = new() { fmtid = new Guid("64440490-4C8B-11D1-8B70-080036B11A03"), pid = 3 };
    private static PROPERTYKEY PKEY_Video_FrameWidth = new() { fmtid = new Guid("64440491-4C8B-11D1-8B70-080036B11A03"), pid = 3 };
    private static PROPERTYKEY PKEY_Video_FrameHeight = new() { fmtid = new Guid("64440491-4C8B-11D1-8B70-080036B11A03"), pid = 4 };
    private static PROPERTYKEY PKEY_Image_HorizontalSize = new() { fmtid = new Guid("6444048F-4C8B-11D1-8B70-080036B11A03"), pid = 3 };
    private static PROPERTYKEY PKEY_Image_VerticalSize = new() { fmtid = new Guid("6444048F-4C8B-11D1-8B70-080036B11A03"), pid = 4 };

    [StructLayout(LayoutKind.Sequential)]
    private struct SIZE { public int cx; public int cy; }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROPERTYKEY { public Guid fmtid; public uint pid; }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    private static extern void SHCreateItemFromParsingName(string pszPath, IntPtr pbc, ref Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out object ppv);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);

    [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemImageFactory
    {
        [PreserveSig] int GetImage(SIZE size, int flags, out IntPtr phbm);
    }

    [ComImport, Guid("7e9fb0d3-919f-4307-ab2e-9b1860310c93"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem2
    {
        // IShellItem
        [PreserveSig] int BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, out IntPtr ppv);
        [PreserveSig] int GetParent(out IntPtr ppsi);
        [PreserveSig] int GetDisplayName(int sigdnName, out IntPtr ppszName);
        [PreserveSig] int GetAttributes(uint sfgaoMask, out uint psfgaoAttribs);
        [PreserveSig] int Compare(IntPtr psi, uint hint, out int piOrder);
        // IShellItem2
        [PreserveSig] int GetPropertyStore(int flags, ref Guid riid, out IntPtr ppv);
        [PreserveSig] int GetPropertyStoreWithCreateObject(int flags, IntPtr punkCreateObject, ref Guid riid, out IntPtr ppv);
        [PreserveSig] int GetPropertyStoreForKeys(IntPtr rgKeys, uint cKeys, int flags, ref Guid riid, out IntPtr ppv);
        [PreserveSig] int GetPropertyDescriptionList(ref PROPERTYKEY keyType, ref Guid riid, out IntPtr ppv);
        [PreserveSig] int Update(IntPtr pbc);
        [PreserveSig] int GetProperty(ref PROPERTYKEY key, IntPtr ppropvar);
        [PreserveSig] int GetCLSID(ref PROPERTYKEY key, out Guid pclsid);
        [PreserveSig] int GetFileTime(ref PROPERTYKEY key, out System.Runtime.InteropServices.ComTypes.FILETIME pft);
        [PreserveSig] int GetInt32(ref PROPERTYKEY key, out int pi);
        [PreserveSig] int GetString(ref PROPERTYKEY key, out IntPtr ppsz);
        [PreserveSig] int GetUInt32(ref PROPERTYKEY key, out uint pui);
        [PreserveSig] int GetUInt64(ref PROPERTYKEY key, out ulong pull);
        [PreserveSig] int GetBool(ref PROPERTYKEY key, out int pf);
    }
}
