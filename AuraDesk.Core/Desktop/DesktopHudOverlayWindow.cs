using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using SkiaSharp;
using AuraDesk.Core.Interop;
using AuraDesk.Core.Rendering;
using AuraDesk.Shared.Diagnostics;

namespace AuraDesk.Core.Desktop;

internal sealed unsafe partial class DesktopHudOverlayWindow : IDisposable
{
    private const string HudClassName = "AuraDesk_DesktopHudWnd";
    private const uint WmNcHitTest = 0x0084;
    private const nint HtTransparent = -1;
    private const uint SwpHideWindow = 0x0080;
    private const uint UlwAlpha = 0x00000002;
    private const byte AcSrcOver = 0x00;
    private const byte AcSrcAlpha = 0x01;

    private static ushort s_classAtom;
    private readonly BoundedLogWriter _log;
    private bool _visible;

    [StructLayout(LayoutKind.Sequential)]
    private struct SIZE { public int cx, cy; }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct BLENDFUNCTION
    {
        public byte BlendOp;
        public byte BlendFlags;
        public byte SourceConstantAlpha;
        public byte AlphaFormat;
    }

    [LibraryImport("user32.dll", SetLastError = true)]
    private static partial nint GetDC(nint hWnd);

    [LibraryImport("user32.dll")]
    private static partial int ReleaseDC(nint hWnd, nint hDC);

    [LibraryImport("user32.dll", SetLastError = true)]
    private static partial int UpdateLayeredWindow(
        nint hWnd, nint hdcDst, Win32Native.POINT* pptDst, SIZE* psize,
        nint hdcSrc, Win32Native.POINT* pptSrc, uint crKey, BLENDFUNCTION* pblend, uint dwFlags);

    [LibraryImport("gdi32.dll", SetLastError = true)]
    private static partial nint CreateDIBSection(
        nint hdc, Win32Native.BITMAPINFO* pbmi, uint usage, out void* ppvBits, nint hSection, uint offset);

    [LibraryImport("gdi32.dll", SetLastError = true)]
    private static partial nint SelectObject(nint hdc, nint h);

    [LibraryImport("kernel32.dll")]
    private static partial uint GetCurrentThreadId();

    [LibraryImport("user32.dll", SetLastError = true)]
    private static partial int AttachThreadInput(uint idAttach, uint idAttachTo, int fAttach);

    public string DeviceName { get; }
    public nint Handle { get; private set; }
    public Win32Native.RECT MonitorRelativeBounds { get; private set; }

    public DesktopHudOverlayWindow(string deviceName, nint parentHwnd, Win32Native.RECT monitorRelativeBounds, BoundedLogWriter log)
    {
        DeviceName = deviceName;
        MonitorRelativeBounds = monitorRelativeBounds;
        _log = log;
        EnsureClassRegistered();
        CreateLayeredHudWindow(parentHwnd, monitorRelativeBounds);
    }

    public void UpdateZOrderAndBounds(Win32Native.RECT monitorRelativeBounds, nint insertAfterHwnd)
    {
        MonitorRelativeBounds = monitorRelativeBounds;
        if (Handle == 0) return;

        _ = Win32Native.SetWindowPos(
            Handle,
            insertAfterHwnd,
            0, 0, 0, 0,
            Win32Native.SWP_NOMOVE | Win32Native.SWP_NOSIZE | Win32Native.SWP_NOACTIVATE | Win32Native.SWP_NOOWNERZORDER | Win32Native.SWP_NOSENDCHANGING);
    }

    public void RefreshAndPaint(BatteryScenePainter? painter, bool allowVisible)
    {
        if (Handle == 0) return;

        int monW = MonitorRelativeBounds.Width;
        int monH = MonitorRelativeBounds.Height;
        if (!allowVisible || painter is null || monW <= 0 || monH <= 0 ||
            !painter.TryComputeHudWindowLayout(DeviceName, monW, monH, out int localX, out int localY, out int winW, out int winH, out string? mediaLabel))
        {
            HideOverlay();
            return;
        }

        int relX = MonitorRelativeBounds.Left + localX;
        int relY = MonitorRelativeBounds.Top + localY;

        nint screenDc = GetDC(0);
        if (screenDc == 0) return;
        nint memDc = Win32Native.CreateCompatibleDC(screenDc);
        nint hDib = 0;
        nint oldBmp = 0;

        try
        {
            if (memDc == 0) return;

            Win32Native.BITMAPINFO bmi = default;
            bmi.bmiHeader.biSize = (uint)sizeof(Win32Native.BITMAPINFOHEADER);
            bmi.bmiHeader.biWidth = winW;
            bmi.bmiHeader.biHeight = -winH;
            bmi.bmiHeader.biPlanes = 1;
            bmi.bmiHeader.biBitCount = 32;

            hDib = CreateDIBSection(screenDc, &bmi, Win32Native.DIB_RGB_COLORS, out void* bits, 0, 0);
            if (hDib == 0 || bits == null) return;
            oldBmp = SelectObject(memDc, hDib);

            SKImageInfo info = new(winW, winH, SKColorType.Bgra8888, SKAlphaType.Premul);
            using (SKSurface? skSurface = SKSurface.Create(info, (nint)bits, winW * 4))
            {
                if (skSurface is null) return;
                painter.DrawHudIntoOverlaySurface(skSurface.Canvas, DeviceName, monW, monH, localX, localY, mediaLabel);
                skSurface.Canvas.Flush();
            }

            _ = Win32Native.SetWindowPos(
                Handle, 0, relX, relY, winW, winH,
                0x0004 /* SWP_NOZORDER */ | Win32Native.SWP_NOACTIVATE | Win32Native.SWP_NOOWNERZORDER | Win32Native.SWP_NOSENDCHANGING);

            SIZE sz = new() { cx = winW, cy = winH };
            Win32Native.POINT ptSrc = default;
            BLENDFUNCTION blend = new()
            {
                BlendOp = AcSrcOver,
                BlendFlags = 0,
                SourceConstantAlpha = 255,
                AlphaFormat = AcSrcAlpha
            };

            int ok = UpdateLayeredWindow(Handle, screenDc, null, &sz, memDc, &ptSrc, 0, &blend, UlwAlpha);
            if (ok == 0)
            {
                _log.Warn($"DesktopHudOverlayWindow UpdateLayeredWindow failed on {DeviceName} (err={Marshal.GetLastPInvokeError()}).");
                return;
            }

            if (!_visible)
            {
                _ = Win32Native.ShowWindow(Handle, Win32Native.SW_SHOWNOACTIVATE);
                _visible = true;
            }
        }
        finally
        {
            SKGraphics.PurgeAllCaches();
            if (oldBmp != 0 && memDc != 0) _ = SelectObject(memDc, oldBmp);
            if (hDib != 0) _ = Win32Native.DeleteObject(hDib);
            if (memDc != 0) _ = Win32Native.DeleteDC(memDc);
            _ = ReleaseDC(0, screenDc);
        }
    }

    public void HideOverlay()
    {
        if (Handle == 0 || !_visible) return;
        _ = Win32Native.SetWindowPos(
            Handle, 0, 0, 0, 0, 0,
            SwpHideWindow | Win32Native.SWP_NOMOVE | Win32Native.SWP_NOSIZE | 0x0004 /* SWP_NOZORDER */ | Win32Native.SWP_NOACTIVATE | Win32Native.SWP_NOSENDCHANGING);
        _visible = false;
    }

    private static void EnsureClassRegistered()
    {
        if (s_classAtom != 0) return;
        nint hInst = Win32Native.GetModuleHandleW(null);
        fixed (char* clsPtr = HudClassName)
        {
            Win32Native.WNDCLASSEXW wcex = default;
            wcex.cbSize = (uint)sizeof(Win32Native.WNDCLASSEXW);
            wcex.lpfnWndProc = &HudWndProc;
            wcex.hInstance = hInst;
            wcex.lpszClassName = clsPtr;
            s_classAtom = Win32Native.RegisterClassExW(&wcex);
        }
    }

    private void CreateLayeredHudWindow(nint parentHwnd, Win32Native.RECT monRel)
    {
        nint hInst = Win32Native.GetModuleHandleW(null);
        fixed (char* clsPtr = HudClassName)
        fixed (char* titlePtr = "AuraDeskHudOverlay")
        {
            Handle = Win32Native.CreateWindowExW(
                Win32Native.WS_EX_LAYERED | Win32Native.WS_EX_TRANSPARENT | Win32Native.WS_EX_NOACTIVATE | Win32Native.WS_EX_NOPARENTNOTIFY | Win32Native.WS_EX_TOOLWINDOW,
                clsPtr,
                titlePtr,
                Win32Native.WS_CHILD | Win32Native.WS_CLIPSIBLINGS,
                monRel.Left + 24, monRel.Top + 24, 240, 96,
                parentHwnd,
                0,
                hInst,
                null);
        }

        if (Handle != 0)
        {
            uint parentTid = Win32Native.GetWindowThreadProcessId(parentHwnd, out _);
            uint myTid = GetCurrentThreadId();
            if (parentTid != 0 && parentTid != myTid)
                _ = AttachThreadInput(myTid, parentTid, 0);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static nint HudWndProc(nint hwnd, uint msg, nuint wParam, nint lParam)
    {
        if (msg == WmNcHitTest) return HtTransparent;
        if (msg == Win32Native.WM_ERASEBKGND) return 1;
        return Win32Native.DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    public void Dispose()
    {
        _visible = false;
        if (Handle != 0)
        {
            _ = Win32Native.DestroyWindow(Handle);
            Handle = 0;
        }
    }
}
