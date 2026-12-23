using System.Globalization;
using System.Text;
using Microsoft.Web.WebView2.Core;
using AuraDesk.Shared.Models;
using AuraDesk.Shared.Paths;

namespace AuraDesk.Worker.Web;

internal static class WebSandboxPolicy
{
    private const string HostPlayerDomain = "player.auradesk.local";

    public static async Task InitializeControllerSandboxOnceAsync(CoreWebView2 webView)
    {
        webView.Settings.AreDefaultContextMenusEnabled = false;
        webView.Settings.AreDevToolsEnabled = false;
        webView.Settings.IsStatusBarEnabled = false;
        webView.Settings.IsZoomControlEnabled = false;
        webView.Settings.AreBrowserAcceleratorKeysEnabled = false;
        webView.Settings.IsBuiltInErrorPageEnabled = false;

        webView.NewWindowRequested += static (_, e) => e.Handled = true;
        webView.PermissionRequested += static (_, e) => e.State = CoreWebView2PermissionState.Deny;

        webView.AddWebResourceRequestedFilter("http://*", CoreWebView2WebResourceContext.All, CoreWebView2WebResourceRequestSourceKinds.All);
        webView.AddWebResourceRequestedFilter("https://*", CoreWebView2WebResourceContext.All, CoreWebView2WebResourceRequestSourceKinds.All);

        _ = await webView.AddScriptToExecuteOnDocumentCreatedAsync(BuildBootstrapScript());

        AppPaths.EnsureDirectories();
        webView.SetVirtualHostNameToFolderMapping(
            HostPlayerDomain,
            AppPaths.WebHostCacheDir,
            CoreWebView2HostResourceAccessKind.Allow);
    }

    public static string PrepareWallpaperUrl(
        CoreWebView2 webView,
        WallpaperItem? item,
        string monitorDeviceName,
        ref bool allowExternalNetwork,
        int spanOffsetX,
        int spanOffsetY,
        int spanTotalW,
        int spanTotalH)
    {
        allowExternalNetwork = item?.AllowExternalNetwork ?? false;
        bool playSound = item is { Kind: WallpaperKind.Video, EnableAcAudio: true, IsLaptopOptimized: false };
        webView.IsMuted = !playSound;
        int fpsCap = (item?.TargetFps is 60) ? 60 : 30;
        string spanQuery = $"fps={fpsCap}&ox={spanOffsetX}&oy={spanOffsetY}&cw={spanTotalW}&ch={spanTotalH}";

        if (item is not null &&
            Directory.Exists(item.FolderPath) &&
            AppPaths.IsSafeRelativeSubPath(item.FolderPath, item.EntryFile, out string fullEntry) &&
            File.Exists(fullEntry))
        {
            string assetHost = $"{AppPaths.SanitizeHostToken(item.Id)}.auradesk.local";
            webView.SetVirtualHostNameToFolderMapping(
                assetHost,
                item.FolderPath,
                CoreWebView2HostResourceAccessKind.Allow);

            string relUrlPath = item.EntryFile.Replace('\\', '/').TrimStart('/');
            if (item.Kind == WallpaperKind.Web)
            {
                char sep = relUrlPath.Contains('?') ? '&' : '?';
                return $"https://{assetHost}/{relUrlPath}{sep}{spanQuery}";
            }

            string monToken = AppPaths.SanitizeHostToken(monitorDeviceName);
            string wrapperName = $"wrap_{AppPaths.SanitizeHostToken(item.Id)}_{monToken}.html";
            string wrapperPath = Path.Combine(AppPaths.WebHostCacheDir, wrapperName);
            string mediaUrl = $"https://{assetHost}/{Uri.EscapeDataString(relUrlPath).Replace("%2F", "/")}";
            File.WriteAllText(wrapperPath, BuildMediaWrapperHtml(mediaUrl, item), Encoding.UTF8);
            return $"https://{HostPlayerDomain}/{wrapperName}?{spanQuery}";
        }

        string defaultPath = Path.Combine(AppPaths.WebHostCacheDir, "default_aurora.html");
        if (!File.Exists(defaultPath))
            File.WriteAllText(defaultPath, BuildDefaultAuroraHtml(), Encoding.UTF8);

        return $"https://{HostPlayerDomain}/default_aurora.html?{spanQuery}";
    }

    public static string BuildSyncStateJson(WallpaperItem? item)
    {
        if (item is null)
            return """{"type":"syncState","props":{}}""";

        bool playSound = item.Kind == WallpaperKind.Video && item.EnableAcAudio && !item.IsLaptopOptimized;
        float vol = Math.Clamp(item.AcVolume, 0f, 1f);
        string fit = item.FitMode switch
        {
            WallpaperFitMode.Contain => "contain",
            WallpaperFitMode.Fill => "fill",
            _ => "cover"
        };

        StringBuilder sb = new(512);
        sb.Append("{\"type\":\"syncState\",\"props\":{");
        bool first = true;

        void AppendPair(string k, string v)
        {
            if (!first) sb.Append(',');
            first = false;
            sb.Append('"').Append(EscapeJson(k)).Append("\":\"").Append(EscapeJson(v)).Append('"');
        }

        AppendPair("__aura_fit", fit);
        AppendPair("__aura_brightness", Math.Clamp(item.BrightnessPercent, 40, 160).ToString(CultureInfo.InvariantCulture));
        AppendPair("__aura_contrast", Math.Clamp(item.ContrastPercent, 40, 160).ToString(CultureInfo.InvariantCulture));
        AppendPair("__aura_saturation", Math.Clamp(item.SaturationPercent, 0, 200).ToString(CultureInfo.InvariantCulture));
        AppendPair("__aura_dim", Math.Clamp(item.DimOverlayPercent, 0, 80).ToString(CultureInfo.InvariantCulture));
        AppendPair("__aura_audio_enabled", playSound ? "true" : "false");
        AppendPair("__aura_audio_volume", vol.ToString("F3", CultureInfo.InvariantCulture));

        foreach (var kvp in item.Properties)
        {
            if (!string.IsNullOrEmpty(kvp.Key))
                AppendPair(kvp.Key, kvp.Value.Value ?? string.Empty);
        }

        sb.Append("}}");
        return sb.ToString();
    }

    public static string EscapeJson(string s) =>
        s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", "\\r").Replace("\n", "\\n");

    public static bool IsAllowedOfflineUri(string? uri)
    {
        if (string.IsNullOrWhiteSpace(uri)) return false;
        if (uri.StartsWith("about:", StringComparison.OrdinalIgnoreCase) ||
            uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ||
            uri.StartsWith("blob:", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return Uri.TryCreate(uri, UriKind.Absolute, out Uri? parsed) &&
               parsed.Host.EndsWith(".auradesk.local", StringComparison.OrdinalIgnoreCase);
    }

    private static string BuildBootstrapScript() => """
        (() => {
            const params = new URLSearchParams(window.location.search);
            const fpsCap = parseInt(params.get('fps') || '30', 10);
            window.__auraSoftFrozen = false;
            window.__auraTargetInterval = 1000 / (fpsCap === 60 ? 60 : 30);

            const hasSpan = params.has('ox');
            const ox = parseInt(params.get('ox') || '0', 10);
            const oy = parseInt(params.get('oy') || '0', 10);
            const cw = parseInt(params.get('cw') || '0', 10);
            const ch = parseInt(params.get('ch') || '0', 10);

            const storedProps = Object.create(null);
            const visualState = { fit: 'cover', b: 100, c: 100, s: 100, dim: 0, audioOn: false, vol: 0.5 };
            let auraListener = typeof window.auraPropertyListener === 'function' ? window.auraPropertyListener : null;
            let livelyListener = typeof window.livelyPropertyListener === 'function' ? window.livelyPropertyListener : null;

            function applyVisualAndAudioDom() {
                const root = document.documentElement;
                if (!root) return;

                if (hasSpan) {
                    root.style.setProperty('--auradesk-offset-x', ox + 'px');
                    root.style.setProperty('--auradesk-offset-y', oy + 'px');
                    if (cw > 0) root.style.setProperty('--auradesk-canvas-w', cw + 'px');
                    if (ch > 0) root.style.setProperty('--auradesk-canvas-h', ch + 'px');
                }

                const isDefaultFilter = visualState.b === 100 && visualState.c === 100 && visualState.s === 100;
                root.style.filter = isDefaultFilter
                    ? ''
                    : `brightness(${visualState.b}%) contrast(${visualState.c}%) saturate(${visualState.s}%)`;
                root.style.setProperty('--auradesk-fit', visualState.fit);

                if (document.body) {
                    let veil = document.getElementById('__aura_dim_veil');
                    if (visualState.dim > 0) {
                        if (!veil) {
                            veil = document.createElement('div');
                            veil.id = '__aura_dim_veil';
                            veil.style.cssText = 'position:fixed;inset:0;pointer-events:none;z-index:2147483646;background:#07090d;transition:opacity 80ms linear;';
                            document.body.appendChild(veil);
                        }
                        veil.style.opacity = String(Math.min(0.85, Math.max(0, visualState.dim / 100)));
                    } else if (veil) {
                        veil.style.opacity = '0';
                    }

                    document.querySelectorAll('video,img.__aura_media').forEach(el => {
                        el.style.objectFit = visualState.fit;
                        if (cw > 0 && ch > 0 && (ox !== 0 || oy !== 0 || cw > window.innerWidth + 4 || ch > window.innerHeight + 4)) {
                            el.style.position = 'fixed';
                            el.style.left = (-ox) + 'px';
                            el.style.top = (-oy) + 'px';
                            el.style.width = cw + 'px';
                            el.style.height = ch + 'px';
                        }
                    });

                    document.querySelectorAll('video').forEach(v => {
                        v.volume = Math.min(1, Math.max(0, visualState.vol));
                        v.muted = !visualState.audioOn;
                        if (!window.__auraSoftFrozen && v.paused) v.play().catch(() => {});
                    });
                }
            }

            function handleSingleProp(key, val) {
                if (!key) return;
                const sVal = val == null ? '' : String(val);
                if (key === '__aura_fit') { visualState.fit = sVal.toLowerCase(); applyVisualAndAudioDom(); return; }
                if (key === '__aura_brightness') { visualState.b = parseFloat(sVal) || 100; applyVisualAndAudioDom(); return; }
                if (key === '__aura_contrast') { visualState.c = parseFloat(sVal) || 100; applyVisualAndAudioDom(); return; }
                if (key === '__aura_saturation') { visualState.s = parseFloat(sVal); if (Number.isNaN(visualState.s)) visualState.s = 100; applyVisualAndAudioDom(); return; }
                if (key === '__aura_dim') { visualState.dim = parseFloat(sVal) || 0; applyVisualAndAudioDom(); return; }
                if (key === '__aura_audio_enabled') { visualState.audioOn = (sVal === 'true' || sVal === '1'); applyVisualAndAudioDom(); return; }
                if (key === '__aura_audio_volume') { const fv = parseFloat(sVal); if (!Number.isNaN(fv)) visualState.vol = fv; applyVisualAndAudioDom(); return; }

                storedProps[key] = sVal;
                if (typeof auraListener === 'function') { try { auraListener(key, sVal); } catch {} }
                if (typeof livelyListener === 'function') { try { livelyListener(key, sVal); } catch {} }
            }

            function replayCustomProps(fn) {
                if (typeof fn !== 'function') return;
                for (const k of Object.keys(storedProps)) {
                    try { fn(k, storedProps[k]); } catch {}
                }
            }

            try {
                Object.defineProperty(window, 'auraPropertyListener', {
                    configurable: true,
                    enumerable: true,
                    get() { return auraListener; },
                    set(fn) { auraListener = fn; replayCustomProps(fn); }
                });
                Object.defineProperty(window, 'livelyPropertyListener', {
                    configurable: true,
                    enumerable: true,
                    get() { return livelyListener; },
                    set(fn) { livelyListener = fn; replayCustomProps(fn); }
                });
            } catch {}

            document.addEventListener('readystatechange', applyVisualAndAudioDom);
            window.addEventListener('DOMContentLoaded', () => {
                applyVisualAndAudioDom();
                replayCustomProps(auraListener);
                replayCustomProps(livelyListener);
            });
            window.addEventListener('load', applyVisualAndAudioDom);

            const nativeRaf = window.requestAnimationFrame.bind(window);
            let pendingCbs = [];
            let loopScheduled = false;
            let lastFrameTime = 0;

            function pumpRaf(now) {
                loopScheduled = false;
                if (window.__auraSoftFrozen) return;
                if ((now - lastFrameTime) < (window.__auraTargetInterval - 1.5)) {
                    loopScheduled = true;
                    nativeRaf(pumpRaf);
                    return;
                }
                lastFrameTime = now;
                const batch = pendingCbs;
                pendingCbs = [];
                for (let i = 0; i < batch.length; i++) {
                    try { batch[i](now); } catch {}
                }
            }

            window.requestAnimationFrame = function(cb) {
                pendingCbs.push(cb);
                if (!loopScheduled && !window.__auraSoftFrozen) {
                    loopScheduled = true;
                    nativeRaf(pumpRaf);
                }
                return pendingCbs.length;
            };

            if (window.chrome && window.chrome.webview) {
                window.chrome.webview.addEventListener('message', (ev) => {
                    const msg = ev.data;
                    if (!msg) return;
                    if (msg.type === 'freeze') {
                        window.__auraSoftFrozen = !!msg.frozen;
                        document.querySelectorAll('video').forEach(v => {
                            if (window.__auraSoftFrozen) v.pause();
                            else v.play().catch(() => {});
                        });
                        if (!window.__auraSoftFrozen && pendingCbs.length > 0 && !loopScheduled) {
                            loopScheduled = true;
                            nativeRaf(pumpRaf);
                        }
                    } else if (msg.type === 'releaseMedia') {
                        document.querySelectorAll('video').forEach(v => {
                            v.pause();
                            v.removeAttribute('src');
                            v.load();
                        });
                    } else if (msg.type === 'prop') {
                        handleSingleProp(msg.key, msg.value);
                    } else if (msg.type === 'syncState' && msg.props) {
                        for (const k of Object.keys(msg.props)) {
                            handleSingleProp(k, msg.props[k]);
                        }
                    }
                });
            }
        })();
        """;

    private static string BuildMediaWrapperHtml(string mediaUrl, WallpaperItem item)
    {
        string fitCss = item.FitMode switch
        {
            WallpaperFitMode.Contain => "contain",
            WallpaperFitMode.Fill => "fill",
            _ => "cover"
        };
        bool playSound = item.Kind == WallpaperKind.Video && item.EnableAcAudio && !item.IsLaptopOptimized;
        string mutedAttr = playSound ? string.Empty : " muted";
        string volStr = Math.Clamp(item.AcVolume, 0f, 1f).ToString("F3", CultureInfo.InvariantCulture);

        return item.Kind == WallpaperKind.Video
            ? $$"""
              <!DOCTYPE html><html><head><meta charset="utf-8">
              <style>html,body{margin:0;padding:0;width:100%;height:100%;overflow:hidden;background:#0b0e13}
              video{width:100vw;height:100vh;object-fit:var(--auradesk-fit,{{fitCss}});display:block}</style></head>
              <body><video id="v" class="__aura_media" src="{{mediaUrl}}" autoplay loop{{mutedAttr}} playsinline disablePictureInPicture></video>
              <script>const v=document.getElementById('v');if(v){v.volume={{volStr}};v.muted={{(playSound ? "false" : "true")}};}</script></body></html>
              """
            : $$"""
              <!DOCTYPE html><html><head><meta charset="utf-8">
              <style>html,body{margin:0;padding:0;width:100%;height:100%;overflow:hidden;background:#0b0e13}
              img{width:100vw;height:100vh;object-fit:var(--auradesk-fit,{{fitCss}});display:block}</style></head>
              <body><img class="__aura_media" src="{{mediaUrl}}" alt=""></body></html>
              """;
    }

    private static string BuildDefaultAuroraHtml() => """
        <!DOCTYPE html><html><head><meta charset="utf-8">
        <style>html,body{margin:0;padding:0;width:100%;height:100%;overflow:hidden;background:#0b1120}canvas{width:100vw;height:100vh;display:block}</style>
        </head><body><canvas id="c"></canvas><script>
        const c = document.getElementById('c'), ctx = c.getContext('2d', { alpha: false });
        function resize(){ c.width = Math.max(1, window.innerWidth >> 1); c.height = Math.max(1, window.innerHeight >> 1); }
        window.addEventListener('resize', resize); resize();
        let t = 0;
        function draw(){
            t += 0.015;
            const w = c.width, h = c.height;
            const g = ctx.createLinearGradient(0, 0, w, h);
            g.addColorStop(0, '#0b132b');
            g.addColorStop(0.5 + 0.2 * Math.sin(t), '#1c3d5a');
            g.addColorStop(1, '#0f2942');
            ctx.fillStyle = g;
            ctx.fillRect(0, 0, w, h);
            requestAnimationFrame(draw);
        }
        requestAnimationFrame(draw);
        </script></body></html>
        """;
}
