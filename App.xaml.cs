using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Windows;
using System.Windows.Forms;
using System.Windows.Threading;
using AntigravityQuotaBattery.Models;
using AntigravityQuotaBattery.Services;
using Microsoft.Win32;
using Application = System.Windows.Application;

namespace AntigravityQuotaBattery;

public partial class App : Application
{
    private const string MutexName = "AntigravityQuotaBattery_SingleInstance_v1";
    private const string AutoStartRegKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
    private const string AutoStartValueName = "AntigravityQuotaBattery";

    private Mutex? _singleInstanceMutex;
    private AppConfig _config = new();
    private QuotaSnapshot _snapshot = new();
    private readonly WindowFollower _follower = new();
    private readonly ComposerSlotDetector _slotDetector = new();
    private WindowEventHook? _windowHook;

    private BatteryPillWindow? _pillWindow;
    private QuotaPopoverWindow? _popoverWindow;
    private NotifyIcon? _trayIcon;
    private ContextMenuStrip? _contextMenu;

    private DispatcherTimer? _followTimer;
    private DispatcherTimer? _pollTimer;
    private DispatcherTimer? _slotScanTimer;
    private DispatcherTimer? _focusDebounceTimer;
    private DispatcherTimer? _sidecarWatchdogTimer;
    private bool _isSidecarMode;
    private bool _seenAntigravityOnce;
    private int _missingAntigravityTicks;
    private DateTime _startupUtc;

    private ComposerSlot? _latestSlot;
    private bool _hasEverFoundSlot;
    private int _consecutiveSlotMisses;
    private bool _isHiddenForMissingComposer;
    private double _lastDpiScale = 1.0;
    private IntPtr _lastTargetHwnd = IntPtr.Zero;
    private int _lastTargetWidth;
    private int _lastTargetHeight;
    private int _lastPillX = int.MinValue;
    private int _lastPillY = int.MinValue;
    private DateTime _lastSizeChangeScanUtc = DateTime.MinValue;
    private bool _isRefreshing;
    private bool _isPillShown;

    protected override void OnStartup(StartupEventArgs e)
    {
        // Headless parser smoke-test mode
        if (e.Args.Length >= 2 && string.Equals(e.Args[0], "--test-parser", StringComparison.OrdinalIgnoreCase))
        {
            RunParserSelfTest(e.Args[1]);
            Shutdown(0);
            return;
        }

        if (e.Args.Length >= 1 && string.Equals(e.Args[0], "--test-compact", StringComparison.OrdinalIgnoreCase))
        {
            RunCompactSelfTest(e.Args.Length >= 2 ? e.Args[1] : null);
            Shutdown(0);
            return;
        }

        if (e.Args.Length >= 1 && string.Equals(e.Args[0], "--bench-uia", StringComparison.OrdinalIgnoreCase))
        {
            RunUiaBenchmark(e.Args.Length >= 2 ? e.Args[1] : null);
            Shutdown(0);
            return;
        }

        _isSidecarMode = e.Args.Any(a => string.Equals(a, "--sidecar", StringComparison.OrdinalIgnoreCase));
        _startupUtc = DateTime.UtcNow;

        _singleInstanceMutex = new Mutex(true, MutexName, out var createdNew);
        if (!createdNew)
        {
            Shutdown(0);
            return;
        }

        base.OnStartup(e);

        DispatcherUnhandledException += (_, args) =>
        {
            LogError("DispatcherUnhandledException", args.Exception);
            args.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex)
                LogError("UnhandledException", ex);
        };

        _config = ConfigStore.Load();

        _pillWindow = new BatteryPillWindow(
            getCurrentOffsets: GetActualPillOffsets,
            getCurrentDpiScale: () => _lastDpiScale,
            applyPreviewOffsets: (or, ob) =>
            {
                _config.UseAutoPosition = false;
                _config.OffsetFromRight = or;
                _config.OffsetFromBottom = ob;
                PositionPillImmediately(force: true);
            });

        _popoverWindow = new QuotaPopoverWindow();

        _pillWindow.PillClicked += OnPillClicked;
        _pillWindow.DragCompleted += OnPillDragCompleted;
        _pillWindow.RightClicked += OnPillRightClicked;

        _popoverWindow.RefreshRequested += () => _ = RefreshQuotaAsync();
        _popoverWindow.LoginRequested += OnLoginRequested;
        _popoverWindow.ThemeToggleRequested += ToggleTheme;
        _popoverWindow.LabelsToggleRequested += ToggleShortLabels;
        _popoverWindow.DefaultPositionRequested += ResetPosition;
        _popoverWindow.LockToggleRequested += ToggleLockPosition;
        _popoverWindow.GroupSelected += SelectTrackedGroup;

        _contextMenu = new ContextMenuStrip();
        ApplyThemeToWindows();
        SyncTrayIconVisibility();

        // Create handles cleanly without stealing focus
        _pillWindow.Left = -20000;
        _pillWindow.Top = -20000;
        _pillWindow.Show();
        _pillWindow.Hide();
        _isPillShown = false;

        _pillWindow.UpdateSnapshot(_snapshot, _config.TrackedGroupId);
        _popoverWindow.RenderSnapshot(_snapshot, _config.TrackedGroupId);

        _followTimer = new DispatcherTimer(DispatcherPriority.Normal)
        {
            Interval = TimeSpan.FromMilliseconds(200)
        };
        _followTimer.Tick += FollowTimer_Tick;
        _followTimer.Start();

        _pollTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(Math.Clamp(_config.PollIntervalSeconds, 15, 600))
        };
        _pollTimer.Tick += (_, _) => _ = RefreshQuotaAsync();
        _pollTimer.Start();

        _slotScanTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(1200)
        };
        _slotScanTimer.Tick += SlotScanTimer_Tick;
        _slotScanTimer.Start();

        _focusDebounceTimer = new DispatcherTimer(DispatcherPriority.Normal)
        {
            Interval = TimeSpan.FromMilliseconds(35)
        };
        _focusDebounceTimer.Tick += (_, _) =>
        {
            _focusDebounceTimer.Stop();
            TriggerFullSlotScanNow();
        };

        _windowHook = new WindowEventHook();
        _windowHook.TargetLocationChanged += OnTargetLocationChanged;
        _windowHook.TargetStateChanged += OnTargetStateChanged;
        _windowHook.ForegroundChanged += OnForegroundChanged;

        _slotDetector.StartFocusListener(
            _follower.IsAntigravityPid,
            () => Dispatcher.BeginInvoke(() =>
            {
                if (_config.EffectiveUseAutoPosition && _focusDebounceTimer != null)
                {
                    _focusDebounceTimer.Stop();
                    _focusDebounceTimer.Start();
                }
            }));

        if (_isSidecarMode)
        {
            _sidecarWatchdogTimer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromSeconds(3)
            };
            _sidecarWatchdogTimer.Tick += SidecarWatchdog_Tick;
            _sidecarWatchdogTimer.Start();
        }

        _ = RefreshQuotaAsync();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _followTimer?.Stop();
        _pollTimer?.Stop();
        _slotScanTimer?.Stop();
        _focusDebounceTimer?.Stop();
        _sidecarWatchdogTimer?.Stop();

        _slotDetector.StopFocusListener();
        _windowHook?.Dispose();
        _windowHook = null;

        DisposeTrayIcon();
        _contextMenu?.Dispose();
        _singleInstanceMutex?.Dispose();
        base.OnExit(e);
    }

    private void SidecarWatchdog_Tick(object? sender, EventArgs e)
    {
        // Give Antigravity a short startup grace window before checking exit.
        if ((DateTime.UtcNow - _startupUtc).TotalSeconds < 15)
            return;

        if (_follower.HasAnyAntigravityProcess)
        {
            _seenAntigravityOnce = true;
            _missingAntigravityTicks = 0;
            return;
        }

        if (_seenAntigravityOnce)
        {
            _missingAntigravityTicks++;
            if (_missingAntigravityTicks >= 2)
                Shutdown(0);
        }
    }

    private void FollowTimer_Tick(object? sender, EventArgs e)
    {
        if (_pillWindow == null || _popoverWindow == null)
            return;

        if (_pillWindow.IsDragging)
            return;

        var state = _follower.Poll();
        if (!state.HasTarget || !state.ShouldShow)
        {
            if (_isPillShown)
            {
                _pillWindow.Hide();
                _isPillShown = false;
                _lastPillX = int.MinValue;
                _lastPillY = int.MinValue;
            }
            if (_popoverWindow.IsVisible)
                _popoverWindow.HideWithTimestamp();
            return;
        }

        var targetChanged = _lastTargetHwnd != state.TargetHwnd;
        var sizeChanged = _lastTargetWidth != state.TargetRect.Width || _lastTargetHeight != state.TargetRect.Height;
        _lastTargetHwnd = state.TargetHwnd;
        _lastTargetWidth = state.TargetRect.Width;
        _lastTargetHeight = state.TargetRect.Height;
        _lastDpiScale = state.DpiScale;

        _windowHook?.AttachToTarget(state.TargetHwnd);

        if (_config.EffectiveUseAutoPosition &&
            (targetChanged || (sizeChanged && (DateTime.UtcNow - _lastSizeChangeScanUtc).TotalMilliseconds >= 16)))
        {
            _lastSizeChangeScanUtc = DateTime.UtcNow;
            RequestSlotScan(state.TargetHwnd, state.TargetRect, state.DpiScale, allowFastPath: !targetChanged);
        }

        if (_config.EffectiveUseAutoPosition && _isHiddenForMissingComposer)
        {
            if (_isPillShown && !_popoverWindow.IsVisible)
            {
                _pillWindow.Hide();
                _isPillShown = false;
                _lastPillX = int.MinValue;
                _lastPillY = int.MinValue;
            }
            return;
        }

        var justShown = false;
        if (!_isPillShown)
        {
            _pillWindow.Show();
            _isPillShown = true;
            justShown = true;
        }

        PlacePill(state.TargetHwnd, state.TargetRect, state.DpiScale, force: justShown || targetChanged);
    }

    private void OnTargetLocationChanged()
    {
        if (_pillWindow == null || _pillWindow.IsDragging || _lastTargetHwnd == IntPtr.Zero)
            return;

        if (!Win32Interop.IsWindow(_lastTargetHwnd) ||
            Win32Interop.IsIconic(_lastTargetHwnd) ||
            !Win32Interop.IsWindowVisible(_lastTargetHwnd))
            return;

        if (!Win32Interop.GetWindowRect(_lastTargetHwnd, out var rect) || rect.Width < 260 || rect.Height < 180)
            return;

        var sizeChanged = _lastTargetWidth != rect.Width || _lastTargetHeight != rect.Height;
        _lastTargetWidth = rect.Width;
        _lastTargetHeight = rect.Height;
        _lastDpiScale = Win32Interop.GetDpiScale(_lastTargetHwnd);

        if (_isPillShown && (!_config.EffectiveUseAutoPosition || !_isHiddenForMissingComposer))
            PlacePill(_lastTargetHwnd, rect, _lastDpiScale, force: false);

        if (_config.EffectiveUseAutoPosition && sizeChanged && (DateTime.UtcNow - _lastSizeChangeScanUtc).TotalMilliseconds >= 16)
        {
            _lastSizeChangeScanUtc = DateTime.UtcNow;
            RequestSlotScan(_lastTargetHwnd, rect, _lastDpiScale, allowFastPath: true);
        }
    }

    private void OnTargetStateChanged(uint eventType)
    {
        if (eventType == Win32Interop.EVENT_SYSTEM_MINIMIZESTART)
        {
            if (_pillWindow != null && _isPillShown)
            {
                _pillWindow.Hide();
                _isPillShown = false;
                _lastPillX = int.MinValue;
                _lastPillY = int.MinValue;
            }
            if (_popoverWindow is { IsVisible: true })
                _popoverWindow.HideWithTimestamp();
            return;
        }

        if (eventType == Win32Interop.EVENT_SYSTEM_MINIMIZEEND ||
            eventType == Win32Interop.EVENT_SYSTEM_MOVESIZEEND)
        {
            FollowTimer_Tick(null, EventArgs.Empty);
            TriggerFullSlotScanNow();
        }
    }

    private void OnForegroundChanged()
    {
        if (_lastTargetHwnd == IntPtr.Zero || !_isPillShown || _pillWindow is not { IsDragging: false })
            return;

        if (Win32Interop.GetWindowRect(_lastTargetHwnd, out var rect))
            PlacePill(_lastTargetHwnd, rect, _lastDpiScale, force: false);
    }

    private void TriggerFullSlotScanNow()
    {
        if (!_config.EffectiveUseAutoPosition || _lastTargetHwnd == IntPtr.Zero)
            return;

        if (!Win32Interop.IsWindow(_lastTargetHwnd) ||
            Win32Interop.IsIconic(_lastTargetHwnd) ||
            !Win32Interop.IsWindowVisible(_lastTargetHwnd))
            return;

        if (Win32Interop.GetWindowRect(_lastTargetHwnd, out var rect) && rect.Width >= 260 && rect.Height >= 180)
            RequestSlotScan(_lastTargetHwnd, rect, _lastDpiScale, allowFastPath: false);
    }

    private void SlotScanTimer_Tick(object? sender, EventArgs e)
    {
        TriggerFullSlotScanNow();
    }

    private void RequestSlotScan(IntPtr targetHwnd, Win32Interop.RECT targetRect, double dpiScale, bool allowFastPath = true)
    {
        _slotDetector.RequestScan(targetHwnd, targetRect, dpiScale, allowFastPath, slot =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (slot.State == ComposerSlotState.Active)
                {
                    _hasEverFoundSlot = true;
                    _consecutiveSlotMisses = 0;
                    _isHiddenForMissingComposer = false;
                    _latestSlot = slot;
                    _pillWindow?.SetDimmed(false);

                    if (_config.EffectiveUseAutoPosition && _pillWindow is { IsDragging: false } &&
                        Win32Interop.IsWindow(slot.TargetHwnd) &&
                        !Win32Interop.IsIconic(slot.TargetHwnd) &&
                        Win32Interop.IsWindowVisible(slot.TargetHwnd))
                    {
                        if (!_isPillShown)
                        {
                            _pillWindow.Show();
                            _isPillShown = true;
                        }
                        PositionPillImmediately(force: true);
                    }
                }
                else if (slot.State == ComposerSlotState.ModalDimmed)
                {
                    if (_config.EffectiveUseAutoPosition && _hasEverFoundSlot && _latestSlot is { Found: true })
                    {
                        _consecutiveSlotMisses = 0;
                        _isHiddenForMissingComposer = false;
                        if (_popoverWindow is { IsVisible: true })
                            _popoverWindow.HideWithTimestamp();

                        if (_pillWindow != null &&
                            Win32Interop.IsWindow(slot.TargetHwnd) &&
                            !Win32Interop.IsIconic(slot.TargetHwnd) &&
                            Win32Interop.IsWindowVisible(slot.TargetHwnd))
                        {
                            if (!_isPillShown)
                            {
                                _pillWindow.Show();
                                _isPillShown = true;
                            }
                            _pillWindow.SetDimmed(true);
                            PositionPillImmediately(force: false);
                        }
                    }
                }
                else if (_config.EffectiveUseAutoPosition && _hasEverFoundSlot)
                {
                    _consecutiveSlotMisses++;
                    if (_consecutiveSlotMisses >= 2)
                    {
                        _pillWindow?.SetDimmed(false);
                        _isHiddenForMissingComposer = true;
                        if (_pillWindow != null && _isPillShown && (_popoverWindow == null || !_popoverWindow.IsVisible))
                        {
                            _pillWindow.Hide();
                            _isPillShown = false;
                            _lastPillX = int.MinValue;
                            _lastPillY = int.MinValue;
                        }
                    }
                }
            });
        });
    }

    private (double OffsetRight, double OffsetBottom) GetActualPillOffsets()
    {
        if (_config.EffectiveUseAutoPosition &&
            _pillWindow != null && _pillWindow.Hwnd != IntPtr.Zero &&
            _lastTargetHwnd != IntPtr.Zero &&
            Win32Interop.GetWindowRect(_lastTargetHwnd, out var targetRect) &&
            Win32Interop.GetWindowRect(_pillWindow.Hwnd, out var pillRect))
        {
            var scale = _lastDpiScale > 0.5 ? _lastDpiScale : 1.0;
            return ((targetRect.Right - pillRect.Right) / scale, (targetRect.Bottom - pillRect.Bottom) / scale);
        }

        return (_config.EffectiveOffsetFromRight, _config.OffsetFromBottom);
    }

    private void PositionPillImmediately(bool force = false)
    {
        if (_lastTargetHwnd != IntPtr.Zero && Win32Interop.GetWindowRect(_lastTargetHwnd, out var rect))
            PlacePill(_lastTargetHwnd, rect, _lastDpiScale, force);
    }

    private void PlacePill(IntPtr targetHwnd, Win32Interop.RECT targetRect, double dpiScale, bool force = false)
    {
        if (_pillWindow == null || _pillWindow.Hwnd == IntPtr.Zero || targetHwnd == IntPtr.Zero)
            return;

        var scale = dpiScale > 0.5 ? dpiScale : 1.0;
        var hasMatchingSlot = _config.EffectiveUseAutoPosition &&
                              _latestSlot is { Found: true } s &&
                              s.TargetHwnd == targetHwnd;

        PillCompactLevel desiredLevel;
        if (hasMatchingSlot)
        {
            desiredLevel = BatteryPillWindow.ComputeCompactLevel(
                _latestSlot!.Value.AvailableWidthDip,
                _config.ShowShortLabels,
                _pillWindow.CurrentCompactLevel);
        }
        else
        {
            desiredLevel = _config.ShowShortLabels
                ? PillCompactLevel.FullWithLabels
                : PillCompactLevel.NoLabels;
        }

        if (_pillWindow.ApplyCompactLevel(desiredLevel))
        {
            _pillWindow.UpdateLayout();
            force = true;
        }
        else if (_pillWindow.ActualWidth <= 1 || _pillWindow.ActualHeight <= 1)
        {
            _pillWindow.UpdateLayout();
        }

        var pillWidthPx = (int)Math.Round(Math.Max(1, _pillWindow.ActualWidth) * scale);
        var pillHeightPx = (int)Math.Round(Math.Max(1, _pillWindow.ActualHeight) * scale);

        int x;
        int y;
        if (hasMatchingSlot)
        {
            var slot = _latestSlot!.Value;
            var permLeftPx = targetRect.Right - slot.RightFromWindowRightPx;
            var permCenterYPx = targetRect.Bottom - slot.CenterYFromWindowBottomPx;
            var gapBeforePermPx = (int)Math.Round(8.0 * scale);
            x = permLeftPx - gapBeforePermPx - pillWidthPx;
            y = permCenterYPx - pillHeightPx / 2;
        }
        else
        {
            var offsetRight = _config.EffectiveOffsetFromRight;
            x = (int)Math.Round(targetRect.Right - offsetRight * scale - pillWidthPx);
            y = (int)Math.Round(targetRect.Bottom - _config.OffsetFromBottom * scale - pillHeightPx);
        }

        Win32Interop.PlaceDirectlyAboveTarget(
            _pillWindow.Hwnd,
            targetHwnd,
            x,
            y,
            ref _lastPillX,
            ref _lastPillY,
            force);
    }

    private void OnPillClicked()
    {
        if (_pillWindow == null || _popoverWindow == null)
            return;

        // Avoid instantly re-opening right after a click on the pill dismissed it via Deactivated.
        if (_popoverWindow.IsVisible)
        {
            _popoverWindow.HideWithTimestamp();
            return;
        }
        if ((DateTime.UtcNow - _popoverWindow.LastClosedUtc).TotalMilliseconds < 180)
            return;

        _popoverWindow.RenderSnapshot(_snapshot, _config.TrackedGroupId);
        _popoverWindow.Left = -20000;
        _popoverWindow.Top = -20000;
        _popoverWindow.Show();
        _popoverWindow.PositionAbovePill(_pillWindow.Hwnd, _lastDpiScale);
        _popoverWindow.Activate();
    }

    private void OnPillDragCompleted(double offsetRight, double offsetBottom)
    {
        _config.UseAutoPosition = false;
        _config.OffsetFromRight = Math.Round(offsetRight, 1);
        _config.OffsetFromBottom = Math.Round(offsetBottom, 1);
        ConfigStore.Save(_config);
        ApplyThemeToWindows();
    }

    private void OnPillRightClicked(System.Windows.Point screenPoint)
    {
        RebuildContextMenu();
        _contextMenu?.Show((int)screenPoint.X, (int)screenPoint.Y);
    }

    private void OnLoginRequested()
    {
        try
        {
            AgyQuotaService.LaunchAgyLoginTerminal(_config.AgyPathOverride);
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show($"无法打开登录终端：{ex.Message}", "Antigravity 额度电池");
        }
    }

    private async Task RefreshQuotaAsync()
    {
        if (_isRefreshing)
            return;

        _isRefreshing = true;
        _popoverWindow?.SetRefreshing(true);

        try
        {
            var next = await AgyQuotaService.FetchAsync(_config.AgyPathOverride);

            // Preserve previous groups on transient errors so the batteries don't flash blank.
            if (!next.Success && !next.NeedsLogin && !next.AgyMissing && _snapshot.Groups.Count > 0)
            {
                _snapshot = new QuotaSnapshot
                {
                    Success = false,
                    ErrorMessage = next.ErrorMessage,
                    FetchedAt = _snapshot.FetchedAt,
                    Groups = _snapshot.Groups
                };
            }
            else
            {
                _snapshot = next;
            }

            _pillWindow?.UpdateSnapshot(_snapshot, _config.TrackedGroupId);
            _popoverWindow?.RenderSnapshot(_snapshot, _config.TrackedGroupId);
            UpdateTrayTooltip();
        }
        finally
        {
            _isRefreshing = false;
            _popoverWindow?.SetRefreshing(false);
        }
    }

    private void ToggleTheme()
    {
        _config.Theme = _config.IsDark ? "light" : "dark";
        ConfigStore.Save(_config);
        ApplyThemeToWindows();
    }

    private void ToggleShortLabels()
    {
        _config.ShowShortLabels = !_config.ShowShortLabels;
        ConfigStore.Save(_config);
        ApplyThemeToWindows();
        PositionPillImmediately(force: true);
    }

    private void ToggleLockPosition()
    {
        _config.LockPosition = !_config.LockPosition;
        ConfigStore.Save(_config);
        ApplyThemeToWindows();
    }

    private void ToggleTrayIcon()
    {
        _config.ShowTrayIcon = !_config.ShowTrayIcon;
        ConfigStore.Save(_config);
        SyncTrayIconVisibility();
    }

    private void ResetPosition()
    {
        _consecutiveSlotMisses = 0;
        _isHiddenForMissingComposer = false;
        _pillWindow?.SetDimmed(false);
        _config.ResetPosition();
        ConfigStore.Save(_config);
        ApplyThemeToWindows();
        if (_lastTargetHwnd != IntPtr.Zero && Win32Interop.GetWindowRect(_lastTargetHwnd, out var rect))
            RequestSlotScan(_lastTargetHwnd, rect, _lastDpiScale, allowFastPath: false);
        PositionPillImmediately(force: true);
    }

    private void SelectTrackedGroup(string groupId)
    {
        _config.TrackedGroupId = groupId;
        ConfigStore.Save(_config);
        _pillWindow?.UpdateSnapshot(_snapshot, _config.TrackedGroupId);
        _popoverWindow?.RenderSnapshot(_snapshot, _config.TrackedGroupId);
    }

    private void ApplyThemeToWindows()
    {
        _pillWindow?.ApplyTheme(_config.IsDark, _config.ShowShortLabels, _config.LockPosition);
        _popoverWindow?.ApplyTheme(_config.IsDark, _config.ShowShortLabels, _config.LockPosition, _config.EffectiveUseAutoPosition);
    }

    private void SyncTrayIconVisibility()
    {
        if (_config.ShowTrayIcon)
        {
            if (_trayIcon == null)
            {
                _trayIcon = new NotifyIcon
                {
                    Icon = CreateBatteryTrayIcon(),
                    Visible = true,
                    Text = "Antigravity 额度电池",
                    ContextMenuStrip = _contextMenu
                };
                _trayIcon.MouseClick += (_, args) =>
                {
                    if (args.Button == MouseButtons.Left)
                        Dispatcher.Invoke(OnPillClicked);
                    else if (args.Button == MouseButtons.Right)
                        Dispatcher.Invoke(RebuildContextMenu);
                };
                UpdateTrayTooltip();
            }
        }
        else
        {
            DisposeTrayIcon();
        }
    }

    private void DisposeTrayIcon()
    {
        if (_trayIcon != null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            _trayIcon = null;
        }
    }

    private void RebuildContextMenu()
    {
        if (_contextMenu == null)
            return;

        _contextMenu.Items.Clear();

        var refreshItem = new ToolStripMenuItem("刷新额度");
        refreshItem.Click += (_, _) => _ = RefreshQuotaAsync();
        _contextMenu.Items.Add(refreshItem);

        if (_snapshot.Groups.Count > 1)
        {
            var groupMenu = new ToolStripMenuItem("电池显示模型组");
            var active = _snapshot.ResolveTrackedGroup(_config.TrackedGroupId);
            foreach (var g in _snapshot.Groups)
            {
                var item = new ToolStripMenuItem(g.DisplayName)
                {
                    Checked = active != null && string.Equals(active.Id, g.Id, StringComparison.OrdinalIgnoreCase)
                };
                var id = g.Id;
                item.Click += (_, _) => SelectTrackedGroup(id);
                groupMenu.DropDownItems.Add(item);
            }
            _contextMenu.Items.Add(groupMenu);
        }

        _contextMenu.Items.Add(new ToolStripSeparator());

        var defaultPosItem = new ToolStripMenuItem("默认位置（自动贴靠权限按钮）") { Checked = _config.EffectiveUseAutoPosition };
        defaultPosItem.Click += (_, _) => ResetPosition();
        _contextMenu.Items.Add(defaultPosItem);

        var lockPosItem = new ToolStripMenuItem("锁定位置") { Checked = _config.LockPosition };
        lockPosItem.Click += (_, _) => ToggleLockPosition();
        _contextMenu.Items.Add(lockPosItem);

        _contextMenu.Items.Add(new ToolStripSeparator());

        var themeItem = new ToolStripMenuItem(_config.IsDark ? "切换为浅色外观" : "切换为深色外观");
        themeItem.Click += (_, _) => ToggleTheme();
        _contextMenu.Items.Add(themeItem);

        var labelsItem = new ToolStripMenuItem("显示 5h/周 小标签") { Checked = _config.ShowShortLabels };
        labelsItem.Click += (_, _) => ToggleShortLabels();
        _contextMenu.Items.Add(labelsItem);

        var trayItem = new ToolStripMenuItem("显示托盘图标") { Checked = _config.ShowTrayIcon };
        trayItem.Click += (_, _) => ToggleTrayIcon();
        _contextMenu.Items.Add(trayItem);

        if (!_isSidecarMode)
        {
            var autoStartItem = new ToolStripMenuItem("开机自动启动") { Checked = IsAutoStartEnabled() };
            autoStartItem.Click += (_, _) => ToggleAutoStart();
            _contextMenu.Items.Add(autoStartItem);
        }

        if (_snapshot.NeedsLogin || _snapshot.AgyMissing)
        {
            var loginItem = new ToolStripMenuItem("打开终端登录 agy");
            loginItem.Click += (_, _) => OnLoginRequested();
            _contextMenu.Items.Add(loginItem);
        }

        _contextMenu.Items.Add(new ToolStripSeparator());

        var exitItem = new ToolStripMenuItem("退出");
        exitItem.Click += (_, _) => Shutdown(0);
        _contextMenu.Items.Add(exitItem);
    }

    private void UpdateTrayTooltip()
    {
        if (_trayIcon == null)
            return;

        var g = _snapshot.ResolveTrackedGroup(_config.TrackedGroupId);
        var text = g != null
            ? $"Antigravity · 5h {g.FiveHour?.PillPercentText ?? "--%"} | 周 {g.Weekly?.PillPercentText ?? "--%"}"
            : "Antigravity 额度电池";

        // NotifyIcon.Text limit is 63 chars on older Windows.
        _trayIcon.Text = text.Length <= 63 ? text : text[..63];
    }

    private static bool IsAutoStartEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(AutoStartRegKey, writable: false);
            return key?.GetValue(AutoStartValueName) is string s && !string.IsNullOrWhiteSpace(s);
        }
        catch
        {
            return false;
        }
    }

    private static void ToggleAutoStart()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(AutoStartRegKey, writable: true);
            if (key == null)
                return;

            if (IsAutoStartEnabled())
            {
                key.DeleteValue(AutoStartValueName, throwOnMissingValue: false);
            }
            else
            {
                var exePath = Environment.ProcessPath;
                if (!string.IsNullOrWhiteSpace(exePath))
                    key.SetValue(AutoStartValueName, $"\"{exePath}\"");
            }
        }
        catch
        {
            // Ignore registry permission errors.
        }
    }

    private static Icon CreateBatteryTrayIcon()
    {
        using var bmp = new Bitmap(32, 32);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.Transparent);

        using var borderPen = new Pen(Color.FromArgb(100, 108, 118), 2.2f);
        using var fillBrush = new SolidBrush(Color.FromArgb(52, 168, 83));
        using var capBrush = new SolidBrush(Color.FromArgb(100, 108, 118));

        g.DrawRectangle(borderPen, 3, 9, 22, 14);
        g.FillRectangle(fillBrush, 6, 12, 14, 8);
        g.FillRectangle(capBrush, 26, 13, 3, 6);

        return Icon.FromHandle(bmp.GetHicon());
    }

    private static void LogError(string kind, Exception ex)
    {
        try
        {
            Directory.CreateDirectory(ConfigStore.ConfigDirectory);
            var logPath = Path.Combine(ConfigStore.ConfigDirectory, "error.log");
            var line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {kind}: {ex}{Environment.NewLine}";
            File.AppendAllText(logPath, line);
        }
        catch
        {
            // Ignore logging failures.
        }
    }

    private static void RunParserSelfTest(string jsonFilePath)
    {
        var content = File.ReadAllText(jsonFilePath);
        var snap = AgyQuotaService.ParseJsonOutput(content) ?? AgyQuotaService.ParseTextOutput(content);
        if (snap == null || snap.Groups.Count == 0)
        {
            File.WriteAllText(jsonFilePath + ".result.txt", "PARSE_FAILED");
            Environment.Exit(2);
        }

        var lines = new List<string> { $"OK groups={snap.Groups.Count}" };
        foreach (var g in snap.Groups)
        {
            lines.Add($"GROUP: {g.DisplayName} (id={g.Id})");
            foreach (var b in g.OrderedBuckets)
                lines.Add($"  BUCKET: {b.Label} | {b.RemainingText} | {b.FormatResetCountdown()}");
        }
        File.WriteAllText(jsonFilePath + ".result.txt", string.Join(Environment.NewLine, lines));
    }

    private static void RunCompactSelfTest(string? outPath)
    {
        var cases = new[]
        {
            (Width: 220.0, Labels: true, Start: PillCompactLevel.NoLabels, Expected: PillCompactLevel.FullWithLabels),
            (Width: 190.0, Labels: true, Start: PillCompactLevel.NoLabels, Expected: PillCompactLevel.FullWithLabels),
            (Width: 160.0, Labels: true, Start: PillCompactLevel.FullWithLabels, Expected: PillCompactLevel.NoLabels),
            (Width: 100.0, Labels: true, Start: PillCompactLevel.NoLabels, Expected: PillCompactLevel.BatteriesOnly),
            (Width: 45.0,  Labels: true, Start: PillCompactLevel.BatteriesOnly, Expected: PillCompactLevel.FiveHourBatteryOnly),
            (Width: 220.0, Labels: false, Start: PillCompactLevel.NoLabels, Expected: PillCompactLevel.NoLabels)
        };

        var lines = new List<string>();
        var allOk = true;
        foreach (var c in cases)
        {
            var actual = BatteryPillWindow.ComputeCompactLevel(c.Width, c.Labels, c.Start);
            var ok = actual == c.Expected;
            if (!ok) allOk = false;
            lines.Add($"{(ok ? "PASS" : "FAIL")} width={c.Width} labels={c.Labels} start={c.Start} => {actual} (expected {c.Expected})");
        }

        if (!string.IsNullOrWhiteSpace(outPath))
            File.WriteAllText(outPath, string.Join(Environment.NewLine, lines));

        if (!allOk)
            Environment.Exit(3);
    }

    private static void RunUiaBenchmark(string? outPath)
    {
        var follower = new WindowFollower();
        var state = follower.Poll();
        var lines = new List<string>();
        if (!state.HasTarget)
        {
            lines.Add("NO_TARGET_WINDOW");
        }
        else
        {
            var detector = new ComposerSlotDetector();
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var warmup = detector.DetectSlotFull(state.TargetHwnd, state.TargetRect, state.DpiScale);
            sw.Stop();
            lines.Add($"WARMUP: state={warmup.State} {sw.Elapsed.TotalMilliseconds:F2}ms permRightOffset={warmup.RightFromWindowRightPx} availDip={warmup.AvailableWidthDip:F1}");

            double fullSum = 0;
            for (var i = 1; i <= 3; i++)
            {
                sw.Restart();
                var s = detector.DetectSlotFull(state.TargetHwnd, state.TargetRect, state.DpiScale);
                sw.Stop();
                fullSum += sw.Elapsed.TotalMilliseconds;
                lines.Add($"FULL_CACHE_{i}: state={s.State} {sw.Elapsed.TotalMilliseconds:F2}ms availDip={s.AvailableWidthDip:F1}");
            }

            double fastSum = 0;
            for (var i = 1; i <= 3; i++)
            {
                sw.Restart();
                var s = detector.TryDetectFast(state.TargetHwnd, state.TargetRect, state.DpiScale);
                sw.Stop();
                fastSum += sw.Elapsed.TotalMilliseconds;
                lines.Add($"FAST_PATH_{i}: found={s.HasValue} {sw.Elapsed.TotalMilliseconds:F2}ms availDip={(s?.AvailableWidthDip ?? 0):F1}");
            }

            lines.Add($"AVG_FULL_MS={fullSum / 3.0:F2}");
            lines.Add($"AVG_FAST_MS={fastSum / 3.0:F2}");
        }

        if (!string.IsNullOrWhiteSpace(outPath))
            File.WriteAllText(outPath, string.Join(Environment.NewLine, lines));
    }
}
