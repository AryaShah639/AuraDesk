using AuraDesk.Core.Interop;

namespace AuraDesk.Core.Monitors;

internal sealed unsafe class DisplayAndSessionMonitor : IDisposable
{
    private static readonly Guid GuidConsoleDisplayState = new("6FE69556-704A-47A0-8F24-C28D936FDA47");

    private readonly nint _hwnd;
    private nint _hDisplayNotify;
    private bool _wtsRegistered;

    public bool IsDisplayOn { get; private set; } = true;
    public bool IsSessionLocked { get; private set; }

    public DisplayAndSessionMonitor(nint hwnd)
    {
        _hwnd = hwnd;
        Guid dispGuid = GuidConsoleDisplayState;
        _hDisplayNotify = Win32Native.RegisterPowerSettingNotification(hwnd, &dispGuid, Win32Native.DEVICE_NOTIFY_WINDOW_HANDLE);
        _wtsRegistered = Win32Native.WTSRegisterSessionNotification(hwnd, Win32Native.NOTIFY_FOR_THIS_SESSION) != 0;
    }

    public bool HandlePowerBroadcast(nuint wParam, nint lParam)
    {
        if (wParam == Win32Native.PBT_POWERSETTINGCHANGE && lParam != 0)
        {
            var setting = (Win32Native.POWERBROADCAST_SETTING*)lParam;
            if (setting->PowerSetting == GuidConsoleDisplayState && setting->DataLength >= 4)
            {
                // 0 = Off (S0 Modern Standby / Lid Closed), 1 = On, 2 = Dimmed
                bool nextDisplayOn = setting->Data != 0;
                if (nextDisplayOn != IsDisplayOn)
                {
                    IsDisplayOn = nextDisplayOn;
                    return true;
                }
            }
        }
        return false;
    }

    public bool HandleSessionChange(nuint wParam)
    {
        if (wParam == Win32Native.WTS_SESSION_LOCK && !IsSessionLocked)
        {
            IsSessionLocked = true;
            return true;
        }

        if (wParam == Win32Native.WTS_SESSION_UNLOCK && IsSessionLocked)
        {
            IsSessionLocked = false;
            return true;
        }

        return false;
    }

    public void Dispose()
    {
        if (_hDisplayNotify != 0)
        {
            _ = Win32Native.UnregisterPowerSettingNotification(_hDisplayNotify);
            _hDisplayNotify = 0;
        }
        if (_wtsRegistered)
        {
            _ = Win32Native.WTSUnRegisterSessionNotification(_hwnd);
            _wtsRegistered = false;
        }
    }
}