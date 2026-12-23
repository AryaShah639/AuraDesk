using System.Diagnostics;
using AuraDesk.Core.Interop;
using AuraDesk.Shared.Models;

namespace AuraDesk.Core.Tray;

internal enum TrayMenuAction : int
{
    None = 0,
    OpenStudio = 100,
    StartFocusNow = 101,
    ToggleAllowOnBattery = 102,
    ToggleBatteryOverride = 103,
    ToggleIcons = 104,
    ResetSafeMode = 105,
    ResumeFromPause = 106,
    ToggleDesktopClock = 107,
    ExitAuraDesk = 199
}

internal sealed unsafe class Win32TrayIcon : IDisposable
{
    public const uint WM_LBUTTONDBLCLK = 0x0203;
    public const uint WM_LBUTTONUP = 0x0202;
    private const uint TrayUid = 1;

    private readonly nint _hwnd;
    private readonly nint _hIcon;
    private bool _added;

    public Win32TrayIcon(nint hwnd)
    {
        _hwnd = hwnd;
        TrayDarkThemeHelper.EnsureWin11DarkPopupMenus();
        nint hModule = Win32Native.GetModuleHandleW(null);
        nint customIcon = Win32Native.LoadIconW(hModule, Win32Native.IDI_APPLICATION);
        _hIcon = customIcon != 0 ? customIcon : Win32Native.LoadIconW(0, Win32Native.IDI_APPLICATION);
        AddOrRestoreIcon("AuraDesk (Click for Quick Menu, Double-Click for Studio)");
    }

    public static void LaunchManagerUi()
    {
        string sibling = Path.Combine(AppContext.BaseDirectory, "AuraDesk.Manager.exe");
        if (!File.Exists(sibling))
        {
            string cfg = AppContext.BaseDirectory.Contains("Release", StringComparison.OrdinalIgnoreCase) ? "Release" : "Debug";
            sibling = Path.GetFullPath(Path.Combine(
                AppContext.BaseDirectory, "..", "..", "..", "..",
                "AuraDesk.Manager", "bin", cfg, "net10.0-windows10.0.19041.0", "AuraDesk.Manager.exe"));
        }
        if (File.Exists(sibling))
            _ = Process.Start(new ProcessStartInfo(sibling) { UseShellExecute = true });
    }

    public void AddOrRestoreIcon(string tooltip)
    {
        Win32Native.NOTIFYICONDATAW nid = default;
        nid.cbSize = (uint)sizeof(Win32Native.NOTIFYICONDATAW);
        nid.hWnd = _hwnd;
        nid.uID = TrayUid;
        nid.uFlags = Win32Native.NIF_MESSAGE | Win32Native.NIF_ICON | Win32Native.NIF_TIP;
        nid.uCallbackMessage = Win32Native.WM_APP_TRAY;
        nid.hIcon = _hIcon;
        CopyFixedString(nid.szTip, 128, tooltip);

        if (_added)
            _ = Win32Native.Shell_NotifyIconW(Win32Native.NIM_DELETE, &nid);
        _added = Win32Native.Shell_NotifyIconW(Win32Native.NIM_ADD, &nid) != 0;
    }

    public void ShowWarningToast(string title, string message)
    {
        if (!_added) return;
        Win32Native.NOTIFYICONDATAW nid = default;
        nid.cbSize = (uint)sizeof(Win32Native.NOTIFYICONDATAW);
        nid.hWnd = _hwnd;
        nid.uID = TrayUid;
        nid.uFlags = Win32Native.NIF_INFO;
        nid.dwInfoFlags = Win32Native.NIIF_WARNING | Win32Native.NIIF_NOSOUND;
        CopyFixedString(nid.szInfoTitle, 64, title);
        CopyFixedString(nid.szInfo, 256, message);
        _ = Win32Native.Shell_NotifyIconW(Win32Native.NIM_MODIFY, &nid);
    }

    public TrayMenuAction ShowContextMenu(
        OperatingState state,
        PowerOverrideMode powerMode,
        bool isSafeMode,
        BatteryMotionPolicy batteryPolicy = BatteryMotionPolicy.EcoStillOnBattery,
        bool showDesktopClock = true)
    {
        TrayDarkThemeHelper.EnsureWin11DarkPopupMenus();
        nint hMenu = Win32Native.CreatePopupMenu();
        if (hMenu == 0) return TrayMenuAction.None;

        try
        {
            string statusHeader = powerMode == PowerOverrideMode.ForcePaused
                ? "\u23F8  AuraDesk \u2014 Paused (Windows Wallpaper)"
                : state switch
                {
                    OperatingState.AcLive => "\u25CF  AuraDesk \u2014 Live Motion Active",
                    OperatingState.BatteryLivingStill => "\u25CF  AuraDesk \u2014 Battery Saver Still (0% GPU)",
                    OperatingState.FocusHubActive => "\u25CF  AuraDesk \u2014 Focus Timer Active",
                    OperatingState.AcOccludedSoftFreeze or OperatingState.AcOccludedDeepSuspend => "\u25D0  AuraDesk \u2014 Paused Behind Apps",
                    OperatingState.SafeMode => "\u25B2  AuraDesk \u2014 Safe Mode",
                    _ => "\u25CB  AuraDesk \u2014 Standby"
                };

            _ = Win32Native.AppendMenuW(hMenu, Win32Native.MF_STRING | Win32Native.MF_GRAYED, 0, statusHeader);
            _ = Win32Native.AppendMenuW(hMenu, Win32Native.MF_SEPARATOR, 0, null);

            if (powerMode == PowerOverrideMode.ForcePaused)
            {
                _ = Win32Native.AppendMenuW(hMenu, Win32Native.MF_STRING, (nuint)TrayMenuAction.ResumeFromPause, "Resume AuraDesk Wallpaper");
                _ = Win32Native.AppendMenuW(hMenu, Win32Native.MF_SEPARATOR, 0, null);
            }

            _ = Win32Native.AppendMenuW(hMenu, Win32Native.MF_STRING, (nuint)TrayMenuAction.OpenStudio, "Open AuraDesk...");
            _ = Win32Native.AppendMenuW(hMenu, Win32Native.MF_STRING, (nuint)TrayMenuAction.StartFocusNow, "Start 25m Focus Timer\tWin+Alt+F");

            uint clockFlags = Win32Native.MF_STRING | (showDesktopClock ? Win32Native.MF_CHECKED : 0u);
            _ = Win32Native.AppendMenuW(hMenu, clockFlags, (nuint)TrayMenuAction.ToggleDesktopClock, "Show Desktop Clock Overlay");

            _ = Win32Native.AppendMenuW(hMenu, Win32Native.MF_STRING, (nuint)TrayMenuAction.ToggleIcons, "Show / Hide Desktop Icons\tWin+Alt+D");
            _ = Win32Native.AppendMenuW(hMenu, Win32Native.MF_SEPARATOR, 0, null);

            uint allowBatFlags = Win32Native.MF_STRING | (batteryPolicy != BatteryMotionPolicy.EcoStillOnBattery ? Win32Native.MF_CHECKED : 0u);
            _ = Win32Native.AppendMenuW(hMenu, allowBatFlags, (nuint)TrayMenuAction.ToggleAllowOnBattery, "Play Live Wallpapers on Battery");

            uint ecoLockFlags = Win32Native.MF_STRING | (powerMode == PowerOverrideMode.ForceBatteryStill ? Win32Native.MF_CHECKED : 0u);
            _ = Win32Native.AppendMenuW(hMenu, ecoLockFlags, (nuint)TrayMenuAction.ToggleBatteryOverride, "Pause Motion (Static Clock Mode)");

            if (isSafeMode)
                _ = Win32Native.AppendMenuW(hMenu, Win32Native.MF_STRING, (nuint)TrayMenuAction.ResetSafeMode, "Resume Live Engine");

            _ = Win32Native.AppendMenuW(hMenu, Win32Native.MF_SEPARATOR, 0, null);
            _ = Win32Native.AppendMenuW(hMenu, Win32Native.MF_STRING, (nuint)TrayMenuAction.ExitAuraDesk, "Quit & Restore Windows Wallpaper");

            _ = Win32Native.GetCursorPos(out Win32Native.POINT pt);
            _ = Win32Native.SetForegroundWindow(_hwnd);
            int cmd = Win32Native.TrackPopupMenu(
                hMenu,
                Win32Native.TPM_RIGHTBUTTON | Win32Native.TPM_RETURNCMD | Win32Native.TPM_NONOTIFY,
                pt.X, pt.Y, 0, _hwnd, 0);
            _ = Win32Native.PostMessageW(_hwnd, Win32Native.WM_NULL, 0, 0);
            return (TrayMenuAction)cmd;
        }
        finally
        {
            _ = Win32Native.DestroyMenu(hMenu);
        }
    }

    private static void CopyFixedString(char* dest, int capacity, string text)
    {
        int copyLen = Math.Min(text.Length, capacity - 1);
        text.AsSpan(0, copyLen).CopyTo(new Span<char>(dest, capacity));
        dest[copyLen] = '\0';
    }

    public void Dispose()
    {
        if (!_added) return;
        Win32Native.NOTIFYICONDATAW nid = default;
        nid.cbSize = (uint)sizeof(Win32Native.NOTIFYICONDATAW);
        nid.hWnd = _hwnd;
        nid.uID = TrayUid;
        _ = Win32Native.Shell_NotifyIconW(Win32Native.NIM_DELETE, &nid);
        _added = false;
    }
}
