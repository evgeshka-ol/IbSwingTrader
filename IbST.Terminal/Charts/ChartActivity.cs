using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace IbST.Terminal.Charts;

public sealed class ChartActivity : Control
{
    private static readonly IPen Track = new Pen(Brush.Parse("#425263"), 2);
    private static readonly IPen Stroke = new Pen(Brush.Parse("#80AAD8"), 2);
    private readonly DispatcherTimer _timer;
    private double _angle;

    public ChartActivity()
    {
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
        _timer.Tick += (_, _) =>
        {
            _angle = (_angle + 15) % 360;
            InvalidateVisual();
        };
    }

    internal void Show(bool busy)
    {
        IsVisible = busy;
        if (busy && this.IsAttachedToVisualTree())
            _timer.Start();
        else
            _timer.Stop();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (IsVisible)
            _timer.Start();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _timer.Stop();
        base.OnDetachedFromVisualTree(e);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var center = new Point(Bounds.Width / 2, Bounds.Height / 2);
        var radius = Math.Min(center.X, center.Y) - 2;
        if (radius <= 0)
            return;

        context.DrawEllipse(null, Track, center, radius, radius);
        var arc = new StreamGeometry();
        using (var figure = arc.Open())
        {
            figure.BeginFigure(PointOnRing(_angle), false);
            figure.ArcTo(PointOnRing(_angle + 105), new Size(radius, radius), 0, false, SweepDirection.Clockwise);
            figure.EndFigure(false);
        }
        context.DrawGeometry(null, Stroke, arc);

        Point PointOnRing(double degrees)
        {
            var radians = degrees * Math.PI / 180;
            return new Point(center.X + radius * Math.Cos(radians), center.Y + radius * Math.Sin(radians));
        }
    }
}
