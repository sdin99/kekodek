using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace VDesk.UI.Shared.Controls;

public sealed class SparklineCanvas : Control
{
    public static readonly StyledProperty<IReadOnlyList<double>?> ValuesProperty =
        AvaloniaProperty.Register<SparklineCanvas, IReadOnlyList<double>?>(nameof(Values));

    private static readonly Pen StrokePen = new(new SolidColorBrush(Color.Parse("#4F74F3")), 1.8, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
    private static readonly LinearGradientBrush AreaFillBrush = new()
    {
        StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
        EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
        GradientStops =
        [
            new GradientStop(Color.Parse("#364F74F3"), 0.0),
            new GradientStop(Color.Parse("#034F74F3"), 1.0)
        ]
    };

    static SparklineCanvas()
    {
        AffectsRender<SparklineCanvas>(ValuesProperty);
    }

    public IReadOnlyList<double>? Values
    {
        get => GetValue(ValuesProperty);
        set => SetValue(ValuesProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        var vals = Values;
        var w = Bounds.Width;
        var h = Bounds.Height;
        if (vals is null || vals.Count < 2 || w < 10 || h < 10) return;

        var maxScale = Math.Max(40.0, vals.Max() * 1.18);
        var step = w / (vals.Count - 1);
        Point PointAt(int idx)
        {
            var x = idx * step;
            var normalized = Math.Clamp(vals[idx] / maxScale, 0.0, 1.0);
            var y = h - 4.0 - normalized * (h - 9.0);
            return new Point(x, y);
        }

        var lineGeo = new StreamGeometry();
        using (var ctx = lineGeo.Open())
        {
            var p0 = PointAt(0);
            ctx.BeginFigure(p0, isFilled: false);
            for (var i = 1; i < vals.Count; i++)
            {
                var prev = PointAt(i - 1);
                var curr = PointAt(i);
                var midX = (prev.X + curr.X) / 2.0;
                ctx.CubicBezierTo(new Point(midX, prev.Y), new Point(midX, curr.Y), curr);
            }
            ctx.EndFigure(isClosed: false);
        }

        var fillGeo = new StreamGeometry();
        using (var ctx = fillGeo.Open())
        {
            var p0 = PointAt(0);
            ctx.BeginFigure(p0, isFilled: true);
            for (var i = 1; i < vals.Count; i++)
            {
                var prev = PointAt(i - 1);
                var curr = PointAt(i);
                var midX = (prev.X + curr.X) / 2.0;
                ctx.CubicBezierTo(new Point(midX, prev.Y), new Point(midX, curr.Y), curr);
            }
            ctx.LineTo(new Point(w, h));
            ctx.LineTo(new Point(0, h));
            ctx.EndFigure(isClosed: true);
        }

        context.DrawGeometry(AreaFillBrush, null, fillGeo);
        context.DrawGeometry(null, StrokePen, lineGeo);
    }
}
