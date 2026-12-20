using AuraDesk.Core.Interop;
using AuraDesk.Shared.Diagnostics;

namespace AuraDesk.Core.Tray;

internal sealed class HotkeyController : IDisposable
{
    public const int ToggleIconsHotkeyId = 0xA001;
    private const uint CmdToggleDesktopIcons = 0x7402;
    private const uint VkD = 0x44;

    private readonly nint _hwnd;
    private readonly BoundedLogWriter _log;
    private bool _registered;

    public HotkeyController(nint hwnd, BoundedLogWriter log)
    {
        _hwnd = hwnd;
        _log = log;
        _registered = Win32Native.RegisterHotKey(
            _hwnd,
            ToggleIconsHotkeyId,
            Win32Native.MOD_WIN | Win32Native.MOD_ALT | Win32Native.MOD_NOREPEAT,
            VkD) != 0;

        if (!_registered)
            _log.Warn("Win+Alt+D hotkey already claimed by another process.");
    }

    public static bool ToggleDesktopIcons()
    {
        nint hDefView = FindDesktopDefView();
        if (hDefView == 0) return false;

        return Win32Native.SendMessageTimeoutW(
            hDefView,
            Win32Native.WM_COMMAND,
            CmdToggleDesktopIcons,
            0,
            Win32Native.SMTO_ABORTIFHUNG,
            500,
            out _) != 0;
    }

    private static nint FindDesktopDefView()
    {
        nint progman = Win32Native.FindWindowW("Progman", null);
        if (progman != 0)
        {
            nint defView = Win32Native.FindWindowExW(progman, 0, "SHELLDLL_DefView", null);
            if (defView != 0) return defView;
        }

        // Fallback for <=23H2 Branch B where SHELLDLL_DefView was reparented under WorkerW
        nint workerW = 0;
        while ((workerW = Win32Native.FindWindowExW(0, workerW, "WorkerW", null)) != 0)
        {
            nint defView = Win32Native.FindWindowExW(workerW, 0, "SHELLDLL_DefView", null);
            if (defView != 0) return defView;
        }

        return 0;
    }

    public void Dispose()
    {
        if (_registered)
        {
            _ = Win32Native.UnregisterHotKey(_hwnd, ToggleIconsHotkeyId);
            _registered = false;
        }
    }
}