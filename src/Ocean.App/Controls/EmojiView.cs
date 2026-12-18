using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Media;
using Ocean.App.Services;

namespace Ocean.App.Controls;

/// <summary>
/// One emoji, in colour (<see cref="ColorEmoji"/>), as big as the control; one the colour drawing can't do is drawn
/// as the font's own glyph in the text's colour. Size it with Width/Height.
/// </summary>
public sealed class EmojiView : Image
{
    public static readonly DependencyProperty EmojiProperty =
        DependencyProperty.Register(nameof(Emoji), typeof(string), typeof(EmojiView), new PropertyMetadata(null, (d, _) => ((EmojiView)d).Update()));

    public string? Emoji { get => (string?)GetValue(EmojiProperty); set => SetValue(EmojiProperty, value); }

    private static readonly Dictionary<string, ImageSource> Plain = new(StringComparer.Ordinal);
    private static readonly Brush Ink = Frozen(Color.FromRgb(0xE8, 0xEE, 0xF8));

    public EmojiView() { Stretch = Stretch.Uniform; }

    private void Update() => Source = string.IsNullOrEmpty(Emoji) ? null : ColorEmoji.Get(Emoji) ?? PlainOf(Emoji);

    private static ImageSource PlainOf(string emoji)
    {
        if (Plain.TryGetValue(emoji, out var hit)) return hit;
        var text = new FormattedText(emoji, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, new Typeface("Segoe UI Emoji"), 64, Ink, 1.0);
        var img = new DrawingImage(new GeometryDrawing(Ink, null, text.BuildGeometry(new Point(0, 0))));
        img.Freeze();
        return Plain[emoji] = img;
    }

    private static Brush Frozen(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }
}

/// <summary>
/// A TextBlock's text with its emoji in colour (<see cref="ColorEmoji"/>): <c>c:EmojiText.Text="{Binding ...}"</c> in
/// place of Text. Each emoji is a picture in the line, a little taller than the letters, centred on them; text with
/// none is set as plain text. (A TextBlock can't be selected: a message's words stay selectable when they have none.)
/// </summary>
public static class EmojiText
{
    public static readonly DependencyProperty TextProperty =
        DependencyProperty.RegisterAttached("Text", typeof(string), typeof(EmojiText), new PropertyMetadata(null, Changed));

    public static string? GetText(DependencyObject d) => (string?)d.GetValue(TextProperty);
    public static void SetText(DependencyObject d, string? value) => d.SetValue(TextProperty, value);

    private static readonly IValueConverter Taller = new ScaleConverter(1.25);

    private static void Changed(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not TextBlock block) return;
        var text = (string?)e.NewValue ?? "";
        if (!ColorEmoji.HasAny(text)) { block.Text = text; return; }
        block.Inlines.Clear();
        foreach (var (part, img) in ColorEmoji.Split(text))
        {
            if (img is null) { block.Inlines.Add(new Run(part)); continue; }
            var image = new Image { Source = img, Stretch = Stretch.Uniform };
            // as tall as the letters say (a trigger may change the size later: a message of emoji alone is big)
            image.SetBinding(FrameworkElement.HeightProperty, new Binding(nameof(TextBlock.FontSize)) { Source = block, Converter = Taller });
            block.Inlines.Add(new InlineUIContainer(image) { BaselineAlignment = BaselineAlignment.Center });
        }
    }

    private sealed class ScaleConverter : IValueConverter
    {
        private readonly double _by;
        public ScaleConverter(double by) => _by = by;
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value is double d ? d * _by : DependencyProperty.UnsetValue;
        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
    }
}
