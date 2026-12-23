using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;
using AuraDesk.Core.Interop;
using AuraDesk.Core.Rendering;
using AuraDesk.Shared.Diagnostics;
using AuraDesk.Shared.Paths;

namespace AuraDesk.Core.Desktop;

internal readonly record struct MonitorDescriptor(string DeviceName, nint HMonitor, Win32Native.RECT ScreenRect, Win32Native.RECT WorkRect);

internal enum DesktopBranch : byte
{
    BranchA_Win11LayeredProgman = 1,
    BranchB_LegacyWorkerW = 2
}

internal sealed unsafe class DesktopAttacher : IDisposable
{
    private readonly BoundedLogWriter _log;
    private readonly Dictionary<string, DesktopHostWindow> _hosts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DesktopHudOverlayWindow> _hudWindows = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, nint> _workerWebHwnds = new(StringComparer.OrdinalIgnoreCase);
    private List<MonitorDescriptor> _lastMonitors = [];

    public DesktopBranch ActiveBranch { get; private set; }
    public uint OsBuildNumber { get; }
    public nint CurrentParentHwnd { get; private set; }
    public nint DefViewHwnd { get; private set; }
    public nint BackgroundWorkerWHwnd { get; private set; }
    public int ParentOriginX { get; private set; }
    public int ParentOriginY { get; private set; }
    public int ActiveMonitorCount => _hosts.Count;
    public IReadOnlyList<MonitorDescriptor> Monitors => _lastMonitors;

    public IDesktopSurfacePainter? Painter { get; set; }
    public BatteryScenePainter? HudPainter { get; set; }

    public DesktopAttacher(BoundedLogWriter log)
    {
        _log = log;
        OsBuildNumber = QueryOsBuildNumber();
    }

    public bool AttachOrReconcile()
    {
        nint progman = Win32Native.FindWindowW("Progman", null);
        if (progman == 0) return false;

        _ = Win32Native.SendMessageTimeoutW(progman, Win32Native.WM_SPAWN_WORKERW, 0xD, 0x1, Win32Native.SMTO_NORMAL, 1000, out _);
        _ = Win32Native.SendMessageTimeoutW(progman, Win32Native.WM_SPAWN_WORKERW, 0, 0, Win32Native.SMTO_NORMAL, 1000, out _);

        nint defViewUnderProgman = Win32Native.FindWindowExW(progman, 0, "SHELLDLL_DefView", null);
        nint targetParent;

        if (defViewUnderProgman != 0)
        {
            ActiveBranch = DesktopBranch.BranchA_Win11LayeredProgman;
            DefViewHwnd = defViewUnderProgman;
            BackgroundWorkerWHwnd = Win32Native.FindWindowExW(progman, 0, "WorkerW", null);
            targetParent = progman;
        }
        else
        {
            ActiveBranch = DesktopBranch.BranchB_LegacyWorkerW;
            (DefViewHwnd, BackgroundWorkerWHwnd) = FindBranchBWorkerW();
            targetParent = BackgroundWorkerWHwnd;
        }

        if (targetParent == 0 || DefViewHwnd == 0) return false;

        if (CurrentParentHwnd != 0 && CurrentParentHwnd != targetParent)
        {
            _workerWebHwnds.Clear();
            DestroyAllHosts();
        }
        CurrentParentHwnd = targetParent;

        List<MonitorDescriptor> monitors = EnumerateMonitors();
        if (monitors.Count == 0) return false;
        _lastMonitors = monitors;

        int originX = Win32Native.GetSystemMetrics(Win32Native.SM_XVIRTUALSCREEN);
        int originY = Win32Native.GetSystemMetrics(Win32Native.SM_YVIRTUALSCREEN);
        if (Win32Native.GetWindowRect(targetParent, out Win32Native.RECT parentRect) != 0 && parentRect.Width > 0)
        {
            originX = parentRect.Left;
            originY = parentRect.Top;
        }
        ParentOriginX = originX;
        ParentOriginY = originY;

        HashSet<string> liveNames = new(monitors.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var m in monitors) liveNames.Add(m.DeviceName);

        foreach (string existingKey in _hosts.Keys.ToArray())
        {
            if (!liveNames.Contains(existingKey))
            {
                _hosts[existingKey].Dispose();
                _hosts.Remove(existingKey);
            }
        }
        foreach (string existingHud in _hudWindows.Keys.ToArray())
        {
            if (!liveNames.Contains(existingHud))
            {
                _hudWindows[existingHud].Dispose();
                _hudWindows.Remove(existingHud);
            }
        }

        nint zAnchor = ActiveBranch == DesktopBranch.BranchA_Win11LayeredProgman ? DefViewHwnd : 0;

        foreach (MonitorDescriptor mon in monitors)
        {
            Win32Native.RECT rel = ComputeRelativeBounds(mon.ScreenRect, originX, originY);

            if (!_hudWindows.TryGetValue(mon.DeviceName, out DesktopHudOverlayWindow? hud) || Win32Native.IsWindow(hud.Handle) == 0)
            {
                hud?.Dispose();
                hud = new DesktopHudOverlayWindow(mon.DeviceName, targetParent, rel, _log);
                if (hud.Handle != 0)
                    _hudWindows[mon.DeviceName] = hud;
            }

            if (hud.Handle != 0)
            {
                hud.UpdateZOrderAndBounds(rel, zAnchor);
                zAnchor = hud.Handle;
            }

            if (_workerWebHwnds.TryGetValue(mon.DeviceName, out nint webHwnd))
            {
                if (Win32Native.IsWindow(webHwnd) != 0)
                {
                    if (zAnchor != 0)
                    {
                        _ = Win32Native.SetWindowPos(
                            webHwnd, zAnchor, 0, 0, 0, 0,
                            Win32Native.SWP_ASYNCWINDOWPOS | Win32Native.SWP_NOMOVE | Win32Native.SWP_NOSIZE | Win32Native.SWP_NOACTIVATE | Win32Native.SWP_NOOWNERZORDER | Win32Native.SWP_NOSENDCHANGING);
                    }
                    zAnchor = webHwnd;
                }
                else
                {
                    _workerWebHwnds.Remove(mon.DeviceName);
                }
            }

            if (!_hosts.TryGetValue(mon.DeviceName, out DesktopHostWindow? host) || Win32Native.IsWindow(host.Handle) == 0)
            {
                host?.Dispose();
                host = new DesktopHostWindow(mon.DeviceName, mon.HMonitor, targetParent, rel, Painter);
                if (host.Handle == 0) return false;
                _hosts[mon.DeviceName] = host;
            }

            host.Painter = Painter;
            host.UpdatePlacement(mon.HMonitor, rel, zAnchor);
            zAnchor = host.Handle;
        }

        if (ActiveBranch == DesktopBranch.BranchA_Win11LayeredProgman && BackgroundWorkerWHwnd != 0 && zAnchor != 0)
        {
            _ = Win32Native.SetWindowPos(
                BackgroundWorkerWHwnd, 1 /* HWND_BOTTOM */, 0, 0, 0, 0,
                Win32Native.SWP_ASYNCWINDOWPOS | Win32Native.SWP_NOMOVE | Win32Native.SWP_NOSIZE | Win32Native.SWP_NOACTIVATE | Win32Native.SWP_NOOWNERZORDER | Win32Native.SWP_NOSENDCHANGING);
        }

        return true;
    }

    public nint GetZAnchorForWebSurface(string monitorDeviceName)
    {
        if (_hudWindows.TryGetValue(monitorDeviceName, out DesktopHudOverlayWindow? hud) && hud.Handle != 0 && Win32Native.IsWindow(hud.Handle) != 0)
            return hud.Handle;
        return ActiveBranch == DesktopBranch.BranchA_Win11LayeredProgman ? DefViewHwnd : 0;
    }

    public void RefreshHudOverlays(bool allowVisible)
    {
        foreach (DesktopHudOverlayWindow hud in _hudWindows.Values)
            hud.RefreshAndPaint(HudPainter, allowVisible);
    }

    public bool IsHealthy()
    {
        if (CurrentParentHwnd == 0 || Win32Native.IsWindow(CurrentParentHwnd) == 0 || _hosts.Count == 0)
            return false;

        foreach (DesktopHostWindow host in _hosts.Values)
        {
            if (Win32Native.IsWindow(host.Handle) == 0 || Win32Native.GetParent(host.Handle) != CurrentParentHwnd)
                return false;
        }

        if (ActiveBranch == DesktopBranch.BranchA_Win11LayeredProgman)
        {
            nint child = Win32Native.GetWindow(CurrentParentHwnd, Win32Native.GW_CHILD);
            bool seenDefView = false;
            while (child != 0)
            {
                if (child == DefViewHwnd) seenDefView = true;
                foreach (DesktopHostWindow host in _hosts.Values)
                {
                    if (child == host.Handle && !seenDefView) return false;
                }
                foreach (DesktopHudOverlayWindow hud in _hudWindows.Values)
                {
                    if (child == hud.Handle && !seenDefView) return false;
                }
                child = Win32Native.GetWindow(child, Win32Native.GW_HWNDNEXT);
            }
        }

        return true;
    }

    public string InspectHierarchySummary()
    {
        if (CurrentParentHwnd == 0) return "NotAttached";
        StringBuilder sb = new();
        sb.Append($"Branch={ActiveBranch}(Build={OsBuildNumber}) Parent=0x{CurrentParentHwnd:X} Order=[");

        char* clsBuf = stackalloc char[64];
        nint child = Win32Native.GetWindow(CurrentParentHwnd, Win32Native.GW_CHILD);
        bool first = true;
        while (child != 0)
        {
            int len = Win32Native.GetClassNameW(child, clsBuf, 64);
            string cls = len > 0 ? new string(clsBuf, 0, len) : "?";
            if (!first) sb.Append(" -> ");
            sb.Append($"{cls}(0x{child:X})");
            first = false;
            child = Win32Native.GetWindow(child, Win32Native.GW_HWNDNEXT);
        }
        sb.Append(']');
        return sb.ToString();
    }

    public static Win32Native.RECT ComputeRelativeBounds(Win32Native.RECT monitorScreenRect, int parentOriginX, int parentOriginY) =>
        new()
        {
            Left = monitorScreenRect.Left - parentOriginX,
            Top = monitorScreenRect.Top - parentOriginY,
            Right = monitorScreenRect.Right - parentOriginX,
            Bottom = monitorScreenRect.Bottom - parentOriginY
        };

    public void RegisterWorkerWebHwnd(string monitorDeviceName, nint webHwnd)
    {
        _workerWebHwnds[monitorDeviceName] = webHwnd;
        _ = AttachOrReconcile();
    }

    public void ClearWorkerWebHwnds()
    {
        if (_workerWebHwnds.Count == 0) return;
        _workerWebHwnds.Clear();
        _ = AttachOrReconcile();
    }

    public void RepaintAll(bool synchronous = false)
    {
        foreach (DesktopHostWindow host in _hosts.Values)
            host.RequestRepaint(synchronous);
    }

    public void DetachSurfacesOnly()
    {
        _workerWebHwnds.Clear();
        DestroyAllHosts();
    }

    public static List<MonitorDescriptor> EnumerateMonitors()
    {
        List<MonitorDescriptor> list = new(4);
        GCHandle handle = GCHandle.Alloc(list);
        try
        {
            _ = Win32Native.EnumDisplayMonitors(0, null, &MonitorEnumCallback, GCHandle.ToIntPtr(handle));
        }
        finally
        {
            handle.Free();
        }
        return list;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int MonitorEnumCallback(nint hMonitor, nint hdcMonitor, Win32Native.RECT* lprcMonitor, nint dwData)
    {
        if (GCHandle.FromIntPtr(dwData).Target is List<MonitorDescriptor> list)
        {
            Win32Native.MONITORINFOEXW mi = default;
            mi.cbSize = (uint)sizeof(Win32Native.MONITORINFOEXW);
            if (Win32Native.GetMonitorInfoW(hMonitor, &mi) != 0)
            {
                list.Add(new MonitorDescriptor(new string(mi.szDevice), hMonitor, mi.rcMonitor, mi.rcWork));
            }
        }
        return 1;
    }

    private static (nint DefView, nint BgWorkerW) FindBranchBWorkerW()
    {
        nint worker = 0;
        while ((worker = Win32Native.FindWindowExW(0, worker, "WorkerW", null)) != 0)
        {
            nint defView = Win32Native.FindWindowExW(worker, 0, "SHELLDLL_DefView", null);
            if (defView != 0)
                return (defView, Win32Native.FindWindowExW(0, worker, "WorkerW", null));
        }
        return (0, 0);
    }

    private static uint QueryOsBuildNumber()
    {
        Win32Native.OSVERSIONINFOEXW osvi = default;
        osvi.dwOSVersionInfoSize = (uint)sizeof(Win32Native.OSVERSIONINFOEXW);
        return Win32Native.RtlGetVersion(&osvi) == 0 ? osvi.dwBuildNumber : (uint)Environment.OSVersion.Version.Build;
    }

    private void DestroyAllHosts()
    {
        foreach (DesktopHudOverlayWindow hud in _hudWindows.Values)
            hud.Dispose();
        _hudWindows.Clear();

        foreach (DesktopHostWindow host in _hosts.Values)
            host.Dispose();
        _hosts.Clear();
    }

    public static string? CaptureCurrentOsWallpaperPath()
    {
        try
        {
            using RegistryKey? deskKey = Registry.CurrentUser.OpenSubKey(@"Control Panel\Desktop");
            string? path = deskKey?.GetValue("WallPaper") as string;
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path) && !path.StartsWith(AppPaths.RootDir, StringComparison.OrdinalIgnoreCase))
                return path;
        }
        catch { }
        return null;
    }

    public static void RestoreWindowsDesktopWallpaper(string? savedPath)
    {
        string? target = !string.IsNullOrWhiteSpace(savedPath) && File.Exists(savedPath) ? savedPath : CaptureCurrentOsWallpaperPath();
        if (!string.IsNullOrWhiteSpace(target))
            _ = Win32Native.SystemParametersInfoW(Win32Native.SPI_SETDESKWALLPAPER, 0, target, Win32Native.SPIF_SENDCHANGE);

        nint progman = Win32Native.FindWindowW("Progman", null);
        if (progman != 0)
            _ = Win32Native.RedrawWindow(progman, null, 0, Win32Native.RDW_INVALIDATE | Win32Native.RDW_ERASE | Win32Native.RDW_ALLCHILDREN | Win32Native.RDW_UPDATENOW | Win32Native.RDW_FRAME);
    }

    public void Dispose()
    {
        DestroyAllHosts();
        RestoreWindowsDesktopWallpaper(null);
    }
}
