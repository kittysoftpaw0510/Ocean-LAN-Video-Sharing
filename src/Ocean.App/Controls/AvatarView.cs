using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using Ocean.App.Services;

namespace Ocean.App.Controls;

/// <summary>
/// A person in a circle: their picture when their PC has one (<see cref="Avatars"/>), else their initials on their
/// colour. Size it with Width/Height; <see cref="PeerId"/> "me" (or my node id) is this PC's user.
/// The mouse on it shows the picture big (with <see cref="Tip"/> under it); without a picture, only the tip, if any.
/// Use <see cref="Tip"/>, not ToolTip: a ToolTip set on it takes the place of the big picture.
/// </summary>
public sealed class AvatarView : Grid
{
    public static readonly DependencyProperty PeerIdProperty = DependencyProperty.Register(nameof(PeerId), typeof(string), typeof(AvatarView),
        new PropertyMetadata(null, (d, _) => ((AvatarView)d).Refresh()));
    public static readonly DependencyProperty InitialsProperty = DependencyProperty.Register(nameof(Initials), typeof(string), typeof(AvatarView),
        new PropertyMetadata("", (d, _) => ((AvatarView)d).Refresh()));

    public string? PeerId { get => (string?)GetValue(PeerIdProperty); set => SetValue(PeerIdProperty, value); }
    public string Initials { get => (string)GetValue(InitialsProperty); set => SetValue(InitialsProperty, value); }

    /// <summary>Words under the big picture (who it is, say): a tip of their own when there's no picture.</summary>
    public static readonly DependencyProperty TipProperty = DependencyProperty.Register(nameof(Tip), typeof(string), typeof(AvatarView),
        new PropertyMetadata(null, (d, _) => ((AvatarView)d).Refresh()));
    public string? Tip { get => (string?)GetValue(TipProperty); set => SetValue(TipProperty, value); }

    /// <summary>
    /// Shown as it is, uncropped, in place of the initials when there's no picture (the Ocean mark, say). Unset: initials.
    /// </summary>
    public static readonly DependencyProperty FallbackProperty = DependencyProperty.Register(nameof(Fallback), typeof(ImageSource), typeof(AvatarView),
        new PropertyMetadata(null, (d, _) => ((AvatarView)d).Refresh()));
    public ImageSource? Fallback { get => (ImageSource?)GetValue(FallbackProperty); set => SetValue(FallbackProperty, value); }

    /// <summary>Room around <see cref="Fallback"/> (a mark drawn smaller than a picture would be).</summary>
    public static readonly DependencyProperty FallbackPaddingProperty = DependencyProperty.Register(nameof(FallbackPadding), typeof(Thickness), typeof(AvatarView),
        new PropertyMetadata(default(Thickness), (d, e) => ((AvatarView)d)._fallback.Margin = (Thickness)e.NewValue));
    public Thickness FallbackPadding { get => (Thickness)GetValue(FallbackPaddingProperty); set => SetValue(FallbackPaddingProperty, value); }

    /// <summary>Pixels a side of the big picture: the picture's own size is 192.</summary>
    private const double Big = 160;
    /// <summary>
    /// Stands for the big picture until the mouse is on it (<see cref="OnToolTipOpening"/> makes it then, so a list
    /// of people makes none it doesn't show). A ToolTip that is neither this nor the one made is someone else's.
    /// </summary>
    private static readonly object Pending = new();
    private ToolTip? _made;

    private static readonly Brush Ink = Frozen(Color.FromRgb(0x0A, 0x11, 0x20));
    private readonly Border _circle = new();
    private readonly TextBlock _text = new() { FontWeight = FontWeights.SemiBold, Foreground = Ink, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    private readonly Ellipse _photo = new() { Visibility = Visibility.Collapsed };
    private readonly ImageBrush _brush = new() { Stretch = Stretch.UniformToFill };
    private readonly Image _fallback = new() { Visibility = Visibility.Collapsed };

    public AvatarView()
    {
        _circle.Child = _text;
        _photo.Fill = _brush;
        RenderOptions.SetBitmapScalingMode(_photo, BitmapScalingMode.HighQuality);
        Children.Add(_circle);
        Children.Add(_photo);
        Children.Add(_fallback);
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
        var fallback = img is null ? Fallback : null;
        _fallback.Source = fallback;
        _fallback.Visibility = fallback is null ? Visibility.Collapsed : Visibility.Visible;
        _circle.Visibility = img is null && fallback is null ? Visibility.Visible : Visibility.Hidden;
        // a tip only when there's something to show: none would hide one of what it's in (a row's, say)
        if (IsMine(ToolTip)) ToolTip = img is not null || !string.IsNullOrEmpty(Tip) ? Pending : null;
    }

    private bool IsMine(object? tip) => tip is null || ReferenceEquals(tip, Pending) || ReferenceEquals(tip, _made);

    protected override void OnToolTipOpening(ToolTipEventArgs e)
    {
        base.OnToolTipOpening(e);
        if (!IsMine(ToolTip)) return;
        var img = Avatars.Get(PeerId);
        var tip = Tip;
        if (img is null && string.IsNullOrEmpty(tip)) { e.Handled = true; return; }

        var panel = new StackPanel();
        if (img is not null)
        {
            var big = new Ellipse { Width = Big, Height = Big, Fill = new ImageBrush(img) { Stretch = Stretch.UniformToFill }, Margin = new Thickness(0, 4, 0, 4) };
            RenderOptions.SetBitmapScalingMode(big, BitmapScalingMode.HighQuality);
            panel.Children.Add(big);
        }
        if (!string.IsNullOrEmpty(tip))
            panel.Children.Add(new TextBlock
            {
                Text = tip, TextAlignment = TextAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center,
                MaxWidth = img is null ? 400 : Big + 40, Margin = new Thickness(0, img is null ? 0 : 2, 0, img is null ? 0 : 2),
            });
        // read after this: the one made now is the one shown
        ToolTip = _made = new ToolTip { Content = panel };
    }

    private static Brush Frozen(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }
}
