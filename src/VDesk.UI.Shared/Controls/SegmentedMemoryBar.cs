using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using VDesk.UI.Shared.Themes;

namespace VDesk.UI.Shared.Controls;

public sealed record MemorySegmentItem(string Label, double RatioPercent, IBrush Brush);

public sealed class SegmentedMemoryBar : Control
{
    public static readonly StyledProperty<IReadOnlyList<MemorySegmentItem>?> SegmentsProperty =
        AvaloniaProperty.Register<SegmentedMemoryBar, IReadOnlyList<MemorySegmentItem>?>(nameof(Segments));

    static SegmentedMemoryBar()
    {
        AffectsRender<SegmentedMemoryBar>(SegmentsProperty);
    }

    public IReadOnlyList<MemorySegmentItem>? Segments
    {
        get => GetValue(SegmentsProperty);
        set => SetValue(SegmentsProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        var w = Bounds.Width;
        var h = Bounds.Height > 2 ? Bounds.Height : 8;
        if (w < 10) return;

        context.FillRectangle(ThemePalette.MemoryBarTrack, new Rect(0, 0, w, h), (float)(h / 2.0));

        var segs = Segments;
        if (segs is null || segs.Count == 0) return;

        var x = 1.5;
        var innerH = Math.Max(2.0, h - 3.0);
        var usableW = Math.Max(0, w - 3.0);

        foreach (var seg in segs)
        {
            var segW = Math.Max(3.0, usableW * Math.Clamp(seg.RatioPercent, 0, 100) / 100.0 - 2.0);
            if (x + segW > w - 1.5) segW = Math.Max(0, (w - 1.5) - x);
            if (segW <= 0.5) break;

            context.FillRectangle(seg.Brush, new Rect(x, 1.5, segW, innerH), (float)(innerH / 2.0));
            x += segW + 2.5;
        }
    }
}
