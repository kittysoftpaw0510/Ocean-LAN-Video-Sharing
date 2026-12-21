using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Ocean.App.Services;

namespace Ocean.App.Views;

/// <summary>
/// A screenshot of an area dragged out by hand: the screen the mouse is on, frozen as it was, with a rectangle dragged
/// over it (Esc or the right button: none). The part comes at the screen's own pixels.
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

    private SnipWindow(MonitorInfo monitor, BitmapSource shot)
    {
        _shot = shot;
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
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 24, 0, 0), IsHitTestVisible = false,
            Child = new TextBlock { Text = "Drag over the part to send.  Esc cancels.", Foreground = Brushes.White, FontSize = 12.5, FontFamily = new FontFamily("Segoe UI") },
        };
        var root = new Grid();
        root.Children.Add(canvas); root.Children.Add(_hint);
        Content = root;

        SourceInitialized += (_, _) => ScreenSources.MoveTo(this, monitor.Bounds);
        Loaded += (_, _) => { ScreenSources.MoveTo(this, monitor.Bounds); Activate(); Focus(); };
        SizeChanged += (_, _) => _all.Rect = new Rect(RenderSize);
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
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

    /// <summary>The part of the screen under the mouse that is dragged out, or null (cancelled, or the screen couldn't be read).</summary>
    public static BitmapSource? Take()
    {
        var monitors = ScreenSources.Monitors();
        var at = System.Windows.Forms.Cursor.Position;
        var monitor = monitors.FirstOrDefault(m => at.X >= m.Bounds.X && at.X < m.Bounds.X + m.Bounds.Width && at.Y >= m.Bounds.Y && at.Y < m.Bounds.Y + m.Bounds.Height)
                      ?? monitors.FirstOrDefault(m => m.Primary) ?? monitors.FirstOrDefault();
        if (monitor is null || ScreenSources.Snapshot(monitor.Bounds, int.MaxValue) is not { } shot) return null;
        var w = new SnipWindow(monitor, shot);
        w.ShowDialog();
        if (w._result is not { } r) return null;
        var part = new CroppedBitmap(shot, r);
        part.Freeze();
        return part;
    }

    private static Brush Frozen(SolidColorBrush b) { b.Freeze(); return b; }
}
