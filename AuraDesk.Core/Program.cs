using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using AuraDesk.Core.Desktop;
using AuraDesk.Core.Interop;
using AuraDesk.Core.Monitors;
using AuraDesk.Core.Rendering;
using AuraDesk.Core.System;
using AuraDesk.Core.Tray;
using AuraDesk.Shared.Diagnostics;
using AuraDesk.Shared.Ipc;
using AuraDesk.Shared.Models;
using AuraDesk.Shared.Paths;

namespace AuraDesk.Core;

internal static unsafe class Program
{
    private const string MutexName = @"Local\AuraDesk_Core_SingleInstance";
    private const string WindowClassName = "AuraDesk_DaemonControllerWnd";
    private const nuint BatteryMinuteTimerId = 0xD004;

    private static DaemonRuntime? s_runtime;

    public static int Main(string[] args)
    {
#if DEBUG
        if (args.Length > 0 && string.Equals(args[0], "--sim", StringComparison.OrdinalIgnoreCase))
        {
            return SimulationCliRunner.Execute(args);
        }
#endif

        using Mutex singleInstance = new(initiallyOwned: true, MutexName, out bool createdNew);
        if (!createdNew)
            return 0;

        AppPaths.EnsureDirectories();
        BoundedLogWriter log = new("AuraDesk.Core");
        uint mainTid = Windows.Win32.PInvoke.GetCurrentThreadId();
        log.Info($"AuraDesk.Core v2.2 booting on main Win32 thread {mainTid}...");

        ProcessHardening.ApplyDaemonLimits(log);

        using DaemonRuntime runtime = new(log);
        s_runtime = runtime;
        int exitCode = runtime.RunMessageLoop();
        s_runtime = null;

        log.Info($"AuraDesk.Core exited cleanly with code {exitCode}.");
        return exitCode;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static nint WndProcThunk(nint hwnd, uint msg, nuint wParam, nint lParam)
    {
        return s_runtime is not null
            ? s_runtime.HandleMessage(hwnd, msg, wParam, lParam)
            : Win32Native.DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private sealed class DaemonRuntime : IDisposable
    {
        private readonly BoundedLogWriter _log;
        private readonly TelemetryMmfStore _telemetry = new();
        private readonly ReloadSignal _reloadSignal = new();
        private readonly CircuitBreaker _circuitBreaker = new();
        private readonly DesktopAttacher _attacher;
        private readonly BatteryScenePainter _painter;
        private readonly ConcurrentQueue<PipeEnvelope> _pipeQueue = new();
        private readonly CancellationTokenSource _ipcCts = new();
        private readonly uint _taskbarCreatedMsg;

#if DEBUG
        private readonly SimulationState _simState = new();
#endif

        private AppConfig _config;
        private nint _hwnd;
        private Win32TrayIcon? _tray;
        private HotkeyController? _hotkeys;
        private PowerStateMonitor? _powerMonitor;
        private DisplayAndSessionMonitor? _sessionMonitor;
        private DesktopWatchdog? _watchdog;
        private GridOcclusionMonitor? _occlusionMonitor;
        private OperatingState _operatingState = OperatingState.Booting;
        private bool _minuteTimerArmed;

        public DaemonRuntime(BoundedLogWriter log)
        {
            _log = log;
            _config = ConfigStore.LoadOrDefault();
            _painter = new BatteryScenePainter(log);
            _attacher = new DesktopAttacher(log) { Painter = _painter };
            _taskbarCreatedMsg = Win32Native.RegisterWindowMessageW("TaskbarCreated");
        }

        public int RunMessageLoop()
        {
            nint hInst = Win32Native.GetModuleHandleW(null);
            fixed (char* clsPtr = WindowClassName)
            fixed (char* titlePtr = "AuraDeskController")
            {
                Win32Native.WNDCLASSEXW wcex = default;
                wcex.cbSize = (uint)sizeof(Win32Native.WNDCLASSEXW);
                wcex.lpfnWndProc = &WndProcThunk;
                wcex.hInstance = hInst;
                wcex.lpszClassName = clsPtr;

                if (Win32Native.RegisterClassExW(&wcex) == 0)
                    return 1;

                _hwnd = Win32Native.CreateWindowExW(
                    Win32Native.WS_EX_TOOLWINDOW | Win32Native.WS_EX_NOACTIVATE,
                    clsPtr,
                    titlePtr,
                    Win32Native.WS_POPUP,
                    0, 0, 0, 0,
                    0, 0, hInst, null);

                if (_hwnd == 0)
                    return 2;
            }

            _tray = new Win32TrayIcon(_hwnd);
            _hotkeys = new HotkeyController(_hwnd, _log);
            _powerMonitor = new PowerStateMonitor(_hwnd);
            _sessionMonitor = new DisplayAndSessionMonitor(_hwnd);
            _watchdog = new DesktopWatchdog(_hwnd, _log);
            _occlusionMonitor = new GridOcclusionMonitor(_hwnd, OnOcclusionEventTriggered);

            SyncPainterSettings();
            ReconcileDesktopWithGuard();
            _ = _occlusionMonitor.Evaluate(_attacher.Monitors);

            if (_watchdog.CheckOsWallpaperConflictOnce() is { } osWarn)
                _tray.ShowWarningToast("AuraDesk Power Guard", osWarn);

            _reloadSignal.RegisterListener(() =>
            {
                if (_hwnd != 0)
                    _ = Win32Native.PostMessageW(_hwnd, Win32Native.WM_APP_RELOAD_CFG, 0, 0);
            });

            _ = Task.Run(() => ControlPipeChannel.RunServerLoopAsync(
                ControlPipeNames.ManagerToCore,
                envelope =>
                {
                    _pipeQueue.Enqueue(envelope);
                    if (_hwnd != 0)
                        _ = Win32Native.PostMessageW(_hwnd, Win32Native.WM_APP_PIPE_MSG, 0, 0);
                    return ValueTask.CompletedTask;
                },
                _ipcCts.Token));

            RecomputeOperatingState(forceSyncPaintOnBattery: true);
            ProcessHardening.TrimStartupWorkingSet();
            PublishTelemetry();

            Win32Native.MSG msg = default;
            int gm;
            while ((gm = Win32Native.GetMessageW(&msg, 0, 0, 0)) > 0)
            {
                _ = Win32Native.TranslateMessage(&msg);
                _ = Win32Native.DispatchMessageW(&msg);
            }

            return gm < 0 ? 3 : (int)msg.wParam;
        }

        public nint HandleMessage(nint hwnd, uint msg, nuint wParam, nint lParam)
        {
            if (_taskbarCreatedMsg != 0 && msg == _taskbarCreatedMsg)
            {
                _log.Info("Explorer TaskbarCreated received; restoring tray & desktop attachment.");
                _tray?.AddOrRestoreIcon("AuraDesk Daemon (Active)");
                _watchdog?.ScheduleDisplaySettle();
                return 0;
            }

            switch (msg)
            {
                case Win32Native.WM_DISPLAYCHANGE:
                case Win32Native.WM_SETTINGCHANGE:
                    _watchdog?.ScheduleDisplaySettle();
                    return 0;

                case Win32Native.WM_TIMER:
                    if (wParam == DesktopWatchdog.SettleTimerId)
                    {
                        _watchdog?.CancelSettleTimer();
                        _painter.RefreshBackdropSource(ResolveDefaultWallpaper());
                        ReconcileDesktopWithGuard();
                        _ = _occlusionMonitor?.Evaluate(_attacher.Monitors);
                        RecomputeOperatingState(forceSyncPaintOnBattery: true);
                        PublishTelemetry();
                    }
                    else if (wParam == DesktopWatchdog.HealthTimerId)
                    {
                        if (!_circuitBreaker.IsTripped && !_attacher.IsHealthy())
                        {
                            _log.Warn("DesktopWatchdog detected detached or Z-shifted HWND; self-healing...");
                            ReconcileDesktopWithGuard();
                            PublishTelemetry();
                        }
                    }
                    else if (wParam == GridOcclusionMonitor.DebounceTimerId)
                    {
                        _occlusionMonitor?.HandleDebounceTimer();
                    }
                    else if (wParam == BatteryMinuteTimerId)
                    {
                        if (_operatingState == OperatingState.BatteryLivingStill && !(_occlusionMonitor?.AllMonitorsOccluded ?? false))
                        {
                            SyncPainterSettings();
                            _attacher.RepaintAll(synchronous: false);
                            ArmNextMinuteAlignedTick();
                        }
                        else
                        {
                            DisarmMinuteTick();
                        }
                    }
                    return 0;

                case Win32Native.WM_POWERBROADCAST:
                    bool pwrChanged = (_powerMonitor?.HandlePowerBroadcast(wParam, lParam) ?? false)
                                    | (_sessionMonitor?.HandlePowerBroadcast(wParam, lParam) ?? false);
                    if (pwrChanged)
                    {
                        RecomputeOperatingState(forceSyncPaintOnBattery: true);
                        PublishTelemetry();
                    }
                    return 1;

                case Win32Native.WM_WTSSESSION_CHANGE:
                    if (_sessionMonitor?.HandleSessionChange(wParam) ?? false)
                    {
                        RecomputeOperatingState(forceSyncPaintOnBattery: true);
                        PublishTelemetry();
                    }
                    return 0;

                case Win32Native.WM_HOTKEY:
                    if ((int)wParam == HotkeyController.ToggleIconsHotkeyId)
                        _ = HotkeyController.ToggleDesktopIcons();
                    return 0;

                case Win32Native.WM_APP_TRAY:
                    uint mouseMsg = (uint)(lParam & 0xFFFF);
                    if (mouseMsg is Win32Native.WM_RBUTTONUP or Win32Native.WM_CONTEXTMENU && _tray is not null)
                        HandleTrayMenuSelection(_tray.ShowContextMenu(_operatingState, _config.PowerMode, _circuitBreaker.IsTripped));
                    return 0;

                case Win32Native.WM_APP_RELOAD_CFG:
                    _config = ConfigStore.LoadOrDefault();
                    _painter.RefreshBackdropSource(ResolveDefaultWallpaper());
                    RecomputeOperatingState(forceSyncPaintOnBattery: true);
                    PublishTelemetry();
                    return 0;

                case Win32Native.WM_APP_PIPE_MSG:
                    DrainPipeQueue();
                    return 0;

                case Win32Native.WM_CLOSE:
                    _ = Win32Native.DestroyWindow(hwnd);
                    return 0;

                case Win32Native.WM_DESTROY:
                    Win32Native.PostQuitMessage(0);
                    return 0;
            }

            return Win32Native.DefWindowProcW(hwnd, msg, wParam, lParam);
        }

        private void OnOcclusionEventTriggered()
        {
            if (_occlusionMonitor is null) return;
            if (_occlusionMonitor.Evaluate(_attacher.Monitors))
            {
                _log.Info($"Occlusion updated: OccludedMons={_occlusionMonitor.OccludedMonitorCount}/{_attacher.ActiveMonitorCount}, MaxTiles={_occlusionMonitor.MaxTileCount}/64");
                RecomputeOperatingState(forceSyncPaintOnBattery: false);
                PublishTelemetry();
            }
        }

        private void ReconcileDesktopWithGuard()
        {
            if (_circuitBreaker.IsTripped) return;

            if (!_attacher.AttachOrReconcile())
            {
                if (_circuitBreaker.RecordFailureAndCheckTrip())
                {
                    _log.Error("CircuitBreaker TRIPPED (3 attachment failures within 60s). Entering Safe Mode.");
                    _tray?.ShowWarningToast("AuraDesk Safe Mode", "Desktop attachment failed 3 times. Paused safely; right-click tray icon to retry.");
                    RecomputeOperatingState(forceSyncPaintOnBattery: false);
                }
            }
        }

        private void HandleTrayMenuSelection(TrayMenuAction action)
        {
            switch (action)
            {
                case TrayMenuAction.ToggleIcons:
                    _ = HotkeyController.ToggleDesktopIcons();
                    break;

                case TrayMenuAction.ToggleBatteryOverride:
                    _config.PowerMode = _config.PowerMode == PowerOverrideMode.ForceBatteryStill
                        ? PowerOverrideMode.Automatic
                        : PowerOverrideMode.ForceBatteryStill;
                    ConfigStore.SaveAtomic(_config);
                    RecomputeOperatingState(forceSyncPaintOnBattery: true);
                    PublishTelemetry();
                    break;

                case TrayMenuAction.ResetSafeMode:
                    _circuitBreaker.Reset();
                    ReconcileDesktopWithGuard();
                    RecomputeOperatingState(forceSyncPaintOnBattery: true);
                    PublishTelemetry();
                    break;

                case TrayMenuAction.ExitAuraDesk:
                    _ = Win32Native.PostMessageW(_hwnd, Win32Native.WM_CLOSE, 0, 0);
                    break;
            }
        }

        private void DrainPipeQueue()
        {
            while (_pipeQueue.TryDequeue(out PipeEnvelope? env))
            {
                switch (env.Command)
                {
                    case PipeCommandKind.RegisterWorkerHwnd:
                        if (!string.IsNullOrEmpty(env.MonitorDeviceName) && env.HwndValue != 0)
                            _attacher.RegisterWorkerWebHwnd(env.MonitorDeviceName, (nint)env.HwndValue);
                        break;

                    case PipeCommandKind.ExitDaemon:
                        _ = Win32Native.PostMessageW(_hwnd, Win32Native.WM_CLOSE, 0, 0);
                        return;

#if DEBUG
                    case PipeCommandKind.SimulationOverride:
                        HandleSimulationFlag(env.SimFlag);
                        break;
#endif
                }
            }
        }

#if DEBUG
        private void HandleSimulationFlag(string? flag)
        {
            if (string.Equals(flag, "inspect-desktop", StringComparison.OrdinalIgnoreCase))
            {
                string dumpPath = Path.Combine(AppPaths.LogsDir, "desktop_hierarchy.txt");
                File.WriteAllText(dumpPath, _attacher.InspectHierarchySummary());
                return;
            }

            if (string.Equals(flag, "bench-4k", StringComparison.OrdinalIgnoreCase))
            {
                string benchPath = Path.Combine(AppPaths.LogsDir, "bench_4k.txt");
                if (File.Exists(benchPath)) File.Delete(benchPath);

                long beforeBytes = ProcessHardening.GetPrivateWorkingSetBytes();
                nint memDc = Win32Native.CreateCompatibleDC(0);
                try
                {
                    _painter.PaintMode = BackdropPaintMode.BatteryLivingStill;
                    for (int i = 0; i < 10; i++)
                    {
                        _painter.PaintSurface(memDc, "VIRTUAL_4K_BENCH", 3840, 2160);
                    }
                }
                finally
                {
                    if (memDc != 0) _ = Win32Native.DeleteDC(memDc);
                }

                ProcessHardening.TrimStartupWorkingSet();
                long afterBytes = ProcessHardening.GetPrivateWorkingSetBytes();
                PublishTelemetry();

                double beforeMb = beforeBytes / (1024.0 * 1024.0);
                double afterMb = afterBytes / (1024.0 * 1024.0);
                File.WriteAllText(benchPath, $"4K x10 Stress (331.7 MB raw pixels rendered) -> Before={beforeMb:F2} MB, After={afterMb:F2} MB (<25 MB SLA PASS={(afterMb < 25.0)})");
                return;
            }

            if (string.Equals(flag, "icon-toggle", StringComparison.OrdinalIgnoreCase))
            {
                _ = HotkeyController.ToggleDesktopIcons();
                return;
            }

            _simState.ApplyFlag(flag);
            RecomputeOperatingState(forceSyncPaintOnBattery: true);
            PublishTelemetry();
        }
#endif

        private WallpaperItem? ResolveDefaultWallpaper()
        {
            if (string.IsNullOrWhiteSpace(_config.DefaultWallpaperId)) return null;
            foreach (WallpaperItem item in _config.Wallpapers)
            {
                if (string.Equals(item.Id, _config.DefaultWallpaperId, StringComparison.OrdinalIgnoreCase))
                    return item;
            }
            return null;
        }

        private void SyncPainterSettings()
        {
            var (onBat, _, _, _) = GetEffectiveSignals();
            _painter.IsOnBattery = onBat;
            _painter.BatteryPercent = _powerMonitor?.BatteryPercent ?? 100;
            _painter.ShowClockOverlay = _config.ShowBatteryClockOverlay;
            _painter.ShowBatteryPill = _config.ShowBatteryPillOverlay;
            _painter.EnableOledShift = _config.EnableOledOrbitShift;
        }

        private (bool OnBat, bool BatSaver, bool DispOn, bool Locked) GetEffectiveSignals()
        {
            bool onBat = _powerMonitor?.IsOnBattery ?? true;
            bool saver = _powerMonitor?.IsBatterySaver ?? false;
            bool dispOn = _sessionMonitor?.IsDisplayOn ?? true;
            bool locked = _sessionMonitor?.IsSessionLocked ?? false;

#if DEBUG
            if (_simState.ForceBattery is { } fb) onBat = fb;
            if (_simState.ForceDisplayOn is { } fd) dispOn = fd;
            if (_simState.ForceSessionLocked is { } fl) locked = fl;
#endif
            return (onBat, saver, dispOn, locked);
        }

        private void RecomputeOperatingState(bool forceSyncPaintOnBattery)
        {
            var (onBat, saver, dispOn, locked) = GetEffectiveSignals();
            OperatingState prevState = _operatingState;

            if (_circuitBreaker.IsTripped)
            {
                _operatingState = OperatingState.SafeMode;
            }
            else if (!dispOn || locked)
            {
                _operatingState = OperatingState.SleepOrLocked;
            }
            else if (onBat || saver || _config.PowerMode == PowerOverrideMode.ForceBatteryStill)
            {
                _operatingState = OperatingState.BatteryLivingStill;
            }
            else if (_occlusionMonitor is { AllMonitorsOccluded: true, MaxTileCount: 64 })
            {
                _operatingState = OperatingState.AcOccludedDeepSuspend;
            }
            else if (_occlusionMonitor is { AllMonitorsOccluded: true })
            {
                _operatingState = OperatingState.AcOccludedSoftFreeze;
            }
            else
            {
                _operatingState = OperatingState.AcLive;
            }

            bool awakeAndHealthy = _operatingState is not (OperatingState.SleepOrLocked or OperatingState.SafeMode);
            _watchdog?.SetActiveMonitoring(awakeAndHealthy);
            _occlusionMonitor?.SetPaused(!awakeAndHealthy);

            if (awakeAndHealthy && !_attacher.IsHealthy())
                ReconcileDesktopWithGuard();

            SyncPainterSettings();
            BackdropPaintMode desiredPaintMode = _operatingState == OperatingState.BatteryLivingStill
                ? BackdropPaintMode.BatteryLivingStill
                : BackdropPaintMode.AcCleanUnderlay;

            bool modeChanged = _painter.PaintMode != desiredPaintMode || prevState != _operatingState;
            _painter.PaintMode = desiredPaintMode;

            if (_operatingState == OperatingState.BatteryLivingStill && !(_occlusionMonitor?.AllMonitorsOccluded ?? false))
            {
                if (forceSyncPaintOnBattery || modeChanged)
                    _attacher.RepaintAll(synchronous: true);
                ArmNextMinuteAlignedTick();
            }
            else
            {
                DisarmMinuteTick();
                if (modeChanged && awakeAndHealthy)
                    _attacher.RepaintAll(synchronous: false);
            }
        }

        private void ArmNextMinuteAlignedTick()
        {
            DateTime now = DateTime.Now;
            uint delayMs = (uint)Math.Clamp(60_000 - (now.Second * 1000 + now.Millisecond) + 30, 250, 60_050);
            _ = Win32Native.SetTimer(_hwnd, BatteryMinuteTimerId, delayMs, 0);
            _minuteTimerArmed = true;
        }

        private void DisarmMinuteTick()
        {
            if (_minuteTimerArmed)
            {
                _ = Win32Native.KillTimer(_hwnd, BatteryMinuteTimerId);
                _minuteTimerArmed = false;
            }
        }

        private void PublishTelemetry()
        {
            var (onBat, saver, dispOn, locked) = GetEffectiveSignals();

            RuntimeStatusSnapshot snap = new()
            {
                TimestampUtcTicks = DateTime.UtcNow.Ticks,
                CoreWorkingSetBytes = ProcessHardening.GetPrivateWorkingSetBytes(),
                CoreProcessId = Environment.ProcessId,
                WebWorkerProcessId = 0,
                ActiveMonitorCount = _attacher.ActiveMonitorCount,
                OccludedMonitorCount = _occlusionMonitor?.OccludedMonitorCount ?? 0,
                CircuitBreakerTrips = _circuitBreaker.TotalTrips,
                State = _operatingState,
                IsOnBattery = (byte)(onBat ? 1 : 0),
                IsBatterySaver = (byte)(saver ? 1 : 0),
                IsDisplayOn = (byte)(dispOn ? 1 : 0),
                IsSessionLocked = (byte)(locked ? 1 : 0),
                IsDgpuMuxOnly = 0,
                MaxOcclusionTileCount = _occlusionMonitor?.MaxTileCount ?? 0
            };
            _telemetry.Publish(in snap);
        }

        public void Dispose()
        {
            _ipcCts.Cancel();
            DisarmMinuteTick();
            _occlusionMonitor?.Dispose();
            _watchdog?.Dispose();
            _sessionMonitor?.Dispose();
            _powerMonitor?.Dispose();
            _hotkeys?.Dispose();
            _tray?.Dispose();
            _attacher.Dispose();
            _painter.Dispose();
            _reloadSignal.Dispose();
            _telemetry.Dispose();
            _ipcCts.Dispose();
        }
    }
}