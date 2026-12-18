using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Ocean.App.Services;

namespace Ocean.App.Controls;

/// <summary>
/// One of the chat's stickers (<see cref="Stickers"/>), moving while <see cref="Animate"/> (still: its first
/// picture) and only while it is on screen. One someone made comes from the service the first time: a faint square
/// holds its place meanwhile, and a picture outline when it can't be had now (the PC that has it offline).
/// </summary>
public sealed class StickerView : Image
{
    public static readonly DependencyProperty StickerProperty =
        DependencyProperty.Register(nameof(Sticker), typeof(string), typeof(StickerView), new PropertyMetadata(null, (d, _) => ((StickerView)d).Update()));
    public static readonly DependencyProperty AnimateProperty =
        DependencyProperty.Register(nameof(Animate), typeof(bool), typeof(StickerView), new PropertyMetadata(true, (d, _) => ((StickerView)d).Update()));

    /// <summary>The sticker's id ("noto/1f602", or "c/…" for one someone made).</summary>
    public string? Sticker { get => (string?)GetValue(StickerProperty); set => SetValue(StickerProperty, value); }
    public bool Animate { get => (bool)GetValue(AnimateProperty); set => SetValue(AnimateProperty, value); }

    /// <summary>The moving pictures while this shows them: held here, so they're let go when no sticker moves.</summary>
    private object? _frames;

    public StickerView()
    {
        Stretch = Stretch.Uniform;
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.HighQuality);
        Loaded += (_, _) => { Stickers.Arrived += OnArrived; Update(); };
        Unloaded += (_, _) => { Stickers.Arrived -= OnArrived; BeginAnimation(SourceProperty, null); _frames = null; };
    }

    private void OnArrived(string id)
    {
        if (id == Sticker) Update();
    }

    private void Update()
    {
        BeginAnimation(SourceProperty, null);
        _frames = null;
        var still = Stickers.StillOf(Sticker);
        Source = still ?? (Stickers.IsCustom(Sticker) ? (Stickers.IsMissing(Sticker) ? Missing : Waiting) : null);
        if (still is null || !Animate || !IsLoaded) return;
        if (Stickers.AnimationOf(Sticker) is { } frames)
        {
            _frames = frames;
            BeginAnimation(SourceProperty, frames);
        }
    }

    /// <summary>Where one someone made will be, while it comes.</summary>
    private static readonly ImageSource Waiting = Place(withPicture: false);
    /// <summary>One that can't be had now.</summary>
    private static readonly ImageSource Missing = Place(withPicture: true);

    private static ImageSource Place(bool withPicture)
    {
        var group = new DrawingGroup();
        group.Children.Add(new GeometryDrawing(new SolidColorBrush(Color.FromArgb(0x1A, 0xFF, 0xFF, 0xFF)), null,
            new RectangleGeometry(new Rect(4, 4, 92, 92), 14, 14)));
        if (withPicture)
        {
            var pen = new Pen(new SolidColorBrush(Color.FromArgb(0x70, 0xFF, 0xFF, 0xFF)), 3) { LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
            group.Children.Add(new GeometryDrawing(null, pen, new RectangleGeometry(new Rect(28, 32, 44, 36), 4, 4)));
            group.Children.Add(new GeometryDrawing(null, pen, Geometry.Parse("M 31,64 L 44,50 L 53,59 L 59,53 L 69,64")));
            group.Children.Add(new GeometryDrawing(null, pen, new EllipseGeometry(new Point(60, 42), 3.5, 3.5)));
        }
        var image = new DrawingImage(group);
        image.Freeze();
        return image;
    }
}
