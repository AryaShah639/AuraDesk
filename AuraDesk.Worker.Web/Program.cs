using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Web.WebView2.Core;
using AuraDesk.Shared.Diagnostics;
using AuraDesk.Shared.Ipc;
using AuraDesk.Shared.Models;
using AuraDesk.Shared.Paths;
using AuraDesk.Worker.Web.Interop;

namespace AuraDesk.Worker.Web;

internal static class Program
{
    private const int MissingWebView2ExitCode = 42;
    private const string MutexName = @"Local\AuraDesk_WorkerWeb_SingleInstance";
    private const string PumpClassName = "AuraDesk_WorkerPumpWnd";
    private const string BrowserArgs = "--force_low_power_gpu --autoplay-policy=no-user-gesture-required --disable-features=RendererCodeIntegrity,HardwareMediaKeyHandling";

    private static WorkerApp? s_app;

    [STAThread]
    public static int Main(string[] args)
    {
        using Mutex singleInstance = new(initiallyOwned: true, MutexName, out bool createdNew);
        if (!createdNew)
            return 0;

        nint parentHwnd = ParseParentHwnd(args);
        if (parentHwnd == 0)
            return 1;

        AppPaths.EnsureDirectories();
        BoundedLogWriter log = new("AuraDesk.Worker.Web");
        WorkerNative.ApplyWorkerEcoQoS();

        using WorkerApp app = new(parentHwnd, log);
        s_app = app;
        int code = app.Run();
        s_app = null;
        return code;
    }

    private static nint ParseParentHwnd(string[] args)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], "--parent-hwnd", StringComparison.OrdinalIgnoreCase))
            {
                string raw = args[i + 1];
                if (raw.StartsWith("0x", StringComparison.OrdinalIgnoreCase) &&
                    long.TryParse(raw.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out long hexVal))
                {
                    return (nint)hexVal;
                }
                if (long.TryParse(raw, CultureInfo.InvariantCulture, out long decVal))
                    return (nint)decVal;
            }
        }
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static nint PumpWndProc(nint hwnd, uint msg, nuint wParam, nint lParam) =>
        s_app is not null ? s_app.HandleMessage(hwnd, msg, wParam, lParam) : WorkerNative.DefWindowProcW(hwnd, msg, wParam, lParam);

    private sealed class WorkerApp : IDisposable
    {
        private readonly nint _desktopParentHwnd;
        private readonly BoundedLogWriter _log;
        private readonly ConcurrentQueue<PipeEnvelope> _pipeQueue = new();
        private readonly Dictionary<string, WebSurfaceWindow> _surfaces = new(StringComparer.OrdinalIgnoreCase);
        private readonly CancellationTokenSource _cts = new();

        private nint _pumpHwnd;
        private Win32StaSynchronizationContext? _syncCtx;
        private CoreWebView2Environment? _env;
        private Task<CoreWebView2Environment?>? _envInitTask;
        private int _exitCode;

        public WorkerApp(nint desktopParentHwnd, BoundedLogWriter log)
        {
            _desktopParentHwnd = desktopParentHwnd;
            _log = log;
        }

        public unsafe int Run()
        {
            nint hInst = WorkerNative.GetModuleHandleW(null);
            fixed (char* clsPtr = PumpClassName)
            fixed (char* titlePtr = "AuraDeskWorkerPump")
            {
                WorkerNative.WNDCLASSEXW wcex = default;
                wcex.cbSize = (uint)sizeof(WorkerNative.WNDCLASSEXW);
                wcex.lpfnWndProc = &PumpWndProc;
                wcex.hInstance = hInst;
                wcex.lpszClassName = clsPtr;
                if (WorkerNative.RegisterClassExW(&wcex) == 0) return 1;

                _pumpHwnd = WorkerNative.CreateWindowExW(
                    WorkerNative.WS_EX_TOOLWINDOW | WorkerNative.WS_EX_NOACTIVATE,
                    clsPtr, titlePtr, WorkerNative.WS_POPUP,
                    0, 0, 0, 0, 0, 0, hInst, null);
                if (_pumpHwnd == 0) return 2;
            }

            _syncCtx = new Win32StaSynchronizationContext(_pumpHwnd, WorkerNative.GetCurrentThreadId());
            SynchronizationContext.SetSynchronizationContext(_syncCtx);

            _envInitTask = EnsureWebViewEnvironmentAsync();

            _ = Task.Run(() => ControlPipeChannel.RunServerLoopAsync(
                ControlPipeNames.CoreToWorker,
                envelope =>
                {
                    _pipeQueue.Enqueue(envelope);
                    if (_pumpHwnd != 0)
                        _ = WorkerNative.PostMessageW(_pumpHwnd, WorkerNative.WM_APP_PIPE_CMD, 0, 0);
                    return ValueTask.CompletedTask;
                },
                _cts.Token));

            WorkerNative.MSG msg = default;
            while (WorkerNative.GetMessageW(&msg, 0, 0, 0) > 0)
            {
                _ = WorkerNative.TranslateMessage(&msg);
                _ = WorkerNative.DispatchMessageW(&msg);
            }

            return _exitCode;
        }

        public nint HandleMessage(nint hwnd, uint msg, nuint wParam, nint lParam)
        {
            switch (msg)
            {
                case WorkerNative.WM_APP_SYNC_CTX:
                    _syncCtx?.DrainQueue();
                    return 0;
                case WorkerNative.WM_APP_PIPE_CMD:
                    while (_pipeQueue.TryDequeue(out PipeEnvelope? env))
                        _ = DispatchCommandAsync(env);
                    return 0;
                case WorkerNative.WM_CLOSE:
                    _ = WorkerNative.DestroyWindow(hwnd);
                    return 0;
                case WorkerNative.WM_DESTROY:
                    WorkerNative.PostQuitMessage(_exitCode);
                    return 0;
            }
            return WorkerNative.DefWindowProcW(hwnd, msg, wParam, lParam);
        }

        private async Task<CoreWebView2Environment?> EnsureWebViewEnvironmentAsync()
        {
            if (_env is not null) return _env;
            try
            {
                CoreWebView2EnvironmentOptions opts = new(additionalBrowserArguments: BrowserArgs);
                _env = await CoreWebView2Environment.CreateAsync(
                    browserExecutableFolder: null,
                    userDataFolder: AppPaths.WebViewLiveWorkerDir,
                    options: opts);

                _env.BrowserProcessExited += (_, e) =>
                {
                    _log.Warn($"CoreWebView2 BrowserProcessExited ({e.BrowserProcessExitKind}).");
                    if (e.BrowserProcessExitKind == CoreWebView2BrowserProcessExitKind.Failed)
                    {
                        _exitCode = 3;
                        _ = WorkerNative.PostMessageW(_pumpHwnd, WorkerNative.WM_CLOSE, 0, 0);
                    }
                };

                _log.Info($"Shared CoreWebView2Environment initialized (v{_env.BrowserVersionString}).");
                return _env;
            }
            catch (WebView2RuntimeNotFoundException ex)
            {
                _log.Error("WebView2 Evergreen Runtime missing; exiting with code 42.", ex);
                _exitCode = MissingWebView2ExitCode;
                _ = WorkerNative.PostMessageW(_pumpHwnd, WorkerNative.WM_CLOSE, 0, 0);
                return null;
            }
            catch (Exception ex)
            {
                _log.Error("Failed initializing CoreWebView2Environment.", ex);
                _exitCode = 4;
                _ = WorkerNative.PostMessageW(_pumpHwnd, WorkerNative.WM_CLOSE, 0, 0);
                return null;
            }
        }

        private async Task DispatchCommandAsync(PipeEnvelope cmd)
        {
            switch (cmd.Command)
            {
                case PipeCommandKind.Ping:
                    return;
                case PipeCommandKind.ShutdownWorker:
                    _ = WorkerNative.PostMessageW(_pumpHwnd, WorkerNative.WM_CLOSE, 0, 0);
                    return;
#if DEBUG
                case PipeCommandKind.SimulationOverride:
                    if (string.Equals(cmd.SimFlag, "sleep-5s", StringComparison.OrdinalIgnoreCase))
                    {
                        _log.Warn("[SIM] Deliberately blocking Worker.Web STA UI thread with Thread.Sleep(5000)...");
                        Thread.Sleep(5000);
                        _log.Info("[SIM] Worker.Web woke from Thread.Sleep(5000).");
                    }
                    else if (string.Equals(cmd.SimFlag, "dump-web-state", StringComparison.OrdinalIgnoreCase))
                    {
                        StringBuilder sb = new();
                        foreach (WebSurfaceWindow s in _surfaces.Values)
                        {
                            string line = await s.DumpDomStateForDebugAsync();
                            sb.AppendLine(line);
                        }
                        string outPath = Path.Combine(AppPaths.LogsDir, "web_dom_state.txt");
                        string tmpPath = outPath + ".tmp";
                        File.WriteAllText(tmpPath, sb.Length > 0 ? sb.ToString().Trim() : "NO_SURFACES");
                        File.Move(tmpPath, outPath, overwrite: true);
                    }
                    return;
#endif
                case PipeCommandKind.ConfigureMonitorSurface:
                    if (string.IsNullOrEmpty(cmd.MonitorDeviceName)) return;
                    CoreWebView2Environment? env = _envInitTask is not null ? await _envInitTask : await EnsureWebViewEnvironmentAsync();
                    if (env is null) return;

                    if (!_surfaces.TryGetValue(cmd.MonitorDeviceName, out WebSurfaceWindow? surface))
                    {
                        surface = new WebSurfaceWindow(
                            cmd.MonitorDeviceName,
                            _desktopParentHwnd,
                            cmd.RelX, cmd.RelY, cmd.Width, cmd.Height,
                            _log);
                        _surfaces[cmd.MonitorDeviceName] = surface;
                    }
                    await surface.InitializeAndConfigureAsync(env, cmd);
                    return;

                case PipeCommandKind.SetOcclusionTier:
                    if (!string.IsNullOrEmpty(cmd.MonitorDeviceName) &&
                        _surfaces.TryGetValue(cmd.MonitorDeviceName, out WebSurfaceWindow? target))
                    {
                        await target.ApplyOcclusionTierAsync(cmd.Tier);
                    }
                    return;

                case PipeCommandKind.UpdatePropertyDelta:
                    if (!string.IsNullOrEmpty(cmd.PropertyKey) && cmd.PropertyValue is not null)
                    {
                        foreach (WebSurfaceWindow s in _surfaces.Values)
                        {
                            if (!string.IsNullOrEmpty(cmd.MonitorDeviceName) &&
                                !string.Equals(s.DeviceName, cmd.MonitorDeviceName, StringComparison.OrdinalIgnoreCase))
                            {
                                continue;
                            }
                            if (!string.IsNullOrEmpty(cmd.WallpaperId) &&
                                !string.Equals(s.CurrentWallpaperId, cmd.WallpaperId, StringComparison.OrdinalIgnoreCase))
                            {
                                continue;
                            }
                            s.PostPropertyDelta(cmd.PropertyKey, cmd.PropertyValue);
                        }
                    }
                    return;
            }
        }

        public void Dispose()
        {
            _cts.Cancel();
            foreach (WebSurfaceWindow s in _surfaces.Values)
                s.Dispose();
            _surfaces.Clear();
            _cts.Dispose();
        }
    }
}
