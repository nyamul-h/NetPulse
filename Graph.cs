using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using NetPulse.Core;

namespace NetPulse.App;

/// <summary>Draws download and upload series, either as a live line graph or as history bars.</summary>
public sealed class Graph : FrameworkElement
{
    public IReadOnlyList<(double Down, double Up)> Points { get; set; } = Array.Empty<(double, double)>();
    public IReadOnlyList<string> Labels { get; set; } = Array.Empty<string>();
    public bool Bars { get; set; }
    public bool IsRate { get; set; } = true;
    public int Capacity { get; set; } = 90;

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w < 20 || h < 40) return;
        var line = (Brush)FindResource("Line");
        var muted = (Brush)FindResource("Muted");
        var down = (Brush)FindResource("Accent");
        var up = (Brush)FindResource("Accent2");
        double bottom = Bars ? h - 18 : h;

        double max = Points.Count == 0 ? 1 : Points.Max(p => Math.Max(p.Down, p.Up));
        max = Math.Max(max * 1.15, IsRate ? 10240 : 1024);
        var pen = new Pen(line, 1);
        for (int i = 0; i <= 4; i++)
        {
            double y = 1 + (bottom - 2) * i / 4;
            dc.DrawLine(pen, new Point(0, y), new Point(w, y));
        }
        Text(dc, IsRate ? Format.Speed(max) : Format.Bytes(max), muted, 2, 3);

        if (Bars)
        {
            if (Points.Count == 0) { Text(dc, "No data yet", muted, w / 2 - 30, h / 2); return; }
            double slot = w / Points.Count, bar = Math.Min(18, slot * 0.35);
            int every = Math.Max(1, (int)Math.Ceiling(60 / slot));
            for (int i = 0; i < Points.Count; i++)
            {
                double mid = slot * i + slot / 2;
                double d = Points[i].Down / max * (bottom - 2), u = Points[i].Up / max * (bottom - 2);
                dc.DrawRectangle(down, null, new Rect(mid - bar, bottom - d, bar, d));
                dc.DrawRectangle(up, null, new Rect(mid, bottom - u, bar, u));
                if (i < Labels.Count && i % every == 0) Text(dc, Labels[i], muted, slot * i + 2, h - 15);
            }
            return;
        }

        Series(dc, down, p => p.Down, max, w, bottom, true);
        Series(dc, up, p => p.Up, max, w, bottom, false);
    }

    void Series(DrawingContext dc, Brush brush, Func<(double Down, double Up), double> value,
                double max, double w, double h, bool fill)
    {
        if (Points.Count < 2) return;
        double step = w / (Capacity - 1), start = w - step * (Points.Count - 1);
        var points = Points.Select((p, i) => new Point(start + step * i, h - 1 - value(p) / max * (h - 2))).ToList();
        var geometry = new StreamGeometry();
        using (var g = geometry.Open())
        {
            g.BeginFigure(points[0], false, false);
            g.PolyLineTo(points.Skip(1).ToList(), true, true);
        }
        if (fill)
        {
            var area = new StreamGeometry();
            using (var g = area.Open())
            {
                g.BeginFigure(new Point(points[0].X, h), true, true);
                g.PolyLineTo(points, false, false);
                g.LineTo(new Point(w, h), false, false);
            }
            var soft = brush.Clone();
            soft.Opacity = 0.14;
            dc.DrawGeometry(soft, null, area);
        }
        dc.DrawGeometry(null, new Pen(brush, 2) { LineJoin = PenLineJoin.Round }, geometry);
    }

    void Text(DrawingContext dc, string text, Brush brush, double x, double y) =>
        dc.DrawText(new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            new Typeface("Segoe UI"), 11, brush, VisualTreeHelper.GetDpi(this).PixelsPerDip), new Point(x, y));
}
