using System.Collections.Concurrent;
using System.Drawing;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Web.WebView2.Core;
using AuraDesk.Shared.Diagnostics;
using AuraDesk.Shared.Ipc;
using AuraDesk.Shared.Models;
using AuraDesk.Shared.Paths;
using AuraDesk.Worker.Web.Interop;

namespace AuraDesk.Worker.Web;

internal sealed class WebSurfaceWindow : IDisposable
{
    private const string SurfaceClassName = "AuraDesk_WebSurfaceWnd";
    private static ushort s_classAtom;
    private static readonly ConcurrentDictionary<nint, WebSurfaceWindow> s_surfaces = new();

    private readonly BoundedLogWriter _log;
    private CoreWebView2Controller? _controller;
    private OcclusionTier _currentTier = OcclusionTier.Unoccluded;
    private WallpaperItem? _activeItem;
    private string? _loadedWallpaperSignature;
    private string? _lastMappedHost;
    private bool _allowExternalNetwork;
    private bool _navigationReady;
    private int _navEpoch;
    private int _fadeStartedForEpoch;
    private int _fadeGeneration;
    private bool _disposed;

    public string DeviceName { get; }
    public nint Handle { get; private set; }
    public string? CurrentWallpaperId => _activeItem?.Id;

    public WebSurfaceWindow(string deviceName, nint parentHwnd, int x, int y, int width, int height, BoundedLogWriter log)
    {
        DeviceName = deviceName;
        _log = log;
        EnsureClassRegistered();
        CreateLayeredChildWindow(parentHwnd, x, y, width, height);
    }

    public async Task InitializeAndConfigureAsync(CoreWebView2Environment env, PipeEnvelope cfg)
    {
        if (_disposed || Handle == 0) return;

        _activeItem = cfg.Wallpaper;
        nint zAfter = (nint)cfg.DefViewHwndValue;

        _ = WorkerNative.SetWindowPos(
            Handle,
            zAfter,
            cfg.RelX, cfg.RelY, cfg.Width, cfg.Height,
            (zAfter != 0 ? 0u : WorkerNative.SWP_NOZORDER) | WorkerNative.SWP_NOACTIVATE | WorkerNative.SWP_NOOWNERZORDER | WorkerNative.SWP_NOSENDCHANGING);

        if (_controller is null)
        {
            _controller = await env.CreateCoreWebView2ControllerAsync(Handle);
            _controller.DefaultBackgroundColor = Color.FromArgb(255, 11, 14, 19);
            _controller.Bounds = new Rectangle(0, 0, cfg.Width, cfg.Height);

            CoreWebView2 wv = _controller.CoreWebView2;
            await WebSandboxPolicy.InitializeControllerSandboxOnceAsync(wv);

            wv.NavigationStarting += (_, e) =>
            {
                if (!_allowExternalNetwork && !WebSandboxPolicy.IsAllowedOfflineUri(e.Uri))
                    e.Cancel = true;
            };

            wv.WebResourceRequested += (_, e) =>
            {
                if (!_allowExternalNetwork && !WebSandboxPolicy.IsAllowedOfflineUri(e.Request.Uri))
                    e.Response = wv.Environment.CreateWebResourceResponse(Stream.Null, 403, "BlockedByAuraDeskSandbox", "");
            };

            wv.NavigationCompleted += async (_, _) =>
            {
                if (_disposed || _controller is null) return;
                string src = wv.Source ?? string.Empty;
                if (src.StartsWith("about:", StringComparison.OrdinalIgnoreCase)) return;

                SyncActiveItemStateToPage();
                await Task.Delay(35);
                _navigationReady = true;
                TryStartFadeOnceForEpoch(Volatile.Read(ref _navEpoch));
            };

            wv.ProcessFailed += (_, e) =>
            {
                _log.Error($"WebView2 ProcessFailed on {DeviceName}: {e.ProcessFailedKind}");
                if (e.ProcessFailedKind == CoreWebView2ProcessFailedKind.BrowserProcessExited)
                    Environment.Exit(2);
            };
        }
        else
        {
            _controller.Bounds = new Rectangle(0, 0, cfg.Width, cfg.Height);
        }

        string sig = $"{cfg.Wallpaper?.Id ?? "builtin"}|{cfg.Wallpaper?.FolderPath}|{cfg.Wallpaper?.EntryFile}|{cfg.Wallpaper?.TargetFps}|{cfg.SpanOffsetX},{cfg.SpanOffsetY},{cfg.SpanTotalWidth},{cfg.SpanTotalHeight}";
        if (!string.Equals(_loadedWallpaperSignature, sig, StringComparison.Ordinal))
        {
            _navigationReady = false;
            int epoch = Interlocked.Increment(ref _navEpoch);
            Interlocked.Increment(ref _fadeGeneration);
            _ = WorkerNative.SetLayeredWindowAttributes(Handle, 0, 0, WorkerNative.LWA_ALPHA);
            _controller.CoreWebView2.PostWebMessageAsJson("""{"type":"releaseMedia"}""");

            if (_lastMappedHost is not null)
            {
                try { _controller.CoreWebView2.ClearVirtualHostNameToFolderMapping(_lastMappedHost); } catch { }
                _lastMappedHost = null;
            }

            _loadedWallpaperSignature = sig;
            if (cfg.Wallpaper is not null)
                _lastMappedHost = $"{AppPaths.SanitizeHostToken(cfg.Wallpaper.Id)}.auradesk.local";

            string startUrl = WebSandboxPolicy.PrepareWallpaperUrl(
                _controller.CoreWebView2,
                cfg.Wallpaper,
                DeviceName,
                ref _allowExternalNetwork,
                cfg.SpanOffsetX, cfg.SpanOffsetY, cfg.SpanTotalWidth, cfg.SpanTotalHeight);

            _controller.CoreWebView2.Navigate(startUrl);

            _ = Task.Run(async () =>
            {
                await Task.Delay(550).ConfigureAwait(false);
                TryStartFadeOnceForEpoch(epoch);
            });
        }
        else
        {
            SyncActiveItemStateToPage();
        }

        _ = WorkerNative.ShowWindow(Handle, WorkerNative.SW_SHOWNOACTIVATE);
        if (zAfter != 0)
        {
            _ = WorkerNative.SetWindowPos(
                Handle, zAfter, cfg.RelX, cfg.RelY, cfg.Width, cfg.Height,
                WorkerNative.SWP_NOACTIVATE | WorkerNative.SWP_NOOWNERZORDER | WorkerNative.SWP_NOSENDCHANGING);
        }

        await ControlPipeChannel.SendOnceAsync(ControlPipeNames.WorkerToCore, new PipeEnvelope
        {
            Command = PipeCommandKind.RegisterWorkerHwnd,
            MonitorDeviceName = DeviceName,
            HwndValue = Handle,
            BrowserProcessId = (int)_controller.CoreWebView2.BrowserProcessId
        }, connectTimeoutMs: 500);

        await ApplyOcclusionTierAsync(cfg.Tier);
    }

    private void SyncActiveItemStateToPage()
    {
        if (_disposed || _controller is null) return;
        CoreWebView2 wv = _controller.CoreWebView2;
        bool playSound = _activeItem is { Kind: WallpaperKind.Video, EnableAcAudio: true, IsLaptopOptimized: false };
        wv.IsMuted = !playSound;
        wv.PostWebMessageAsJson(WebSandboxPolicy.BuildSyncStateJson(_activeItem));
    }

    private void TryStartFadeOnceForEpoch(int epoch)
    {
        if (_disposed || Handle == 0 || Volatile.Read(ref _navEpoch) != epoch) return;
        if (Interlocked.Exchange(ref _fadeStartedForEpoch, epoch) == epoch) return;
        StartSmoothCrossfadeIn();
    }

    private void StartSmoothCrossfadeIn()
    {
        if (_disposed || Handle == 0) return;
        int gen = Interlocked.Increment(ref _fadeGeneration);
        nint hwnd = Handle;

        _ = Task.Run(async () =>
        {
            const int steps = 12;
            for (int i = 1; i <= steps; i++)
            {
                if (_disposed || Volatile.Read(ref _fadeGeneration) != gen) return;
                byte alpha = (byte)Math.Clamp((i * 255) / steps, 0, 255);
                _ = WorkerNative.SetLayeredWindowAttributes(hwnd, 0, alpha, WorkerNative.LWA_ALPHA);
                if (i < steps) await Task.Delay(18).ConfigureAwait(false);
            }
        });
    }

    public async Task ApplyOcclusionTierAsync(OcclusionTier tier)
    {
        if (_disposed || _controller is null || _currentTier == tier) return;
        _currentTier = tier;
        CoreWebView2 wv = _controller.CoreWebView2;

        switch (tier)
        {
            case OcclusionTier.Unoccluded:
                wv.Resume();
                wv.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Normal;
                _controller.IsVisible = true;
                wv.PostWebMessageAsJson("""{"type":"freeze","frozen":false}""");
                break;
            case OcclusionTier.SoftFreeze:
                wv.Resume();
                _controller.IsVisible = true;
                wv.PostWebMessageAsJson("""{"type":"freeze","frozen":true}""");
                break;
            case OcclusionTier.DeepSuspend:
                wv.PostWebMessageAsJson("""{"type":"freeze","frozen":true}""");
                _controller.IsVisible = false;
                wv.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Low;
                try { _log.Info($"WebView2 TrySuspendAsync on {DeviceName}: {await wv.TrySuspendAsync()}"); }
                catch (COMException ex) { _log.Warn($"TrySuspendAsync COM state 0x{ex.HResult:X8}"); }
                break;
        }
    }

    public void PostPropertyDelta(string key, string value)
    {
        if (_disposed || _controller is null) return;
        CoreWebView2 wv = _controller.CoreWebView2;

        if (string.Equals(key, "__aura_audio_enabled", StringComparison.Ordinal))
        {
            bool audioAllowed = _activeItem is null || (_activeItem.Kind == WallpaperKind.Video && !_activeItem.IsLaptopOptimized);
            bool wantSound = audioAllowed && (string.Equals(value, "true", StringComparison.OrdinalIgnoreCase) || value == "1");
            wv.IsMuted = !wantSound;
            if (_activeItem is not null) _activeItem.EnableAcAudio = wantSound;
            value = wantSound ? "true" : "false";
        }
        else if (string.Equals(key, "__aura_audio_volume", StringComparison.Ordinal) && _activeItem is not null)
        {
            if (float.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float vol))
                _activeItem.AcVolume = Math.Clamp(vol, 0f, 1f);
        }
        else if (_activeItem is not null && !key.StartsWith("__aura_", StringComparison.Ordinal) && _activeItem.Properties.TryGetValue(key, out var def))
        {
            def.Value = value;
        }

        string ek = WebSandboxPolicy.EscapeJson(key);
        string ev = WebSandboxPolicy.EscapeJson(value);
        wv.PostWebMessageAsJson($"{{\"type\":\"prop\",\"key\":\"{ek}\",\"value\":\"{ev}\"}}");
    }

#if DEBUG
    public async Task<string> DumpDomStateForDebugAsync()
    {
        if (_disposed) return $"{DeviceName}|DISPOSED";
        if (_controller is null || !_navigationReady) return $"{DeviceName}|INITIALIZING";
        CoreWebView2 wv = _controller.CoreWebView2;
        const string probeJs = """
            (() => {
                const root = document.documentElement;
                const veil = document.getElementById('__aura_dim_veil');
                const vid = document.querySelector('video');
                const img = document.querySelector('img.__aura_media');
                const mediaEl = vid || img;
                const fit = mediaEl ? (mediaEl.style.objectFit || getComputedStyle(mediaEl).objectFit || '') : (root.style.getPropertyValue('--auradesk-fit') || '');
                const vInfo = vid ? (`muted=${vid.muted};vol=${vid.volume.toFixed(2)}`) : 'no-video';
                const pInfo = window.__regProbe ? JSON.stringify(window.__regProbe) : '';
                return `fps=${window.__auraTargetInterval.toFixed(1)}|frozen=${!!window.__auraSoftFrozen}|filter=${root.style.filter}|dim=${veil ? veil.style.opacity : '0'}|fit=${fit}|${vInfo}|probe=${pInfo}`;
            })()
            """;
        string raw = await wv.ExecuteScriptAsync(probeJs);
        return $"{DeviceName}|Wp={CurrentWallpaperId}|WvMuted={wv.IsMuted}|Tier={_currentTier}|Dom={raw}";
    }
#endif

    private static unsafe void EnsureClassRegistered()
    {
        if (s_classAtom != 0) return;
        nint hInst = WorkerNative.GetModuleHandleW(null);
        fixed (char* clsPtr = SurfaceClassName)
        {
            WorkerNative.WNDCLASSEXW wcex = default;
            wcex.cbSize = (uint)sizeof(WorkerNative.WNDCLASSEXW);
            wcex.lpfnWndProc = &SurfaceWndProc;
            wcex.hInstance = hInst;
            wcex.lpszClassName = clsPtr;
            s_classAtom = WorkerNative.RegisterClassExW(&wcex);
        }
    }

    private unsafe void CreateLayeredChildWindow(nint parentHwnd, int x, int y, int w, int h)
    {
        nint hInst = WorkerNative.GetModuleHandleW(null);
        fixed (char* clsPtr = SurfaceClassName)
        fixed (char* titlePtr = "AuraDeskWebSurface")
        {
            Handle = WorkerNative.CreateWindowExW(
                WorkerNative.WS_EX_LAYERED | WorkerNative.WS_EX_NOACTIVATE | WorkerNative.WS_EX_NOPARENTNOTIFY | WorkerNative.WS_EX_TOOLWINDOW,
                clsPtr, titlePtr,
                WorkerNative.WS_CHILD | WorkerNative.WS_CLIPSIBLINGS | WorkerNative.WS_CLIPCHILDREN,
                x, y, Math.Max(1, w), Math.Max(1, h), parentHwnd, 0, hInst, null);
        }

        if (Handle != 0)
        {
            uint parentTid = WorkerNative.GetWindowThreadProcessId(parentHwnd, out _);
            uint myTid = WorkerNative.GetCurrentThreadId();
            if (parentTid != 0 && parentTid != myTid)
                _ = WorkerNative.AttachThreadInput(myTid, parentTid, 0);

            s_surfaces[Handle] = this;
            _ = WorkerNative.SetLayeredWindowAttributes(Handle, 0, 255, WorkerNative.LWA_ALPHA);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static nint SurfaceWndProc(nint hwnd, uint msg, nuint wParam, nint lParam)
    {
        if (msg == WorkerNative.WM_ERASEBKGND) return 1;
        if (msg == WorkerNative.WM_SIZE && s_surfaces.TryGetValue(hwnd, out WebSurfaceWindow? self) && self._controller is not null)
        {
            int w = (short)(lParam & 0xFFFF), h = (short)((lParam >> 16) & 0xFFFF);
            if (w > 0 && h > 0) self._controller.Bounds = new Rectangle(0, 0, w, h);
            return 0;
        }
        return WorkerNative.DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Interlocked.Increment(ref _navEpoch);
        Interlocked.Increment(ref _fadeGeneration);
        try { _controller?.Close(); } catch { }
        _controller = null;
        if (Handle != 0) { s_surfaces.TryRemove(Handle, out _); _ = WorkerNative.DestroyWindow(Handle); Handle = 0; }
    }
}
