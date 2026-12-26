using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using AntigravityQuotaBattery.Controls;
using AntigravityQuotaBattery.Models;
using AntigravityQuotaBattery.Services;
using WpfButton = System.Windows.Controls.Button;
using WpfCursors = System.Windows.Input.Cursors;
using WpfFontFamily = System.Windows.Media.FontFamily;
using WpfOrientation = System.Windows.Controls.Orientation;

namespace AntigravityQuotaBattery;

public partial class QuotaPopoverWindow : Window
{
    private static readonly WpfFontFamily UiFont = new("Segoe UI Variable Text, Segoe UI, Microsoft YaHei UI");

    private static readonly SolidColorBrush LightCardBg = Freeze("#FFFFFF");
    private static readonly SolidColorBrush LightCardBorder = Freeze("#E5E7EB");
    private static readonly SolidColorBrush LightFooterBorder = Freeze("#F1F3F4");
    private static readonly SolidColorBrush LightPrimary = Freeze("#202124");
    private static readonly SolidColorBrush LightMuted = Freeze("#5F6368");
    private static readonly SolidColorBrush LightSubtle = Freeze("#70757A");
    private static readonly SolidColorBrush LightBadgeBg = Freeze("#E8F5E9");
    private static readonly SolidColorBrush LightBadgeFg = Freeze("#2E7D32");
    private static readonly SolidColorBrush LightWarnBg = Freeze("#FEF3C7");
    private static readonly SolidColorBrush LightWarnBorder = Freeze("#FDE68A");
    private static readonly SolidColorBrush LightWarnText = Freeze("#92400E");

    private static readonly SolidColorBrush DarkCardBg = Freeze("#202124");
    private static readonly SolidColorBrush DarkCardBorder = Freeze("#3C4043");
    private static readonly SolidColorBrush DarkFooterBorder = Freeze("#303134");
    private static readonly SolidColorBrush DarkPrimary = Freeze("#E8EAED");
    private static readonly SolidColorBrush DarkMuted = Freeze("#9AA0A6");
    private static readonly SolidColorBrush DarkSubtle = Freeze("#9AA0A6");
    private static readonly SolidColorBrush DarkBadgeBg = Freeze("#1E3A24");
    private static readonly SolidColorBrush DarkBadgeFg = Freeze("#81C995");
    private static readonly SolidColorBrush DarkWarnBg = Freeze("#3B2E10");
    private static readonly SolidColorBrush DarkWarnBorder = Freeze("#6B4E16");
    private static readonly SolidColorBrush DarkWarnText = Freeze("#FCD34D");

    private bool _isDark;
    private bool _showShortLabels;
    private QuotaSnapshot? _lastSnapshot;
    private string _trackedGroupId = string.Empty;

    public IntPtr Hwnd { get; private set; }
    public DateTime LastClosedUtc { get; private set; } = DateTime.MinValue;

    public event Action? RefreshRequested;
    public event Action? LoginRequested;
    public event Action? ThemeToggleRequested;
    public event Action? LabelsToggleRequested;
    public event Action? DefaultPositionRequested;
    public event Action? LockToggleRequested;
    public event Action<string>? GroupSelected;

    public QuotaPopoverWindow()
    {
        InitializeComponent();
        SourceInitialized += (_, _) =>
        {
            Hwnd = new WindowInteropHelper(this).Handle;
            Win32Interop.ApplyToolWindowStyle(Hwnd, noActivate: false);
        };
    }

    public void ApplyTheme(bool isDark, bool showShortLabels, bool isLocked, bool isAutoPosition)
    {
        _isDark = isDark;
        _showShortLabels = showShortLabels;

        CardBorder.Background = isDark ? DarkCardBg : LightCardBg;
        CardBorder.BorderBrush = isDark ? DarkCardBorder : LightCardBorder;
        FooterBorder.BorderBrush = isDark ? DarkFooterBorder : LightFooterBorder;

        var muted = isDark ? DarkMuted : LightMuted;
        var accent = isDark ? DarkBadgeFg : LightBadgeFg;
        TitleText.Foreground = muted;
        UpdatedText.Foreground = muted;
        RefreshButton.Foreground = muted;
        DefaultPosButton.Foreground = isAutoPosition ? accent : muted;
        DefaultPosButton.FontWeight = isAutoPosition ? FontWeights.SemiBold : FontWeights.Normal;
        LockPosButton.Foreground = isLocked ? accent : muted;
        LockPosButton.FontWeight = isLocked ? FontWeights.SemiBold : FontWeights.Normal;
        LockPosButton.Content = isLocked ? "已锁定" : "锁定位置";
        LabelsToggleButton.Foreground = showShortLabels ? accent : muted;
        LabelsToggleButton.Content = showShortLabels ? "隐藏标签" : "5h/周标签";
        ThemeToggleButton.Foreground = muted;
        ThemeToggleButton.Content = isDark ? "浅色" : "深色";
        LoadingText.Foreground = muted;

        StatusBanner.Background = isDark ? DarkWarnBg : LightWarnBg;
        StatusBanner.BorderBrush = isDark ? DarkWarnBorder : LightWarnBorder;
        StatusMessageText.Foreground = isDark ? DarkWarnText : LightWarnText;

        if (_lastSnapshot != null)
            RenderSnapshot(_lastSnapshot, _trackedGroupId);
    }

    public void SetRefreshing(bool isRefreshing)
    {
        RefreshButton.IsEnabled = !isRefreshing;
        RefreshButton.Content = isRefreshing ? "刷新中..." : "刷新";
    }

    public void RenderSnapshot(QuotaSnapshot snapshot, string trackedGroupId)
    {
        _lastSnapshot = snapshot;
        _trackedGroupId = trackedGroupId;

        var elapsed = DateTimeOffset.Now - snapshot.FetchedAt;
        UpdatedText.Text = elapsed.TotalSeconds < 60
            ? "刚刚更新"
            : snapshot.FetchedAt.LocalDateTime.ToString("HH:mm");

        // Status banner
        if (snapshot.NeedsLogin || snapshot.AgyMissing || (!snapshot.Success && snapshot.Groups.Count == 0))
        {
            StatusBanner.Visibility = Visibility.Visible;
            StatusMessageText.Text = snapshot.ErrorMessage ?? "无法获取额度数据。";
            LoginButton.Visibility = snapshot.NeedsLogin ? Visibility.Visible : Visibility.Collapsed;
        }
        else if (!snapshot.Success && !string.IsNullOrWhiteSpace(snapshot.ErrorMessage))
        {
            StatusBanner.Visibility = Visibility.Visible;
            StatusMessageText.Text = $"刷新失败，显示上次数据：{snapshot.ErrorMessage}";
            LoginButton.Visibility = Visibility.Collapsed;
        }
        else
        {
            StatusBanner.Visibility = Visibility.Collapsed;
        }

        LoadingText.Visibility = Visibility.Collapsed;
        GroupsPanel.Children.Clear();

        var activeGroup = snapshot.ResolveTrackedGroup(trackedGroupId);
        var primary = _isDark ? DarkPrimary : LightPrimary;
        var subtle = _isDark ? DarkSubtle : LightSubtle;

        for (var i = 0; i < snapshot.Groups.Count; i++)
        {
            var group = snapshot.Groups[i];
            var isTracked = activeGroup != null && string.Equals(group.Id, activeGroup.Id, StringComparison.OrdinalIgnoreCase);

            var groupContainer = new StackPanel
            {
                Margin = new Thickness(0, i == 0 ? 0 : 12, 0, 0)
            };

            // Group header row (clickable to track this group on the two batteries)
            var headerGrid = new Grid { Margin = new Thickness(0, 0, 0, 6) };
            var headerBtn = new WpfButton
            {
                Background = System.Windows.Media.Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(0),
                HorizontalContentAlignment = System.Windows.HorizontalAlignment.Left,
                Cursor = WpfCursors.Hand,
                ToolTip = isTracked ? "当前电池正在追踪此模型组" : "点击将电池切换为追踪此模型组"
            };

            var headerContent = new StackPanel { Orientation = WpfOrientation.Horizontal };
            headerContent.Children.Add(new TextBlock
            {
                Text = group.DisplayName,
                FontSize = 13.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = primary,
                FontFamily = UiFont,
                VerticalAlignment = VerticalAlignment.Center
            });

            if (isTracked && snapshot.Groups.Count > 1)
            {
                headerContent.Children.Add(new Border
                {
                    Background = _isDark ? DarkBadgeBg : LightBadgeBg,
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(5, 1, 5, 1),
                    Margin = new Thickness(7, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = new TextBlock
                    {
                        Text = "电池显示中",
                        FontSize = 10,
                        Foreground = _isDark ? DarkBadgeFg : LightBadgeFg,
                        FontFamily = UiFont
                    }
                });
            }

            headerBtn.Content = headerContent;
            var capturedId = group.Id;
            headerBtn.Click += (_, _) => GroupSelected?.Invoke(capturedId);
            headerGrid.Children.Add(headerBtn);
            groupContainer.Children.Add(headerGrid);

            var buckets = group.OrderedBuckets.ToList();
            for (var j = 0; j < buckets.Count; j++)
            {
                var bucket = buckets[j];
                var row = new Grid
                {
                    Margin = new Thickness(0, j == 0 ? 0 : 10, 0, 0)
                };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var leftStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                leftStack.Children.Add(new TextBlock
                {
                    Text = bucket.Label,
                    FontSize = 12.5,
                    Foreground = subtle,
                    FontFamily = UiFont
                });

                var countdown = bucket.FormatResetCountdown();
                if (!string.IsNullOrEmpty(countdown))
                {
                    leftStack.Children.Add(new TextBlock
                    {
                        Text = countdown,
                        FontSize = 12,
                        Foreground = subtle,
                        Margin = new Thickness(0, 2, 0, 0),
                        FontFamily = UiFont
                    });
                }

                Grid.SetColumn(leftStack, 0);
                row.Children.Add(leftStack);

                var rightStack = new StackPanel
                {
                    Orientation = WpfOrientation.Horizontal,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(12, 0, 0, 0)
                };
                rightStack.Children.Add(new TextBlock
                {
                    Text = bucket.RemainingText,
                    FontSize = 12.5,
                    Foreground = primary,
                    FontFamily = UiFont,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 8, 0)
                });
                rightStack.Children.Add(new RingProgressIcon
                {
                    Percent = bucket.RemainingPercent,
                    IsDark = _isDark,
                    VerticalAlignment = VerticalAlignment.Center
                });

                Grid.SetColumn(rightStack, 1);
                row.Children.Add(rightStack);

                groupContainer.Children.Add(row);
            }

            GroupsPanel.Children.Add(groupContainer);
        }
    }

    public void PositionAbovePill(IntPtr pillHwnd, double dpiScale)
    {
        if (pillHwnd == IntPtr.Zero || !Win32Interop.GetWindowRect(pillHwnd, out var pillRect))
            return;

        UpdateLayout();
        var scale = dpiScale > 0.5 ? dpiScale : Win32Interop.GetDpiScale(pillHwnd);
        var shadowPadPx = (int)Math.Round(14 * scale);
        var widthPx = (int)Math.Round(ActualWidth * scale);
        var heightPx = (int)Math.Round(ActualHeight * scale);
        var gapPx = (int)Math.Round(6 * scale);

        if (widthPx <= 0 || heightPx <= 0)
            return;

        // Right-align card edge with the pill's right edge, slightly above it.
        var x = pillRect.Right - widthPx + shadowPadPx;
        var y = pillRect.Top - heightPx + shadowPadPx - gapPx;

        var work = Win32Interop.GetMonitorWorkArea(pillHwnd);
        var visibleCardWidth = widthPx - 2 * shadowPadPx;
        var visibleCardHeight = heightPx - 2 * shadowPadPx;

        // If not enough room above, flip below the pill.
        if (y + shadowPadPx < work.Top + 4)
            y = pillRect.Bottom + gapPx - shadowPadPx;

        var minX = work.Left + 4 - shadowPadPx;
        var maxX = work.Right - 4 - shadowPadPx - visibleCardWidth;
        var minY = work.Top + 4 - shadowPadPx;
        var maxY = work.Bottom - 4 - shadowPadPx - visibleCardHeight;

        x = Math.Clamp(x, Math.Min(minX, maxX), Math.Max(minX, maxX));
        y = Math.Clamp(y, Math.Min(minY, maxY), Math.Max(minY, maxY));

        if (Hwnd != IntPtr.Zero)
        {
            Win32Interop.SetWindowPos(
                Hwnd,
                Win32Interop.HWND_TOPMOST,
                x,
                y,
                0,
                0,
                Win32Interop.SWP_NOSIZE | Win32Interop.SWP_SHOWWINDOW);
        }
    }

    public void HideWithTimestamp()
    {
        if (IsVisible)
        {
            LastClosedUtc = DateTime.UtcNow;
            Hide();
        }
    }

    private void Window_Deactivated(object? sender, EventArgs e)
    {
        HideWithTimestamp();
    }

    private void Window_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            HideWithTimestamp();
            e.Handled = true;
        }
    }

    private void RefreshButton_Click(object sender, RoutedEventArgs e) => RefreshRequested?.Invoke();
    private void LoginButton_Click(object sender, RoutedEventArgs e) => LoginRequested?.Invoke();
    private void ThemeToggleButton_Click(object sender, RoutedEventArgs e) => ThemeToggleRequested?.Invoke();
    private void LabelsToggleButton_Click(object sender, RoutedEventArgs e) => LabelsToggleRequested?.Invoke();
    private void DefaultPosButton_Click(object sender, RoutedEventArgs e) => DefaultPositionRequested?.Invoke();
    private void LockPosButton_Click(object sender, RoutedEventArgs e) => LockToggleRequested?.Invoke();

    private static SolidColorBrush Freeze(string hex)
    {
        var brush = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
        brush.Freeze();
        return brush;
    }
}
