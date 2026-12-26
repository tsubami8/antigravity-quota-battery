using System.Windows;
using System.Windows.Automation;

namespace AntigravityQuotaBattery.Services;

internal enum ComposerSlotState
{
    Absent,
    Active,
    ModalDimmed
}

internal readonly record struct ComposerSlot(
    bool Found,
    ComposerSlotState State,
    IntPtr TargetHwnd,
    int RightFromWindowRightPx,
    int CenterYFromWindowBottomPx,
    double AvailableWidthDip,
    DateTime UpdatedUtc);

internal sealed class ComposerSlotDetector
{
    private readonly record struct ButtonRectInfo(AutomationElement Element, string Name, Rect Bounds)
    {
        public double CenterY => (Bounds.Top + Bounds.Bottom) / 2.0;
    }

    private static readonly PropertyCondition ButtonCondition =
        new(AutomationElement.ControlTypeProperty, ControlType.Button);

    private readonly object _cacheLock = new();
    private IntPtr _cachedTargetHwnd;
    private AutomationElement? _cachedPermEl;
    private AutomationElement? _cachedLeftEl;

    private int _scanInFlight;
    private int _rescanRequested;
    private int _pendingForceFull;

    private AutomationFocusChangedEventHandler? _focusHandler;
    private int _focusListenerActive;

    public void StartFocusListener(Func<uint, bool> isAntigravityPid, Action onAntigravityFocusChanged)
    {
        if (Interlocked.CompareExchange(ref _focusListenerActive, 1, 0) != 0)
            return;

        _focusHandler = (sender, _) =>
        {
            if (Volatile.Read(ref _focusListenerActive) == 0)
                return;

            try
            {
                if (sender is AutomationElement el)
                {
                    var pid = el.Current.ProcessId;
                    if (pid > 0 && isAntigravityPid((uint)pid))
                        onAntigravityFocusChanged();
                }
            }
            catch
            {
                // Ignore transient ElementNotAvailable / COM errors during focus hops.
            }
        };

        var handler = _focusHandler;
        _ = Task.Run(() =>
        {
            try
            {
                if (Volatile.Read(ref _focusListenerActive) != 0)
                    Automation.AddAutomationFocusChangedEventHandler(handler);
            }
            catch
            {
                // Non-fatal: fallback timer still handles updates.
            }
        });
    }

    public void StopFocusListener()
    {
        if (Interlocked.Exchange(ref _focusListenerActive, 0) == 0)
            return;

        var handler = _focusHandler;
        _focusHandler = null;
        if (handler == null)
            return;

        _ = Task.Run(() =>
        {
            try
            {
                Automation.RemoveAutomationFocusChangedEventHandler(handler);
            }
            catch
            {
                // Ignore shutdown race errors.
            }
        });
    }

    public void RequestScan(
        IntPtr targetHwnd,
        Win32Interop.RECT targetRect,
        double dpiScale,
        bool allowFastPath,
        Action<ComposerSlot> onDetected)
    {
        if (targetHwnd == IntPtr.Zero || targetRect.Width < 260 || targetRect.Height < 180)
            return;

        if (Interlocked.CompareExchange(ref _scanInFlight, 1, 0) != 0)
        {
            if (!allowFastPath)
                Volatile.Write(ref _pendingForceFull, 1);
            Volatile.Write(ref _rescanRequested, 1);
            return;
        }

        _ = Task.Run(() =>
        {
            try
            {
                ComposerSlot slot;
                if (allowFastPath)
                {
                    var fast = TryDetectFast(targetHwnd, targetRect, dpiScale);
                    slot = fast ?? DetectSlotFull(targetHwnd, targetRect, dpiScale);
                }
                else
                {
                    slot = DetectSlotFull(targetHwnd, targetRect, dpiScale);
                }

                onDetected(slot);
            }
            finally
            {
                Volatile.Write(ref _scanInFlight, 0);
                if (Interlocked.Exchange(ref _rescanRequested, 0) != 0)
                {
                    var nextForceFull = Interlocked.Exchange(ref _pendingForceFull, 0) != 0;
                    if (Win32Interop.IsWindow(targetHwnd) &&
                        Win32Interop.GetWindowRect(targetHwnd, out var latestRect))
                    {
                        var latestScale = Win32Interop.GetDpiScale(targetHwnd);
                        RequestScan(targetHwnd, latestRect, latestScale, allowFastPath: !nextForceFull, onDetected);
                    }
                }
            }
        });
    }

    public ComposerSlot? TryDetectFast(IntPtr targetHwnd, Win32Interop.RECT targetRect, double dpiScale)
    {
        AutomationElement? permEl;
        AutomationElement? leftEl;

        lock (_cacheLock)
        {
            if (_cachedTargetHwnd != targetHwnd || _cachedPermEl == null || _cachedLeftEl == null)
                return null;
            permEl = _cachedPermEl;
            leftEl = _cachedLeftEl;
        }

        var scale = dpiScale > 0.5 ? dpiScale : 1.0;

        try
        {
            var permRect = permEl.Current.BoundingRectangle;
            var leftRect = leftEl.Current.BoundingRectangle;

            if (!IsValidComposerRect(permRect, targetRect, scale) ||
                !IsValidComposerRect(leftRect, targetRect, scale))
            {
                ClearCache();
                return null;
            }

            var permCenterY = (permRect.Top + permRect.Bottom) / 2.0;
            var leftCenterY = (leftRect.Top + leftRect.Bottom) / 2.0;
            var rowTolPx = 10.0 * scale;

            if (Math.Abs(permCenterY - leftCenterY) > rowTolPx || leftRect.Right > permRect.Left + 2)
            {
                ClearCache();
                return null;
            }

            var rawGapPx = Math.Max(0.0, permRect.Left - leftRect.Right);
            var availableWidthDip = Math.Max(0.0, rawGapPx / scale - 14.0);
            var rightFromWindowRightPx = targetRect.Right - (int)Math.Round(permRect.Left);
            var centerYFromWindowBottomPx = targetRect.Bottom - (int)Math.Round(permCenterY);

            return new ComposerSlot(
                Found: true,
                State: ComposerSlotState.Active,
                TargetHwnd: targetHwnd,
                RightFromWindowRightPx: rightFromWindowRightPx,
                CenterYFromWindowBottomPx: centerYFromWindowBottomPx,
                AvailableWidthDip: availableWidthDip,
                UpdatedUtc: DateTime.UtcNow);
        }
        catch
        {
            ClearCache();
            return null;
        }
    }

    public ComposerSlot DetectSlotFull(IntPtr targetHwnd, Win32Interop.RECT targetRect, double dpiScale)
    {
        var scale = dpiScale > 0.5 ? dpiScale : 1.0;

        try
        {
            var root = AutomationElement.FromHandle(targetHwnd);
            if (root == null)
            {
                ClearCache();
                return default;
            }

            var cacheRequest = new CacheRequest
            {
                TreeScope = TreeScope.Element,
                AutomationElementMode = AutomationElementMode.Full
            };
            cacheRequest.Add(AutomationElement.NameProperty);
            cacheRequest.Add(AutomationElement.BoundingRectangleProperty);

            AutomationElementCollection? elements;
            using (cacheRequest.Activate())
            {
                elements = root.FindAll(TreeScope.Descendants, ButtonCondition);

                // Wake Chromium/Electron lazy accessibility tree once if empty.
                if (elements == null || elements.Count == 0)
                {
                    try
                    {
                        _ = TreeWalker.RawViewWalker.GetFirstChild(root);
                    }
                    catch
                    {
                        // Ignore wakeup errors.
                    }

                    Thread.Sleep(200);
                    elements = root.FindAll(TreeScope.Descendants, ButtonCondition);
                }
            }

            if (elements == null || elements.Count == 0)
            {
                ClearCache();
                return default;
            }

            var minTop = targetRect.Top + targetRect.Height * 0.25;
            var buttons = new List<ButtonRectInfo>(32);
            var settingsSignalCount = 0;
            var seenSettingsSignals = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (AutomationElement el in elements)
            {
                try
                {
                    string name;
                    Rect rect;
                    try
                    {
                        name = el.Cached.Name ?? string.Empty;
                        rect = el.Cached.BoundingRectangle;
                    }
                    catch
                    {
                        name = el.Current.Name ?? string.Empty;
                        rect = el.Current.BoundingRectangle;
                    }

                    if (double.IsInfinity(rect.Left) || double.IsNaN(rect.Left) ||
                        double.IsInfinity(rect.Top) || double.IsNaN(rect.Top))
                        continue;

                    if (rect.Width <= 12 || rect.Height < 16)
                        continue;

                    if (rect.Left < targetRect.Left - 4 || rect.Right > targetRect.Right + 4 ||
                        rect.Top < targetRect.Top - 4 || rect.Bottom > targetRect.Bottom + 4)
                        continue;

                    var signal = MatchSettingsSignal(name);
                    if (signal != null && seenSettingsSignals.Add(signal))
                        settingsSignalCount++;

                    if (rect.Height > 44 * scale || rect.Top < minTop)
                        continue;

                    buttons.Add(new ButtonRectInfo(el, name, rect));
                }
                catch
                {
                    // Individual elements can disappear mid-traversal.
                }
            }

            if (buttons.Count == 0)
            {
                ClearCache();
                return settingsSignalCount >= 2
                    ? new ComposerSlot(false, ComposerSlotState.ModalDimmed, targetHwnd, 0, 0, 0, DateTime.UtcNow)
                    : default;
            }

            var rowTolPx = 10.0 * scale;

            // 1) Primary: explicit permission preset button paired with a left composer anchor on the exact same row.
            var permBtn = FindPermissionButton(buttons);
            ButtonRectInfo? leftNeighbor = null;

            if (permBtn.HasValue)
            {
                leftNeighbor = FindLeftComposerAnchorOnRow(buttons, permBtn.Value, rowTolPx);
                if (!leftNeighbor.HasValue)
                    permBtn = null;
            }

            // 2) Secondary geometry fallback: must contain a real left composer anchor AND a right cluster on the same row.
            if (!permBtn.HasValue)
            {
                var fallback = FindByComposerRowGap(buttons, rowTolPx);
                if (!fallback.HasValue)
                {
                    ClearCache();
                    return settingsSignalCount >= 2
                        ? new ComposerSlot(false, ComposerSlotState.ModalDimmed, targetHwnd, 0, 0, 0, DateTime.UtcNow)
                        : default;
                }

                leftNeighbor = fallback.Value.LeftAnchor;
                permBtn = fallback.Value.RightAnchor;
            }

            if (!permBtn.HasValue || !leftNeighbor.HasValue)
            {
                ClearCache();
                return settingsSignalCount >= 2
                    ? new ComposerSlot(false, ComposerSlotState.ModalDimmed, targetHwnd, 0, 0, 0, DateTime.UtcNow)
                    : default;
            }

            var perm = permBtn.Value;
            var left = leftNeighbor.Value;

            lock (_cacheLock)
            {
                _cachedTargetHwnd = targetHwnd;
                _cachedPermEl = perm.Element;
                _cachedLeftEl = left.Element;
            }

            var rawGapPx = Math.Max(0.0, perm.Bounds.Left - left.Bounds.Right);
            var availableWidthDip = Math.Max(0.0, rawGapPx / scale - 14.0);
            var rightFromWindowRightPx = targetRect.Right - (int)Math.Round(perm.Bounds.Left);
            var centerYFromWindowBottomPx = targetRect.Bottom - (int)Math.Round(perm.CenterY);

            return new ComposerSlot(
                Found: true,
                State: ComposerSlotState.Active,
                TargetHwnd: targetHwnd,
                RightFromWindowRightPx: rightFromWindowRightPx,
                CenterYFromWindowBottomPx: centerYFromWindowBottomPx,
                AvailableWidthDip: availableWidthDip,
                UpdatedUtc: DateTime.UtcNow);
        }
        catch
        {
            ClearCache();
            return default;
        }
    }

    private void ClearCache()
    {
        lock (_cacheLock)
        {
            _cachedTargetHwnd = IntPtr.Zero;
            _cachedPermEl = null;
            _cachedLeftEl = null;
        }
    }

    private static bool IsValidComposerRect(Rect rect, Win32Interop.RECT targetRect, double scale)
    {
        if (double.IsInfinity(rect.Left) || double.IsNaN(rect.Left) ||
            double.IsInfinity(rect.Top) || double.IsNaN(rect.Top))
            return false;

        if (rect.Width <= 12 || rect.Height < 16 || rect.Height > 44 * scale)
            return false;

        return rect.Left >= targetRect.Left - 4 &&
               rect.Right <= targetRect.Right + 4 &&
               rect.Top >= targetRect.Top + targetRect.Height * 0.25 &&
               rect.Bottom <= targetRect.Bottom + 4;
    }

    private static ButtonRectInfo? FindPermissionButton(List<ButtonRectInfo> buttons)
    {
        var explicitMatches = buttons
            .Where(b =>
                ContainsAny(b.Name, "权限预设", "智能体权限", "agent permission", "permission preset", "permission"))
            .OrderByDescending(b => b.Bounds.Bottom)
            .ThenByDescending(b => b.Bounds.Right)
            .ToList();

        return explicitMatches.Count > 0 ? explicitMatches[0] : null;
    }

    private static ButtonRectInfo? FindLeftComposerAnchorOnRow(
        List<ButtonRectInfo> buttons,
        ButtonRectInfo permBtn,
        double rowTolPx)
    {
        var sameRowAnchors = buttons
            .Where(b =>
                Math.Abs(b.CenterY - permBtn.CenterY) <= rowTolPx &&
                b.Bounds.Right <= permBtn.Bounds.Left + 2 &&
                IsLeftComposerAnchor(b))
            .ToList();

        if (sameRowAnchors.Count == 0)
            return null;

        var modelBtn = sameRowAnchors
            .Where(IsModelSelectorButton)
            .OrderByDescending(b => b.Bounds.Right)
            .Cast<ButtonRectInfo?>()
            .FirstOrDefault();

        return modelBtn ?? sameRowAnchors.OrderByDescending(b => b.Bounds.Right).First();
    }

    private static (ButtonRectInfo LeftAnchor, ButtonRectInfo RightAnchor)? FindByComposerRowGap(
        List<ButtonRectInfo> buttons,
        double rowTolPx)
    {
        var leftAnchors = buttons
            .Where(IsLeftComposerAnchor)
            .OrderByDescending(b => b.Bounds.Bottom)
            .ToList();

        foreach (var candidateLeft in leftAnchors)
        {
            var rowRight = buttons
                .Where(b =>
                    Math.Abs(b.CenterY - candidateLeft.CenterY) <= rowTolPx &&
                    b.Bounds.Left > candidateLeft.Bounds.Right + 4)
                .OrderBy(b => b.Bounds.Left)
                .ToList();

            if (rowRight.Count == 0)
                continue;

            var row = buttons
                .Where(b => Math.Abs(b.CenterY - candidateLeft.CenterY) <= rowTolPx)
                .OrderBy(b => b.Bounds.Left)
                .ToList();

            double bestGap = -1;
            ButtonRectInfo bestLeft = default;
            ButtonRectInfo bestRight = default;

            for (var i = 0; i < row.Count - 1; i++)
            {
                var gap = row[i + 1].Bounds.Left - row[i].Bounds.Right;
                if (gap > bestGap)
                {
                    bestGap = gap;
                    bestLeft = row[i];
                    bestRight = row[i + 1];
                }
            }

            if (bestGap >= 0 && IsLeftComposerAnchor(bestLeft))
                return (bestLeft, bestRight);
        }

        return null;
    }

    private static string? MatchSettingsSignal(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return null;

        var trimmed = name.Trim();
        string[] exactSignals =
        {
            "常规", "外观", "语音", "键盘快捷键", "通知", "偏好设置", "立即发送", "排队",
            "General", "Appearance", "Voice", "Keyboard Shortcuts", "Notifications", "Preferences"
        };

        foreach (var s in exactSignals)
        {
            if (string.Equals(trimmed, s, StringComparison.OrdinalIgnoreCase))
                return s;
        }

        if (trimmed.Contains("键盘快捷键", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Contains("Keyboard Shortcuts", StringComparison.OrdinalIgnoreCase))
            return "Keyboard Shortcuts";

        if (trimmed.Contains("搜索设置", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Contains("Search settings", StringComparison.OrdinalIgnoreCase))
            return "Search settings";

        return null;
    }

    private static bool IsLeftComposerAnchor(ButtonRectInfo b) =>
        ContainsAny(b.Name, "选择模型", "select model", "model", "添加上下文", "add context", "attach");

    private static bool IsModelSelectorButton(ButtonRectInfo b) =>
        ContainsAny(b.Name, "选择模型", "select model", "model");

    private static bool ContainsAny(string text, params string[] keywords)
    {
        if (string.IsNullOrEmpty(text))
            return false;

        foreach (var kw in keywords)
        {
            if (text.Contains(kw, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }
}
