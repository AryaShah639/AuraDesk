using AuraDesk.Core.Interop;

namespace AuraDesk.Core.Monitors;

internal sealed unsafe class PowerStateMonitor : IDisposable
{
    private static readonly Guid GuidAcDcPowerSource = new("5D3E9A59-E9D5-4B00-A6BD-FF34FF516548");
    private static readonly Guid GuidPowerSavingStatus = new("E00958C0-C213-4ACE-AC77-FECCED2EEEA5");

    private nint _hAcDcNotify;
    private nint _hSaverNotify;

    public bool IsOnBattery { get; private set; }
    public bool IsBatterySaver { get; private set; }
    public int BatteryPercent { get; private set; } = 100;

    public PowerStateMonitor(nint hwnd)
    {
        RefreshFromSystem();

        Guid acdc = GuidAcDcPowerSource;
        Guid saver = GuidPowerSavingStatus;
        _hAcDcNotify = Win32Native.RegisterPowerSettingNotification(hwnd, &acdc, Win32Native.DEVICE_NOTIFY_WINDOW_HANDLE);
        _hSaverNotify = Win32Native.RegisterPowerSettingNotification(hwnd, &saver, Win32Native.DEVICE_NOTIFY_WINDOW_HANDLE);
    }

    public bool RefreshFromSystem()
    {
        bool prevBat = IsOnBattery;
        bool prevSaver = IsBatterySaver;
        int prevPct = BatteryPercent;

        if (Win32Native.GetSystemPowerStatus(out Win32Native.SYSTEM_POWER_STATUS sps) != 0)
        {
            // ACLineStatus == 0 means Battery; 1 means AC; 255 means Unknown/Desktop (treat as AC)
            IsOnBattery = sps.ACLineStatus == 0;
            IsBatterySaver = sps.SystemStatusFlag == 1;
            BatteryPercent = sps.BatteryLifePercent <= 100 ? sps.BatteryLifePercent : 100;
        }

        return prevBat != IsOnBattery || prevSaver != IsBatterySaver || prevPct != BatteryPercent;
    }

    public bool HandlePowerBroadcast(nuint wParam, nint lParam)
    {
        if (wParam == Win32Native.PBT_APMPOWERSTATUSCHANGE)
            return RefreshFromSystem();

        if (wParam == Win32Native.PBT_POWERSETTINGCHANGE && lParam != 0)
        {
            var setting = (Win32Native.POWERBROADCAST_SETTING*)lParam;
            if (setting->PowerSetting == GuidAcDcPowerSource || setting->PowerSetting == GuidPowerSavingStatus)
                return RefreshFromSystem();
        }

        return false;
    }

    public void Dispose()
    {
        if (_hAcDcNotify != 0) { _ = Win32Native.UnregisterPowerSettingNotification(_hAcDcNotify); _hAcDcNotify = 0; }
        if (_hSaverNotify != 0) { _ = Win32Native.UnregisterPowerSettingNotification(_hSaverNotify); _hSaverNotify = 0; }
    }
}