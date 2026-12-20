using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using LlanoCool.Control;

namespace LlanoCool.UI;

/// <summary>Model temperature vs fan speed (at each component's reference power). One axis: °C.</summary>
public sealed class EffectChart : FrameworkElement
{
    private readonly List<(ComponentResult r, Brush brush)> _series = new();
    private Point? _mouse;
    private const double PadL = 48, PadR = 110, PadT = 12, PadB = 28;

    public void SetData(params (ComponentResult r, Brush brush)[] series)
    {
        _series.Clear();
        _series.AddRange(series.Where(s => s.r.HasData));
        InvalidateVisual();
    }

    private Rect Plot => new(PadL, PadT, Math.Max(10, ActualWidth - PadL - PadR), Math.Max(10, ActualHeight - PadT - PadB));

    private FormattedText Text(string s, double size, Brush brush, bool bold = false) =>
        new(s, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, bold ? Theme.FontBold : Theme.Font, size, brush, VisualTreeHelper.GetDpi(this).PixelsPerDip);

    protected override void OnRender(DrawingContext dc)
    {
        var r = Plot;
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, ActualWidth, ActualHeight));
        if (_series.Count == 0)
        {
            var t = Text("Нет данных — запустите калибровку", 12, Theme.TextSecondary);
            dc.DrawText(t, new Point((ActualWidth - t.Width) / 2, (ActualHeight - t.Height) / 2));
            return;
        }

        var all = _series.SelectMany(s => Enumerable.Range(0, 101).Select(f => s.r.ModelT(f))).ToList();
        double yMin = Math.Floor((all.Min() - 2) / 5) * 5, yMax = Math.Ceiling((all.Max() + 2) / 5) * 5;
        if (yMax - yMin < 10) yMax = yMin + 10;
        double X(double f) => r.Left + f / 100 * r.Width;
        double Y(double t) => r.Bottom - (t - yMin) / (yMax - yMin) * r.Height;

        var grid = new Pen(Theme.Grid, 1);
        double step = (yMax - yMin) > 30 ? 10 : 5;
        for (double v = yMin; v <= yMax + 0.01; v += step)
        {
            dc.DrawLine(v == yMin ? new Pen(Theme.Axis, 1) : grid, new Point(r.Left, Y(v)), new Point(r.Right, Y(v)));
            var t = Text($"{v:0}°C", 11, Theme.TextSecondary);
            dc.DrawText(t, new Point(r.Left - t.Width - 6, Y(v) - t.Height / 2));
        }
        for (int f = 0; f <= 100; f += 20)
        {
            var t = Text($"{f}%", 11, Theme.TextSecondary);
            dc.DrawText(t, new Point(X(f) - t.Width / 2, r.Bottom + 6));
        }

        var labelYs = new List<double>();
        foreach (var (res, brush) in _series)
        {
            var geo = new StreamGeometry();
            using (var g = geo.Open())
            {
                g.BeginFigure(new Point(X(0), Y(res.ModelT(0))), false, false);
                for (int f = 1; f <= 100; f++) g.LineTo(new Point(X(f), Y(res.ModelT(f))), true, true);
            }
            geo.Freeze();
            dc.DrawGeometry(null, new Pen(brush, 2), geo);
            foreach (var l in res.Levels)
                dc.DrawEllipse(brush, new Pen(Theme.Surface, 2), new Point(X(l.Fan), Y(l.ModelT)), 4.5, 4.5);
            // knee marker
            var kp = new Point(X(res.Knee), Y(res.ModelT(res.Knee)));
            dc.DrawEllipse(null, new Pen(Theme.TextPrimary, 1.5), kp, 8, 8);

            double ly = Y(res.ModelT(100));
            foreach (var o in labelYs) if (Math.Abs(o - ly) < 30) ly = o + 30;
            labelYs.Add(ly);
            dc.DrawRectangle(brush, null, new Rect(r.Right + 8, ly - 4, 8, 8));
            var lbl = Text(res.Name, 11, Theme.TextPrimary, true);
            dc.DrawText(lbl, new Point(r.Right + 20, ly - lbl.Height / 2));
            var sub = Text($"−{res.Benefit:0.0}°C макс.", 11, Theme.TextSecondary);
            dc.DrawText(sub, new Point(r.Right + 20, ly + lbl.Height / 2 - 2));
        }

        if (_mouse is Point m && r.Contains(m))
        {
            int f = (int)Math.Round((m.X - r.Left) / r.Width * 100);
            double x = X(f);
            dc.DrawLine(new Pen(Theme.TextSecondary, 1), new Point(x, r.Top), new Point(x, r.Bottom));
            var lines = new List<(Brush?, FormattedText)> { (null, Text($"Обдув {f}%", 12, Theme.TextPrimary, true)) };
            foreach (var (res, brush) in _series)
            {
                double t = res.ModelT(f);
                dc.DrawEllipse(brush, new Pen(Theme.Surface, 2), new Point(x, Y(t)), 4, 4);
                lines.Add((brush, Text($"{res.Name}: {t:0.0}°C ({t - res.ModelT(0):+0.0;-0.0}°C)", 12, Theme.TextPrimary)));
            }
            double w = lines.Max(l => l.Item2.Width) + 26, h = lines.Sum(l => l.Item2.Height) + 8;
            double bx = x + 12 + w > ActualWidth ? x - w - 12 : x + 12;
            double by = Math.Clamp(m.Y - h / 2, 0, Math.Max(0, ActualHeight - h));
            dc.DrawRoundedRectangle(Theme.Card, new Pen(Theme.Axis, 1), new Rect(bx, by, w, h), 4, 4);
            double ty = by + 4;
            foreach (var (brush, ft) in lines)
            {
                if (brush != null) dc.DrawRectangle(brush, null, new Rect(bx + 6, ty + ft.Height / 2 - 4, 8, 8));
                dc.DrawText(ft, new Point(bx + 18, ty));
                ty += ft.Height;
            }
        }
    }

    protected override void OnMouseMove(MouseEventArgs e) { _mouse = e.GetPosition(this); InvalidateVisual(); }
    protected override void OnMouseLeave(MouseEventArgs e) { _mouse = null; InvalidateVisual(); }
}
