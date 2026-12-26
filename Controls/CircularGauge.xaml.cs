using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace OptiCore.Controls;

public partial class CircularGauge : UserControl
{
    public static readonly DependencyProperty ValueProperty =
        DependencyProperty.Register(nameof(Value), typeof(double), typeof(CircularGauge),
            new PropertyMetadata(0.0, (_, _) => { }));

    public static readonly DependencyProperty StrokeWidthProperty =
        DependencyProperty.Register(nameof(StrokeWidth), typeof(double), typeof(CircularGauge),
            new PropertyMetadata(6.0));

    public static readonly DependencyProperty ValueFontSizeProperty =
        DependencyProperty.Register(nameof(ValueFontSize), typeof(double), typeof(CircularGauge),
            new PropertyMetadata(14.0));

    public double Value
    {
        get => (double)GetValue(ValueProperty);
        set
        {
            SetValue(ValueProperty, value);
            UpdateArc();
        }
    }

    public double StrokeWidth
    {
        get => (double)GetValue(StrokeWidthProperty);
        set => SetValue(StrokeWidthProperty, value);
    }

    public double ValueFontSize
    {
        get => (double)GetValue(ValueFontSizeProperty);
        set => SetValue(ValueFontSizeProperty, value);
    }

    public CircularGauge()
    {
        InitializeComponent();
        SizeChanged += (_, _) => UpdateArc();
    }

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.Property == ValueProperty || e.Property == StrokeWidthProperty)
            UpdateArc();
    }

    private void UpdateArc()
    {
        double w = ActualWidth > 0 ? ActualWidth : Width;
        double h = ActualHeight > 0 ? ActualHeight : Height;
        if (double.IsNaN(w) || double.IsNaN(h) || w <= 0 || h <= 0) return;

        double pct = Math.Clamp(Value, 0, 100);
        TxtPercent.Text = $"{(int)Math.Round(pct)}%";

        if (pct <= 0.1)
        {
            ArcPath.Data = Geometry.Empty;
            return;
        }
        if (pct >= 99.9) pct = 99.9;

        double stroke = StrokeWidth;
        double r = Math.Max(2, Math.Min(w, h) / 2.0 - stroke / 2.0);
        double cx = w / 2.0;
        double cy = h / 2.0;
        double angle = pct / 100.0 * 360.0;
        double rad = (angle - 90.0) * Math.PI / 180.0;

        Point start = new(cx, cy - r);
        Point end = new(cx + r * Math.Cos(rad), cy + r * Math.Sin(rad));
        bool isLarge = angle > 180.0;

        var fig = new PathFigure { StartPoint = start, IsClosed = false };
        fig.Segments.Add(new ArcSegment(end, new Size(r, r), 0, isLarge, SweepDirection.Clockwise, true));
        var geom = new PathGeometry();
        geom.Figures.Add(fig);
        ArcPath.Data = geom;
    }
}
