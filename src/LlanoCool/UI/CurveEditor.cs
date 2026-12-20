using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using LlanoCool.Control;

namespace LlanoCool.UI;

/// <summary>
/// Temperature → fan speed curve editor.
/// Drag a point to move it, double-click empty space to add a point, right-click a point to delete it.
/// </summary>
public sealed class CurveEditor : FrameworkElement
{
    private List<CurvePoint> _points = new();
    private int _drag = -1;
    private int _hover = -1;

    public Brush Accent { get; set; } = Theme.Cpu;
    public bool IsCurveEnabled { get; set; } = true;
    /// <summary>Current (smoothed) temperature to show as a marker.</summary>
    public double? Marker { get; private set; }

    /// <summary>Raised with a fresh copy of the points after every edit.</summary>
    public event Action<List<CurvePoint>>? PointsChanged;

    private const double PadL = 44, PadR = 14, PadT = 12, PadB = 28;

    public CurveEditor()
    {
        Focusable = true;
        Cursor = Cursors.Arrow;
    }

    public void SetPoints(IEnumerable<CurvePoint> pts)
    {
        _points = pts.Select(p => p.Clone()).OrderBy(p => p.T).ToList();
        _drag = -1;
        InvalidateVisual();
    }

    public void SetMarker(double? t)
    {
        if (Marker.HasValue && t.HasValue && Math.Abs(Marker.Value - t.Value) < 0.05) return;
        Marker = t;
        InvalidateVisual();
    }

    private Rect Plot => new(PadL, PadT, Math.Max(10, ActualWidth - PadL - PadR), Math.Max(10, ActualHeight - PadT - PadB));
    private Point ToScreen(double t, double s) { var r = Plot; return new Point(r.Left + t / 100 * r.Width, r.Bottom - s / 100 * r.Height); }
    private (double t, double s) FromScreen(Point p)
    {
        var r = Plot;
        return (Math.Clamp((p.X - r.Left) / r.Width * 100, 0, 100), Math.Clamp((r.Bottom - p.Y) / r.Height * 100, 0, 100));
    }

    private int HitTest(Point p)
    {
        for (int i = 0; i < _points.Count; i++)
            if ((ToScreen(_points[i].T, _points[i].S) - p).Length <= 11) return i;
        return -1;
    }

    private FormattedText Text(string s, double size, Brush brush, bool bold = false) =>
        new(s, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, bold ? Theme.FontBold : Theme.Font, size, brush, VisualTreeHelper.GetDpi(this).PixelsPerDip);

    protected override void OnRender(DrawingContext dc)
    {
        var r = Plot;
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, ActualWidth, ActualHeight)); // hit-test surface
        var gridPen = new Pen(Theme.Grid, 1);
        var axisPen = new Pen(Theme.Axis, 1);

        for (int v = 0; v <= 100; v += 10)
        {
            double x = r.Left + v / 100.0 * r.Width, y = r.Bottom - v / 100.0 * r.Height;
            dc.DrawLine(v == 0 ? axisPen : gridPen, new Point(x, r.Top), new Point(x, r.Bottom));
            dc.DrawLine(v == 0 ? axisPen : gridPen, new Point(r.Left, y), new Point(r.Right, y));
            if (v % 20 == 0)
            {
                var tx = Text($"{v}°C", 11, Theme.TextSecondary);
                dc.DrawText(tx, new Point(x - tx.Width / 2, r.Bottom + 6));
                var ty = Text($"{v}%", 11, Theme.TextSecondary);
                dc.DrawText(ty, new Point(r.Left - ty.Width - 6, y - ty.Height / 2));
            }
        }

        if (_points.Count == 0) return;
        var line = new Pen(Accent, 2) { LineJoin = PenLineJoin.Round };
        double opacity = IsCurveEnabled ? 1 : 0.35;
        dc.PushOpacity(opacity);

        // area + line, extended flat to both edges
        var first = _points[0]; var lastP = _points[^1];
        var linePts = new List<Point> { ToScreen(0, first.S) };
        linePts.AddRange(_points.Select(p => ToScreen(p.T, p.S)));
        linePts.Add(ToScreen(100, lastP.S));

        var area = new StreamGeometry();
        using (var g = area.Open())
        {
            g.BeginFigure(new Point(linePts[0].X, r.Bottom), true, true);
            g.PolyLineTo(linePts, false, true);
            g.LineTo(new Point(linePts[^1].X, r.Bottom), false, true);
        }
        area.Freeze();
        var fill = Accent.Clone(); fill.Opacity = 0.12;
        dc.DrawGeometry(fill, null, area);

        var path = new StreamGeometry();
        using (var g = path.Open())
        {
            g.BeginFigure(linePts[0], false, false);
            g.PolyLineTo(linePts.Skip(1).ToList(), true, true);
        }
        path.Freeze();
        dc.DrawGeometry(null, line, path);

        // current-temperature marker
        if (Marker is double m)
        {
            double sp = FanCurve.Eval(_points, m);
            var mp = ToScreen(Math.Clamp(m, 0, 100), sp);
            var dash = new Pen(Theme.TextSecondary, 1) { DashStyle = DashStyles.Dash };
            dc.DrawLine(dash, new Point(mp.X, r.Top), new Point(mp.X, r.Bottom));
            dc.DrawEllipse(Theme.TextPrimary, new Pen(Theme.Surface, 2), mp, 5, 5);
            var lbl = Text($"{m:0.#}°C → {sp:0}%", 12, Theme.TextPrimary, true);
            double lx = Math.Min(mp.X + 8, r.Right - lbl.Width - 2);
            dc.DrawText(lbl, new Point(lx, r.Top + 2));
        }

        // points: 2px surface ring keeps them legible over the line
        for (int i = 0; i < _points.Count; i++)
        {
            var p = ToScreen(_points[i].T, _points[i].S);
            double rad = i == _drag || i == _hover ? 7 : 5;
            dc.DrawEllipse(Accent, new Pen(Theme.Surface, 2), p, rad, rad);
        }
        dc.Pop();

        int show = _drag >= 0 ? _drag : _hover;
        if (show >= 0 && show < _points.Count)
        {
            var pt = _points[show];
            var p = ToScreen(pt.T, pt.S);
            var tip = Text($"{pt.T:0}°C : {pt.S:0}%", 12, Theme.TextPrimary, true);
            var box = new Rect(p.X + 10, p.Y - tip.Height - 12, tip.Width + 12, tip.Height + 6);
            if (box.Right > ActualWidth) box.X = p.X - box.Width - 10;
            if (box.Top < 0) box.Y = p.Y + 10;
            dc.DrawRoundedRectangle(Theme.Card, new Pen(Theme.Axis, 1), box, 4, 4);
            dc.DrawText(tip, new Point(box.X + 6, box.Y + 3));
        }
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        var pos = e.GetPosition(this);
        int hit = HitTest(pos);
        if (hit >= 0)
        {
            _drag = hit;
            CaptureMouse();
        }
        else if (e.ClickCount == 2 && Plot.Contains(pos))
        {
            var (t, s) = FromScreen(pos);
            t = Math.Round(t); s = Math.Round(s);
            if (_points.All(p => Math.Abs(p.T - t) >= 1))
            {
                _points.Add(new CurvePoint(t, s));
                _points = _points.OrderBy(p => p.T).ToList();
                Changed();
            }
        }
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        var pos = e.GetPosition(this);
        if (_drag >= 0 && e.LeftButton == MouseButtonState.Pressed)
        {
            var (t, s) = FromScreen(pos);
            double lo = _drag > 0 ? _points[_drag - 1].T + 1 : 0;
            double hi = _drag < _points.Count - 1 ? _points[_drag + 1].T - 1 : 100;
            _points[_drag] = new CurvePoint(Math.Round(Math.Clamp(t, lo, hi)), Math.Round(s));
            Changed();
        }
        else
        {
            int h = HitTest(pos);
            if (h != _hover) { _hover = h; Cursor = h >= 0 ? Cursors.Hand : Cursors.Arrow; InvalidateVisual(); }
        }
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (_drag >= 0) { _drag = -1; ReleaseMouseCapture(); InvalidateVisual(); }
    }

    protected override void OnMouseRightButtonDown(MouseButtonEventArgs e)
    {
        int hit = HitTest(e.GetPosition(this));
        if (hit >= 0 && _points.Count > 2)
        {
            _points.RemoveAt(hit);
            _hover = -1;
            Changed();
        }
        e.Handled = true;
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        if (_hover >= 0) { _hover = -1; InvalidateVisual(); }
    }

    private void Changed()
    {
        InvalidateVisual();
        PointsChanged?.Invoke(_points.Select(p => p.Clone()).ToList());
    }
}
