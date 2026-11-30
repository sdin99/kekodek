using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;

namespace VDesk.UI.Shared.Controls;

/// <summary>
/// Lightweight vector arc spinner that animates smoothly only while visible in the visual tree (0% idle CPU).
/// </summary>
public sealed class LoadingSpinner : Control
{
    public static readonly StyledProperty<IBrush> StrokeProperty =
        AvaloniaProperty.Register<LoadingSpinner, IBrush>(nameof(Stroke), new SolidColorBrush(Color.Parse("#6183F7")));

    public static readonly StyledProperty<double> ThicknessProperty =
        AvaloniaProperty.Register<LoadingSpinner, double>(nameof(Thickness), 2.0);

    private static readonly Pen TrackPen = new(new SolidColorBrush(Color.Parse("#26ECEFF5")), 1.8);
    private readonly DispatcherTimer _timer;
    private double _angleDeg;

    public IBrush Stroke
    {
        get => GetValue(StrokeProperty);
        set => SetValue(StrokeProperty, value);
    }

    public double Thickness
    {
        get => GetValue(ThicknessProperty);
        set => SetValue(ThicknessProperty, value);
    }

    public LoadingSpinner()
    {
        Width = 14;
        Height = 14;
        IsHitTestVisible = false;

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(32) };
        _timer.Tick += (_, _) =>
        {
            if (!IsEffectivelyVisible)
            {
                _timer.Stop();
                return;
            }
            _angleDeg = (_angleDeg + 14.0) % 360.0;
            InvalidateVisual();
        };
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        UpdateTimerState();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _timer.Stop();
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsVisibleProperty)
        {
            UpdateTimerState();
        }
    }

    private void UpdateTimerState()
    {
        if (IsVisible && VisualRoot is not null)
        {
            if (!_timer.IsEnabled) _timer.Start();
        }
        else
        {
            _timer.Stop();
        }
    }

    public override void Render(DrawingContext context)
    {
        var w = Bounds.Width > 2 ? Bounds.Width : 14;
        var h = Bounds.Height > 2 ? Bounds.Height : 14;
        var radius = Math.Max(2.0, (Math.Min(w, h) - Thickness - 1.0) / 2.0);
        var center = new Point(w / 2.0, h / 2.0);

        context.DrawEllipse(null, TrackPen, center, radius, radius);

        const double sweepDeg = 250.0;
        var startRad = _angleDeg * Math.PI / 180.0;
        var endRad = (_angleDeg + sweepDeg) * Math.PI / 180.0;

        var startPt = new Point(center.X + radius * Math.Cos(startRad), center.Y + radius * Math.Sin(startRad));
        var endPt = new Point(center.X + radius * Math.Cos(endRad), center.Y + radius * Math.Sin(endRad));

        var geo = new StreamGeometry();
        using (var gctx = geo.Open())
        {
            gctx.BeginFigure(startPt, isFilled: false);
            gctx.ArcTo(endPt, new Size(radius, radius), 0, isLargeArc: true, SweepDirection.Clockwise);
            gctx.EndFigure(isClosed: false);
        }

        var pen = new Pen(Stroke, Thickness, lineCap: PenLineCap.Round);
        context.DrawGeometry(null, pen, geo);
    }
}
