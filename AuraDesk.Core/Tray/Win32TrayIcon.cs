using System.Diagnostics;
using AuraDesk.Core.Interop;
using AuraDesk.Core.System;
using AuraDesk.Shared.Models;

namespace AuraDesk.Core.Tray;

internal enum TrayMenuAction : int
{
    None = 0,
    OpenStudio = 100,
    ToggleIcons = 101,
    ToggleBatteryOverride = 102,
    ResetSafeMode = 103,
    ExitAuraDesk = 199
}

internal sealed unsafe class Win32TrayIcon : IDisposable
{
    public const uint WM_LBUTTONDBLCLK = 0x0203;
    private const uint TrayUid = 1;
    private readonly nint _hwnd;
    private readonly nint _hIcon;
    private bool _added;

    public Win32TrayIcon(nint hwnd)
    {
        _hwnd = hwnd;
        _hIcon = Win32Native.LoadIconW(0, Win32Native.IDI_APPLICATION);
        AddOrRestoreIcon("AuraDesk Daemon (Double-click for Studio)");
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
        {
            _ = Process.Start(new ProcessStartInfo(sibling) { UseShellExecute = true });
        }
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

    public TrayMenuAction ShowContextMenu(OperatingState state, PowerOverrideMode powerMode, bool isSafeMode)
    {
        nint hMenu = Win32Native.CreatePopupMenu();
        if (hMenu == 0) return TrayMenuAction.None;

        try
        {
            double ramMb = ProcessHardening.GetPrivateWorkingSetBytes() / (1024.0 * 1024.0);
            _ = Win32Native.AppendMenuW(hMenu, Win32Native.MF_STRING | Win32Native.MF_GRAYED, 0, $"AuraDesk [{state}] • {ramMb:F1} MB");
            _ = Win32Native.AppendMenuW(hMenu, Win32Native.MF_SEPARATOR, 0, null);
            _ = Win32Native.AppendMenuW(hMenu, Win32Native.MF_STRING, (nuint)TrayMenuAction.OpenStudio, "Open AuraDesk Studio...");
            _ = Win32Native.AppendMenuW(hMenu, Win32Native.MF_STRING, (nuint)TrayMenuAction.ToggleIcons, "Toggle Desktop Icons (Win+Alt+D)");

            uint forceBatFlags = Win32Native.MF_STRING | (powerMode == PowerOverrideMode.ForceBatteryStill ? Win32Native.MF_CHECKED : 0u);
            _ = Win32Native.AppendMenuW(hMenu, forceBatFlags, (nuint)TrayMenuAction.ToggleBatteryOverride, "Force Battery 'Living Still' Mode");

            if (isSafeMode)
                _ = Win32Native.AppendMenuW(hMenu, Win32Native.MF_STRING, (nuint)TrayMenuAction.ResetSafeMode, "Reset Safe Mode Circuit Breaker");

            _ = Win32Native.AppendMenuW(hMenu, Win32Native.MF_SEPARATOR, 0, null);
            _ = Win32Native.AppendMenuW(hMenu, Win32Native.MF_STRING, (nuint)TrayMenuAction.ExitAuraDesk, "Exit AuraDesk");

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