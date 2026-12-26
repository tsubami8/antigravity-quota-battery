namespace AntigravityQuotaBattery.Services;

internal sealed class WindowEventHook : IDisposable
{
    private readonly Win32Interop.WinEventDelegate _callback;
    private IntPtr _fgHook;
    private IntPtr _targetLocHook;
    private IntPtr _targetStateHook;
    private IntPtr _targetHwnd;
    private uint _hookedPid;
    private bool _disposed;

    public event Action? TargetLocationChanged;
    public event Action<uint>? TargetStateChanged;
    public event Action? ForegroundChanged;

    public WindowEventHook()
    {
        // Keep delegate rooted in field so GC never collects it while hooked.
        _callback = OnWinEvent;
        _fgHook = Win32Interop.SetWinEventHook(
            Win32Interop.EVENT_SYSTEM_FOREGROUND,
            Win32Interop.EVENT_SYSTEM_FOREGROUND,
            IntPtr.Zero,
            _callback,
            0,
            0,
            Win32Interop.WINEVENT_OUTOFCONTEXT | Win32Interop.WINEVENT_SKIPOWNPROCESS);
    }

    public void AttachToTarget(IntPtr targetHwnd)
    {
        if (_disposed || targetHwnd == IntPtr.Zero)
            return;

        Win32Interop.GetWindowThreadProcessId(targetHwnd, out var pid);
        if (pid == 0)
            return;

        _targetHwnd = targetHwnd;
        if (pid == _hookedPid && _targetLocHook != IntPtr.Zero)
            return;

        DetachTargetHooks();
        _hookedPid = pid;

        var flags = Win32Interop.WINEVENT_OUTOFCONTEXT | Win32Interop.WINEVENT_SKIPOWNPROCESS;
        _targetLocHook = Win32Interop.SetWinEventHook(
            Win32Interop.EVENT_OBJECT_LOCATIONCHANGE,
            Win32Interop.EVENT_OBJECT_LOCATIONCHANGE,
            IntPtr.Zero,
            _callback,
            pid,
            0,
            flags);

        _targetStateHook = Win32Interop.SetWinEventHook(
            Win32Interop.EVENT_SYSTEM_MOVESIZEEND,
            Win32Interop.EVENT_SYSTEM_MINIMIZEEND,
            IntPtr.Zero,
            _callback,
            pid,
            0,
            flags);
    }

    private void OnWinEvent(
        IntPtr hWinEventHook,
        uint eventType,
        IntPtr hwnd,
        int idObject,
        int idChild,
        uint dwEventThread,
        uint dwmsEventTime)
    {
        if (_disposed)
            return;

        if (eventType == Win32Interop.EVENT_SYSTEM_FOREGROUND)
        {
            ForegroundChanged?.Invoke();
            return;
        }

        if (hwnd == IntPtr.Zero || hwnd != _targetHwnd)
            return;

        if (eventType == Win32Interop.EVENT_OBJECT_LOCATIONCHANGE)
        {
            if (idObject == Win32Interop.OBJID_WINDOW && idChild == Win32Interop.CHILDID_SELF)
                TargetLocationChanged?.Invoke();
            return;
        }

        if (eventType == Win32Interop.EVENT_SYSTEM_MOVESIZEEND ||
            eventType == Win32Interop.EVENT_SYSTEM_MINIMIZESTART ||
            eventType == Win32Interop.EVENT_SYSTEM_MINIMIZEEND)
        {
            TargetStateChanged?.Invoke(eventType);
        }
    }

    private void DetachTargetHooks()
    {
        if (_targetLocHook != IntPtr.Zero)
        {
            Win32Interop.UnhookWinEvent(_targetLocHook);
            _targetLocHook = IntPtr.Zero;
        }

        if (_targetStateHook != IntPtr.Zero)
        {
            Win32Interop.UnhookWinEvent(_targetStateHook);
            _targetStateHook = IntPtr.Zero;
        }

        _hookedPid = 0;
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        DetachTargetHooks();
        if (_fgHook != IntPtr.Zero)
        {
            Win32Interop.UnhookWinEvent(_fgHook);
            _fgHook = IntPtr.Zero;
        }
    }
}
