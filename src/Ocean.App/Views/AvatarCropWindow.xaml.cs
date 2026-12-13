using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Ocean.App.Services;
using Ocean.Core.Protocol;

namespace Ocean.App.Views;

/// <summary>
/// Picks the part of a photo that becomes the user's picture: dragged and zoomed under a round window, then cut to a
/// small square JPEG (<see cref="AvatarLimits.Size"/> pixels a side, ~10–20 KB).
/// </summary>
public partial class AvatarCropWindow : Window
{
    private const double View = 280;
    private readonly BitmapSource _src;
    private readonly double _fill; // scale at which the photo just covers the circle
    private double _scale, _x, _y; // shown scale, and where its top-left corner is
    private Point? _grab;
    private bool _zooming;

    public byte[]? Result { get; private set; }

    private AvatarCropWindow(BitmapSource src)
    {
        InitializeComponent();
        SourceInitialized += (_, _) => DarkTitleBar.Apply(this);
        _src = src;
        Photo.Source = src;
        _fill = View / Math.Min(src.PixelWidth, src.PixelHeight);
        _scale = _fill;
        // centred; a tall photo a little higher (faces are in its upper part)
        _x = (View - src.PixelWidth * _scale) / 2;
        _y = View / 2 - src.PixelHeight * _scale * (src.PixelHeight > src.PixelWidth * 1.15 ? 0.38 : 0.5);
        Place();
    }

    /// <summary>Asks for a picture file, then where to cut it; the JPEG to use, or null.</summary>
    public static byte[]? Pick(Window? owner)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Choose your picture",
            Filter = "Pictures|*.jpg;*.jpeg;*.jfif;*.png;*.bmp;*.gif;*.tif;*.tiff;*.webp;*.heic;*.heif;*.avif|All files|*.*",
            CheckFileExists = true,
        };
        try { dlg.InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures); } catch { }
        if (dlg.ShowDialog(owner) != true) return null;
        BitmapSource src;
        try { src = Load(dlg.FileName); }
        catch (Exception ex)
        {
            AppLog.Warn("Avatar", $"picture {dlg.FileName} not opened", ex);
            ConfirmWindow.Show(owner, "This picture can't be opened", "Windows can't read this file as a picture. A JPEG or PNG always works.", "OK", null, true);
            return null;
        }
        var w = new AvatarCropWindow(src);
        if (owner is not null) w.Owner = owner; else w.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        w.ShowDialog();
        return w.Result;
    }

    /// <summary>The photo upright (as a phone's camera says it was held), at most 1600 px a side.</summary>
    private static BitmapSource Load(string path)
    {
        using var fs = File.OpenRead(path);
        var frame = BitmapDecoder.Create(fs, BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad).Frames[0];
        BitmapSource src = frame;
        var angle = 0;
        try
        {
            if (frame.Metadata is BitmapMetadata meta && meta.GetQuery("/app1/ifd/{ushort=274}") is ushort o)
                angle = o switch { 3 or 4 => 180, 5 or 6 => 90, 7 or 8 => 270, _ => 0 };
        }
        catch { /* no EXIF (PNG and others) */ }
        if (angle != 0) src = new TransformedBitmap(src, new RotateTransform(angle));
        var big = Math.Max(src.PixelWidth, src.PixelHeight);
        if (big > 1600) src = new TransformedBitmap(src, new ScaleTransform(1600.0 / big, 1600.0 / big));
        if (src.PixelWidth < 8 || src.PixelHeight < 8) throw new InvalidDataException("too small");
        var upright = new FormatConvertedBitmap(src, PixelFormats.Pbgra32, null, 0);
        upright.Freeze();
        return upright;
    }

    /// <summary>Keeps the circle covered (no empty edge), then shows it there.</summary>
    private void Place()
    {
        var w = _src.PixelWidth * _scale;
        var h = _src.PixelHeight * _scale;
        _x = Math.Clamp(_x, View - w, 0);
        _y = Math.Clamp(_y, View - h, 0);
        Photo.Width = w; Photo.Height = h;
        Canvas.SetLeft(Photo, _x); Canvas.SetTop(Photo, _y);
    }

    /// <summary>Zoom to <paramref name="zoom"/> keeping the photo's point under <paramref name="at"/> where it is.</summary>
    private void ZoomTo(double zoom, Point at)
    {
        var next = _fill * Math.Clamp(zoom, 1, 4);
        _x = at.X - (at.X - _x) * next / _scale;
        _y = at.Y - (at.Y - _y) * next / _scale;
        _scale = next;
        Place();
    }

    private void Stage_MouseDown(object sender, MouseButtonEventArgs e) { _grab = e.GetPosition(Stage); Stage.CaptureMouse(); }
    private void Stage_MouseUp(object sender, MouseButtonEventArgs e) { _grab = null; Stage.ReleaseMouseCapture(); }

    private void Stage_MouseMove(object sender, MouseEventArgs e)
    {
        if (_grab is not { } from) return;
        var p = e.GetPosition(Stage);
        _x += p.X - from.X; _y += p.Y - from.Y;
        _grab = p;
        Place();
    }

    private void Stage_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        var zoom = Math.Clamp(_scale / _fill * (e.Delta > 0 ? 1.12 : 1 / 1.12), 1, 4);
        ZoomTo(zoom, e.GetPosition(Stage));
        _zooming = true; Zoom.Value = zoom; _zooming = false;
    }

    private void Zoom_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_zooming || _src is null) return;
        ZoomTo(e.NewValue, new Point(View / 2, View / 2));
    }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        try { Result = Cut(); DialogResult = true; }
        catch (Exception ex) { AppLog.Warn("Avatar", "picture not cut", ex); DialogResult = false; }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;

    /// <summary>What's under the circle (its square), scaled smoothly to the picture's size, as a JPEG.</summary>
    private byte[] Cut()
    {
        var size = (int)Math.Round(View / _scale);
        var left = (int)Math.Round(-_x / _scale);
        var top = (int)Math.Round(-_y / _scale);
        size = Math.Max(1, Math.Min(size, Math.Min(_src.PixelWidth, _src.PixelHeight)));
        left = Math.Clamp(left, 0, _src.PixelWidth - size);
        top = Math.Clamp(top, 0, _src.PixelHeight - size);
        var crop = new CroppedBitmap(_src, new Int32Rect(left, top, size, size));

        const int px = AvatarLimits.Size;
        var visual = new DrawingVisual();
        RenderOptions.SetBitmapScalingMode(visual, BitmapScalingMode.HighQuality);
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, px, px)); // (a see-through picture on white)
            dc.DrawImage(crop, new Rect(0, 0, px, px));
        }
        var target = new RenderTargetBitmap(px, px, 96, 96, PixelFormats.Pbgra32);
        target.Render(visual);
        var encoder = new JpegBitmapEncoder { QualityLevel = 90 };
        encoder.Frames.Add(BitmapFrame.Create(new FormatConvertedBitmap(target, PixelFormats.Bgr24, null, 0)));
        using var ms = new MemoryStream();
        encoder.Save(ms);
        return ms.ToArray();
    }
}
