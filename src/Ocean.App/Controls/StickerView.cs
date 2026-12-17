using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Ocean.App.Services;

namespace Ocean.App.Controls;

/// <summary>
/// One of the chat's stickers (<see cref="Stickers"/>), moving while <see cref="Animate"/> (still: its first
/// picture) and only while it is on screen.
/// </summary>
public sealed class StickerView : Image
{
    public static readonly DependencyProperty StickerProperty =
        DependencyProperty.Register(nameof(Sticker), typeof(string), typeof(StickerView), new PropertyMetadata(null, (d, _) => ((StickerView)d).Update()));
    public static readonly DependencyProperty AnimateProperty =
        DependencyProperty.Register(nameof(Animate), typeof(bool), typeof(StickerView), new PropertyMetadata(true, (d, _) => ((StickerView)d).Update()));

    /// <summary>The sticker's id ("noto/1f602").</summary>
    public string? Sticker { get => (string?)GetValue(StickerProperty); set => SetValue(StickerProperty, value); }
    public bool Animate { get => (bool)GetValue(AnimateProperty); set => SetValue(AnimateProperty, value); }

    /// <summary>The moving pictures while this shows them: held here, so they're let go when no sticker moves.</summary>
    private object? _frames;

    public StickerView()
    {
        Stretch = Stretch.Uniform;
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.HighQuality);
        Loaded += (_, _) => Update();
        Unloaded += (_, _) => { BeginAnimation(SourceProperty, null); _frames = null; };
    }

    private void Update()
    {
        BeginAnimation(SourceProperty, null);
        _frames = null;
        Source = Stickers.StillOf(Sticker);
        if (!Animate || !IsLoaded) return;
        if (Stickers.AnimationOf(Sticker) is { } frames)
        {
            _frames = frames;
            BeginAnimation(SourceProperty, frames);
        }
    }
}
