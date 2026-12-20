using Microsoft.Win32;
using AuraDesk.Core.Interop;
using AuraDesk.Shared.Diagnostics;

namespace AuraDesk.Core.Desktop;

internal sealed unsafe class DesktopWatchdog : IDisposable
{
    public const nuint SettleTimerId = 0xD001;
    public const nuint HealthTimerId = 0xD002;
    private const uint SettleDelayMs = 250;
    private const uint HealthIntervalMs = 1500;

    private static readonly string[] VideoExtensions = [".mp4", ".webm", ".mkv", ".mov", ".avi", ".wmv", ".m4v"];

    private readonly nint _controllerHwnd;
    private readonly BoundedLogWriter _log;
    private bool _healthTimerActive;
    private bool _warnedNativeVideoOrSlideshow;

    public DesktopWatchdog(nint controllerHwnd, BoundedLogWriter log)
    {
        _controllerHwnd = controllerHwnd;
        _log = log;
    }

    public void ScheduleDisplaySettle()
    {
        _ = Win32Native.SetTimer(_controllerHwnd, SettleTimerId, SettleDelayMs, 0);
    }

    public void CancelSettleTimer()
    {
        _ = Win32Native.KillTimer(_controllerHwnd, SettleTimerId);
    }

    public void SetActiveMonitoring(bool active)
    {
        if (active && !_healthTimerActive)
        {
            _ = Win32Native.SetTimer(_controllerHwnd, HealthTimerId, HealthIntervalMs, 0);
            _healthTimerActive = true;
        }
        else if (!active && _healthTimerActive)
        {
            // S0 Sleep / Session Lock: halt 100% of timers for clean powercfg /sleepstudy
            _ = Win32Native.KillTimer(_controllerHwnd, HealthTimerId);
            _ = Win32Native.KillTimer(_controllerHwnd, SettleTimerId);
            _healthTimerActive = false;
        }
    }

    public string? CheckOsWallpaperConflictOnce()
    {
        if (_warnedNativeVideoOrSlideshow) return null;

        try
        {
            using RegistryKey? deskKey = Registry.CurrentUser.OpenSubKey(@"Control Panel\Desktop");
            string? wpPath = deskKey?.GetValue("WallPaper") as string;
            if (!string.IsNullOrWhiteSpace(wpPath))
            {
                string ext = Path.GetExtension(wpPath);
                foreach (string vidExt in VideoExtensions)
                {
                    if (string.Equals(ext, vidExt, StringComparison.OrdinalIgnoreCase))
                    {
                        _warnedNativeVideoOrSlideshow = true;
                        string msg = $"Windows native video wallpaper ({ext}) is active underneath AuraDesk and may use extra GPU.";
                        _log.Warn(msg);
                        return msg;
                    }
                }
            }

            using RegistryKey? explorerWp = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Wallpapers");
            if (explorerWp?.GetValue("BackgroundType") is int bgType && bgType == 2)
            {
                _warnedNativeVideoOrSlideshow = true;
                const string msg = "Windows Desktop Slideshow is active underneath AuraDesk; switching OS background to Picture saves battery.";
                _log.Warn(msg);
                return msg;
            }
        }
        catch
        {
        }

        return null;
    }

    public void Dispose()
    {
        SetActiveMonitoring(false);
    }
}