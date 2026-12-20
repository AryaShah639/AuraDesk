using System.Text;
using Microsoft.Web.WebView2.Core;
using AuraDesk.Shared.Models;
using AuraDesk.Shared.Paths;

namespace AuraDesk.Worker.Web;

internal static class WebSandboxPolicy
{
    private const string HostPlayerDomain = "player.auradesk.local";

    public static async Task<string> ConfigureAndResolveStartUrlAsync(
        CoreWebView2 webView,
        WallpaperItem? item,
        int spanOffsetX,
        int spanOffsetY,
        int spanTotalW,
        int spanTotalH)
    {
        webView.Settings.AreDefaultContextMenusEnabled = false;
        webView.Settings.AreDevToolsEnabled = false;
        webView.Settings.IsStatusBarEnabled = false;
        webView.Settings.IsZoomControlEnabled = false;
        webView.Settings.AreBrowserAcceleratorKeysEnabled = false;
        webView.Settings.IsBuiltInErrorPageEnabled = false;

        // Mute strictly before Navigate() unless AC audio explicitly opted in
        webView.IsMuted = !(item?.EnableAcAudio ?? false);

        // Block popups & permission prompts unconditionally
        webView.NewWindowRequested += static (_, e) => e.Handled = true;
        webView.PermissionRequested += static (_, e) => e.State = CoreWebView2PermissionState.Deny;

        bool allowExternal = item?.AllowExternalNetwork ?? false;
        webView.AddWebResourceRequestedFilter(
            "http://*",
            CoreWebView2WebResourceContext.All,
            CoreWebView2WebResourceRequestSourceKinds.All);
        webView.AddWebResourceRequestedFilter(
            "https://*",
            CoreWebView2WebResourceContext.All,
            CoreWebView2WebResourceRequestSourceKinds.All);

        webView.NavigationStarting += (_, e) =>
        {
            if (!allowExternal && !IsAllowedOfflineUri(e.Uri))
                e.Cancel = true;
        };

        webView.WebResourceRequested += (_, e) =>
        {
            if (!allowExternal && !IsAllowedOfflineUri(e.Request.Uri))
            {
                e.Response = webView.Environment.CreateWebResourceResponse(Stream.Null, 403, "BlockedByAuraDeskSandbox", "");
            }
        };

        int fpsCap = (item?.TargetFps is 60) ? 60 : 30;
        string bootstrapJs = BuildBootstrapScript(fpsCap, spanOffsetX, spanOffsetY, spanTotalW, spanTotalH);
        _ = await webView.AddScriptToExecuteOnDocumentCreatedAsync(bootstrapJs);

        // Map internal cache host for generated video/gif/default aurora wrapper pages
        AppPaths.EnsureDirectories();
        webView.SetVirtualHostNameToFolderMapping(
            HostPlayerDomain,
            AppPaths.WebHostCacheDir,
            CoreWebView2HostResourceAccessKind.Allow);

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
                return $"https://{assetHost}/{relUrlPath}";
            }

            // Video / GIF / Image wrapper using zero-copy HTTP 206 byte-range virtual host
            string wrapperName = $"wrap_{AppPaths.SanitizeHostToken(item.Id)}.html";
            string wrapperPath = Path.Combine(AppPaths.WebHostCacheDir, wrapperName);
            string mediaUrl = $"https://{assetHost}/{Uri.EscapeDataString(relUrlPath).Replace("%2F", "/")}";
            File.WriteAllText(wrapperPath, BuildMediaWrapperHtml(mediaUrl, item.Kind), Encoding.UTF8);
            return $"https://{HostPlayerDomain}/{wrapperName}";
        }

        // Built-in fallback live ambient Aurora canvas (hardware-composited 30 FPS)
        string defaultPath = Path.Combine(AppPaths.WebHostCacheDir, "default_aurora.html");
        if (!File.Exists(defaultPath))
            File.WriteAllText(defaultPath, BuildDefaultAuroraHtml(), Encoding.UTF8);

        return $"https://{HostPlayerDomain}/default_aurora.html";
    }

    private static bool IsAllowedOfflineUri(string? uri)
    {
        if (string.IsNullOrWhiteSpace(uri)) return false;
        if (uri.StartsWith("about:", StringComparison.OrdinalIgnoreCase) ||
            uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ||
            uri.StartsWith("blob:", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (Uri.TryCreate(uri, UriKind.Absolute, out Uri? parsed))
            return parsed.Host.EndsWith(".auradesk.local", StringComparison.OrdinalIgnoreCase);

        return false;
    }

    private static string BuildBootstrapScript(int fpsCap, int offX, int offY, int totalW, int totalH) => $$"""
        (() => {
            window.__auraSoftFrozen = false;
            window.__auraTargetInterval = 1000 / {{fpsCap}};
            document.documentElement.style.setProperty('--auradesk-offset-x', '{{offX}}px');
            document.documentElement.style.setProperty('--auradesk-offset-y', '{{offY}}px');
            document.documentElement.style.setProperty('--auradesk-canvas-w', '{{totalW}}px');
            document.documentElement.style.setProperty('--auradesk-canvas-h', '{{totalH}}px');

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
                    } else if (msg.type === 'prop' && typeof window.auraPropertyListener === 'function') {
                        window.auraPropertyListener(msg.key, msg.value);
                    }
                });
            }
        })();
        """;

    private static string BuildMediaWrapperHtml(string mediaUrl, WallpaperKind kind) =>
        kind == WallpaperKind.Video
            ? $$"""
              <!DOCTYPE html><html><head><meta charset="utf-8">
              <style>html,body{margin:0;padding:0;width:100%;height:100%;overflow:hidden;background:#0e1526}
              video{width:100vw;height:100vh;object-fit:cover;display:block}</style></head>
              <body><video src="{{mediaUrl}}" autoplay loop muted playsinline disablePictureInPicture></video></body></html>
              """
            : $$"""
              <!DOCTYPE html><html><head><meta charset="utf-8">
              <style>html,body{margin:0;padding:0;width:100%;height:100%;overflow:hidden;background:#0e1526}
              img{width:100vw;height:100vh;object-fit:cover;display:block}</style></head>
              <body><img src="{{mediaUrl}}" alt=""></body></html>
              """;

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