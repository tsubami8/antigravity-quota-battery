using System.Diagnostics;

namespace AntigravityQuotaBattery.Services;

internal sealed class WindowFollower
{
    private readonly uint _selfPid = (uint)Environment.ProcessId;
    private readonly HashSet<uint> _antigravityPids = new();
    private DateTime _lastPidRefresh = DateTime.MinValue;
    private IntPtr _lastTargetHwnd = IntPtr.Zero;

    public readonly record struct FollowState(
        bool HasTarget,
        bool ShouldShow,
        IntPtr TargetHwnd,
        Win32Interop.RECT TargetRect,
        double DpiScale);

    public bool HasAnyAntigravityProcess
    {
        get
        {
            RefreshPidsIfNeeded(force: true);
            return _antigravityPids.Count > 0;
        }
    }

    public bool IsAntigravityPid(uint pid)
    {
        if (pid == 0)
            return false;

        lock (_pidLock)
        {
            if (_antigravityPids.Contains(pid))
                return true;
        }

        RefreshPidsIfNeeded();
        lock (_pidLock)
        {
            return _antigravityPids.Contains(pid);
        }
    }

    private readonly object _pidLock = new();

    public FollowState Poll()
    {
        RefreshPidsIfNeeded();

        var fg = Win32Interop.GetForegroundWindow();
        var fgPid = 0u;
        if (fg != IntPtr.Zero)
            Win32Interop.GetWindowThreadProcessId(fg, out fgPid);

        var targetHwnd = FindBestTargetWindow(fg, fgPid);
        if (targetHwnd == IntPtr.Zero)
            return new FollowState(false, false, IntPtr.Zero, default, 1.0);

        if (Win32Interop.IsIconic(targetHwnd) || !Win32Interop.IsWindowVisible(targetHwnd))
            return new FollowState(true, false, targetHwnd, default, 1.0);

        if (!Win32Interop.GetWindowRect(targetHwnd, out var rect) || rect.Width < 260 || rect.Height < 180)
            return new FollowState(true, false, targetHwnd, default, 1.0);

        _lastTargetHwnd = targetHwnd;
        var dpiScale = Win32Interop.GetDpiScale(targetHwnd);

        // Stay visible whenever Antigravity is open and not minimized; Z-order keeps it right above Antigravity.
        return new FollowState(true, true, targetHwnd, rect, dpiScale);
    }

    private void RefreshPidsIfNeeded(bool force = false)
    {
        if (!force && (DateTime.UtcNow - _lastPidRefresh).TotalSeconds < 2.0 && _antigravityPids.Count > 0)
            return;

        _lastPidRefresh = DateTime.UtcNow;
        var nextPids = new HashSet<uint>();

        try
        {
            foreach (var proc in Process.GetProcessesByName("Antigravity"))
            {
                using (proc)
                {
                    nextPids.Add((uint)proc.Id);
                }
            }
        }
        catch
        {
            // Ignore transient process enumeration issues.
        }

        lock (_pidLock)
        {
            _antigravityPids.Clear();
            foreach (var id in nextPids)
                _antigravityPids.Add(id);
        }
    }

    private IntPtr FindBestTargetWindow(IntPtr foregroundHwnd, uint foregroundPid)
    {
        if (_antigravityPids.Count == 0)
            return IntPtr.Zero;

        // If an Antigravity top-level window is currently focused, prefer it immediately.
        if (foregroundHwnd != IntPtr.Zero &&
            _antigravityPids.Contains(foregroundPid) &&
            IsCandidateWindow(foregroundHwnd))
        {
            return foregroundHwnd;
        }

        // Reuse the previous valid window when still visible and sized properly.
        if (_lastTargetHwnd != IntPtr.Zero &&
            Win32Interop.IsWindow(_lastTargetHwnd) &&
            IsCandidateWindow(_lastTargetHwnd))
        {
            Win32Interop.GetWindowThreadProcessId(_lastTargetHwnd, out var lastPid);
            if (_antigravityPids.Contains(lastPid))
                return _lastTargetHwnd;
        }

        // Otherwise pick the largest visible top-level Antigravity window.
        IntPtr best = IntPtr.Zero;
        long bestArea = 0;

        Win32Interop.EnumWindows((hWnd, _) =>
        {
            Win32Interop.GetWindowThreadProcessId(hWnd, out var pid);
            if (!_antigravityPids.Contains(pid))
                return true;

            if (!IsCandidateWindow(hWnd))
                return true;

            if (Win32Interop.GetWindowRect(hWnd, out var rect))
            {
                var area = (long)rect.Width * rect.Height;
                if (area > bestArea)
                {
                    bestArea = area;
                    best = hWnd;
                }
            }

            return true;
        }, IntPtr.Zero);

        return best;
    }

    private static bool IsCandidateWindow(IntPtr hWnd)
    {
        if (!Win32Interop.IsWindowVisible(hWnd))
            return false;

        if (Win32Interop.GetWindow(hWnd, Win32Interop.GW_OWNER) != IntPtr.Zero)
            return false;

        if (!Win32Interop.GetWindowRect(hWnd, out var rect))
            return false;

        return rect.Width >= 300 && rect.Height >= 200;
    }
}
