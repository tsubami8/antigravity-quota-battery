using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using WpfPoint = System.Windows.Point;
using WpfSize = System.Windows.Size;

namespace AntigravityQuotaBattery.Controls;

public partial class RingProgressIcon : System.Windows.Controls.UserControl
{
    private const double Center = 8.0;
    private const double Radius = 6.75 - 0.95; // visual center of 13.5px ellipse minus half stroke

    private static readonly SolidColorBrush LightTrack = Freeze("#E5E7EB");
    private static readonly SolidColorBrush DarkTrack = Freeze("#374151");
    private static readonly SolidColorBrush GreenStroke = Freeze("#3D8B40");
    private static readonly SolidColorBrush AmberStroke = Freeze("#D97706");
    private static readonly SolidColorBrush RedStroke = Freeze("#DC2626");
    private static readonly SolidColorBrush UnknownStroke = Freeze("#9CA3AF");

    public static readonly DependencyProperty PercentProperty =
        DependencyProperty.Register(
            nameof(Percent),
            typeof(double?),
            typeof(RingProgressIcon),
            new PropertyMetadata(null, OnVisualPropertyChanged));

    public static readonly DependencyProperty IsDarkProperty =
        DependencyProperty.Register(
            nameof(IsDark),
            typeof(bool),
            typeof(RingProgressIcon),
            new PropertyMetadata(false, OnVisualPropertyChanged));

    public double? Percent
    {
        get => (double?)GetValue(PercentProperty);
        set => SetValue(PercentProperty, value);
    }

    public bool IsDark
    {
        get => (bool)GetValue(IsDarkProperty);
        set => SetValue(IsDarkProperty, value);
    }

    public RingProgressIcon()
    {
        InitializeComponent();
        UpdateVisual();
    }

    private static void OnVisualPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is RingProgressIcon ring)
            ring.UpdateVisual();
    }

    private void UpdateVisual()
    {
        TrackRing.Stroke = IsDark ? DarkTrack : LightTrack;

        if (!Percent.HasValue)
        {
            FullRing.Visibility = Visibility.Collapsed;
            ArcPath.Data = null;
            ArcPath.Stroke = UnknownStroke;
            return;
        }

        var clamped = Math.Clamp(Percent.Value, 0, 100);
        var stroke = clamped >= 50
            ? GreenStroke
            : clamped >= 20
                ? AmberStroke
                : RedStroke;

        FullRing.Stroke = stroke;
        ArcPath.Stroke = stroke;

        if (clamped >= 99.5)
        {
            FullRing.Visibility = Visibility.Visible;
            ArcPath.Data = null;
            return;
        }

        FullRing.Visibility = Visibility.Collapsed;

        if (clamped <= 0.1)
        {
            ArcPath.Data = null;
            return;
        }

        // Exact radius matching the 13.5px outer Ellipse whose stroke center is (13.5 - 1.9)/2 = 5.8
        const double r = 5.8;
        var angleDeg = clamped / 100.0 * 360.0;
        var angleRad = (angleDeg - 90.0) * Math.PI / 180.0;

        var startPoint = new WpfPoint(Center, Center - r);
        var endPoint = new WpfPoint(Center + r * Math.Cos(angleRad), Center + r * Math.Sin(angleRad));
        var isLargeArc = angleDeg > 180.0;

        var figure = new PathFigure
        {
            StartPoint = startPoint,
            IsClosed = false,
            IsFilled = false
        };
        figure.Segments.Add(new ArcSegment
        {
            Point = endPoint,
            Size = new WpfSize(r, r),
            SweepDirection = SweepDirection.Clockwise,
            IsLargeArc = isLargeArc
        });

        var geometry = new PathGeometry();
        geometry.Figures.Add(figure);
        geometry.Freeze();
        ArcPath.Data = geometry;
    }

    private static SolidColorBrush Freeze(string hex)
    {
        var brush = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
        brush.Freeze();
        return brush;
    }
}
