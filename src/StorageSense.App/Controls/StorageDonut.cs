using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace StorageSense.App.Controls;

public sealed class DonutSlice
{
    public double Fraction { get; init; }
    public Brush Fill { get; init; } = Brushes.Transparent;
}

/// <summary>
/// Ring chart drawn with arcs. Fractions are normalised when they do not sum to 1,
/// so a partially loaded dashboard still renders honestly instead of overdrawing.
/// </summary>
public sealed class StorageDonut : FrameworkElement
{
    public static readonly DependencyProperty SegmentsProperty = DependencyProperty.Register(
        nameof(Segments), typeof(IEnumerable<DonutSlice>), typeof(StorageDonut),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnSegmentsChanged));

    public static readonly DependencyProperty TrackBrushProperty = DependencyProperty.Register(
        nameof(TrackBrush), typeof(Brush), typeof(StorageDonut),
        new FrameworkPropertyMetadata(Brushes.DimGray, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ThicknessProperty = DependencyProperty.Register(
        nameof(Thickness), typeof(double), typeof(StorageDonut),
        new FrameworkPropertyMetadata(18d, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty GapDegreesProperty = DependencyProperty.Register(
        nameof(GapDegrees), typeof(double), typeof(StorageDonut),
        new FrameworkPropertyMetadata(2.4d, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty RevealProperty = DependencyProperty.Register(
        nameof(Reveal), typeof(double), typeof(StorageDonut),
        new FrameworkPropertyMetadata(1d, FrameworkPropertyMetadataOptions.AffectsRender));

    public IEnumerable<DonutSlice>? Segments
    {
        get => (IEnumerable<DonutSlice>?)GetValue(SegmentsProperty);
        set => SetValue(SegmentsProperty, value);
    }

    public Brush TrackBrush
    {
        get => (Brush)GetValue(TrackBrushProperty);
        set => SetValue(TrackBrushProperty, value);
    }

    public double Thickness
    {
        get => (double)GetValue(ThicknessProperty);
        set => SetValue(ThicknessProperty, value);
    }

    public double GapDegrees
    {
        get => (double)GetValue(GapDegreesProperty);
        set => SetValue(GapDegreesProperty, value);
    }

    public double Reveal
    {
        get => (double)GetValue(RevealProperty);
        set => SetValue(RevealProperty, value);
    }

    public StorageDonut()
    {
        Loaded += (_, _) => Animate();
        IsVisibleChanged += (_, e) =>
        {
            if (e.NewValue is true) Animate();
        };
    }

    private static void OnSegmentsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is StorageDonut donut && donut.IsLoaded) donut.Animate();
    }

    private void Animate()
    {
        BeginAnimation(RevealProperty, null);
        var animation = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(650))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        BeginAnimation(RevealProperty, animation);
    }

    protected override void OnRender(DrawingContext dc)
    {
        var width = ActualWidth;
        var height = ActualHeight;
        if (width <= 4 || height <= 4) return;

        var thickness = Math.Max(2, Thickness);
        var radius = Math.Min(width, height) / 2 - thickness / 2 - 2;
        if (radius <= 0) return;
        var center = new Point(width / 2, height / 2);
        var trackPen = new Pen(TrackBrush, thickness);
        dc.DrawEllipse(null, trackPen, center, radius, radius);

        var segments = Segments?.Where(s => s is { Fraction: > 0 }).ToList();
        if (segments is null || segments.Count == 0) return;

        var total = segments.Sum(s => s.Fraction);
        if (total <= 0) return;

        // Fractions are absolute shares of the ring. Only overdraw is normalised,
        // so one 53% slice stays a 53% arc instead of becoming a full circle.
        var scale = total > 1 ? 1 / total : 1;
        var reveal = Math.Clamp(Reveal, 0, 1);
        var start = -90d;
        var gap = Math.Clamp(GapDegrees, 0, 12);
        foreach (var slice in segments)
        {
            var sweep = slice.Fraction * scale * 360d * reveal;
            if (sweep <= 0.05) continue;
            var drawSweep = Math.Max(0.05, sweep - (segments.Count > 1 ? gap : 0));
            var pen = new Pen(slice.Fill, thickness)
            {
                StartLineCap = PenLineCap.Flat,
                EndLineCap = PenLineCap.Flat
            };
            pen.Freeze();
            if (drawSweep >= 359.5)
                dc.DrawEllipse(null, pen, center, radius, radius);
            else
                dc.DrawGeometry(null, pen, Arc(center, radius, start, drawSweep));
            start += sweep;
        }
    }

    private static Geometry Arc(Point center, double radius, double startDegrees, double sweepDegrees)
    {
        var start = PointOn(center, radius, startDegrees);
        var end = PointOn(center, radius, startDegrees + sweepDegrees);
        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            ctx.BeginFigure(start, isFilled: false, isClosed: false);
            ctx.ArcTo(
                end,
                new Size(radius, radius),
                0,
                sweepDegrees > 180,
                SweepDirection.Clockwise,
                isStroked: true,
                isSmoothJoin: false);
        }
        geometry.Freeze();
        return geometry;
    }

    private static Point PointOn(Point center, double radius, double angleDegrees)
    {
        var radians = angleDegrees * Math.PI / 180d;
        return new Point(center.X + radius * Math.Cos(radians), center.Y + radius * Math.Sin(radians));
    }
}

/// <summary>Small indeterminate arc used while a scan or inspection is running.</summary>
public sealed class LoadingSpinner : FrameworkElement
{
    private readonly RotateTransform _rotate = new();

    public static readonly DependencyProperty ForegroundProperty = DependencyProperty.Register(
        nameof(Foreground), typeof(Brush), typeof(LoadingSpinner),
        new FrameworkPropertyMetadata(Brushes.MediumSpringGreen, FrameworkPropertyMetadataOptions.AffectsRender));

    public Brush Foreground
    {
        get => (Brush)GetValue(ForegroundProperty);
        set => SetValue(ForegroundProperty, value);
    }

    public LoadingSpinner()
    {
        RenderTransformOrigin = new Point(0.5, 0.5);
        RenderTransform = _rotate;
        Loaded += (_, _) => Start();
        Unloaded += (_, _) => _rotate.BeginAnimation(RotateTransform.AngleProperty, null);
    }

    private void Start()
    {
        var animation = new DoubleAnimation(0, 360, TimeSpan.FromMilliseconds(900))
        {
            RepeatBehavior = RepeatBehavior.Forever
        };
        _rotate.BeginAnimation(RotateTransform.AngleProperty, animation);
    }

    protected override void OnRender(DrawingContext dc)
    {
        var size = Math.Min(ActualWidth, ActualHeight);
        if (size <= 4) return;
        var thickness = Math.Max(1.5, size / 9);
        var radius = size / 2 - thickness / 2 - 1;
        var center = new Point(ActualWidth / 2, ActualHeight / 2);
        var pen = new Pen(Foreground, thickness)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round
        };
        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            var start = new Point(center.X, center.Y - radius);
            var end = new Point(center.X + radius, center.Y);
            ctx.BeginFigure(start, false, false);
            ctx.ArcTo(end, new Size(radius, radius), 0, false, SweepDirection.Clockwise, true, false);
        }
        geometry.Freeze();
        dc.DrawGeometry(null, pen, geometry);
    }
}
