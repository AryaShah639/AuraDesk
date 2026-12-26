using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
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
    private const nuint HudMinuteTimerId = 0xD004;
    private const nuint BatteryPreviewTimerId = 0xD009;
    private const nuint DeferredBackdropTimerId = 0xD00A;

    private static DaemonRuntime? s_runtime;

    public static int Main(string[] args)
    {
        string? firstArg = args.FirstOrDefault();
        if (string.Equals(firstArg, "--restore-desktop", StringComparison.OrdinalIgnoreCase))
        {
            AppConfig cfg = ConfigStore.LoadOrDefault();
            DesktopAttacher.RestoreWindowsDesktopWallpaper(cfg.SavedOsWallpaperPath);
            return 0;
        }

#if DEBUG
        if (string.Equals(firstArg, "--sim", StringComparison.OrdinalIgnoreCase))
            return SimulationCliRunner.Execute(args);
#endif

        using Mutex singleInstance = new(initiallyOwned: true, MutexName, out bool createdNew);
        if (!createdNew) return 0;

        AppPaths.EnsureDirectories();
        BoundedLogWriter log = new("AuraDesk.Core");
        ProcessHardening.ApplyDaemonLimits(log);

        using DaemonRuntime runtime = new(log);
        s_runtime = runtime;
        int exitCode = runtime.RunMessageLoop();
        s_runtime = null;
        return exitCode;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static nint WndProcThunk(nint hwnd, uint msg, nuint wParam, nint lParam) =>
        s_runtime is not null ? s_runtime.HandleMessage(hwnd, msg, wParam, lParam) : Win32Native.DefWindowProcW(hwnd, msg, wParam, lParam);

    private sealed class DaemonRuntime : IDisposable
    {
        private readonly BoundedLogWriter _log;
        private readonly TelemetryMmfStore _telemetry = new();
        private readonly ReloadSignal _reloadSignal = new();
        private readonly CircuitBreaker _circuitBreaker = new();
        private readonly JobObjectManager _jobManager;
        private readonly DesktopAttacher _attacher;
        private readonly BatteryScenePainter _painter;
        private readonly WebWorkerController _webController;
        private readonly StandbyFocusOverlay _focusOverlay;
        private readonly ConcurrentQueue<PipeEnvelope> _pipeQueue = new();
        private readonly CancellationTokenSource _ipcCts = new();
        private readonly uint _taskbarCreatedMsg;
        private readonly bool _isDgpuMuxOnly;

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
        private IdleActivityGuard? _idleGuard;

        private OperatingState _operatingState = OperatingState.Booting;
        private bool _minuteTimerArmed;
        private bool _reloadCoalescePending;
        private long _lastHandledFocusReqTicks;

        public DaemonRuntime(BoundedLogWriter log)
        {
            _log = log;
            _config = ConfigStore.LoadOrDefault();
            _lastHandledFocusReqTicks = _config.ForceFocusSessionUntilUtcTicks;

            if (string.IsNullOrWhiteSpace(_config.SavedOsWallpaperPath))
            {
                _config.SavedOsWallpaperPath = DesktopAttacher.CaptureCurrentOsWallpaperPath();
                if (_config.SavedOsWallpaperPath is not null)
                    ConfigStore.SaveAtomic(_config);
            }

            _jobManager = new JobObjectManager(log);
            _painter = new BatteryScenePainter(log);
            _attacher = new DesktopAttacher(log) { Painter = _painter };
            _webController = new WebWorkerController(_jobManager, _attacher, log);
            _focusOverlay = new StandbyFocusOverlay(
                log,
                OnFocusOverlayDismissRequested,
                () => _tray?.ShowWarningToast("AuraDesk Focus", "25m Focus session completed."));
            _taskbarCreatedMsg = Win32Native.RegisterWindowMessageW("TaskbarCreated");

            string coreExe = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "AuraDesk.Core.exe");
            _isDgpuMuxOnly = GpuAdapterGuard.EnforceLowPowerGpuAndCheckMux(coreExe, _webController.WorkerExePath, log);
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
                if (Win32Native.RegisterClassExW(&wcex) == 0) return 1;

                _hwnd = Win32Native.CreateWindowExW(
                    Win32Native.WS_EX_TOOLWINDOW | Win32Native.WS_EX_NOACTIVATE,
                    clsPtr, titlePtr, Win32Native.WS_POPUP, 0, 0, 0, 0, 0, 0, hInst, null);
                if (_hwnd == 0) return 2;
            }

            _tray = new Win32TrayIcon(_hwnd);
            _hotkeys = new HotkeyController(_hwnd, _log);
            _powerMonitor = new PowerStateMonitor(_hwnd);
            _sessionMonitor = new DisplayAndSessionMonitor(_hwnd);
            _watchdog = new DesktopWatchdog(_hwnd, _log);
            _occlusionMonitor = new GridOcclusionMonitor(_hwnd, OnOcclusionEventTriggered);
            _idleGuard = new IdleActivityGuard(_hwnd, _log);

            SyncPainterSettings();
            ReconcileDesktopWithGuard();
            _occlusionMonitor.DesktopShellParentHwnd = _attacher.CurrentParentHwnd;
            _painter.ConfigureMonitorBackdrops(_config, _attacher.Monitors);
            _ = _occlusionMonitor.Evaluate(_attacher.Monitors);

            if (_watchdog.CheckOsWallpaperConflictOnce() is { } osWarn)
                _tray.ShowWarningToast("AuraDesk Power Guard", osWarn);

            _reloadSignal.RegisterListener(RequestCoalescedReload);
            _ = Task.Run(() => ControlPipeChannel.RunServerLoopAsync(ControlPipeNames.ManagerToCore, EnqueuePipeMessage, _ipcCts.Token));
            _ = Task.Run(() => ControlPipeChannel.RunServerLoopAsync(ControlPipeNames.WorkerToCore, EnqueuePipeMessage, _ipcCts.Token));

            RecomputeOperatingState(forceBackdropRepaint: true);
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

        private void RequestCoalescedReload()
        {
            if (_hwnd != 0 && !_reloadCoalescePending)
            {
                _reloadCoalescePending = true;
                _ = Win32Native.PostMessageW(_hwnd, Win32Native.WM_APP_RELOAD_CFG, 0, 0);
            }
        }

        private ValueTask EnqueuePipeMessage(PipeEnvelope envelope)
        {
            _pipeQueue.Enqueue(envelope);
            if (_hwnd != 0) _ = Win32Native.PostMessageW(_hwnd, Win32Native.WM_APP_PIPE_MSG, 0, 0);
            return ValueTask.CompletedTask;
        }

        private void OnFocusOverlayDismissRequested()
        {
            if (!_focusOverlay.IsVisible) return;
            _ = _focusOverlay.DismissImmediate(_hwnd);
            RecomputeOperatingState(forceBackdropRepaint: false);
            PublishTelemetry();
        }

        private void ToggleManualFocusSession(bool forceOpenOnly = false)
        {
            if (_focusOverlay.IsVisible)
            {
                if (!forceOpenOnly) OnFocusOverlayDismissRequested();
                return;
            }

            _focusOverlay.ShowNowPlaying = _config.ShowNowPlayingOverlay;
            _focusOverlay.EnableOledShift = _config.EnableOledOrbitShift;
            _focusOverlay.Use12HourClock = _config.Use12HourClock;

            if (_focusOverlay.ShowOnPrimaryMonitor(_hwnd, manualLaunch: true))
            {
                RecomputeOperatingState(forceBackdropRepaint: false);
                PublishTelemetry();
            }
        }

        public nint HandleMessage(nint hwnd, uint msg, nuint wParam, nint lParam)
        {
            if (_taskbarCreatedMsg != 0 && msg == _taskbarCreatedMsg)
            {
                _tray?.AddOrRestoreIcon("AuraDesk (Click for Quick Menu)");
                _webController.TerminateWorkerImmediate();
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
                        ReloadAndApplyConfig();
                    }
                    else if (wParam == DesktopWatchdog.HealthTimerId)
                    {
                        if (!_circuitBreaker.IsTripped && _config.PowerMode != PowerOverrideMode.ForcePaused && !_attacher.IsHealthy())
                            ReconcileDesktopWithGuard();
                        ReconcileWorkerAndPublish();
                    }
                    else if (wParam == GridOcclusionMonitor.DebounceTimerId)
                    {
                        _occlusionMonitor?.HandleDebounceTimer();
                    }
                    else if (wParam == BatteryPreviewTimerId)
                    {
                        _ = Win32Native.KillTimer(_hwnd, BatteryPreviewTimerId);
                        RecomputeOperatingState(forceBackdropRepaint: false);
                        PublishTelemetry();
                    }
                    else if (wParam == DeferredBackdropTimerId)
                    {
                        _ = Win32Native.KillTimer(_hwnd, DeferredBackdropTimerId);
                        if (_config.PowerMode != PowerOverrideMode.ForcePaused && _attacher.IsHealthy())
                        {
                            _attacher.RepaintAll(synchronous: false);
                            if (_webController.WorkerPid > 0)
                                _webController.PushHudState(_config, BuildHudStateJsonForMonitor);
                        }
                    }
                    else if (wParam == HudMinuteTimerId)
                    {
                        if (ShouldShowDesktopHud())
                        {
                            SyncPainterSettings();
                            if (_operatingState == OperatingState.BatteryLivingStill)
                                _attacher.RepaintAll(synchronous: false);
                            else
                                _webController.PushHudState(_config, BuildHudStateJsonForMonitor);
                            ArmNextMinuteAlignedTick();
                        }
                        else DisarmMinuteTick();
                    }
                    else if (wParam == IdleActivityGuard.IdleDeltaTimerId)
                    {
                        var (_, _, dispOn, locked) = GetEffectiveSignals();
                        if (_config.EnableStandbyFocusHub && !_focusOverlay.IsVisible &&
                            (_idleGuard?.ShouldEnterFocusHub(_config.FocusHubIdleMinutes, dispOn, locked) ?? false))
                        {
                            _focusOverlay.ShowNowPlaying = _config.ShowNowPlayingOverlay;
                            _focusOverlay.EnableOledShift = _config.EnableOledOrbitShift;
                            _focusOverlay.Use12HourClock = _config.Use12HourClock;
                            if (_focusOverlay.ShowOnPrimaryMonitor(_hwnd, manualLaunch: false))
                            {
                                RecomputeOperatingState(forceBackdropRepaint: false);
                                PublishTelemetry();
                            }
                        }
                        else
                        {
                            _idleGuard?.ArmDeltaTimer(_config.FocusHubIdleMinutes, _config.EnableStandbyFocusHub && dispOn && !locked);
                        }
                    }
                    else if (wParam == StandbyFocusOverlay.FocusMinuteTimerId)
                    {
                        _focusOverlay.RefreshClock();
                    }
                    return 0;

                case Win32Native.WM_POWERBROADCAST:
                    if ((_powerMonitor?.HandlePowerBroadcast(wParam, lParam) ?? false) | (_sessionMonitor?.HandlePowerBroadcast(wParam, lParam) ?? false))
                    {
                        var (_, _, dispOn, locked) = GetEffectiveSignals();
                        if (!dispOn || locked) _ = _focusOverlay.DismissImmediate(_hwnd);
                        RecomputeOperatingState(forceBackdropRepaint: false);
                        PublishTelemetry();
                    }
                    return 1;

                case Win32Native.WM_WTSSESSION_CHANGE:
                    if (_sessionMonitor?.HandleSessionChange(wParam) ?? false)
                    {
                        if (_sessionMonitor.IsSessionLocked) _ = _focusOverlay.DismissImmediate(_hwnd);
                        RecomputeOperatingState(forceBackdropRepaint: false);
                        PublishTelemetry();
                    }
                    return 0;

                case Win32Native.WM_HOTKEY:
                    int hkId = (int)wParam;
                    if (hkId == HotkeyController.ToggleIconsHotkeyId) _ = HotkeyController.ToggleDesktopIcons();
                    else if (hkId == HotkeyController.ToggleFocusHotkeyId) ToggleManualFocusSession();
                    return 0;

                case Win32Native.WM_APP_TRAY:
                    uint mouseMsg = (uint)(lParam & 0xFFFF);
                    if (mouseMsg == Win32TrayIcon.WM_LBUTTONDBLCLK) { Win32TrayIcon.LaunchManagerUi(); return 0; }
                    if (mouseMsg is Win32TrayIcon.WM_LBUTTONUP or Win32Native.WM_RBUTTONUP or Win32Native.WM_CONTEXTMENU && _tray is not null)
                        HandleTrayMenuSelection(_tray.ShowContextMenu(_operatingState, _config.PowerMode, _circuitBreaker.IsTripped, _config.BatteryPolicy, _config.ShowBatteryClockOverlay));
                    return 0;

                case Win32Native.WM_APP_RELOAD_CFG:
                    _reloadCoalescePending = false;
                    ReloadAndApplyConfig();
                    return 0;

                case Win32Native.WM_APP_PIPE_MSG:
                    DrainPipeQueue();
                    return 0;

                case Win32Native.WM_CLOSE:
                    _ = _focusOverlay.DismissImmediate(_hwnd);
                    _webController.TerminateWorkerImmediate();
                    _attacher.DetachSurfacesOnly();
                    DesktopAttacher.RestoreWindowsDesktopWallpaper(_config.SavedOsWallpaperPath);
                    _ = Win32Native.DestroyWindow(hwnd);
                    return 0;

                case Win32Native.WM_DESTROY:
                    Win32Native.PostQuitMessage(0);
                    return 0;
            }
            return Win32Native.DefWindowProcW(hwnd, msg, wParam, lParam);
        }

        private void ReloadAndApplyConfig()
        {
            _config = ConfigStore.LoadOrDefault();
            bool startFocusRequested = false;
            if (_config.ForceFocusSessionUntilUtcTicks != _lastHandledFocusReqTicks)
            {
                _lastHandledFocusReqTicks = _config.ForceFocusSessionUntilUtcTicks;
                startFocusRequested = _config.ForceFocusSessionUntilUtcTicks > DateTime.UtcNow.Ticks;
            }

            if (_config.PowerMode == PowerOverrideMode.ForcePaused)
            {
                _ = Win32Native.KillTimer(_hwnd, DeferredBackdropTimerId);
                _webController.TerminateWorkerImmediate();
                _attacher.DetachSurfacesOnly();
                DesktopAttacher.RestoreWindowsDesktopWallpaper(_config.SavedOsWallpaperPath);
                RecomputeOperatingState(forceBackdropRepaint: false);
                if (startFocusRequested) ToggleManualFocusSession(forceOpenOnly: true);
                PublishTelemetry();
                return;
            }

            if (!_attacher.IsHealthy()) ReconcileDesktopWithGuard();
            if (_occlusionMonitor is not null) _occlusionMonitor.DesktopShellParentHwnd = _attacher.CurrentParentHwnd;
            _painter.ConfigureMonitorBackdrops(_config, _attacher.Monitors);

            bool workerWasAlive = _webController.WorkerPid > 0;
            bool immediateRepaint = !workerWasAlive;
            RecomputeOperatingState(forceBackdropRepaint: immediateRepaint || _operatingState == OperatingState.BatteryLivingStill);

            if (workerWasAlive && _operatingState is OperatingState.AcLive or OperatingState.AcOccludedSoftFreeze or OperatingState.AcOccludedDeepSuspend)
                _ = Win32Native.SetTimer(_hwnd, DeferredBackdropTimerId, 420, 0);

            if (workerWasAlive && _webController.WorkerPid > 0)
                _webController.PushAllMonitorWallpapers(_config, GetEffectiveOcclusionMap(), BuildHudStateJsonForMonitor);

            if (startFocusRequested) ToggleManualFocusSession(forceOpenOnly: true);

            PublishTelemetry();
        }

        private void OnOcclusionEventTriggered()
        {
            if (_occlusionMonitor is not null && _occlusionMonitor.Evaluate(_attacher.Monitors))
            {
                RecomputeOperatingState(forceBackdropRepaint: false);
                PublishTelemetry();
            }
        }

        private void ReconcileDesktopWithGuard()
        {
            if (_circuitBreaker.IsTripped || _config.PowerMode == PowerOverrideMode.ForcePaused) return;
            if (!_attacher.AttachOrReconcile()) TripCircuitBreakerIfExceeded("Desktop attachment failed 3 times.");
            if (_occlusionMonitor is not null) _occlusionMonitor.DesktopShellParentHwnd = _attacher.CurrentParentHwnd;
        }

        private void ReconcileWorkerAndPublish()
        {
            var (_, allOccl, maxTiles) = GetEffectiveOcclusionSummary();
            bool ok = _webController.ReconcileState(_operatingState, _config, GetEffectiveOcclusionMap(), allOccl, maxTiles, BuildHudStateJsonForMonitor, out string? warnToast);
            if (warnToast is not null) _tray?.ShowWarningToast("AuraDesk WebView2 Guard", warnToast);
            if (!ok && warnToast is null) TripCircuitBreakerIfExceeded("WebView2 Worker crashed 3 times.");
            PublishTelemetry();
        }

        private void TripCircuitBreakerIfExceeded(string reason)
        {
            if (_circuitBreaker.RecordFailureAndCheckTrip())
            {
                _webController.TerminateWorkerImmediate();
                _tray?.ShowWarningToast("AuraDesk Safe Mode", $"{reason} Click tray icon to resume.");
                RecomputeOperatingState(forceBackdropRepaint: true);
            }
        }

        private void HandleTrayMenuSelection(TrayMenuAction action)
        {
            switch (action)
            {
                case TrayMenuAction.OpenStudio:
                    Win32TrayIcon.LaunchManagerUi();
                    break;
                case TrayMenuAction.StartFocusNow:
                    ToggleManualFocusSession(forceOpenOnly: true);
                    break;
                case TrayMenuAction.ToggleDesktopClock:
                    _config.ShowBatteryClockOverlay = !_config.ShowBatteryClockOverlay;
                    ConfigStore.SaveAtomic(_config);
                    ReloadAndApplyConfig();
                    break;
                case TrayMenuAction.ToggleIcons:
                    _ = HotkeyController.ToggleDesktopIcons();
                    break;
                case TrayMenuAction.ResumeFromPause:
                    _config.PowerMode = PowerOverrideMode.Automatic;
                    ConfigStore.SaveAtomic(_config);
                    ReloadAndApplyConfig();
                    break;
                case TrayMenuAction.ToggleAllowOnBattery:
                    if (_config.PowerMode == PowerOverrideMode.ForcePaused)
                        _config.PowerMode = PowerOverrideMode.Automatic;
                    _config.BatteryPolicy = _config.BatteryPolicy == BatteryMotionPolicy.EcoStillOnBattery
                        ? BatteryMotionPolicy.PlayUntilBatterySaver
                        : BatteryMotionPolicy.EcoStillOnBattery;
                    ConfigStore.SaveAtomic(_config);
                    ReloadAndApplyConfig();
                    break;
                case TrayMenuAction.ToggleBatteryOverride:
                    _config.PowerMode = _config.PowerMode == PowerOverrideMode.ForceBatteryStill
                        ? PowerOverrideMode.Automatic
                        : PowerOverrideMode.ForceBatteryStill;
                    ConfigStore.SaveAtomic(_config);
                    ReloadAndApplyConfig();
                    break;
                case TrayMenuAction.ResetSafeMode:
                    _circuitBreaker.Reset();
                    if (_config.PowerMode == PowerOverrideMode.ForcePaused)
                        _config.PowerMode = PowerOverrideMode.Automatic;
                    ConfigStore.SaveAtomic(_config);
                    ReloadAndApplyConfig();
                    break;
                case TrayMenuAction.ExitAuraDesk:
                    _ = Win32Native.PostMessageW(_hwnd, Win32Native.WM_CLOSE, 0, 0);
                    break;
            }
        }

        private void DrainPipeQueue()
        {
            bool reloadNeeded = false;
            while (_pipeQueue.TryDequeue(out PipeEnvelope? env))
            {
                switch (env.Command)
                {
                    case PipeCommandKind.RegisterWorkerHwnd:
                        if (env.BrowserProcessId > 0) _webController.RecordBrowserPid(env.BrowserProcessId);
                        if (!string.IsNullOrEmpty(env.MonitorDeviceName) && env.HwndValue != 0)
                            _attacher.RegisterWorkerWebHwnd(env.MonitorDeviceName, (nint)env.HwndValue);
                        _webController.PushHudState(_config, BuildHudStateJsonForMonitor);
                        PublishTelemetry();
                        break;
                    case PipeCommandKind.UpdatePropertyDelta:
                        _webController.ForwardEnvelopeToWorker(env);
                        break;
                    case PipeCommandKind.ConfigureMonitorSurface:
                        reloadNeeded = true;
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
            if (reloadNeeded)
            {
                _reloadCoalescePending = false;
                ReloadAndApplyConfig();
            }
        }

#if DEBUG
        private void HandleSimulationFlag(string? flag)
        {
            if (string.Equals(flag, "honest-audit", StringComparison.OrdinalIgnoreCase))
            {
                BackdropPaintMode prevMode = _painter.PaintMode;
                try { SimulationCliRunner.RunHonestDebtAudit(_painter); }
                finally { _painter.PaintMode = prevMode; }
                return;
            }
            if (string.Equals(flag, "inspect-desktop", StringComparison.OrdinalIgnoreCase))
            {
                SimulationCliRunner.WriteSimResultAtomic(Path.Combine(AppPaths.LogsDir, "desktop_hierarchy.txt"), _attacher.InspectHierarchySummary());
                return;
            }
            if (string.Equals(flag, "verify-job", StringComparison.OrdinalIgnoreCase))
            {
                int wPid = _webController.WorkerPid, bPid = _webController.BrowserPid;
                SimulationCliRunner.WriteSimResultAtomic(
                    Path.Combine(AppPaths.LogsDir, "verify_job.txt"),
                    $"JobGuard: WorkerPID={wPid}(InJob={_jobManager.IsPidInJob(wPid)}), BrowserPID={bPid}(InJob={_jobManager.IsPidInJob(bPid)}), LastReapMs={_webController.LastReapElapsedMs:F1}");
                return;
            }
            if (string.Equals(flag, "eval-real-occlusion", StringComparison.OrdinalIgnoreCase))
            {
                string outFile = Path.Combine(AppPaths.LogsDir, "real_occlusion.txt");
                SimulationCliRunner.DeleteIfPresentWithRetry(outFile);

                OcclusionTier? savedSim = _simState.ForceOcclusion;
                _simState.ForceOcclusion = null;
                try
                {
                    if (_occlusionMonitor is null)
                    {
                        SimulationCliRunner.WriteSimResultAtomic(outFile, "FAIL|MonitorNull");
                        return;
                    }

                    _occlusionMonitor.DesktopShellParentHwnd = _attacher.CurrentParentHwnd;
                    RealDesktopShellAudit audit = _occlusionMonitor.AuditLiveDesktopAndShellBoundary(_attacher.Monitors);
                    RecomputeOperatingState(forceBackdropRepaint: false);
                    PublishTelemetry();

                    SimulationCliRunner.WriteSimResultAtomic(
                        outFile,
                        string.Create(
                            CultureInfo.InvariantCulture,
                            $"PASS|ParentHwnd=0x{_attacher.CurrentParentHwnd:X}|ShellZStopHit={audit.ShellZStopHit}|ShellSelfTiles={audit.ShellSelfOcclusionTiles}|LiveTiles={audit.LiveMaxTiles}|LiveTier={audit.LivePrimaryTier}|State={_operatingState}"));
                }
                finally
                {
                    _simState.ForceOcclusion = savedSim;
                    if (savedSim is not null)
                    {
                        RecomputeOperatingState(forceBackdropRepaint: false);
                        PublishTelemetry();
                    }
                }
                return;
            }
            if (string.Equals(flag, "dump-web-state", StringComparison.OrdinalIgnoreCase))
            {
                string outFile = Path.Combine(AppPaths.LogsDir, "web_dom_state.txt");
                SimulationCliRunner.DeleteIfPresentWithRetry(outFile);
                if (_webController.WorkerPid <= 0)
                {
                    SimulationCliRunner.WriteSimResultAtomic(outFile, "WORKER_OFF");
                    return;
                }
                _webController.ForwardEnvelopeToWorker(new PipeEnvelope { Command = PipeCommandKind.SimulationOverride, SimFlag = "dump-web-state" });
                return;
            }
            if (string.Equals(flag, "gate4-focus", StringComparison.OrdinalIgnoreCase))
            {
                string outFile = Path.Combine(AppPaths.LogsDir, "gate4_focus.txt");
                SimulationCliRunner.DeleteIfPresentWithRetry(outFile);
                _ = Win32Native.SetThreadExecutionState(Win32Native.ES_CONTINUOUS | Win32Native.ES_DISPLAY_REQUIRED);
                bool blockedByVideo;
                try { blockedByVideo = !(_idleGuard?.ShouldEnterFocusHub(5, true, false, bypassIdleClockForSim: true) ?? true); }
                finally { _ = Win32Native.SetThreadExecutionState(Win32Native.ES_CONTINUOUS); }

                nint fgBefore = Win32Native.GetForegroundWindow();
                _ = _focusOverlay.ShowOnPrimaryMonitor(_hwnd, manualLaunch: false);
                bool focusPreserved = (fgBefore == Win32Native.GetForegroundWindow());
                double wakeMs = _focusOverlay.DismissImmediate(_hwnd);
                string verdict = (blockedByVideo && focusPreserved && wakeMs < 16.0) ? "PASS" : "FAIL";
                SimulationCliRunner.WriteSimResultAtomic(
                    outFile,
                    string.Create(CultureInfo.InvariantCulture, $"{verdict}|BlockedDuringVideo={blockedByVideo}|FocusPreserved={focusPreserved}|WakeMs={wakeMs:F2}"));
                return;
            }

            _simState.ApplyFlag(flag);
            RecomputeOperatingState(forceBackdropRepaint: false);
            if (_simState.ForceOcclusion == OcclusionTier.DeepSuspend) _webController.ForceDeepSuspendNow();
            PublishTelemetry();
        }
#endif

        private string BuildHudStateJsonForMonitor(string monitorDeviceName)
        {
            var (onBat, _, _, _) = GetEffectiveSignals();
            int batPct = Math.Clamp(_powerMonitor?.BatteryPercent ?? 100, 0, 100);
            string media = SmTcComInterop.TryQueryAmbientMediaLabel(_config.ShowNowPlayingOverlay) ?? string.Empty;
            var (dx, dy) = OledOrbitShifter.GetOffset(DateTime.Now, _config.EnableOledOrbitShift);
            double lum = Math.Round(_painter.GetAnchorLuminance(monitorDeviceName, _config.HudAnchor), 3);

            DesktopHudState hud = new(
                Allow: ShouldShowDesktopHud(),
                Clock: _config.ShowBatteryClockOverlay,
                Battery: _config.ShowBatteryPillOverlay,
                BatteryPercent: batPct,
                OnBattery: onBat,
                Media: media,
                Anchor: _config.HudAnchor.ToString(),
                Use12Hour: _config.Use12HourClock,
                Scale: Math.Clamp(_config.HudScalePercent, AppConfig.HudScaleMin, AppConfig.HudScaleMax),
                Opacity: Math.Clamp(_config.HudOpacityPercent, AppConfig.HudOpacityMin, AppConfig.HudOpacityMax),
                Luminance: lum,
                OffsetX: MathF.Round(dx, 1),
                OffsetY: MathF.Round(dy, 1));

            return JsonSerializer.Serialize(hud, AuraDeskPipeJsonContext.Default.DesktopHudState);
        }

        private IReadOnlyDictionary<string, MonitorOcclusionResult> GetEffectiveOcclusionMap()
        {
#if DEBUG
            if (_simState.ForceOcclusion is { } forced)
            {
                int tiles = forced switch { OcclusionTier.DeepSuspend => 64, OcclusionTier.SoftFreeze => 62, _ => 0 };
                Dictionary<string, MonitorOcclusionResult> map = new(StringComparer.OrdinalIgnoreCase);
                foreach (var m in _attacher.Monitors) map[m.DeviceName] = new MonitorOcclusionResult(m.DeviceName, tiles, forced);
                return map;
            }
#endif
            return _occlusionMonitor?.Results ?? new Dictionary<string, MonitorOcclusionResult>();
        }

        private (int OccludedCount, bool AllOccluded, byte MaxTiles) GetEffectiveOcclusionSummary()
        {
#if DEBUG
            if (_simState.ForceOcclusion is { } forced)
            {
                int monCount = _attacher.ActiveMonitorCount;
                byte tiles = forced switch { OcclusionTier.DeepSuspend => 64, OcclusionTier.SoftFreeze => 62, _ => (byte)0 };
                bool isOccl = forced != OcclusionTier.Unoccluded && monCount > 0;
                return (isOccl ? monCount : 0, isOccl, tiles);
            }
#endif
            return (_occlusionMonitor?.OccludedMonitorCount ?? 0, _occlusionMonitor?.AllMonitorsOccluded ?? false, _occlusionMonitor?.MaxTileCount ?? 0);
        }

        private bool ShouldShowDesktopHud() =>
            _config.PowerMode != PowerOverrideMode.ForcePaused &&
            (_config.ShowBatteryClockOverlay || _config.ShowBatteryPillOverlay || _config.ShowNowPlayingOverlay) &&
            _operatingState is OperatingState.AcLive or OperatingState.AcOccludedSoftFreeze or OperatingState.AcOccludedDeepSuspend or OperatingState.BatteryLivingStill;

        private void SyncPainterSettings()
        {
            var (onBat, _, _, _) = GetEffectiveSignals();
            _painter.IsOnBattery = onBat;
            _painter.BatteryPercent = _powerMonitor?.BatteryPercent ?? 100;
            _painter.ShowClockOverlay = _config.ShowBatteryClockOverlay;
            _painter.ShowBatteryPill = _config.ShowBatteryPillOverlay;
            _painter.ShowNowPlaying = _config.ShowNowPlayingOverlay;
            _painter.EnableOledShift = _config.EnableOledOrbitShift;
            _painter.Anchor = _config.HudAnchor;
            _painter.Use12HourClock = _config.Use12HourClock;
            _painter.ScalePercent = _config.HudScalePercent;
            _painter.OpacityPercent = _config.HudOpacityPercent;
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

        private void RecomputeOperatingState(bool forceBackdropRepaint)
        {
            var (onBat, saver, dispOn, locked) = GetEffectiveSignals();
            var (_, allOccl, maxTiles) = GetEffectiveOcclusionSummary();

            long nowUtc = DateTime.UtcNow.Ticks;
            bool previewActive = false;
#if DEBUG
            bool simForcingBat = _simState.ForceBattery == true;
#else
            const bool simForcingBat = false;
#endif
            if (!simForcingBat && _config.PreviewLiveUntilUtcTicks > nowUtc)
            {
                previewActive = true;
                uint remainMs = (uint)Math.Clamp((_config.PreviewLiveUntilUtcTicks - nowUtc) / TimeSpan.TicksPerMillisecond + 50, 200, 60_000);
                _ = Win32Native.SetTimer(_hwnd, BatteryPreviewTimerId, remainMs, 0);
            }
            else
            {
                _ = Win32Native.KillTimer(_hwnd, BatteryPreviewTimerId);
            }

            bool batteryPrefersStill = onBat && !previewActive && (simForcingBat || _config.BatteryPolicy switch
            {
                BatteryMotionPolicy.AlwaysPlayLive => false,
                BatteryMotionPolicy.PlayUntilBatterySaver => saver,
                _ => true
            });

            OperatingState prevState = _operatingState;
            if (_circuitBreaker.IsTripped) _operatingState = OperatingState.SafeMode;
            else if (!dispOn || locked) _operatingState = OperatingState.SleepOrLocked;
            else if (_focusOverlay.IsVisible) _operatingState = OperatingState.FocusHubActive;
            else if (_config.PowerMode == PowerOverrideMode.ForcePaused) _operatingState = OperatingState.BatteryLivingStill;
            else if (batteryPrefersStill || _config.PowerMode == PowerOverrideMode.ForceBatteryStill) _operatingState = OperatingState.BatteryLivingStill;
            else if (allOccl && maxTiles == 64) _operatingState = OperatingState.AcOccludedDeepSuspend;
            else if (allOccl) _operatingState = OperatingState.AcOccludedSoftFreeze;
            else _operatingState = OperatingState.AcLive;

            bool awakeAndHealthy = _operatingState is not (OperatingState.SleepOrLocked or OperatingState.SafeMode)
                                   && _config.PowerMode != PowerOverrideMode.ForcePaused;

            _watchdog?.SetActiveMonitoring(awakeAndHealthy);
            _occlusionMonitor?.SetPaused(!awakeAndHealthy);
            _idleGuard?.ArmDeltaTimer(_config.FocusHubIdleMinutes, _config.EnableStandbyFocusHub && dispOn && !locked && !_focusOverlay.IsVisible);

            if (awakeAndHealthy && !_attacher.IsHealthy())
            {
                ReconcileDesktopWithGuard();
                _painter.ConfigureMonitorBackdrops(_config, _attacher.Monitors);
                forceBackdropRepaint = true;
            }

            SyncPainterSettings();
            BackdropPaintMode nextPaintMode = (_operatingState == OperatingState.BatteryLivingStill && _config.PowerMode != PowerOverrideMode.ForcePaused)
                ? BackdropPaintMode.BatteryLivingStill
                : BackdropPaintMode.AcCleanUnderlay;

            if (_painter.PaintMode != nextPaintMode)
            {
                _painter.PaintMode = nextPaintMode;
                forceBackdropRepaint = true;
            }
            else if (prevState != _operatingState && nextPaintMode == BackdropPaintMode.BatteryLivingStill)
            {
                forceBackdropRepaint = true;
            }

            if (_config.PowerMode != PowerOverrideMode.ForcePaused)
            {
                if (forceBackdropRepaint && awakeAndHealthy)
                {
                    _ = Win32Native.KillTimer(_hwnd, DeferredBackdropTimerId);
                    _attacher.RepaintAll(synchronous: true);
                }

                bool showHud = ShouldShowDesktopHud();
                if (_webController.WorkerPid > 0)
                    _webController.PushHudState(_config, BuildHudStateJsonForMonitor);

                if (showHud) ArmNextMinuteAlignedTick();
                else DisarmMinuteTick();
            }
            else
            {
                DisarmMinuteTick();
            }

            ReconcileWorkerAndPublish();
        }

        private void ArmNextMinuteAlignedTick()
        {
            DateTime now = DateTime.Now;
            uint delayMs = (uint)Math.Clamp(60_000 - (now.Second * 1000 + now.Millisecond) + 30, 250, 60_050);
            _ = Win32Native.SetTimer(_hwnd, HudMinuteTimerId, delayMs, 0);
            _minuteTimerArmed = true;
        }

        private void DisarmMinuteTick()
        {
            if (_minuteTimerArmed) { _ = Win32Native.KillTimer(_hwnd, HudMinuteTimerId); _minuteTimerArmed = false; }
        }

        private void PublishTelemetry()
        {
            var (onBat, saver, dispOn, locked) = GetEffectiveSignals();
            var (occlCount, _, maxTiles) = GetEffectiveOcclusionSummary();

            RuntimeStatusSnapshot snap = new()
            {
                TimestampUtcTicks = DateTime.UtcNow.Ticks,
                CoreWorkingSetBytes = ProcessHardening.GetPrivateWorkingSetBytes(),
                CoreProcessId = Environment.ProcessId,
                WebWorkerProcessId = _webController.WorkerPid,
                ActiveMonitorCount = _attacher.ActiveMonitorCount,
                OccludedMonitorCount = occlCount,
                CircuitBreakerTrips = _circuitBreaker.TotalTrips,
                State = _operatingState,
                IsOnBattery = (byte)(onBat ? 1 : 0),
                IsBatterySaver = (byte)(saver ? 1 : 0),
                IsDisplayOn = (byte)(dispOn ? 1 : 0),
                IsSessionLocked = (byte)(locked ? 1 : 0),
                IsDgpuMuxOnly = (byte)(_isDgpuMuxOnly ? 1 : 0),
                MaxOcclusionTileCount = maxTiles
            };
            _telemetry.Publish(in snap);
        }

        public void Dispose()
        {
            _ipcCts.Cancel();
            DisarmMinuteTick();
            _ = Win32Native.KillTimer(_hwnd, BatteryPreviewTimerId);
            _ = Win32Native.KillTimer(_hwnd, DeferredBackdropTimerId);

            _focusOverlay.Dispose();
            _idleGuard?.Dispose();
            _webController.Dispose();
            _occlusionMonitor?.Dispose();
            _watchdog?.Dispose();
            _sessionMonitor?.Dispose();
            _powerMonitor?.Dispose();
            _hotkeys?.Dispose();
            _tray?.Dispose();
            _attacher.Dispose();
            _painter.Dispose();
            _jobManager.Dispose();
            _reloadSignal.Dispose();
            _telemetry.Dispose();
            _ipcCts.Dispose();
        }
    }
}
