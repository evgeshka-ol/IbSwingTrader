using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace IbST.Terminal.Charts;

internal sealed record ChartViewport(int First, int Length);

public sealed class ChartPlot : Control
{
    private static readonly IBrush Ink = Brush.Parse("#AEBDC9");
    private static readonly IPen GridLine = new Pen(Brush.Parse("#303B48"));
    private static readonly IPen Guide = new Pen(Brush.Parse("#687E95"), 1, DashStyle.Dash);
    private static readonly IBrush Up = Brush.Parse("#319C87");
    private static readonly IBrush Down = Brush.Parse("#CC626F");
    private static readonly IPen UpWick = new Pen(Up);
    private static readonly IPen DownWick = new Pen(Down);
    private static readonly IPen Band = new Pen(Brush.Parse("#C9B877"), 1.3);
    private static readonly IPen Middle = new Pen(Brush.Parse("#D99F67"), 1.45);
    private static readonly IPen Rsi = new Pen(Brush.Parse("#A38AD1"), 1.6);
    private static readonly IPen Macd = new Pen(Brush.Parse("#9BAED4"), 1.6);
    private static readonly IPen Signal = new Pen(Brush.Parse("#CF7578"), 1.6);
    private static readonly IBrush PlotBackground = Brush.Parse("#171D24");
    private static readonly IBrush BandFill = Brush.Parse("#25C9B877");
    private static readonly IBrush AxisBadge = Brush.Parse("#384B60");
    private static readonly IBrush AxisBadgeInk = Brush.Parse("#E0E7EF");
    private static readonly IBrush BadgeInk = Brush.Parse("#24202A");
    private static readonly Typeface PlotFont = new("Segoe UI");
    private static readonly (ChartMetric First, ChartMetric Last, string Caption)[] Panels =
    [
        (ChartMetric.Open, ChartMetric.Lower, "OHLC · Bollinger"),
        (ChartMetric.Rsi, ChartMetric.Rsi, "RSI"),
        (ChartMetric.Macd, ChartMetric.Histogram, "MACD · Signal · Histogram")
    ];

    private const double Left = 12;
    private const double Right = 60;
    private ChartData? _data;
    private ChartViewport _viewport = new(0, 0);
    private Point? _pointer;
    private double? _dragStart;
    private int _dragFirst;

    internal ChartViewport Viewport => _viewport;

    internal void Show(ChartData? data, ChartViewport? viewport = null)
    {
        _data = data;
        _pointer = null;
        _dragStart = null;
        SetViewport(viewport ?? new ChartViewport(0, data?.Count ?? 0));
    }

    internal void ResetZoom() => SetViewport(new ChartViewport(0, _data?.Count ?? 0));

    private void SetViewport(ChartViewport view)
    {
        var count = _data?.Count ?? 0;
        var length = Math.Clamp(view.Length, Math.Min(count, 5), count);
        _viewport = new ChartViewport(Math.Clamp(view.First, 0, count - length), length);
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        Draw(context, Bounds.Size, _pointer);
    }

    internal byte[] MakePreview()
    {
        using var bitmap = RenderPreview();
        using var buffer = new MemoryStream();
        bitmap.Save(buffer, PngBitmapEncoderOptions.Default);
        return buffer.ToArray();
    }

    internal RenderTargetBitmap RenderPreview()
    {
        var bitmap = new RenderTargetBitmap(new PixelSize(420, 290), new Vector(96, 96));
        try
        {
            using var context = bitmap.CreateDrawingContext();
            Draw(context, new Size(420, 290), null);
            return bitmap;
        }
        catch
        {
            bitmap.Dispose();
            throw;
        }
    }

    private void Draw(DrawingContext context, Size size, Point? pointer)
    {
        context.DrawRectangle(PlotBackground, null, new Rect(size));
        if (_data is null || _viewport.Length == 0 || size.Width <= Left + Right || size.Height < 110)
            return;

        var width = size.Width - Left - Right;
        var height = size.Height - 30;
        var top = 0d;
        var hover = pointer is { } position && position.X >= Left && position.X < Left + width
            ? _viewport.First + (int)((position.X - Left) / width * _viewport.Length) : (int?)null;
        var hoverLabel = hover is { } indexUnderPointer ? _data.AxisLabel(indexUnderPointer) : null;
        if (hoverLabel is null)
            hover = null;
        for (var index = 0; index < Panels.Length; index++)
        {
            var panelHeight = height * (index == 0 ? 0.52 : 0.24);
            var (first, last, caption) = Panels[index];
            var area = new Rect(Left, top + 23, width, panelHeight - 24);
            DrawPanel(context, area, first, last, caption, hover);
            top += panelHeight;
        }

        DrawTimeAxis(context, width, height, hover, hoverLabel);
    }

    private void DrawTimeAxis(DrawingContext context, double width, double top, int? hover, string? hoverLabel)
    {
        var first = Math.Max(_viewport.First, _data!.FirstTimedObservation);
        var last = _viewport.First + _viewport.Length - 1;
        var timedWidth = width * Math.Max(0, last - first + 1) / _viewport.Length;
        var ticks = Math.Min(last - first + 1, Math.Max(1, (int)timedWidth / 105 + 1));
        var guideX = hover is { } selected ? X(selected, width) : 0;
        var badge = hoverLabel is null ? null : Format(hoverLabel, 11, AxisBadgeInk);
        var bounds = default(Rect);
        if (badge is not null)
        {
            var badgeWidth = Math.Min(width, Math.Ceiling(badge.Width) + 12);
            var left = Math.Clamp(guideX - badgeWidth / 2, Left, Left + width - badgeWidth);
            bounds = new Rect(left, top + 2, badgeWidth, Math.Ceiling(badge.Height) + 6);
        }

        var previousRight = double.NegativeInfinity;
        for (var tick = 0; tick < ticks; tick++)
        {
            var index = ticks == 1 ? last : first + tick * (last - first) / (ticks - 1);
            if (_data.AxisLabel(index, compact: true) is not { } label)
                continue;

            var text = Format(label);
            var x = Math.Clamp(X(index, width) - text.Width / 2, Left, Left + Math.Max(0, width - text.Width));
            if (x < previousRight + 6 ||
                (badge is not null && x < bounds.Right + 4 && x + text.Width > bounds.Left - 4))
                continue;

            context.DrawText(text, new Point(x, top + 6));
            previousRight = x + text.Width;
        }

        if (badge is null)
        {
            if (ticks <= 0)
                Text(context, "Timestamps unavailable", new Point(Left, top + 6), 10);
            return;
        }

        context.DrawLine(Guide, new Point(guideX, top - 1), new Point(guideX, bounds.Top));
        context.DrawRectangle(AxisBadge, null, bounds, 3, 3);
        using (context.PushClip(bounds))
            context.DrawText(badge, new Point(bounds.Left + 6, bounds.Top + 3));
    }

    private void DrawPanel(DrawingContext context, Rect area, ChartMetric first, ChartMetric last,
        string caption, int? hover)
    {
        var series = _data!.Series.Where(item => item.Metric >= first && item.Metric <= last).ToArray();
        var values = series.SelectMany(item => Observations(item)).Select(point => point.Value).ToArray();
        var heading = Format(caption, 12);
        context.DrawText(heading, new Point(Left, area.Top - 19));
        context.DrawRectangle(null, GridLine, area);
        if (values.Length == 0)
        {
            Text(context, "No values in this range", new Point(area.X + 8, area.Top + 5), 11);
            return;
        }

        var (min, max) = first == ChartMetric.Rsi ? (0d, 100d)
            : first == ChartMetric.Macd ? (Math.Min(0, values.Min()), Math.Max(0, values.Max()))
            : (values.Min(), values.Max());
        var padding = max > min ? (max - min) * 0.08 : Math.Max(Math.Abs(max) * 0.02, 0.01);
        if (first != ChartMetric.Rsi)
            (min, max) = (min - padding, max + padding);
        double Y(double value) => area.Bottom - area.Height * (value - min) / (max - min);

        var levels = first == ChartMetric.Rsi ? new[] { 70d, 50, 30 }
            : first == ChartMetric.Macd ? [max, 0, min] : [max, (max + min) / 2, min];
        foreach (var level in levels)
        {
            var y = Y(level);
            context.DrawLine(GridLine, new Point(area.Left, y), new Point(area.Right, y));
            Text(context, level.ToString("0.##", CultureInfo.InvariantCulture), new Point(area.Right + 5, y - 7), 10);
        }

        using (context.PushClip(area))
        {
            foreach (var divider in _data.Dividers.Where(InView))
            {
                var x = X(divider, area.Width);
                context.DrawLine(Guide, new Point(x, area.Top), new Point(x, area.Bottom));
            }

            if (first == ChartMetric.Open)
                DrawBandFill(context, area.Width, series, Y);

            var completeOhlc = first == ChartMetric.Open && DrawCandles(context, area.Width, series, Y);
            foreach (var item in series)
            {
                if (item.Metric <= ChartMetric.Close && completeOhlc)
                    continue;
                DrawSeries(context, area.Width, item, Y);
            }

            if (hover is { } selected)
            {
                var x = X(selected, area.Width);
                context.DrawLine(Guide, new Point(x, area.Top), new Point(x, area.Bottom));
            }
        }

        if (first == ChartMetric.Open && series.FirstOrDefault(item => item.Metric == ChartMetric.Middle) is { } middle &&
            middle.Values.LastOrDefault(value => value.HasValue) is { } current)
        {
            var inset = Math.Min(9, area.Height / 2);
            var y = Math.Clamp(Y(current), area.Top + inset, area.Bottom - inset);
            var marker = current > max ? "↑ " : current < min ? "↓ " : "";
            var text = Format(marker + current.ToString("0.##", CultureInfo.InvariantCulture), 11, BadgeInk);
            context.DrawRectangle(Middle.Brush, null, new Rect(area.Right + 3, y - 9, Right - 6, 18), 3, 3);
            context.DrawText(text, new Point(area.Right + 6, y - text.Height / 2));
        }

        if (hover is { } observation)
            DrawValues(context, area, series, observation, Left + heading.Width + 12);
    }

    private void DrawValues(DrawingContext context, Rect area, ChartSeries[] series, int observation, double x)
    {
        if (x >= area.Right)
            return;

        using var clip = context.PushClip(new Rect(x, area.Top - 21, area.Right - x, 20));
        foreach (var item in series)
        {
            if (At(item, observation) is not { } value)
                continue;

            var (label, color) = item.Metric switch
            {
                ChartMetric.Open => ("O", Ink),
                ChartMetric.High => ("H", Ink),
                ChartMetric.Low => ("L", Ink),
                ChartMetric.Close => ("C", Ink),
                ChartMetric.Upper => ("BB U", Band.Brush),
                ChartMetric.Middle => ("BB M", Middle.Brush),
                ChartMetric.Lower => ("BB L", Band.Brush),
                _ => (item.Label, Ink)
            };
            var number = value.ToString(item.Metric <= ChartMetric.Lower ? "0.00" : "0.##", CultureInfo.InvariantCulture);
            var text = Format($"{label}:{number}", 10, color);
            context.DrawText(text, new Point(x, area.Top - 17));
            x += text.Width + 8;
            if (x >= area.Right)
                break;
        }
    }

    private void DrawBandFill(DrawingContext context, double width, ChartSeries[] series, Func<double, double> y)
    {
        var upper = series.FirstOrDefault(item => item.Metric == ChartMetric.Upper);
        var lower = series.FirstOrDefault(item => item.Metric == ChartMetric.Lower);
        if (upper is null || lower is null || upper.FromCache != lower.FromCache ||
            _data!.Start(upper) != _data.Start(lower))
            return;

        var fill = new StreamGeometry();
        using (var figure = fill.Open())
        {
            var end = _viewport.First + _viewport.Length;
            var index = _viewport.First;
            while (index < end)
            {
                if (At(upper, index) is not { } top || At(lower, index) is not { } bottom)
                {
                    index++;
                    continue;
                }

                var first = index++;
                figure.BeginFigure(new Point(X(first, width), y(top)), true);
                while (index < end && At(upper, index) is { } nextTop && At(lower, index).HasValue)
                {
                    figure.LineTo(new Point(X(index, width), y(nextTop)));
                    index++;
                }
                for (var point = index - 1; point > first; point--)
                    figure.LineTo(new Point(X(point, width), y(At(lower, point)!.Value)));
                figure.LineTo(new Point(X(first, width), y(bottom)));
                figure.EndFigure(true);
            }
        }
        context.DrawGeometry(BandFill, null, fill);
    }

    private bool DrawCandles(DrawingContext context, double width, ChartSeries[] series, Func<double, double> y)
    {
        var ohlc = series.Where(item => item.Metric <= ChartMetric.Close).OrderBy(item => item.Metric).ToArray();
        if (ohlc.Length != 4 || ohlc.Select(item => (item.FromCache, item.Values.Length)).Distinct().Count() != 1)
            return false;

        var bodyWidth = Math.Clamp(width / _viewport.Length * 0.6, 1, 16);
        var drewCandle = false;
        for (var i = _viewport.First; i < _viewport.First + _viewport.Length; i++)
        {
            if (At(ohlc[0], i) is not { } open || At(ohlc[1], i) is not { } high ||
                At(ohlc[2], i) is not { } low || At(ohlc[3], i) is not { } close ||
                high < Math.Max(open, close) || low > Math.Min(open, close))
                continue;
            var x = X(i, width);
            var up = close >= open;
            context.DrawLine(up ? UpWick : DownWick, new Point(x, y(high)), new Point(x, y(low)));
            var first = y(open);
            var last = y(close);
            context.DrawRectangle(up ? Up : Down, null,
                new Rect(x - bodyWidth / 2, Math.Min(first, last), bodyWidth, Math.Max(1, Math.Abs(first - last))));
            drewCandle = true;
        }
        return drewCandle;
    }

    private void DrawSeries(DrawingContext context, double width, ChartSeries series, Func<double, double> y)
    {
        var pen = series.Metric switch
        {
            ChartMetric.Upper or ChartMetric.Lower => Band,
            ChartMetric.Middle => Middle,
            ChartMetric.Rsi => Rsi,
            ChartMetric.Signal => Signal,
            ChartMetric.Open or ChartMetric.Low => Middle,
            _ => Macd
        };
        (int Index, Point Point)? previous = null;
        foreach (var (index, value) in Observations(series))
        {
            var point = new Point(X(index, width), y(value));
            if (series.Metric == ChartMetric.Histogram)
            {
                var barWidth = Math.Clamp(width / _viewport.Length * 0.55, 1, 13);
                var zero = y(0);
                context.DrawRectangle(value >= 0 ? Up : Down, null,
                    new Rect(point.X - barWidth / 2, Math.Min(point.Y, zero), barWidth, Math.Abs(point.Y - zero)));
            }
            else if (previous is { } prior && prior.Index == index - 1)
            {
                context.DrawLine(pen, prior.Point, point);
            }
            else
            {
                context.DrawEllipse(pen.Brush, null, point, 1.5, 1.5);
            }
            previous = (index, point);
        }
    }

    private IEnumerable<(int Index, double Value)> Observations(ChartSeries series)
    {
        var start = _data!.Start(series);
        var stop = Math.Min(start + series.Values.Length, _viewport.First + _viewport.Length);
        for (var i = Math.Max(start, _viewport.First); i < stop; i++)
        {
            if (series.Values[i - start] is { } value)
                yield return (i, value);
        }
    }

    private double? At(ChartSeries series, int index)
    {
        var offset = index - _data!.Start(series);
        return offset >= 0 && offset < series.Values.Length ? series.Values[offset] : null;
    }

    private bool InView(int index) => index >= _viewport.First && index < _viewport.First + _viewport.Length;

    private double X(int index, double width) =>
        Left + (index - _viewport.First + 0.5) / _viewport.Length * width;

    private static FormattedText Format(string value, double size = 10, IBrush? color = null) =>
        new(value, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, PlotFont, size, color ?? Ink);

    private static void Text(DrawingContext context, string value, Point point, double size) =>
        context.DrawText(Format(value, size), point);

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        var width = Bounds.Width - Left - Right;
        if (_data is null || _viewport.Length == 0 || width <= 0 || e.Delta.Y == 0)
            return;
        var length = e.Delta.Y > 0 ? (int)Math.Floor(_viewport.Length / 1.25)
            : (int)Math.Ceiling(_viewport.Length * 1.25);
        length = Math.Clamp(length, Math.Min(_data.Count, 5), _data.Count);
        var fraction = Math.Clamp((e.GetPosition(this).X - Left) / width, 0, 1);
        SetViewport(new ChartViewport(_viewport.First + (int)Math.Round((_viewport.Length - length) * fraction), length));
        e.Handled = true;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (_viewport.Length == 0 || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;
        _dragStart = e.GetPosition(this).X;
        _dragFirst = _viewport.First;
        e.Pointer.Capture(this);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        _pointer = e.GetPosition(this);
        var width = Bounds.Width - Left - Right;
        if (_dragStart is { } start && width > 0)
        {
            var change = (int)Math.Round((start - _pointer.Value.X) * _viewport.Length / width);
            SetViewport(new ChartViewport(_dragFirst + change, _viewport.Length));
        }
        InvalidateVisual();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (e.Pointer.Captured == this)
            e.Pointer.Capture(null);
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        _dragStart = null;
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        _pointer = null;
        InvalidateVisual();
    }
}
