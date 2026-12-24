using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using AuraDesk.Core.Desktop;
using AuraDesk.Core.Interop;
using AuraDesk.Shared.Models;

namespace AuraDesk.Core.Monitors;

internal readonly record struct MonitorOcclusionResult(string DeviceName, int CoveredTiles, OcclusionTier Tier);

internal readonly record struct RealDesktopShellAudit(
    bool ShellZStopHit,
    int ShellSelfOcclusionTiles,
    int LiveMaxTiles,
    OcclusionTier LivePrimaryTier);

internal sealed unsafe class GridOcclusionMonitor : IDisposable
{
    public const nuint DebounceTimerId = 0xD003;
    private const uint DebounceMs = 150;
    private const int SoftFreezeTileThreshold = 61; // 61/64 = 95.3%

    private static GridOcclusionMonitor? s_active;

    private readonly nint _controllerHwnd;
    private readonly uint _ownPid;
    private readonly Action _onOcclusionChanged;
    private readonly Dictionary<string, MonitorOcclusionResult> _results = new(StringComparer.OrdinalIgnoreCase);

    private nint _hookSystem;
    private nint _hookObject;
    private nint _hookCloak;
    private bool _paused;
    private bool _debouncePending;
    private bool _auditShellOnlyMode;
    private bool _lastEvalHitShellZStop;

    private MonitorDescriptor[] _evalMonitors = [];
    private ulong[] _evalMasks = [];

    public nint DesktopShellParentHwnd { get; set; }
    public IReadOnlyDictionary<string, MonitorOcclusionResult> Results => _results;
    public int OccludedMonitorCount { get; private set; }
    public byte MaxTileCount { get; private set; }
    public bool AllMonitorsOccluded => _results.Count > 0 && OccludedMonitorCount == _results.Count;

    public GridOcclusionMonitor(nint controllerHwnd, Action onOcclusionChanged)
    {
        _controllerHwnd = controllerHwnd;
        _ownPid = (uint)Environment.ProcessId;
        _onOcclusionChanged = onOcclusionChanged;
        s_active = this;
        InstallHooks();
    }

    public void SetPaused(bool paused)
    {
        if (_paused == paused) return;
        _paused = paused;
        if (_paused)
        {
            _ = Win32Native.KillTimer(_controllerHwnd, DebounceTimerId);
            _debouncePending = false;
            RemoveHooks();
        }
        else
        {
            InstallHooks();
        }
    }

    public void HandleDebounceTimer()
    {
        _ = Win32Native.KillTimer(_controllerHwnd, DebounceTimerId);
        _debouncePending = false;
        _onOcclusionChanged();
    }

    public bool Evaluate(IReadOnlyList<MonitorDescriptor> monitors)
    {
        if (monitors.Count == 0) return false;

        if (_evalMonitors.Length != monitors.Count)
        {
            _evalMonitors = new MonitorDescriptor[monitors.Count];
            _evalMasks = new ulong[monitors.Count];
        }

        for (int i = 0; i < monitors.Count; i++)
        {
            _evalMonitors[i] = monitors[i];
            _evalMasks[i] = 0UL;
        }

        _auditShellOnlyMode = false;
        _lastEvalHitShellZStop = false;
        _ = Win32Native.EnumWindows(&EnumWindowCallback, 0);

        bool changed = false;
        int occludedCount = 0;
        byte maxTiles = 0;

        for (int i = 0; i < _evalMonitors.Length; i++)
        {
            int covered = BitOperations.PopCount(_evalMasks[i]);
            if (covered > maxTiles) maxTiles = (byte)covered;

            OcclusionTier tier = covered == 64
                ? OcclusionTier.DeepSuspend
                : (covered >= SoftFreezeTileThreshold ? OcclusionTier.SoftFreeze : OcclusionTier.Unoccluded);

            if (tier != OcclusionTier.Unoccluded)
                occludedCount++;

            string dev = _evalMonitors[i].DeviceName;
            MonitorOcclusionResult next = new(dev, covered, tier);
            if (!_results.TryGetValue(dev, out MonitorOcclusionResult prev) || prev.Tier != next.Tier || prev.CoveredTiles != next.CoveredTiles)
            {
                _results[dev] = next;
                changed = true;
            }
        }

        OccludedMonitorCount = occludedCount;
        MaxTileCount = maxTiles;
        return changed;
    }

    public RealDesktopShellAudit AuditLiveDesktopAndShellBoundary(IReadOnlyList<MonitorDescriptor> monitors)
    {
        if (monitors.Count == 0)
            return new RealDesktopShellAudit(false, 0, 0, OcclusionTier.Unoccluded);

        if (_evalMonitors.Length != monitors.Count)
        {
            _evalMonitors = new MonitorDescriptor[monitors.Count];
            _evalMasks = new ulong[monitors.Count];
        }

        for (int i = 0; i < monitors.Count; i++)
        {
            _evalMonitors[i] = monitors[i];
            _evalMasks[i] = 0UL;
        }

        _auditShellOnlyMode = true;
        _lastEvalHitShellZStop = false;
        _ = Win32Native.EnumWindows(&EnumWindowCallback, 0);
        bool shellZStop = _lastEvalHitShellZStop;
        int shellSelfTiles = 0;
        for (int i = 0; i < _evalMasks.Length; i++)
            shellSelfTiles = Math.Max(shellSelfTiles, BitOperations.PopCount(_evalMasks[i]));
        _auditShellOnlyMode = false;

        _ = Evaluate(monitors);
        OcclusionTier priTier = _results.TryGetValue(monitors[0].DeviceName, out var r) ? r.Tier : OcclusionTier.Unoccluded;
        return new RealDesktopShellAudit(shellZStop, shellSelfTiles, MaxTileCount, priTier);
    }

    public static ulong RasterizeWindowMask(Win32Native.RECT workspace, Win32Native.RECT windowRect)
    {
        int workW = workspace.Width;
        int workH = workspace.Height;
        if (workW <= 0 || workH <= 0) return 0UL;

        int interL = Math.Max(workspace.Left, windowRect.Left);
        int interT = Math.Max(workspace.Top, windowRect.Top);
        int interR = Math.Min(workspace.Right, windowRect.Right);
        int interB = Math.Min(workspace.Bottom, windowRect.Bottom);
        if (interL >= interR || interT >= interB) return 0UL;

        ulong mask = 0UL;
        for (int row = 0; row < 8; row++)
        {
            int tileT = workspace.Top + (row * workH) / 8;
            int tileB = workspace.Top + ((row + 1) * workH) / 8;
            int ovH = Math.Min(interB, tileB) - Math.Max(interT, tileT);
            if (ovH <= 0) continue;

            for (int col = 0; col < 8; col++)
            {
                int tileL = workspace.Left + (col * workW) / 8;
                int tileR = workspace.Left + ((col + 1) * workW) / 8;
                int ovW = Math.Min(interR, tileR) - Math.Max(interL, tileL);
                if (ovW <= 0) continue;

                long tileArea = (long)(tileR - tileL) * (tileB - tileT);
                long ovArea = (long)ovW * ovH;
                if (ovArea * 2 >= tileArea)
                    mask |= (1UL << (row * 8 + col));
            }
        }

        return mask;
    }

    private void RequestDebouncedEvaluation(uint delayMs)
    {
        if (_paused) return;
        if (delayMs == 0)
        {
            _ = Win32Native.KillTimer(_controllerHwnd, DebounceTimerId);
            _debouncePending = false;
            _onOcclusionChanged();
            return;
        }

        if (!_debouncePending)
        {
            _debouncePending = true;
            _ = Win32Native.SetTimer(_controllerHwnd, DebounceTimerId, delayMs, 0);
        }
    }

    private void InstallHooks()
    {
        uint flags = Win32Native.WINEVENT_OUTOFCONTEXT | Win32Native.WINEVENT_SKIPOWNPROCESS;
        if (_hookSystem == 0)
            _hookSystem = Win32Native.SetWinEventHook(Win32Native.EVENT_SYSTEM_FOREGROUND, Win32Native.EVENT_SYSTEM_MINIMIZEEND, 0, &WinEventCallback, 0, 0, flags);
        if (_hookObject == 0)
            _hookObject = Win32Native.SetWinEventHook(Win32Native.EVENT_OBJECT_DESTROY, Win32Native.EVENT_OBJECT_LOCATIONCHANGE, 0, &WinEventCallback, 0, 0, flags);
        if (_hookCloak == 0)
            _hookCloak = Win32Native.SetWinEventHook(Win32Native.EVENT_OBJECT_CLOAKED, Win32Native.EVENT_OBJECT_UNCLOAKED, 0, &WinEventCallback, 0, 0, flags);
    }

    private void RemoveHooks()
    {
        if (_hookSystem != 0) { _ = Win32Native.UnhookWinEvent(_hookSystem); _hookSystem = 0; }
        if (_hookObject != 0) { _ = Win32Native.UnhookWinEvent(_hookObject); _hookObject = 0; }
        if (_hookCloak != 0)  { _ = Win32Native.UnhookWinEvent(_hookCloak);  _hookCloak = 0; }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static void WinEventCallback(nint hWinEventHook, uint eventType, nint hwnd, int idObject, int idChild, uint idEventThread, uint dwmsEventTime)
    {
        GridOcclusionMonitor? self = s_active;
        if (self is null || self._paused || idObject != Win32Native.OBJID_WINDOW || idChild != 0 || hwnd == 0)
            return;

        if (Win32Native.GetParent(hwnd) != 0)
            return;

        switch (eventType)
        {
            case Win32Native.EVENT_SYSTEM_FOREGROUND:
            case Win32Native.EVENT_SYSTEM_MOVESIZEEND:
            case Win32Native.EVENT_SYSTEM_MINIMIZESTART:
            case Win32Native.EVENT_SYSTEM_MINIMIZEEND:
            case Win32Native.EVENT_OBJECT_CLOAKED:
            case Win32Native.EVENT_OBJECT_UNCLOAKED:
                self.RequestDebouncedEvaluation(40);
                break;

            case Win32Native.EVENT_OBJECT_SHOW:
            case Win32Native.EVENT_OBJECT_HIDE:
            case Win32Native.EVENT_OBJECT_DESTROY:
            case Win32Native.EVENT_OBJECT_LOCATIONCHANGE:
                self.RequestDebouncedEvaluation(DebounceMs);
                break;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int EnumWindowCallback(nint hwnd, nint lParam)
    {
        GridOcclusionMonitor? self = s_active;
        if (self is null) return 0;

        if (self.DesktopShellParentHwnd != 0 && hwnd == self.DesktopShellParentHwnd)
        {
            self._lastEvalHitShellZStop = true;
            return 0;
        }

        char* clsBuf = stackalloc char[64];
        int clsLen = Win32Native.GetClassNameW(hwnd, clsBuf, 64);
        ReadOnlySpan<char> cls = clsLen > 0 ? new ReadOnlySpan<char>(clsBuf, clsLen) : ReadOnlySpan<char>.Empty;

        // Hard Z-stop at desktop shell boundary in both Branch A (Progman) and Branch B (Explorer WorkerW hosting SHELLDLL_DefView)
        if (cls.Equals("Progman", StringComparison.Ordinal) || cls.Equals("SHELLDLL_DefView", StringComparison.Ordinal))
        {
            self._lastEvalHitShellZStop = true;
            return 0;
        }

        if (cls.Equals("WorkerW", StringComparison.Ordinal) &&
            Win32Native.FindWindowExW(hwnd, 0, "SHELLDLL_DefView", null) != 0)
        {
            self._lastEvalHitShellZStop = true;
            return 0;
        }

        if (Win32Native.IsWindowVisible(hwnd) == 0 || Win32Native.IsIconic(hwnd) != 0)
            return 1;

        bool isShellClass =
            cls.Equals("WorkerW", StringComparison.Ordinal) ||
            cls.Equals("Shell_TrayWnd", StringComparison.Ordinal) ||
            cls.Equals("Shell_SecondaryTrayWnd", StringComparison.Ordinal) ||
            cls.Equals("Windows.UI.Core.CoreWindow", StringComparison.Ordinal) ||
            cls.Equals("XamlExplorerHostIslandWindow", StringComparison.Ordinal) ||
            cls.Equals("AuraDesk_WebSurfaceWnd", StringComparison.Ordinal);

        if (self._auditShellOnlyMode && !isShellClass)
            return 1;

        if (isShellClass)
            return 1;

        _ = Win32Native.GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == self._ownPid)
            return 1;

        int cloaked = 0;
        if (Win32Native.DwmGetWindowAttribute(hwnd, Win32Native.DWMWA_CLOAKED, &cloaked, sizeof(int)) == 0 && cloaked != 0)
            return 1;

        long exStyle = Win32Native.GetWindowLongPtrW(hwnd, Win32Native.GWL_EXSTYLE);
        if ((exStyle & Win32Native.WS_EX_TRANSPARENT) != 0)
            return 1;

        if ((exStyle & Win32Native.WS_EX_LAYERED) != 0)
        {
            if (Win32Native.GetLayeredWindowAttributes(hwnd, out _, out byte alpha, out uint lwaFlags) != 0)
            {
                if ((lwaFlags & Win32Native.LWA_COLORKEY) != 0) return 1;
                if ((lwaFlags & Win32Native.LWA_ALPHA) != 0 && alpha < 200) return 1;
            }
        }

        Win32Native.RECT winRect;
        if (Win32Native.DwmGetWindowAttribute(hwnd, Win32Native.DWMWA_EXTENDED_FRAME_BOUNDS, &winRect, (uint)sizeof(Win32Native.RECT)) != 0)
        {
            if (Win32Native.GetWindowRect(hwnd, out winRect) == 0)
                return 1;
        }

        if (winRect.Width <= 0 || winRect.Height <= 0)
            return 1;

        bool allFull = true;
        for (int i = 0; i < self._evalMonitors.Length; i++)
        {
            if (self._evalMasks[i] != ulong.MaxValue)
                self._evalMasks[i] |= RasterizeWindowMask(self._evalMonitors[i].WorkRect, winRect);

            if (self._evalMasks[i] != ulong.MaxValue)
                allFull = false;
        }

        return (!self._auditShellOnlyMode && allFull) ? 0 : 1;
    }

    public void Dispose()
    {
        SetPaused(true);
        if (ReferenceEquals(s_active, this))
            s_active = null;
    }
}
