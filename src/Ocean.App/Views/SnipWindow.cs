using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Ocean.App.Services;

namespace Ocean.App.Views;

/// <summary>
/// A screenshot of an area dragged out by hand: every monitor, frozen as it was, under one window that covers them all,
/// with a rectangle dragged over it, across monitors as well (Enter: all of it; Esc or the right button: none). The part
/// comes at the screens' own pixels.
/// </summary>
public sealed class SnipWindow : Window
{
    private static readonly Brush Accent = Frozen(new SolidColorBrush(Color.FromRgb(0x2D, 0xD4, 0xBF)));

    private readonly BitmapSource _shot;
    private readonly RectangleGeometry _all = new(), _hole = new();
    private readonly Rectangle _box = new() { Stroke = Accent, StrokeThickness = 1.5, Visibility = Visibility.Collapsed, IsHitTestVisible = false };
    private readonly Border _sizeTag = new() { Background = new SolidColorBrush(Color.FromArgb(0xE0, 0x0A, 0x11, 0x20)), CornerRadius = new CornerRadius(4), Padding = new Thickness(7, 2, 7, 3), Visibility = Visibility.Collapsed, IsHitTestVisible = false };
    private readonly TextBlock _sizeText = new() { Foreground = Brushes.White, FontSize = 12, FontWeight = FontWeights.SemiBold, FontFamily = new FontFamily("Segoe UI") };
    private readonly Border _hint;
    private Point? _start;
    private Int32Rect? _result;

    /// <summary>All the monitors together, in pixels: what the window covers and the picture shows.</summary>
    private readonly Int32Rect _desk;
    /// <summary>The monitor the mouse was on: the hint shows there.</summary>
    private readonly Int32Rect _here;

    private SnipWindow(Int32Rect desk, Int32Rect here, BitmapSource shot)
    {
        _shot = shot; _desk = desk; _here = here;
        WindowStyle = WindowStyle.None; ResizeMode = ResizeMode.NoResize; Topmost = true; ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = 0; Top = 0; Width = 200; Height = 200;
        Cursor = Cursors.Cross;
        Background = new ImageBrush(shot) { Stretch = Stretch.Fill };
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.NearestNeighbor);

        // the screen dimmed, but for the part being dragged out
        var shade = new System.Windows.Shapes.Path { Fill = new SolidColorBrush(Color.FromArgb(0x73, 0, 0, 0)), Data = new CombinedGeometry(GeometryCombineMode.Exclude, _all, _hole), IsHitTestVisible = false };
        _sizeTag.Child = _sizeText;
        var canvas = new Canvas();
        canvas.Children.Add(shade); canvas.Children.Add(_box); canvas.Children.Add(_sizeTag);
        _hint = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0xF0, 0x0A, 0x11, 0x20)), CornerRadius = new CornerRadius(9), Padding = new Thickness(16, 8, 16, 9),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF)), BorderThickness = new Thickness(1),
            IsHitTestVisible = false,
            Child = new TextBlock { Text = "Drag over the part to send, on any screen.  Enter takes them all.  Esc cancels.", Foreground = Brushes.White, FontSize = 12.5, FontFamily = new FontFamily("Segoe UI") },
        };
        canvas.Children.Add(_hint);
        Content = canvas;

        SourceInitialized += (_, _) =>
        {
            // over monitors scaled differently: Windows asks the window to resize for the scaling of the one it is
            // mostly on; it stays over them all instead (its picture and the mouse go by its own size, so they agree)
            HwndSource.FromHwnd(new WindowInteropHelper(this).Handle)?.AddHook((IntPtr hwnd, int msg, IntPtr wp, IntPtr lp, ref bool handled) =>
            {
                if (msg == 0x02E0 /* WM_DPICHANGED */) handled = true;
                return IntPtr.Zero;
            });
            ScreenSources.MoveTo(this, desk);
        };
        Loaded += (_, _) => { ScreenSources.MoveTo(this, desk); Activate(); Focus(); };
        SizeChanged += (_, _) => { _all.Rect = new Rect(RenderSize); PlaceHint(); };
        _hint.SizeChanged += (_, _) => PlaceHint();
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) Close();
            else if (e.Key == Key.Enter) { _result = new Int32Rect(0, 0, _shot.PixelWidth, _shot.PixelHeight); Close(); }
        };
        MouseRightButtonDown += (_, _) => Close();
        MouseLeftButtonDown += (_, e) => { _start = e.GetPosition(this); CaptureMouse(); _hint.Visibility = Visibility.Collapsed; };
        MouseMove += (_, e) => { if (_start is { } s) Draw(s, e.GetPosition(this)); };
        MouseLeftButtonUp += (_, e) =>
        {
            if (_start is not { } s) return;
            _start = null;
            ReleaseMouseCapture();
            var px = ToPixels(new Rect(s, e.GetPosition(this)));
            if (px.Width >= 4 && px.Height >= 4) { _result = px; Close(); return; }
            // (a click, not a drag: start again)
            _box.Visibility = Visibility.Collapsed; _sizeTag.Visibility = Visibility.Collapsed; _hole.Rect = Rect.Empty; _hint.Visibility = Visibility.Visible;
        };
    }

    /// <summary>The hint: at the top of the monitor the mouse is on, in the middle.</summary>
    private void PlaceHint()
    {
        if (ActualWidth <= 0 || _desk.Width <= 0) return;
        var scale = ActualWidth / _desk.Width; // (pixels to the window's own units)
        var left = (_here.X - _desk.X + _here.Width / 2.0) * scale - _hint.ActualWidth / 2;
        Canvas.SetLeft(_hint, Math.Max(8, left));
        Canvas.SetTop(_hint, (_here.Y - _desk.Y) * scale + 24);
    }

    private void Draw(Point a, Point b)
    {
        var r = new Rect(a, b);
        _hole.Rect = r;
        Canvas.SetLeft(_box, r.X); Canvas.SetTop(_box, r.Y); _box.Width = r.Width; _box.Height = r.Height;
        _box.Visibility = Visibility.Visible;
        var px = ToPixels(r);
        _sizeText.Text = $"{px.Width} × {px.Height}";
        Canvas.SetLeft(_sizeTag, r.X); Canvas.SetTop(_sizeTag, r.Y > 30 ? r.Y - 26 : r.Bottom + 6);
        _sizeTag.Visibility = Visibility.Visible;
    }

    /// <summary>A rectangle of the window, in the frozen picture's pixels (whatever the screen's scaling).</summary>
    private Int32Rect ToPixels(Rect r)
    {
        if (ActualWidth <= 0 || ActualHeight <= 0) return Int32Rect.Empty;
        double sx = _shot.PixelWidth / ActualWidth, sy = _shot.PixelHeight / ActualHeight;
        int x0 = Math.Clamp((int)Math.Round(r.Left * sx), 0, _shot.PixelWidth), y0 = Math.Clamp((int)Math.Round(r.Top * sy), 0, _shot.PixelHeight);
        int x1 = Math.Clamp((int)Math.Round(r.Right * sx), 0, _shot.PixelWidth), y1 = Math.Clamp((int)Math.Round(r.Bottom * sy), 0, _shot.PixelHeight);
        return new Int32Rect(x0, y0, x1 - x0, y1 - y0);
    }

    /// <summary>The part of the screens that is dragged out (all of them: Enter), or null (cancelled, or the screens couldn't be read).</summary>
    public static BitmapSource? Take()
    {
        var monitors = ScreenSources.Monitors();
        if (monitors.Count == 0) return null;
        var at = System.Windows.Forms.Cursor.Position;
        var here = (monitors.FirstOrDefault(m => at.X >= m.Bounds.X && at.X < m.Bounds.X + m.Bounds.Width && at.Y >= m.Bounds.Y && at.Y < m.Bounds.Y + m.Bounds.Height)
                    ?? monitors.FirstOrDefault(m => m.Primary) ?? monitors[0]).Bounds;
        // every monitor: the rectangle around them all (where they don't fill it, the picture is black)
        int left = monitors.Min(m => m.Bounds.X), top = monitors.Min(m => m.Bounds.Y);
        int right = monitors.Max(m => m.Bounds.X + m.Bounds.Width), bottom = monitors.Max(m => m.Bounds.Y + m.Bounds.Height);
        var desk = new Int32Rect(left, top, right - left, bottom - top);
        if (ScreenSources.Snapshot(desk, int.MaxValue) is not { } shot) return null;
        var w = new SnipWindow(desk, here, shot);
        w.ShowDialog();
        if (w._result is not { } r) return null;
        var part = new CroppedBitmap(shot, r);
        part.Freeze();
        return part;
    }

    private static Brush Frozen(SolidColorBrush b) { b.Freeze(); return b; }
}
