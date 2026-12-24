using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace LlanoCool.UI;

/// <summary>Scrolling line chart (one unit per chart, 0..100 scale) with a hover crosshair and tooltip.</summary>
public sealed class HistoryChart : FrameworkElement
{
    public sealed class Series
    {
        public required string Name { get; init; }
        public required Brush Brush { get; init; }
        public List<double?> Values { get; } = new();
    }

    private readonly List<Series> _series = new();
    private readonly List<DateTime> _times = new();
    private Point? _mouse;

    public int Capacity { get; set; } = 300;
    public string Unit { get; set; } = "°C";
    public double Max { get; set; } = 100;

    private const double PadL = 44, PadR = 70, PadT = 8, PadB = 8;

    public HistoryChart() { }

    public void AddSeries(string name, Brush brush) => _series.Add(new Series { Name = name, Brush = brush });

    public void Clear()
    {
        _times.Clear();
        foreach (var s in _series) s.Values.Clear();
        InvalidateVisual();
    }

    public void Push(DateTime time, params double?[] values)
    {
        _times.Add(time);
        for (int i = 0; i < _series.Count; i++) _series[i].Values.Add(i < values.Length ? values[i] : null);
        if (_times.Count > Capacity)
        {
            _times.RemoveAt(0);
            foreach (var s in _series) s.Values.RemoveAt(0);
        }
        InvalidateVisual();
    }

    private Rect Plot => new(PadL, PadT, Math.Max(10, ActualWidth - PadL - PadR), Math.Max(10, ActualHeight - PadT - PadB));
    private double X(int i) { var r = Plot; return r.Left + (Capacity - _times.Count + i) / (double)(Capacity - 1) * r.Width; }
    private double Y(double v) { var r = Plot; return r.Bottom - Math.Clamp(v / Max, 0, 1) * r.Height; }

    private FormattedText Text(string s, double size, Brush brush, bool bold = false) =>
        new(s, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, bold ? Theme.FontBold : Theme.Font, size, brush, VisualTreeHelper.GetDpi(this).PixelsPerDip);

    protected override void OnRender(DrawingContext dc)
    {
        var r = Plot;
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, ActualWidth, ActualHeight));
        var grid = new Pen(Theme.Grid, 1);
        for (int v = 0; v <= 100; v += 25)
        {
            double y = Y(v / 100.0 * Max);
            dc.DrawLine(v == 0 ? new Pen(Theme.Axis, 1) : grid, new Point(r.Left, y), new Point(r.Right, y));
            if (v % 50 == 0)
            {
                var t = Text($"{v / 100.0 * Max:0}{Unit}", 11, Theme.TextSecondary);
                dc.DrawText(t, new Point(r.Left - t.Width - 6, y - t.Height / 2));
            }
        }

        // direct labels at line ends (text in text ink; colored swatch carries identity)
        var labelYs = new List<double>();
        foreach (var s in _series)
        {
            var pts = new List<Point>();
            var geo = new StreamGeometry();
            using (var g = geo.Open())
            {
                bool open = false;
                for (int i = 0; i < s.Values.Count; i++)
                {
                    if (s.Values[i] is not double v) { open = false; continue; }
                    var p = new Point(X(i), Y(v));
                    if (!open) { g.BeginFigure(p, false, false); open = true; }
                    else g.LineTo(p, true, true);
                }
            }
            geo.Freeze();
            dc.DrawGeometry(null, new Pen(s.Brush, 2) { LineJoin = PenLineJoin.Round }, geo);

            var lastV = s.Values.LastOrDefault(v => v.HasValue);
            if (lastV is double lv)
            {
                double ly = Y(lv);
                foreach (var other in labelYs.OrderBy(o => o))
                    if (Math.Abs(other - ly) < 14) ly = other + 14;
                labelYs.Add(ly);
                dc.DrawRectangle(s.Brush, null, new Rect(r.Right + 6, ly - 4, 8, 8));
                var lbl = Text($"{s.Name} {lv:0}{Unit}", 11, Theme.TextPrimary);
                dc.DrawText(lbl, new Point(r.Right + 18, ly - lbl.Height / 2));
            }
        }

        // hover crosshair + tooltip
        if (_mouse is Point m && _times.Count > 1 && r.Contains(m))
        {
            int idx = (int)Math.Round((m.X - r.Left) / r.Width * (Capacity - 1)) - (Capacity - _times.Count);
            if (idx >= 0 && idx < _times.Count)
            {
                double x = X(idx);
                dc.DrawLine(new Pen(Theme.TextSecondary, 1), new Point(x, r.Top), new Point(x, r.Bottom));
                var lines = new List<(Brush?, string)> { (null, _times[idx].ToString("HH:mm:ss")) };
                foreach (var s in _series)
                    if (s.Values[idx] is double v)
                    {
                        lines.Add((s.Brush, $"{s.Name}: {v:0.#}{Unit}"));
                        dc.DrawEllipse(s.Brush, new Pen(Theme.Surface, 2), new Point(x, Y(v)), 4, 4);
                    }
                var texts = lines.Select(l => (l.Item1, Text(l.Item2, 12, Theme.TextPrimary, l.Item1 == null))).ToList();
                double w = texts.Max(t => t.Item2.Width) + 26, h = texts.Sum(t => t.Item2.Height) + 8;
                double bx = x + 12 + w > ActualWidth ? x - w - 12 : x + 12;
                double by = Math.Clamp(m.Y - h / 2, 0, Math.Max(0, ActualHeight - h));
                dc.DrawRoundedRectangle(Theme.Card, new Pen(Theme.Axis, 1), new Rect(bx, by, w, h), 4, 4);
                double ty = by + 4;
                foreach (var (brush, ft) in texts)
                {
                    if (brush != null) dc.DrawRectangle(brush, null, new Rect(bx + 6, ty + ft.Height / 2 - 4, 8, 8));
                    dc.DrawText(ft, new Point(bx + 18, ty));
                    ty += ft.Height;
                }
            }
        }
    }

    protected override void OnMouseMove(MouseEventArgs e) { _mouse = e.GetPosition(this); InvalidateVisual(); }
    protected override void OnMouseLeave(MouseEventArgs e) { _mouse = null; InvalidateVisual(); }
}
