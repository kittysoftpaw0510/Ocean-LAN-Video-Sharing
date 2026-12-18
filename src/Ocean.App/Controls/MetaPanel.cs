using System.Windows;
using System.Windows.Controls;

namespace Ocean.App.Controls;

/// <summary>
/// A message's words and, after them, its time (and tick): the first child and the second. Beside the words, at the
/// bottom, when the words fit on their lines with it; else on a line of its own under them, on the right. With no
/// words (a card, a sticker) the time stands alone on the right. Either child collapsed takes no room.
/// </summary>
public sealed class MetaPanel : Panel
{
    /// <summary>Between the words and the time, when beside them.</summary>
    public double Gap { get; set; } = 8;

    private bool _beside;

    private UIElement? Body => Children.Count > 0 && Children[0].Visibility != Visibility.Collapsed ? Children[0] : null;
    private UIElement? Meta => Children.Count > 1 && Children[1].Visibility != Visibility.Collapsed ? Children[1] : null;

    protected override Size MeasureOverride(Size available)
    {
        foreach (UIElement c in Children) if (c.Visibility == Visibility.Collapsed) c.Measure(default);
        var meta = Meta;
        meta?.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var m = meta?.DesiredSize ?? default;
        var body = Body;
        if (body is null) { _beside = true; return m; }

        var gap = meta is null ? 0 : Gap;
        // the words as long as they like (each line unbroken): beside them if that fits
        body.Measure(new Size(double.PositiveInfinity, available.Height));
        var natural = body.DesiredSize;
        if (natural.Width + gap + m.Width <= available.Width)
        {
            _beside = true;
            return new Size(natural.Width + gap + m.Width, Math.Max(natural.Height, m.Height));
        }
        _beside = false;
        body.Measure(available);
        var b = body.DesiredSize;
        return new Size(Math.Max(b.Width, m.Width), b.Height + m.Height);
    }

    protected override Size ArrangeOverride(Size final)
    {
        foreach (UIElement c in Children) if (c.Visibility == Visibility.Collapsed) c.Arrange(default);
        var meta = Meta;
        var m = meta?.DesiredSize ?? default;
        var body = Body;
        if (_beside)
        {
            var gap = meta is null || body is null ? 0 : Gap;
            body?.Arrange(new Rect(0, 0, Math.Max(0, final.Width - gap - m.Width), final.Height));
            meta?.Arrange(new Rect(Math.Max(0, final.Width - m.Width), Math.Max(0, final.Height - m.Height), m.Width, m.Height));
        }
        else
        {
            var bh = body?.DesiredSize.Height ?? 0;
            body?.Arrange(new Rect(0, 0, final.Width, bh));
            meta?.Arrange(new Rect(Math.Max(0, final.Width - m.Width), bh, m.Width, m.Height));
        }
        return final;
    }
}
