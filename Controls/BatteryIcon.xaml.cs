using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace AntigravityQuotaBattery.Controls;

public partial class BatteryIcon : System.Windows.Controls.UserControl
{
    private const double MaxInnerWidth = 15.6;

    private static readonly SolidColorBrush LightBorder = Freeze("#9AA0A6");
    private static readonly SolidColorBrush LightTrack = Freeze("#F3F4F6");
    private static readonly SolidColorBrush DarkBorder = Freeze("#6B7280");
    private static readonly SolidColorBrush DarkTrack = Freeze("#2A2D32");

    private static readonly SolidColorBrush GreenFill = Freeze("#34A853");
    private static readonly SolidColorBrush AmberFill = Freeze("#F59E0B");
    private static readonly SolidColorBrush RedFill = Freeze("#EF4444");
    private static readonly SolidColorBrush UnknownFill = Freeze("#BDBDBD");

    public static readonly DependencyProperty PercentProperty =
        DependencyProperty.Register(
            nameof(Percent),
            typeof(double?),
            typeof(BatteryIcon),
            new PropertyMetadata(null, OnVisualPropertyChanged));

    public static readonly DependencyProperty IsDarkProperty =
        DependencyProperty.Register(
            nameof(IsDark),
            typeof(bool),
            typeof(BatteryIcon),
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

    public BatteryIcon()
    {
        InitializeComponent();
        UpdateVisual();
    }

    private static void OnVisualPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is BatteryIcon icon)
            icon.UpdateVisual();
    }

    private void UpdateVisual()
    {
        BodyBorder.BorderBrush = IsDark ? DarkBorder : LightBorder;
        BodyBorder.Background = IsDark ? DarkTrack : LightTrack;
        CapBorder.Background = IsDark ? DarkBorder : LightBorder;

        if (!Percent.HasValue)
        {
            FillBar.Width = 0;
            FillBar.Background = UnknownFill;
            return;
        }

        var clamped = Math.Clamp(Percent.Value, 0, 100);
        FillBar.Width = clamped <= 0
            ? 0
            : Math.Max(1.6, MaxInnerWidth * clamped / 100.0);

        FillBar.Background = clamped >= 50
            ? GreenFill
            : clamped >= 20
                ? AmberFill
                : RedFill;
    }

    private static SolidColorBrush Freeze(string hex)
    {
        var brush = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
        brush.Freeze();
        return brush;
    }
}
