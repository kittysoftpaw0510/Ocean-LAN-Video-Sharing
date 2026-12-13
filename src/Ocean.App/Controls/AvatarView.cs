using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using Ocean.App.Services;

namespace Ocean.App.Controls;

/// <summary>
/// A person in a circle: their picture when their PC has one (<see cref="Avatars"/>), else their initials on their
/// colour. Size it with Width/Height; <see cref="PeerId"/> "me" (or my node id) is this PC's user.
/// </summary>
public sealed class AvatarView : Grid
{
    public static readonly DependencyProperty PeerIdProperty = DependencyProperty.Register(nameof(PeerId), typeof(string), typeof(AvatarView),
        new PropertyMetadata(null, (d, _) => ((AvatarView)d).Refresh()));
    public static readonly DependencyProperty InitialsProperty = DependencyProperty.Register(nameof(Initials), typeof(string), typeof(AvatarView),
        new PropertyMetadata("", (d, _) => ((AvatarView)d).Refresh()));

    public string? PeerId { get => (string?)GetValue(PeerIdProperty); set => SetValue(PeerIdProperty, value); }
    public string Initials { get => (string)GetValue(InitialsProperty); set => SetValue(InitialsProperty, value); }

    private static readonly Brush Ink = Frozen(Color.FromRgb(0x0A, 0x11, 0x20));
    private readonly Border _circle = new();
    private readonly TextBlock _text = new() { FontWeight = FontWeights.SemiBold, Foreground = Ink, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    private readonly Ellipse _photo = new() { Visibility = Visibility.Collapsed };
    private readonly ImageBrush _brush = new() { Stretch = Stretch.UniformToFill };

    public AvatarView()
    {
        _circle.Child = _text;
        _photo.Fill = _brush;
        RenderOptions.SetBitmapScalingMode(_photo, BitmapScalingMode.HighQuality);
        Children.Add(_circle);
        Children.Add(_photo);
        SizeChanged += (_, _) =>
        {
            var d = Math.Min(ActualWidth, ActualHeight);
            _circle.CornerRadius = new CornerRadius(d / 2);
            _text.FontSize = Math.Max(8, d * 0.36);
        };
        // listen only while shown (rows of a list come and go)
        Loaded += (_, _) => { Avatars.Changed -= OnChanged; Avatars.Changed += OnChanged; Refresh(); };
        Unloaded += (_, _) => Avatars.Changed -= OnChanged;
    }

    private void OnChanged(string id) { if (id == PeerId) Refresh(); }

    private void Refresh()
    {
        _circle.Background = new SolidColorBrush(InitialsBrushConverter.ColorOf(PeerId));
        _text.Text = Initials ?? "";
        var img = Avatars.Get(PeerId);
        _brush.ImageSource = img;
        _photo.Visibility = img is null ? Visibility.Collapsed : Visibility.Visible;
        _circle.Visibility = img is null ? Visibility.Visible : Visibility.Hidden;
    }

    private static Brush Frozen(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }
}
