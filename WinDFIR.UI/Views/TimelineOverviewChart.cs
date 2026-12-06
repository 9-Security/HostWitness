using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using WinDFIR.Core.Timeline;

namespace WinDFIR.UI.Views;

/// <summary>
/// Overview of the Timeline: stacked event counts per time bucket (one segment per activity group), status
/// markers for detections (▲) and anomalies (◆) above the bars, the selected time range highlighted and the
/// selected event as a vertical line. Hover a bar for its counts; drag to select a range; click a bar to zoom to
/// it; double-click to show all time.
/// </summary>
public sealed class TimelineOverviewChart : FrameworkElement
{
    private const double PlotLeft = 46;
    private const double PlotRight = 10;
    private const double MarkerStrip = 16;
    private const double AxisHeight = 18;

    public static readonly DependencyProperty HistogramProperty = DependencyProperty.Register(
        nameof(Histogram), typeof(TimelineHistogram), typeof(TimelineOverviewChart),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty RangeStartProperty = DependencyProperty.Register(
        nameof(RangeStart), typeof(DateTime?), typeof(TimelineOverviewChart),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty RangeEndProperty = DependencyProperty.Register(
        nameof(RangeEnd), typeof(DateTime?), typeof(TimelineOverviewChart),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty MarkerTimeProperty = DependencyProperty.Register(
        nameof(MarkerTime), typeof(DateTime?), typeof(TimelineOverviewChart),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    private readonly Popup _tooltip;
    private readonly TextBlock _tooltipText;
    private int _hoverIndex = -1;
    private readonly ChartDrag _drag = new();

    public TimelineOverviewChart()
    {
        _tooltipText = new TextBlock { Foreground = TimelinePalette.InkPrimary, FontSize = 12 };
        _tooltip = new Popup
        {
            PlacementTarget = this,
            Placement = PlacementMode.Relative,
            AllowsTransparency = true,
            IsHitTestVisible = false,
            Child = new Border
            {
                Background = TimelinePalette.Surface,
                BorderBrush = TimelinePalette.Baseline,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(8, 6, 8, 6),
                Child = _tooltipText
            }
        };
        Cursor = Cursors.Cross;
        Focusable = false;
        SnapsToDevicePixels = true;
    }

    public TimelineHistogram? Histogram
    {
        get => (TimelineHistogram?)GetValue(HistogramProperty);
        set => SetValue(HistogramProperty, value);
    }

    /// <summary>Start of the selected range (display time); null = open start.</summary>
    public DateTime? RangeStart
    {
        get => (DateTime?)GetValue(RangeStartProperty);
        set => SetValue(RangeStartProperty, value);
    }

    public DateTime? RangeEnd
    {
        get => (DateTime?)GetValue(RangeEndProperty);
        set => SetValue(RangeEndProperty, value);
    }

    /// <summary>Display time of the selected event, drawn as a vertical line.</summary>
    public DateTime? MarkerTime
    {
        get => (DateTime?)GetValue(MarkerTimeProperty);
        set => SetValue(MarkerTimeProperty, value);
    }

    /// <summary>The user dragged across, or clicked, the chart: show this range (display time).</summary>
    public event Action<DateTime, DateTime>? RangeSelected;

    /// <summary>The user double-clicked: show all time.</summary>
    public event Action? RangeCleared;

    private Rect Plot => new(PlotLeft, MarkerStrip, Math.Max(0, ActualWidth - PlotLeft - PlotRight),
        Math.Max(0, ActualHeight - MarkerStrip - AxisHeight));

    private double BucketWidth(TimelineHistogram h) => Plot.Width / Math.Max(1, h.Buckets.Count);

    private double XOf(TimelineHistogram h, DateTime time)
    {
        var fraction = (time - h.Start).Ticks / (double)(h.End - h.Start).Ticks;
        return Plot.Left + Math.Clamp(fraction, 0, 1) * Plot.Width;
    }

    private DateTime TimeAt(TimelineHistogram h, double x)
    {
        var fraction = Math.Clamp((x - Plot.Left) / Math.Max(1, Plot.Width), 0, 1);
        return h.Start + TimeSpan.FromTicks((long)((h.End - h.Start).Ticks * fraction));
    }

    private int IndexAt(TimelineHistogram h, double x)
    {
        if (x < Plot.Left || x > Plot.Right)
            return -1;
        return Math.Clamp((int)((x - Plot.Left) / BucketWidth(h)), 0, h.Buckets.Count - 1);
    }

    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawRectangle(TimelinePalette.Surface, null, new Rect(0, 0, ActualWidth, ActualHeight));
        var h = Histogram;
        var plot = Plot;
        if (h is null || plot.Width < 20 || plot.Height < 10)
        {
            DrawText(dc, "No events to chart", new Point(PlotLeft, MarkerStrip), TimelinePalette.InkSecondary, 12);
            return;
        }

        var bw = BucketWidth(h);
        if (_hoverIndex >= 0 && _hoverIndex < h.Buckets.Count)
            dc.DrawRectangle(TimelinePalette.Hover, null, new Rect(plot.Left + _hoverIndex * bw, 0, bw, plot.Bottom));

        DrawValueAxis(dc, h, plot);
        DrawBars(dc, h, plot, bw);
        DrawMarkers(dc, h, plot, bw);
        DrawSelection(dc, h, plot);
        DrawTimeAxis(dc, h, plot);
        DrawOutlierNotes(dc, h, plot);
        DrawDragBand(dc, plot);
    }

    private void DrawValueAxis(DrawingContext dc, TimelineHistogram h, Rect plot)
    {
        var gridPen = new Pen(TimelinePalette.Gridline, 1);
        var max = Math.Max(1, h.MaxTotal);
        foreach (var value in new[] { max, max / 2 })
        {
            if (value <= 0)
                continue;
            var y = Math.Round(plot.Bottom - plot.Height * value / max) + 0.5;
            dc.DrawLine(gridPen, new Point(plot.Left, y), new Point(plot.Right, y));
            var label = Format(value);
            var text = MakeText(label, TimelinePalette.InkSecondary, 10);
            dc.DrawText(text, new Point(plot.Left - 6 - text.Width, y - text.Height / 2));
        }
        dc.DrawLine(new Pen(TimelinePalette.Baseline, 1), new Point(plot.Left, plot.Bottom + 0.5), new Point(plot.Right, plot.Bottom + 0.5));
    }

    private static void DrawBars(DrawingContext dc, TimelineHistogram h, Rect plot, double bw)
    {
        var gap = bw >= 6 ? 2 : bw >= 3 ? 1 : 0; // surface gap between neighbouring bars
        var max = Math.Max(1, h.MaxTotal);
        for (var i = 0; i < h.Buckets.Count; i++)
        {
            var bucket = h.Buckets[i];
            if (bucket.Total == 0)
                continue;
            var x = plot.Left + i * bw;
            var width = Math.Max(1, bw - gap);
            foreach (var (group, top, bottom) in StackSegments(bucket.Counts, max, plot.Bottom, plot.Height))
            {
                var height = bottom - top;
                // 1 px surface gap between stacked segments when the segment is tall enough to keep one.
                var drawn = height >= 3 ? height - 1 : height;
                dc.DrawRectangle(TimelinePalette.For(group), null, new Rect(x, bottom - drawn, width, drawn));
            }
        }
    }

    /// <summary>
    /// Vertical extent of each non-empty segment of a stacked bar. Positions come from running totals, so the bar
    /// is exactly as tall as its total; a segment too small to see is drawn 1 px tall (overlapping the one below
    /// rather than pushing the bar up), and nothing goes above the plot top (<paramref name="bottom"/> − <paramref name="height"/>).
    /// </summary>
    public static IEnumerable<(TimelineGroup Group, double Top, double Bottom)> StackSegments(
        IReadOnlyList<int> counts, int max, double bottom, double height)
    {
        max = Math.Max(1, max);
        var plotTop = bottom - height;
        long running = 0;
        for (var g = 0; g < Math.Min(counts.Count, TimelineGroups.SeriesCount); g++)
        {
            if (counts[g] <= 0)
                continue;
            var segmentBottom = bottom - height * running / max;
            running += counts[g];
            var segmentTop = Math.Min(bottom - height * running / max, segmentBottom - 1);
            segmentTop = Math.Max(plotTop, segmentTop);
            if (segmentBottom - segmentTop > 0)
                yield return ((TimelineGroup)g, segmentTop, segmentBottom);
        }
    }

    private static void DrawMarkers(DrawingContext dc, TimelineHistogram h, Rect plot, double bw)
    {
        for (var i = 0; i < h.Buckets.Count; i++)
        {
            var bucket = h.Buckets[i];
            var cx = plot.Left + i * bw + bw / 2;
            if (bucket.Detections > 0)
                dc.DrawGeometry(TimelinePalette.Critical, null, Triangle(cx, 3, 9));
            else if (bucket.Anomalies > 0)
                dc.DrawGeometry(TimelinePalette.Serious, null, Diamond(cx, 3, 9));
        }
    }

    private void DrawSelection(DrawingContext dc, TimelineHistogram h, Rect plot)
    {
        if (RangeStart is not null || RangeEnd is not null)
        {
            var x1 = RangeStart is { } s ? XOf(h, s) : plot.Left;
            var x2 = RangeEnd is { } e ? XOf(h, e) : plot.Right;
            if (x2 - x1 < 2)
            {
                var mid = (x1 + x2) / 2;
                x1 = mid - 1;
                x2 = mid + 1;
            }
            dc.DrawRectangle(TimelinePalette.OutsideSelection, null, new Rect(plot.Left, 0, Math.Max(0, x1 - plot.Left), plot.Bottom));
            dc.DrawRectangle(TimelinePalette.OutsideSelection, null, new Rect(x2, 0, Math.Max(0, plot.Right - x2), plot.Bottom));
            var edge = new Pen(TimelinePalette.InkPrimary, 1);
            dc.DrawLine(edge, new Point(Math.Round(x1) + 0.5, 0), new Point(Math.Round(x1) + 0.5, plot.Bottom));
            dc.DrawLine(edge, new Point(Math.Round(x2) + 0.5, 0), new Point(Math.Round(x2) + 0.5, plot.Bottom));
        }

        if (MarkerTime is { } marker && h.BucketIndexOf(marker) >= 0)
        {
            var x = Math.Round(XOf(h, marker)) + 0.5;
            var pen = new Pen(TimelinePalette.InkPrimary, 1.5) { DashStyle = new DashStyle(new double[] { 3, 2 }, 0) };
            dc.DrawLine(pen, new Point(x, 0), new Point(x, plot.Bottom));
        }
    }

    private void DrawTimeAxis(DrawingContext dc, TimelineHistogram h, Rect plot)
    {
        var bw = plot.Width / Math.Max(1, h.Buckets.Count);
        var step = Math.Max(1, (int)Math.Ceiling(110 / Math.Max(0.1, bw))); // labels at least ~110 px apart
        DateTime? previous = null;
        for (var i = 0; i < h.Buckets.Count; i += step)
        {
            var time = h.Buckets[i].Start;
            var x = plot.Left + i * bw;
            var label = AxisLabel(time, h.BucketSize, previous);
            previous = time;
            var text = MakeText(label, TimelinePalette.InkSecondary, 10);
            if (x + text.Width > plot.Right + PlotRight)
                break;
            dc.DrawLine(new Pen(TimelinePalette.Baseline, 1), new Point(Math.Round(x) + 0.5, plot.Bottom), new Point(Math.Round(x) + 0.5, plot.Bottom + 3));
            dc.DrawText(text, new Point(x + 2, plot.Bottom + 3));
        }
    }

    private static string AxisLabel(DateTime time, TimeSpan bucket, DateTime? previous)
    {
        var newDay = previous is null || previous.Value.Date != time.Date;
        if (bucket >= TimeSpan.FromDays(28))
            return time.ToString("yyyy-MM", CultureInfo.InvariantCulture);
        if (bucket >= TimeSpan.FromDays(1))
            return time.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (bucket >= TimeSpan.FromMinutes(1))
            return time.ToString(newDay ? "MM-dd HH:mm" : "HH:mm", CultureInfo.InvariantCulture);
        return time.ToString(newDay ? "MM-dd HH:mm:ss" : "HH:mm:ss", CultureInfo.InvariantCulture);
    }

    private void DrawOutlierNotes(DrawingContext dc, TimelineHistogram h, Rect plot)
    {
        if (h.EarlierCount > 0)
            DrawText(dc, $"◀ {Format(h.EarlierCount)} earlier", new Point(plot.Left + 2, 1), TimelinePalette.InkSecondary, 10);
        if (h.LaterCount > 0)
        {
            var text = MakeText($"{Format(h.LaterCount)} later ▶", TimelinePalette.InkSecondary, 10);
            dc.DrawText(text, new Point(plot.Right - text.Width - 2, 1));
        }
    }

    private void DrawDragBand(DrawingContext dc, Rect plot)
    {
        if (!_drag.IsBand || _drag.StartX is not { } startX)
            return;
        var x1 = Math.Clamp(Math.Min(startX, _drag.CurrentX), plot.Left, plot.Right);
        var x2 = Math.Clamp(Math.Max(startX, _drag.CurrentX), plot.Left, plot.Right);
        var fill = new SolidColorBrush(Color.FromArgb(0x22, 0x19, 0x19, 0x19));
        dc.DrawRectangle(fill, new Pen(TimelinePalette.InkPrimary, 1), new Rect(x1, 0, x2 - x1, plot.Bottom));
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var h = Histogram;
        if (h is null)
            return;
        var position = e.GetPosition(this);
        if (_drag.Move(position.X))
        {
            _tooltip.IsOpen = false;
            InvalidateVisual();
            return;
        }

        var index = IndexAt(h, position.X);
        if (index != _hoverIndex)
        {
            _hoverIndex = index;
            InvalidateVisual();
        }
        if (index < 0)
        {
            _tooltip.IsOpen = false;
            return;
        }
        _tooltipText.Text = TooltipText(h, h.Buckets[index]);
        _tooltip.HorizontalOffset = Math.Min(position.X + 14, Math.Max(0, ActualWidth - 260));
        _tooltip.VerticalOffset = position.Y + 18;
        _tooltip.IsOpen = true;
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        _tooltip.IsOpen = false;
        if (_hoverIndex != -1)
        {
            _hoverIndex = -1;
            InvalidateVisual();
        }
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (e.ClickCount == 2)
        {
            _drag.Cancel();
            ReleaseMouseCapture();
            RangeCleared?.Invoke();
            e.Handled = true;
            return;
        }
        if (Histogram is null)
            return;
        _drag.Begin(e.GetPosition(this).X);
        CaptureMouse();
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        // End the gesture and release capture first, whatever else happens (the histogram may be gone by now).
        var gesture = _drag.End(e.GetPosition(this).X);
        if (IsMouseCaptured)
            ReleaseMouseCapture();
        var h = Histogram;
        if (gesture is not { } g || h is null)
        {
            InvalidateVisual();
            return;
        }
        var (startX, endX) = g;
        if (Math.Abs(endX - startX) >= ChartDrag.Threshold)
        {
            var from = TimeAt(h, Math.Min(startX, endX));
            var to = TimeAt(h, Math.Max(startX, endX));
            RangeSelected?.Invoke(from, to);
        }
        else if (IndexAt(h, startX) is var index and >= 0 && h.Buckets[index].Total + h.Buckets[index].Detections + h.Buckets[index].Anomalies > 0)
        {
            var bucket = h.Buckets[index];
            RangeSelected?.Invoke(bucket.Start, bucket.End.AddTicks(-1)); // click a bar: zoom to it
        }
        InvalidateVisual();
        e.Handled = true;
    }

    /// <summary>Capture lost mid-drag (Alt-Tab, a dialog): abandon the drag instead of leaving it stuck.</summary>
    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        if (_drag.Cancel())
            InvalidateVisual();
    }

    private static string TooltipText(TimelineHistogram h, TimelineBucket bucket)
    {
        var text = new StringBuilder();
        text.Append(bucket.Start.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture))
            .Append(" → ")
            .AppendLine(bucket.End.ToString(bucket.End.Date == bucket.Start.Date ? "HH:mm:ss" : "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
        text.Append(Format(bucket.Total)).Append(bucket.Total == 1 ? " event" : " events");
        foreach (var group in TimelineGroups.Series.OrderByDescending(g => bucket.Counts[(int)g]))
        {
            var count = bucket.Counts[(int)group];
            if (count > 0)
                text.AppendLine().Append("  ").Append(TimelineGroups.Label(group)).Append(": ").Append(Format(count));
        }
        if (bucket.Detections > 0)
            text.AppendLine().Append("▲ Detections: ").Append(Format(bucket.Detections));
        if (bucket.Anomalies > 0)
            text.AppendLine().Append("◆ Anomalies: ").Append(Format(bucket.Anomalies));
        text.AppendLine().AppendLine().Append("Click: zoom to this bar · Drag: select a range · Double-click: all time");
        return text.ToString();
    }

    private static Geometry Triangle(double cx, double top, double size)
    {
        var g = new StreamGeometry();
        using (var ctx = g.Open())
        {
            ctx.BeginFigure(new Point(cx, top), true, true);
            ctx.LineTo(new Point(cx + size / 2, top + size), true, false);
            ctx.LineTo(new Point(cx - size / 2, top + size), true, false);
        }
        g.Freeze();
        return g;
    }

    private static Geometry Diamond(double cx, double top, double size)
    {
        var g = new StreamGeometry();
        using (var ctx = g.Open())
        {
            ctx.BeginFigure(new Point(cx, top), true, true);
            ctx.LineTo(new Point(cx + size / 2, top + size / 2), true, false);
            ctx.LineTo(new Point(cx, top + size), true, false);
            ctx.LineTo(new Point(cx - size / 2, top + size / 2), true, false);
        }
        g.Freeze();
        return g;
    }

    private static string Format(int value) => value.ToString("N0", CultureInfo.CurrentCulture);

    private FormattedText MakeText(string text, Brush brush, double size) =>
        new(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), size, brush,
            VisualTreeHelper.GetDpi(this).PixelsPerDip);

    private void DrawText(DrawingContext dc, string text, Point at, Brush brush, double size) =>
        dc.DrawText(MakeText(text, brush, size), at);
}

/// <summary>
/// Drag-to-select state of the overview chart, kept apart from WPF input so it can be tested. A drag shorter than
/// <see cref="Threshold"/> is a click.
/// </summary>
public sealed class ChartDrag
{
    public const double Threshold = 4;

    public double? StartX { get; private set; }
    public double CurrentX { get; private set; }
    public bool IsActive => StartX is not null;

    /// <summary>The drag has moved far enough to draw (and select) a band.</summary>
    public bool IsBand => StartX is { } start && Math.Abs(CurrentX - start) >= Threshold;

    public void Begin(double x)
    {
        StartX = x;
        CurrentX = x;
    }

    /// <summary>Tracks the pointer; false when no drag is in progress.</summary>
    public bool Move(double x)
    {
        if (!IsActive)
            return false;
        CurrentX = x;
        return true;
    }

    /// <summary>Ends the drag and returns where it started and ended; null when none was in progress.</summary>
    public (double StartX, double EndX)? End(double x)
    {
        if (StartX is not { } start)
            return null;
        StartX = null;
        return (start, x);
    }

    /// <summary>Abandons the drag; true when one was in progress.</summary>
    public bool Cancel()
    {
        var wasActive = IsActive;
        StartX = null;
        return wasActive;
    }
}
