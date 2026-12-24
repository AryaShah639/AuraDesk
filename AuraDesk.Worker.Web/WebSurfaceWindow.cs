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
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private CoreWebView2Controller? _controller;
    private OcclusionTier _currentTier = OcclusionTier.Unoccluded;
    private WallpaperItem? _activeItem;
    private string? _loadedWallpaperSignature;
    private string? _lastMappedHost;
    private string? _lastHudJson;
    private int _registeredBrowserPid;
    private bool _hwndRegistered;
    private bool _allowExternalNetwork;
    private bool _navigationReady;
    private bool _lastTrySuspendSucceeded;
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
        await _initLock.WaitAsync();
        try
        {
            if (_disposed || Handle == 0) return;
            _activeItem = cfg.Wallpaper;

            nint zAfter = (nint)cfg.DefViewHwndValue;
            _ = WorkerNative.SetWindowPos(
                Handle, zAfter, cfg.RelX, cfg.RelY, cfg.Width, cfg.Height,
                WorkerNative.SWP_NOACTIVATE | WorkerNative.SWP_NOOWNERZORDER | WorkerNative.SWP_NOSENDCHANGING);

            if (_controller is null)
            {
                _controller = await env.CreateCoreWebView2ControllerAsync(Handle);
                _controller.DefaultBackgroundColor = Color.FromArgb(255, 11, 14, 19);
                _controller.Bounds = new Rectangle(0, 0, cfg.Width, cfg.Height);
                _controller.IsVisible = true;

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
                    await Task.Delay(30);
                    _navigationReady = true;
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
                _controller.IsVisible = true;
                _controller.CoreWebView2.Resume();
            }

            string sig = $"{cfg.Wallpaper?.Id ?? "builtin"}|{cfg.Wallpaper?.FolderPath}|{cfg.Wallpaper?.EntryFile}|{cfg.Wallpaper?.TargetFps}|{cfg.SpanOffsetX},{cfg.SpanOffsetY},{cfg.SpanTotalWidth},{cfg.SpanTotalHeight}";
            if (!string.Equals(_loadedWallpaperSignature, sig, StringComparison.Ordinal))
            {
                _navigationReady = false;
                _currentTier = OcclusionTier.Unoccluded;
                _lastTrySuspendSucceeded = false;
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
            }
            else
            {
                SyncActiveItemStateToPage();
            }

            _ = WorkerNative.SetLayeredWindowAttributes(Handle, 0, 255, WorkerNative.LWA_ALPHA);
            _ = WorkerNative.ShowWindow(Handle, WorkerNative.SW_SHOWNOACTIVATE);
            _ = WorkerNative.SetWindowPos(
                Handle, zAfter, cfg.RelX, cfg.RelY, cfg.Width, cfg.Height,
                WorkerNative.SWP_NOACTIVATE | WorkerNative.SWP_NOOWNERZORDER | WorkerNative.SWP_NOSENDCHANGING);

            int curBrowserPid = (int)_controller.CoreWebView2.BrowserProcessId;
            if (!_hwndRegistered || _registeredBrowserPid != curBrowserPid)
            {
                await ControlPipeChannel.SendOnceAsync(ControlPipeNames.WorkerToCore, new PipeEnvelope
                {
                    Command = PipeCommandKind.RegisterWorkerHwnd,
                    MonitorDeviceName = DeviceName,
                    HwndValue = Handle,
                    BrowserProcessId = curBrowserPid
                }, connectTimeoutMs: 500);
                _hwndRegistered = true;
                _registeredBrowserPid = curBrowserPid;
            }

            await ApplyOcclusionTierAsync(cfg.Tier);
        }
        finally
        {
            _initLock.Release();
        }
    }

    private void SyncActiveItemStateToPage()
    {
        if (_disposed || _controller is null) return;
        CoreWebView2 wv = _controller.CoreWebView2;
        bool playSound = _activeItem is { EnableAcAudio: true } && _activeItem.SupportsVideoAudio;
        wv.IsMuted = !playSound;
        wv.PostWebMessageAsJson(WebSandboxPolicy.BuildSyncStateJson(_activeItem, _lastHudJson));
    }

    public async Task ApplyOcclusionTierAsync(OcclusionTier tier)
    {
        if (_disposed || _controller is null) return;
        if (tier == OcclusionTier.DeepSuspend && !_navigationReady)
            tier = OcclusionTier.SoftFreeze;

        if (_currentTier == tier) return;
        _currentTier = tier;
        CoreWebView2 wv = _controller.CoreWebView2;

        switch (tier)
        {
            case OcclusionTier.Unoccluded:
                _lastTrySuspendSucceeded = false;
                wv.Resume();
                wv.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Normal;
                _controller.IsVisible = true;
                wv.PostWebMessageAsJson("""{"type":"freeze","frozen":false}""");
                break;

            case OcclusionTier.SoftFreeze:
                _lastTrySuspendSucceeded = false;
                wv.Resume();
                _controller.IsVisible = true;
                wv.PostWebMessageAsJson("""{"type":"freeze","frozen":true}""");
                break;

            case OcclusionTier.DeepSuspend:
                wv.PostWebMessageAsJson("""{"type":"freeze","frozen":true}""");
                wv.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Low;
                wv.IsMuted = true;
                // Per WebView2 contract, IsVisible must be false before TrySuspendAsync can suspend Chromium.
                _controller.IsVisible = false;
                await Task.Delay(40);
                if (_disposed || _controller is null || _currentTier != OcclusionTier.DeepSuspend)
                    return;
                try
                {
                    _lastTrySuspendSucceeded = await wv.TrySuspendAsync();
                    _log.Info($"WebView2 TrySuspendAsync on {DeviceName}: {_lastTrySuspendSucceeded}");
                }
                catch (COMException ex)
                {
                    _lastTrySuspendSucceeded = false;
                    _log.Warn($"TrySuspendAsync COM state 0x{ex.HResult:X8}");
                }
                break;
        }

        if (tier == OcclusionTier.Unoccluded)
        {
            bool playSound = _activeItem is { EnableAcAudio: true } && _activeItem.SupportsVideoAudio;
            wv.IsMuted = !playSound;
        }
    }

    public void PostPropertyDelta(string key, string value)
    {
        if (_disposed) return;
        if (string.Equals(key, "__aura_hud", StringComparison.Ordinal))
            _lastHudJson = value;
        else if (string.Equals(key, "__aura_suppress_clock", StringComparison.Ordinal) && _activeItem is not null)
        {
            _activeItem.SuppressDesktopClock = string.Equals(value, "true", StringComparison.OrdinalIgnoreCase) || value == "1";
            SyncActiveItemStateToPage();
            return;
        }

        if (_controller is null) return;
        CoreWebView2 wv = _controller.CoreWebView2;

        if (string.Equals(key, "__aura_audio_enabled", StringComparison.Ordinal))
        {
            bool audioAllowed = _activeItem is null || _activeItem.SupportsVideoAudio;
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
        if (_currentTier == OcclusionTier.DeepSuspend)
            return $"{DeviceName}|Wp={CurrentWallpaperId}|WvMuted={wv.IsMuted}|Tier=DeepSuspend|TrySuspend={_lastTrySuspendSucceeded}|Dom=frozen=true|suspended=true";

        const string probeJs = """
            (() => {
                const root = document.documentElement;
                const body = document.body;
                const veil = document.getElementById('__aura_dim_veil');
                const hud = document.getElementById('__aura_hud_host');
                const hudVis = hud ? (hud.getAttribute('data-hud-visible') || 'false') : 'false';
                const vid = document.querySelector('video');
                const img = document.querySelector('img.__aura_media');
                const mediaEl = vid || img;
                const fit = mediaEl ? (mediaEl.style.objectFit || getComputedStyle(mediaEl).objectFit || '') : (root.style.getPropertyValue('--auradesk-fit') || '');
                const vInfo = vid ? (`muted=${vid.muted};vol=${vid.volume.toFixed(2)};vw=${vid.videoWidth};vh=${vid.videoHeight};rs=${vid.readyState}`) : 'no-video';
                const flt = (body && body.style.filter) ? body.style.filter : root.style.filter;
                const pInfo = window.__regProbe ? JSON.stringify(window.__regProbe) : '';
                return `fps=${window.__auraTargetInterval.toFixed(1)}|frozen=${!!window.__auraSoftFrozen}|hudVis=${hudVis}|filter=${flt}|dim=${veil ? veil.style.opacity : '0'}|fit=${fit}|${vInfo}|probe=${pInfo}`;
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
        try { _controller?.Close(); } catch { }
        _controller = null;
        _initLock.Dispose();
        if (Handle != 0) { s_surfaces.TryRemove(Handle, out _); _ = WorkerNative.DestroyWindow(Handle); Handle = 0; }
    }
}
