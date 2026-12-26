using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using AntigravityQuotaBattery.Models;
using AntigravityQuotaBattery.Services;
using WpfMouseEventArgs = System.Windows.Input.MouseEventArgs;

namespace AntigravityQuotaBattery;

public partial class BatteryPillWindow : Window
{
    private static readonly SolidColorBrush LightBg = Freeze("#FFFFFF");
    private static readonly SolidColorBrush LightHoverBg = Freeze("#F3F4F6");
    private static readonly SolidColorBrush LightBorder = Freeze("#E5E7EB");
    private static readonly SolidColorBrush LightText = Freeze("#202124");
    private static readonly SolidColorBrush LightMuted = Freeze("#5F6368");

    private static readonly SolidColorBrush DarkBg = Freeze("#202124");
    private static readonly SolidColorBrush DarkHoverBg = Freeze("#2D2F34");
    private static readonly SolidColorBrush DarkBorder = Freeze("#3C4043");
    private static readonly SolidColorBrush DarkText = Freeze("#E8EAED");
    private static readonly SolidColorBrush DarkMuted = Freeze("#9AA0A6");
    private static readonly SolidColorBrush LightScrim = Freeze("#59000000");
    private static readonly SolidColorBrush DarkScrim = Freeze("#66000000");

    private bool _isDark;
    private bool _isHovered;
    private bool _isMouseDown;
    private bool _isDragging;
    private bool _isPositionLocked;
    private bool _isDimmed;
    private bool _showShortLabels;
    private PillCompactLevel _compactLevel = PillCompactLevel.NoLabels;
    private QuotaSnapshot? _lastSnapshot;
    private string? _lastTrackedGroupId;
    private Win32Interop.POINT _dragStartCursor;
    private double _dragStartOffsetRight;
    private double _dragStartOffsetBottom;

    public event Action? PillClicked;
    public event Action<double, double>? DragCompleted;
    public event Action<System.Windows.Point>? RightClicked;

    public IntPtr Hwnd { get; private set; }
    public bool IsDragging => _isDragging;
    public bool IsDimmed => _isDimmed;
    public PillCompactLevel CurrentCompactLevel => _compactLevel;

    private readonly Func<(double OffsetRight, double OffsetBottom)> _getCurrentOffsets;
    private readonly Func<double> _getCurrentDpiScale;
    private readonly Action<double, double> _applyPreviewOffsets;

    public BatteryPillWindow(
        Func<(double OffsetRight, double OffsetBottom)> getCurrentOffsets,
        Func<double> getCurrentDpiScale,
        Action<double, double> applyPreviewOffsets)
    {
        _getCurrentOffsets = getCurrentOffsets;
        _getCurrentDpiScale = getCurrentDpiScale;
        _applyPreviewOffsets = applyPreviewOffsets;

        InitializeComponent();
        SourceInitialized += (_, _) =>
        {
            Hwnd = new WindowInteropHelper(this).Handle;
            Win32Interop.ApplyToolWindowStyle(Hwnd, noActivate: true);
            Win32Interop.SetClickThrough(Hwnd, _isDimmed);
        };
    }

    public void SetDimmed(bool dimmed)
    {
        if (_isDimmed == dimmed && DimScrim.Visibility == (dimmed ? Visibility.Visible : Visibility.Collapsed))
            return;

        _isDimmed = dimmed;
        DimScrim.Background = _isDark ? DarkScrim : LightScrim;
        DimScrim.Visibility = dimmed ? Visibility.Visible : Visibility.Collapsed;
        System.Windows.Controls.ToolTipService.SetIsEnabled(this, !dimmed);

        if (dimmed)
        {
            _isHovered = false;
            PillBorder.Background = _isDark ? DarkBg : LightBg;
        }

        if (Hwnd != IntPtr.Zero)
            Win32Interop.SetClickThrough(Hwnd, dimmed);
    }

    public static PillCompactLevel ComputeCompactLevel(
        double availableWidthDip,
        bool wantShortLabels,
        PillCompactLevel currentLevel)
    {
        // Apply 6 DIP hysteresis to avoid rapid flicker right on boundary widths.
        if (wantShortLabels)
        {
            var fullMin = currentLevel == PillCompactLevel.FullWithLabels ? 182.0 : 188.0;
            if (availableWidthDip >= fullMin)
                return PillCompactLevel.FullWithLabels;
        }

        var noLabelMin = currentLevel <= PillCompactLevel.NoLabels ? 146.0 : 152.0;
        if (availableWidthDip >= noLabelMin)
            return PillCompactLevel.NoLabels;

        var twoBatMin = currentLevel <= PillCompactLevel.BatteriesOnly ? 76.0 : 82.0;
        if (availableWidthDip >= twoBatMin)
            return PillCompactLevel.BatteriesOnly;

        return PillCompactLevel.FiveHourBatteryOnly;
    }

    public bool ApplyCompactLevel(PillCompactLevel level)
    {
        var changed = _compactLevel != level;
        _compactLevel = level;
        ApplyCompactVisuals();
        return changed;
    }

    private void ApplyCompactVisuals()
    {
        switch (_compactLevel)
        {
            case PillCompactLevel.FullWithLabels:
                PillBorder.Padding = new Thickness(8, 4, 8, 4);
                FiveHourLabel.Visibility = Visibility.Visible;
                WeeklyLabel.Visibility = Visibility.Visible;
                FiveHourPercentText.Visibility = Visibility.Visible;
                WeeklyPercentText.Visibility = Visibility.Visible;
                Divider.Visibility = Visibility.Visible;
                WeeklyBattery.Visibility = Visibility.Visible;
                break;

            case PillCompactLevel.NoLabels:
                PillBorder.Padding = new Thickness(8, 4, 8, 4);
                FiveHourLabel.Visibility = Visibility.Collapsed;
                WeeklyLabel.Visibility = Visibility.Collapsed;
                FiveHourPercentText.Visibility = Visibility.Visible;
                WeeklyPercentText.Visibility = Visibility.Visible;
                Divider.Visibility = Visibility.Visible;
                WeeklyBattery.Visibility = Visibility.Visible;
                break;

            case PillCompactLevel.BatteriesOnly:
                PillBorder.Padding = new Thickness(7, 4, 7, 4);
                FiveHourLabel.Visibility = Visibility.Collapsed;
                WeeklyLabel.Visibility = Visibility.Collapsed;
                FiveHourPercentText.Visibility = Visibility.Collapsed;
                WeeklyPercentText.Visibility = Visibility.Collapsed;
                Divider.Visibility = Visibility.Visible;
                WeeklyBattery.Visibility = Visibility.Visible;
                break;

            case PillCompactLevel.FiveHourBatteryOnly:
                PillBorder.Padding = new Thickness(6, 4, 6, 4);
                FiveHourLabel.Visibility = Visibility.Collapsed;
                WeeklyLabel.Visibility = Visibility.Collapsed;
                FiveHourPercentText.Visibility = Visibility.Collapsed;
                WeeklyPercentText.Visibility = Visibility.Collapsed;
                Divider.Visibility = Visibility.Collapsed;
                WeeklyBattery.Visibility = Visibility.Collapsed;
                break;
        }
    }

    public void ApplyTheme(bool isDark, bool showShortLabels, bool isPositionLocked)
    {
        _isDark = isDark;
        _showShortLabels = showShortLabels;
        _isPositionLocked = isPositionLocked;

        if (!showShortLabels && _compactLevel == PillCompactLevel.FullWithLabels)
            _compactLevel = PillCompactLevel.NoLabels;

        ApplyCompactVisuals();

        FiveHourBattery.IsDark = isDark;
        WeeklyBattery.IsDark = isDark;

        PillBorder.BorderBrush = isDark ? DarkBorder : LightBorder;
        PillBorder.Background = _isHovered
            ? (isDark ? DarkHoverBg : LightHoverBg)
            : (isDark ? DarkBg : LightBg);

        FiveHourPercentText.Foreground = isDark ? DarkText : LightText;
        WeeklyPercentText.Foreground = isDark ? DarkText : LightText;
        FiveHourLabel.Foreground = isDark ? DarkMuted : LightMuted;
        WeeklyLabel.Foreground = isDark ? DarkMuted : LightMuted;
        Divider.Background = isDark ? DarkBorder : LightBorder;
        DimScrim.Background = isDark ? DarkScrim : LightScrim;

        if (_lastSnapshot != null)
            UpdateToolTip(_lastSnapshot, _lastTrackedGroupId);
    }

    public void UpdateSnapshot(QuotaSnapshot snapshot, string? trackedGroupId)
    {
        _lastSnapshot = snapshot;
        _lastTrackedGroupId = trackedGroupId;

        var group = snapshot.ResolveTrackedGroup(trackedGroupId);
        var fiveHour = group?.FiveHour;
        var weekly = group?.Weekly;

        FiveHourPercentText.Text = fiveHour?.PillPercentText ?? "--%";
        FiveHourBattery.Percent = fiveHour?.RemainingPercent;

        WeeklyPercentText.Text = weekly?.PillPercentText ?? "--%";
        WeeklyBattery.Percent = weekly?.RemainingPercent;

        UpdateToolTip(snapshot, trackedGroupId);
    }

    private void UpdateToolTip(QuotaSnapshot snapshot, string? trackedGroupId)
    {
        var hint = _isPositionLocked ? "点击查看详情 · 位置已锁定" : "点击查看详情 · 拖动调整位置";
        var group = snapshot.ResolveTrackedGroup(trackedGroupId);
        var fiveHour = group?.FiveHour;
        var weekly = group?.Weekly;

        if (snapshot.NeedsLogin)
        {
            ToolTip = $"未登录 agy CLI — 点击打开详情并登录\n{hint}";
        }
        else if (snapshot.AgyMissing)
        {
            ToolTip = $"未检测到 agy CLI — 点击查看详情\n{hint}";
        }
        else if (!snapshot.Success && group == null)
        {
            ToolTip = $"{snapshot.ErrorMessage ?? "获取额度失败"}\n{hint}";
        }
        else
        {
            var groupName = group?.DisplayName ?? "当前模型";
            var fhText = fiveHour != null
                ? $"5h 剩余 {fiveHour.PillPercentText}" + (string.IsNullOrEmpty(fiveHour.FormatResetCountdown()) ? "" : $" ({fiveHour.FormatResetCountdown()})")
                : "5h 暂无数据";
            var wkText = weekly != null
                ? $"周 剩余 {weekly.PillPercentText}" + (string.IsNullOrEmpty(weekly.FormatResetCountdown()) ? "" : $" ({weekly.FormatResetCountdown()})")
                : "周 暂无数据";
            ToolTip = $"{groupName}\n{fhText}\n{wkText}\n{hint}";
        }
    }

    private void PillBorder_MouseEnter(object sender, WpfMouseEventArgs e)
    {
        if (_isDimmed)
            return;
        _isHovered = true;
        PillBorder.Background = _isDark ? DarkHoverBg : LightHoverBg;
    }

    private void PillBorder_MouseLeave(object sender, WpfMouseEventArgs e)
    {
        _isHovered = false;
        PillBorder.Background = _isDark ? DarkBg : LightBg;
    }

    private void PillBorder_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_isDimmed)
            return;
        _isMouseDown = true;
        _isDragging = false;
        Win32Interop.GetCursorPos(out _dragStartCursor);
        var (or, ob) = _getCurrentOffsets();
        _dragStartOffsetRight = or;
        _dragStartOffsetBottom = ob;
        PillBorder.CaptureMouse();
        e.Handled = true;
    }

    private void PillBorder_MouseMove(object sender, WpfMouseEventArgs e)
    {
        if (!_isMouseDown || _isPositionLocked)
            return;

        Win32Interop.GetCursorPos(out var cur);
        var dx = cur.X - _dragStartCursor.X;
        var dy = cur.Y - _dragStartCursor.Y;

        if (!_isDragging && (Math.Abs(dx) >= 4 || Math.Abs(dy) >= 4))
            _isDragging = true;

        if (_isDragging)
        {
            var scale = Math.Max(0.5, _getCurrentDpiScale());
            var newOffsetRight = _dragStartOffsetRight - dx / scale;
            var newOffsetBottom = _dragStartOffsetBottom - dy / scale;
            _applyPreviewOffsets(newOffsetRight, newOffsetBottom);
        }
    }

    private void PillBorder_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isMouseDown)
            return;

        _isMouseDown = false;
        PillBorder.ReleaseMouseCapture();

        if (_isDragging)
        {
            _isDragging = false;
            var (or, ob) = _getCurrentOffsets();
            DragCompleted?.Invoke(or, ob);
        }
        else
        {
            PillClicked?.Invoke();
        }

        e.Handled = true;
    }

    private void PillBorder_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        Win32Interop.GetCursorPos(out var pt);
        RightClicked?.Invoke(new System.Windows.Point(pt.X, pt.Y));
        e.Handled = true;
    }

    private static SolidColorBrush Freeze(string hex)
    {
        var brush = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
        brush.Freeze();
        return brush;
    }
}
