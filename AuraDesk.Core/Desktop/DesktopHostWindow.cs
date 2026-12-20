using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using AuraDesk.Core.Interop;

namespace AuraDesk.Core.Desktop;

internal interface IDesktopSurfacePainter
{
    void PaintSurface(nint hdc, string monitorDeviceName, int width, int height);
}

internal sealed unsafe class DesktopHostWindow : IDisposable
{
    private const string HostClassName = "AuraDesk_DesktopHostWnd";
    private static ushort s_classAtom;
    private static readonly ConcurrentDictionary<nint, DesktopHostWindow> s_instances = new();

    public string DeviceName { get; }
    public nint HMonitor { get; private set; }
    public nint Handle { get; private set; }
    public Win32Native.RECT RelativeBounds { get; private set; }
    public IDesktopSurfacePainter? Painter { get; set; }

    public DesktopHostWindow(string deviceName, nint hMonitor, nint parentHwnd, Win32Native.RECT relativeBounds, IDesktopSurfacePainter? painter)
    {
        DeviceName = deviceName;
        HMonitor = hMonitor;
        RelativeBounds = relativeBounds;
        Painter = painter;

        EnsureClassRegistered();
        CreateChildSurface(parentHwnd, relativeBounds);
    }

    public void UpdatePlacement(nint hMonitor, Win32Native.RECT relativeBounds, nint insertAfterHwnd)
    {
        HMonitor = hMonitor;
        RelativeBounds = relativeBounds;
        if (Handle == 0) return;

        _ = Win32Native.SetWindowPos(
            Handle,
            insertAfterHwnd,
            relativeBounds.Left,
            relativeBounds.Top,
            relativeBounds.Width,
            relativeBounds.Height,
            Win32Native.SWP_NOACTIVATE | Win32Native.SWP_NOOWNERZORDER | Win32Native.SWP_NOSENDCHANGING | Win32Native.SWP_SHOWWINDOW);
    }

    public void RequestRepaint(bool synchronous = false)
    {
        if (Handle == 0) return;
        if (synchronous)
            _ = Win32Native.RedrawWindow(Handle, null, 0, Win32Native.RDW_INVALIDATE | Win32Native.RDW_UPDATENOW);
        else
            _ = Win32Native.InvalidateRect(Handle, null, 0);
    }

    private static void EnsureClassRegistered()
    {
        if (s_classAtom != 0) return;

        nint hInst = Win32Native.GetModuleHandleW(null);
        fixed (char* clsPtr = HostClassName)
        {
            Win32Native.WNDCLASSEXW wcex = default;
            wcex.cbSize = (uint)sizeof(Win32Native.WNDCLASSEXW);
            wcex.style = 0; // Zero CS_OWNDC/CS_CLASSDC for WS_EX_LAYERED child compatibility
            wcex.lpfnWndProc = &HostWndProc;
            wcex.hInstance = hInst;
            wcex.lpszClassName = clsPtr;

            s_classAtom = Win32Native.RegisterClassExW(&wcex);
        }
    }

    private void CreateChildSurface(nint parentHwnd, Win32Native.RECT r)
    {
        nint hInst = Win32Native.GetModuleHandleW(null);
        fixed (char* clsPtr = HostClassName)
        fixed (char* titlePtr = "AuraDeskSurface")
        {
            Handle = Win32Native.CreateWindowExW(
                Win32Native.WS_EX_LAYERED | Win32Native.WS_EX_NOACTIVATE | Win32Native.WS_EX_NOPARENTNOTIFY | Win32Native.WS_EX_TOOLWINDOW,
                clsPtr,
                titlePtr,
                Win32Native.WS_CHILD | Win32Native.WS_CLIPSIBLINGS,
                r.Left,
                r.Top,
                r.Width,
                r.Height,
                parentHwnd,
                0,
                hInst,
                null);
        }

        if (Handle != 0)
        {
            s_instances[Handle] = this;
            _ = Win32Native.SetLayeredWindowAttributes(Handle, 0, 255, Win32Native.LWA_ALPHA);
            _ = Win32Native.ShowWindow(Handle, Win32Native.SW_SHOWNOACTIVATE);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static nint HostWndProc(nint hwnd, uint msg, nuint wParam, nint lParam)
    {
        if (msg == Win32Native.WM_ERASEBKGND)
            return 1;

        if (msg == Win32Native.WM_PAINT)
        {
            nint hdc = Win32Native.BeginPaint(hwnd, out Win32Native.PAINTSTRUCT ps);
            if (hdc != 0)
            {
                if (s_instances.TryGetValue(hwnd, out DesktopHostWindow? self))
                {
                    int w = self.RelativeBounds.Width;
                    int h = self.RelativeBounds.Height;
                    if (self.Painter is not null)
                    {
                        self.Painter.PaintSurface(hdc, self.DeviceName, w, h);
                    }
                    else
                    {
                        Win32Native.RECT fill = new() { Left = 0, Top = 0, Right = w, Bottom = h };
                        nint brush = Win32Native.CreateSolidBrush(0x00241A12);
                        _ = Win32Native.FillRect(hdc, ref fill, brush);
                        _ = Win32Native.DeleteObject(brush);
                    }
                }
                _ = Win32Native.EndPaint(hwnd, ref ps);
            }
            return 0;
        }

        return Win32Native.DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    public void Dispose()
    {
        if (Handle != 0)
        {
            s_instances.TryRemove(Handle, out _);
            _ = Win32Native.DestroyWindow(Handle);
            Handle = 0;
        }
    }
}