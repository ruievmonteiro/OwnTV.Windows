using System.Windows;
using Point = System.Windows.Point;
using Size = System.Windows.Size;
using System.Windows.Media;
using System.Windows.Shapes;

namespace OwnTV.Desktop.App.Theming;

/// <summary>
/// WPF equivalent of OwnTV_Mobile `SquircleShape`.
/// The Compose original uses AndroidX `RoundedPolygon` with `CornerRounding(smoothing)` for continuous
/// curvature. WPF `CornerRadius` cannot do that, so this shape emits a rounded-rectangle `StreamGeometry`
/// with smoothed corner spread; use it where `Squircle` matters instead of relying on `Border.CornerRadius`.
/// </summary>
public sealed class SquircleShape : Shape
{
    public static readonly DependencyProperty CornerProperty =
        DependencyProperty.Register(nameof(Corner), typeof(double), typeof(SquircleShape),
            new FrameworkPropertyMetadata(16.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty SmoothingProperty =
        DependencyProperty.Register(nameof(Smoothing), typeof(double), typeof(SquircleShape),
            new FrameworkPropertyMetadata(0.6, FrameworkPropertyMetadataOptions.AffectsRender));

    public double Corner
    {
        get => (double)GetValue(CornerProperty);
        set => SetValue(CornerProperty, value);
    }

    public double Smoothing
    {
        get => (double)GetValue(SmoothingProperty);
        set => SetValue(SmoothingProperty, value);
    }

    protected override Geometry DefiningGeometry
    {
        get
        {
            var w = Math.Max(0, RenderSize.Width);
            var h = Math.Max(0, RenderSize.Height);
            if (!double.IsFinite(w) || !double.IsFinite(h) || w <= 0 || h <= 0)
            {
                return Geometry.Empty;
            }

            var smoothing = Math.Clamp(Smoothing, 0, 1);
            var radius = Math.Min(Corner, Math.Min(w, h) / 2 / (1 + smoothing));
            if (radius < 0.5)
            {
                return new RectangleGeometry(new Rect(0, 0, w, h));
            }

            // Spread the curve along the edge by `smoothing`, as AndroidX `CornerRounding` does,
            // while keeping a valid WPF arc. This is a WPF approximation of continuous curvature.
            var k = radius * (1 + smoothing * 0.35);
            k = Math.Min(k, Math.Min(w, h) / 2);

            var fig = new PathFigure { StartPoint = new Point(k, 0), IsClosed = true };
            fig.Segments.Add(new LineSegment(new Point(w - k, 0), true));
            fig.Segments.Add(new ArcSegment(new Point(w, k), new Size(k, k), 0, false, SweepDirection.Clockwise, true));
            fig.Segments.Add(new LineSegment(new Point(w, h - k), true));
            fig.Segments.Add(new ArcSegment(new Point(w - k, h), new Size(k, k), 0, false, SweepDirection.Clockwise, true));
            fig.Segments.Add(new LineSegment(new Point(k, h), true));
            fig.Segments.Add(new ArcSegment(new Point(0, h - k), new Size(k, k), 0, false, SweepDirection.Clockwise, true));
            fig.Segments.Add(new LineSegment(new Point(0, k), true));
            fig.Segments.Add(new ArcSegment(new Point(k, 0), new Size(k, k), 0, false, SweepDirection.Clockwise, true));

            var geo = new PathGeometry();
            geo.Figures.Add(fig);
            return geo;
        }
    }
}
