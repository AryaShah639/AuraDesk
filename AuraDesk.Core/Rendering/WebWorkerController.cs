using System.Collections.Concurrent;
using System.Diagnostics;
using AuraDesk.Core.Desktop;
using AuraDesk.Core.Interop;
using AuraDesk.Core.Monitors;
using AuraDesk.Core.System;
using AuraDesk.Shared.Diagnostics;
using AuraDesk.Shared.Ipc;
using AuraDesk.Shared.Models;

namespace AuraDesk.Core.Rendering;

internal sealed class WebWorkerController : IDisposable
{
    public const int MissingWebView2ExitCode = 42;

    private readonly JobObjectManager _jobManager;
    private readonly DesktopAttacher _attacher;
    private readonly BoundedLogWriter _log;
    private readonly string _workerExePath;
    private readonly ConcurrentDictionary<string, OcclusionTier> _lastSentTierByMonitor = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _pipeOrderLock = new(1, 1);

    private nint _hWorkerProcess;
    private int _workerPid;
    private int _browserPid;
    private bool _webViewRuntimeMissing;
    private bool _reapedByLongOcclusion;
    private long _allOccludedSinceTick;
    private long _deepOccludedSinceTick;
    private bool _deepSuspendSent;

    public int WorkerPid => IsWorkerAlive() ? _workerPid : 0;
    public int BrowserPid => IsWorkerAlive() ? _browserPid : 0;
    public string WorkerExePath => _workerExePath;
    public double LastReapElapsedMs { get; private set; }

    public WebWorkerController(JobObjectManager jobManager, DesktopAttacher attacher, BoundedLogWriter log)
    {
        _jobManager = jobManager;
        _attacher = attacher;
        _log = log;
        _workerExePath = ResolveWorkerExePath();
    }

    public void RecordBrowserPid(int browserPid)
    {
        if (browserPid > 0 && _browserPid != browserPid)
        {
            _browserPid = browserPid;
            bool inJob = _jobManager.IsPidInJob(browserPid);
            _log.Info($"WebView2 BrowserProcessId={browserPid} registered (InAtomicJobObject={inJob}).");
        }
    }

    public bool ReconcileState(
        OperatingState state,
        AppConfig config,
        IReadOnlyDictionary<string, MonitorOcclusionResult> occlusionByMonitor,
        bool allMonitorsOccluded,
        int maxTiles,
        Func<string, string> buildHudJsonForMonitor,
        out string? userWarningToast)
    {
        userWarningToast = null;

        if (_hWorkerProcess != 0 && !IsWorkerAlive(out uint exitCode))
        {
            _jobManager.TerminateActiveSessionJob();
            CleanupHandles();
            _attacher.ClearWorkerWebHwnds();

            if (exitCode == MissingWebView2ExitCode)
            {
                _webViewRuntimeMissing = true;
                userWarningToast = "Microsoft Edge WebView2 Runtime is missing. AuraDesk switched safely to Living Still mode.";
                _log.Warn(userWarningToast);
                return false;
            }
        }

        bool shouldAllowWorker = state is OperatingState.AcLive or OperatingState.AcOccludedSoftFreeze or OperatingState.AcOccludedDeepSuspend
                                 && config.PowerMode != PowerOverrideMode.ForcePaused
                                 && !_webViewRuntimeMissing;

        if (!shouldAllowWorker)
        {
            _allOccludedSinceTick = 0;
            _deepOccludedSinceTick = 0;
            _deepSuspendSent = false;
            _reapedByLongOcclusion = false;
            TerminateWorkerImmediate();
            return true;
        }

        long nowMs = Environment.TickCount64;
        if (allMonitorsOccluded)
        {
            if (_allOccludedSinceTick == 0) _allOccludedSinceTick = nowMs;
            long killThresholdMs = Math.Max(1, config.OcclusionKillMinutes) * 60_000L;
            if ((nowMs - _allOccludedSinceTick) >= killThresholdMs)
            {
                if (!_reapedByLongOcclusion)
                {
                    _log.Info($"All monitors occluded >= {config.OcclusionKillMinutes} min; reaping Worker.Web.");
                    _reapedByLongOcclusion = true;
                }
                TerminateWorkerImmediate();
                return true;
            }
        }
        else
        {
            _allOccludedSinceTick = 0;
            _reapedByLongOcclusion = false;
        }

        if (!IsWorkerAlive())
        {
            if (_attacher.CurrentParentHwnd == 0) return true;
            string args = $"--parent-hwnd 0x{_attacher.CurrentParentHwnd:X}";
            if (!_jobManager.SpawnProcessInNewSessionJob(_workerExePath, args, out _hWorkerProcess, out _workerPid))
                return false;

            _lastSentTierByMonitor.Clear();
            _deepSuspendSent = false;
            _deepOccludedSinceTick = 0;
            _ = Task.Run(() => PushMonitorConfigurationsAsync(config, occlusionByMonitor, buildHudJsonForMonitor));
            return true;
        }

        if (allMonitorsOccluded && maxTiles == 64)
        {
            if (_deepOccludedSinceTick == 0) _deepOccludedSinceTick = nowMs;
            if (!_deepSuspendSent && (nowMs - _deepOccludedSinceTick) >= 30_000L)
            {
                _deepSuspendSent = true;
                BroadcastOcclusionTier(OcclusionTier.DeepSuspend);
                return true;
            }
        }
        else
        {
            _deepOccludedSinceTick = 0;
            _deepSuspendSent = false;
        }

        foreach (var kvp in occlusionByMonitor)
        {
            OcclusionTier targetTier = _deepSuspendSent
                ? OcclusionTier.DeepSuspend
                : (kvp.Value.Tier == OcclusionTier.Unoccluded ? OcclusionTier.Unoccluded : OcclusionTier.SoftFreeze);

            if (!_lastSentTierByMonitor.TryGetValue(kvp.Key, out OcclusionTier prevTier) || prevTier != targetTier)
            {
                _lastSentTierByMonitor[kvp.Key] = targetTier;
                SendToWorkerFireAndForget(new PipeEnvelope
                {
                    Command = PipeCommandKind.SetOcclusionTier,
                    MonitorDeviceName = kvp.Key,
                    Tier = targetTier
                });
            }
        }

        return true;
    }

    public void ForceDeepSuspendNow()
    {
        if (!IsWorkerAlive()) return;
        _deepSuspendSent = true;
        BroadcastOcclusionTier(OcclusionTier.DeepSuspend);
    }

    public void PushAllMonitorWallpapers(AppConfig config, IReadOnlyDictionary<string, MonitorOcclusionResult> occlusion, Func<string, string> buildHudJsonForMonitor)
    {
        if (!IsWorkerAlive()) return;
        _deepOccludedSinceTick = 0;
        _deepSuspendSent = false;
        _ = Task.Run(() => PushMonitorConfigurationsAsync(config, occlusion, buildHudJsonForMonitor));
    }

    public void PushHudState(AppConfig config, Func<string, string> buildHudJsonForMonitor)
    {
        if (!IsWorkerAlive()) return;
        foreach (MonitorDescriptor mon in _attacher.Monitors)
        {
            WallpaperItem? wp = ResolveWallpaperForMonitor(config, mon.DeviceName);
            SendToWorkerFireAndForget(new PipeEnvelope
            {
                Command = PipeCommandKind.UpdatePropertyDelta,
                MonitorDeviceName = mon.DeviceName,
                WallpaperId = wp?.Id,
                PropertyKey = "__aura_hud",
                PropertyValue = buildHudJsonForMonitor(mon.DeviceName)
            });
        }
    }

    public void ForwardEnvelopeToWorker(PipeEnvelope envelope)
    {
        if (!IsWorkerAlive()) return;
        SendToWorkerFireAndForget(envelope);
    }

    public void TerminateWorkerImmediate()
    {
        if (_hWorkerProcess == 0) return;
        Stopwatch sw = Stopwatch.StartNew();
        int dyingWorker = _workerPid;
        int dyingBrowser = _browserPid;
        nint hWorker = _hWorkerProcess;
        nint hBrowser = dyingBrowser > 0 ? Win32Native.OpenProcess(Win32Native.SYNCHRONIZE, 0, (uint)dyingBrowser) : 0;

        _hWorkerProcess = 0;
        _workerPid = 0;
        _browserPid = 0;
        _lastSentTierByMonitor.Clear();

        try
        {
            _jobManager.TerminateActiveSessionJob();
            _ = Win32Native.WaitForSingleObject(hWorker, 350);
            if (hBrowser != 0)
            {
                uint remMs = (uint)Math.Max(25, 420 - (int)sw.ElapsedMilliseconds);
                _ = Win32Native.WaitForSingleObject(hBrowser, remMs);
            }
        }
        finally
        {
            _ = Win32Native.CloseHandle(hWorker);
            if (hBrowser != 0) _ = Win32Native.CloseHandle(hBrowser);
        }

        _attacher.ClearWorkerWebHwnds();
        sw.Stop();
        LastReapElapsedMs = sw.Elapsed.TotalMilliseconds;
        _log.Info($"Terminated Worker.Web (PID={dyingWorker}, BrowserPID={dyingBrowser}) via atomic Job Object in {LastReapElapsedMs:F1} ms.");
    }

    private async Task PushMonitorConfigurationsAsync(AppConfig config, IReadOnlyDictionary<string, MonitorOcclusionResult> occlusion, Func<string, string> buildHudJsonForMonitor)
    {
        IReadOnlyList<MonitorDescriptor> monitors = _attacher.Monitors;
        if (monitors.Count == 0) return;

        int minX = int.MaxValue, minY = int.MaxValue, maxR = int.MinValue, maxB = int.MinValue;
        foreach (var m in monitors)
        {
            if (m.ScreenRect.Left < minX) minX = m.ScreenRect.Left;
            if (m.ScreenRect.Top < minY) minY = m.ScreenRect.Top;
            if (m.ScreenRect.Right > maxR) maxR = m.ScreenRect.Right;
            if (m.ScreenRect.Bottom > maxB) maxB = m.ScreenRect.Bottom;
        }

        for (int attempt = 0; attempt < 15; attempt++)
        {
            if (!IsWorkerAlive()) return;
            try
            {
                await ControlPipeChannel.SendOnceAsync(ControlPipeNames.CoreToWorker, new PipeEnvelope { Command = PipeCommandKind.Ping }, 120).ConfigureAwait(false);
                break;
            }
            catch { await Task.Delay(55).ConfigureAwait(false); }
        }

        foreach (MonitorDescriptor mon in monitors)
        {
            Win32Native.RECT rel = DesktopAttacher.ComputeRelativeBounds(mon.ScreenRect, _attacher.ParentOriginX, _attacher.ParentOriginY);
            WallpaperItem? wp = ResolveWallpaperForMonitor(config, mon.DeviceName);
            OcclusionTier initialTier = occlusion.TryGetValue(mon.DeviceName, out var occ) && occ.Tier != OcclusionTier.Unoccluded
                ? OcclusionTier.SoftFreeze : OcclusionTier.Unoccluded;

            _lastSentTierByMonitor[mon.DeviceName] = initialTier;

            PipeEnvelope cfgMsg = new()
            {
                Command = PipeCommandKind.ConfigureMonitorSurface,
                MonitorDeviceName = mon.DeviceName,
                RelX = rel.Left,
                RelY = rel.Top,
                Width = rel.Width,
                Height = rel.Height,
                SpanOffsetX = config.MonitorLayout == MultiMonitorMode.Span ? (mon.ScreenRect.Left - minX) : 0,
                SpanOffsetY = config.MonitorLayout == MultiMonitorMode.Span ? (mon.ScreenRect.Top - minY) : 0,
                SpanTotalWidth = config.MonitorLayout == MultiMonitorMode.Span ? Math.Max(1, maxR - minX) : rel.Width,
                SpanTotalHeight = config.MonitorLayout == MultiMonitorMode.Span ? Math.Max(1, maxB - minY) : rel.Height,
                DefViewHwndValue = _attacher.GetZAnchorForWebSurface(mon.DeviceName),
                Wallpaper = wp,
                Tier = initialTier
            };

            await _pipeOrderLock.WaitAsync().ConfigureAwait(false);
            try
            {
                await ControlPipeChannel.SendOnceAsync(ControlPipeNames.CoreToWorker, cfgMsg, 400).ConfigureAwait(false);
                await ControlPipeChannel.SendOnceAsync(ControlPipeNames.CoreToWorker, new PipeEnvelope
                {
                    Command = PipeCommandKind.UpdatePropertyDelta,
                    MonitorDeviceName = mon.DeviceName,
                    WallpaperId = wp?.Id,
                    PropertyKey = "__aura_hud",
                    PropertyValue = buildHudJsonForMonitor(mon.DeviceName)
                }, 250).ConfigureAwait(false);
            }
            catch { }
            finally { _pipeOrderLock.Release(); }
        }
    }

    private static WallpaperItem? ResolveWallpaperForMonitor(AppConfig config, string deviceName)
    {
        string? targetId = null;
        if (config.MonitorLayout == MultiMonitorMode.PerMonitor && config.MonitorAssignments.TryGetValue(deviceName, out string? assignedId))
            targetId = assignedId;

        targetId ??= config.DefaultWallpaperId;
        if (!string.IsNullOrWhiteSpace(targetId))
        {
            foreach (WallpaperItem item in config.Wallpapers)
                if (string.Equals(item.Id, targetId, StringComparison.OrdinalIgnoreCase)) return item;
        }
        return config.Wallpapers.Count > 0 ? config.Wallpapers[0] : null;
    }

    private void BroadcastOcclusionTier(OcclusionTier tier)
    {
        foreach (MonitorDescriptor mon in _attacher.Monitors)
        {
            _lastSentTierByMonitor[mon.DeviceName] = tier;
            SendToWorkerFireAndForget(new PipeEnvelope { Command = PipeCommandKind.SetOcclusionTier, MonitorDeviceName = mon.DeviceName, Tier = tier });
        }
    }

    private void SendToWorkerFireAndForget(PipeEnvelope env) =>
        _ = Task.Run(async () =>
        {
            await _pipeOrderLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (IsWorkerAlive())
                    await ControlPipeChannel.SendOnceAsync(ControlPipeNames.CoreToWorker, env, 150).ConfigureAwait(false);
            }
            catch { }
            finally { _pipeOrderLock.Release(); }
        });

    private static string ResolveWorkerExePath()
    {
        string sibling = Path.Combine(AppContext.BaseDirectory, "AuraDesk.Worker.Web.exe");
        if (File.Exists(sibling)) return sibling;
        string cfg = AppContext.BaseDirectory.Contains("Release", StringComparison.OrdinalIgnoreCase) ? "Release" : "Debug";
        return Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "AuraDesk.Worker.Web", "bin", cfg, "net10.0-windows", "AuraDesk.Worker.Web.exe"));
    }

    private bool IsWorkerAlive() => IsWorkerAlive(out _);

    private bool IsWorkerAlive(out uint exitCode)
    {
        exitCode = 0;
        return _hWorkerProcess != 0 && Win32Native.GetExitCodeProcess(_hWorkerProcess, out exitCode) != 0 && exitCode == Win32Native.STILL_ACTIVE;
    }

    private void CleanupHandles()
    {
        if (_hWorkerProcess != 0) { _ = Win32Native.CloseHandle(_hWorkerProcess); _hWorkerProcess = 0; }
        _workerPid = 0;
        _browserPid = 0;
        _lastSentTierByMonitor.Clear();
    }

    public void Dispose() => TerminateWorkerImmediate();
}
