using System.Windows;
using System.Windows.Media;

namespace GUARD_plus.Controls;

/// <summary>
/// Minimalist, zero-allocation Task-Manager-style 60-sample area sparkline.
/// </summary>
public sealed class SparklineControl : FrameworkElement
{
    public static readonly DependencyProperty AccentColorProperty =
        DependencyProperty.Register(
            nameof(AccentColor),
            typeof(Color),
            typeof(SparklineControl),
            new FrameworkPropertyMetadata(Color.FromRgb(56, 189, 248), FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty MaxValueProperty =
        DependencyProperty.Register(
            nameof(MaxValue),
            typeof(double),
            typeof(SparklineControl),
            new FrameworkPropertyMetadata(100.0, FrameworkPropertyMetadataOptions.AffectsRender));

    private static readonly Brush BgBrush = FreezeBrush(new SolidColorBrush(Color.FromArgb(40, 15, 23, 42)));
    private static readonly Pen GridPen = FreezePen(new Pen(FreezeBrush(new SolidColorBrush(Color.FromArgb(30, 148, 163, 184))), 1));

    private readonly double[] _samples = new double[60];
    private int _count;
    private Color? _cachedAccent;
    private Brush? _cachedFill;
    private Pen? _cachedPen;

    private static Brush FreezeBrush(Brush b) { b.Freeze(); return b; }
    private static Pen FreezePen(Pen p) { p.Freeze(); return p; }

    public Color AccentColor
    {
        get => (Color)GetValue(AccentColorProperty);
        set => SetValue(AccentColorProperty, value);
    }

    public double MaxValue
    {
        get => (double)GetValue(MaxValueProperty);
        set => SetValue(MaxValueProperty, value);
    }

    public void PushSample(double value)
    {
        double clamped = Math.Clamp(value, 0, Math.Max(1.0, MaxValue));
        if (_count < _samples.Length)
        {
            _samples[_count++] = clamped;
        }
        else
        {
            Array.Copy(_samples, 1, _samples, 0, _samples.Length - 1);
            _samples[^1] = clamped;
        }
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth;
        double h = ActualHeight;
        if (w <= 4 || h <= 4) return;

        dc.DrawRoundedRectangle(BgBrush, null, new Rect(0, 0, w, h), 6, 6);

        for (int i = 1; i <= 3; i++)
        {
            double y = h * (i / 4.0);
            dc.DrawLine(GridPen, new Point(0, y), new Point(w, y));
        }

        if (_count < 2) return;

        double max = Math.Max(1.0, MaxValue);
        int n = _samples.Length;
        double stepX = w / (n - 1);
        int startSlot = n - _count;

        var strokeGeo = new StreamGeometry();
        var fillGeo = new StreamGeometry();

        using (var sg = strokeGeo.Open())
        using (var fg = fillGeo.Open())
        {
            for (int i = 0; i < _count; i++)
            {
                double x = (startSlot + i) * stepX;
                double norm = Math.Clamp(_samples[i] / max, 0.0, 1.0);
                double y = h - norm * (h - 4) - 2;
                var pt = new Point(x, y);

                if (i == 0)
                {
                    sg.BeginFigure(pt, false, false);
                    fg.BeginFigure(new Point(x, h), true, true);
                    fg.LineTo(pt, false, false);
                }
                else
                {
                    sg.LineTo(pt, true, true);
                    fg.LineTo(pt, true, false);
                }

                if (i == _count - 1)
                    fg.LineTo(new Point(x, h), false, false);
            }
        }

        strokeGeo.Freeze();
        fillGeo.Freeze();

        Color c = AccentColor;
        if (_cachedAccent != c || _cachedFill == null || _cachedPen == null)
        {
            _cachedAccent = c;
            _cachedFill = FreezeBrush(new LinearGradientBrush(
                Color.FromArgb(95, c.R, c.G, c.B),
                Color.FromArgb(8, c.R, c.G, c.B),
                90.0));
            _cachedPen = FreezePen(new Pen(FreezeBrush(new SolidColorBrush(c)), 1.6));
        }

        dc.DrawGeometry(_cachedFill, null, fillGeo);
        dc.DrawGeometry(null, _cachedPen, strokeGeo);
    }
}
