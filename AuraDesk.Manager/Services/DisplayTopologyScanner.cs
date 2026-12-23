using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace AuraDesk.Manager.Services;

public sealed record ConnectedMonitorInfo(
    int Index,
    string DeviceName,
    int Left,
    int Top,
    int Width,
    int Height,
    int RefreshHz,
    bool IsPrimary);

public static unsafe partial class DisplayTopologyScanner
{
    private const uint MonitorInfoPrimary = 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MONITORINFOEXW
    {
        public uint cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
        public fixed char szDevice[32];
    }

    [LibraryImport("user32.dll")]
    private static partial int EnumDisplayMonitors(
        nint hdc,
        RECT* lprcClip,
        delegate* unmanaged[Stdcall]<nint, nint, RECT*, nint, int> lpfnEnum,
        nint dwData);

    [LibraryImport("user32.dll")]
    private static partial int GetMonitorInfoW(nint hMonitor, MONITORINFOEXW* lpmi);

    public static IReadOnlyList<ConnectedMonitorInfo> QueryConnectedMonitors()
    {
        List<ConnectedMonitorInfo> raw = [];
        GCHandle handle = GCHandle.Alloc(raw);
        try
        {
            _ = EnumDisplayMonitors(0, null, &EnumMonitorCallback, GCHandle.ToIntPtr(handle));
        }
        finally
        {
            handle.Free();
        }

        var (pw, ph, phz) = LaptopOptimizerService.GetNativePrimaryPanelMode();
        if (raw.Count == 0)
            return [new ConnectedMonitorInfo(1, @"\\.\DISPLAY1", 0, 0, (int)pw, (int)ph, (int)phz, true)];

        List<ConnectedMonitorInfo> ordered = raw
            .OrderByDescending(m => m.IsPrimary)
            .ThenBy(m => m.Left)
            .ToList();

        for (int i = 0; i < ordered.Count; i++)
        {
            ConnectedMonitorInfo m = ordered[i];
            var (_, _, monHz) = LaptopOptimizerService.GetNativeDisplayMode(m.DeviceName);
            int resolvedHz = monHz > 0 ? (int)monHz : (m.IsPrimary ? (int)phz : 60);
            ordered[i] = m with { Index = i + 1, RefreshHz = resolvedHz };
        }
        return ordered;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int EnumMonitorCallback(nint hMonitor, nint hdc, RECT* lprc, nint dwData)
    {
        if (GCHandle.FromIntPtr(dwData).Target is not List<ConnectedMonitorInfo> list)
            return 1;

        MONITORINFOEXW mi = default;
        mi.cbSize = (uint)sizeof(MONITORINFOEXW);
        if (GetMonitorInfoW(hMonitor, &mi) != 0)
        {
            string devName = new(mi.szDevice);
            int w = Math.Max(640, mi.rcMonitor.Right - mi.rcMonitor.Left);
            int h = Math.Max(480, mi.rcMonitor.Bottom - mi.rcMonitor.Top);
            bool primary = (mi.dwFlags & MonitorInfoPrimary) != 0;
            list.Add(new ConnectedMonitorInfo(list.Count + 1, devName, mi.rcMonitor.Left, mi.rcMonitor.Top, w, h, 60, primary));
        }
        return 1;
    }
}
