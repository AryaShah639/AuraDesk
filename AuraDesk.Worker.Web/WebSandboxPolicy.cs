using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using AuraDesk.Shared.Ipc;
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
        bool playSound = item is { EnableAcAudio: true } && item.SupportsVideoAudio;
        webView.IsMuted = !playSound;

        int fpsCap = (item?.TargetFps is 60) ? 60 : 30;
        string spanQuery = $"fps={fpsCap}&ox={spanOffsetX}&oy={spanOffsetY}&cw={spanTotalW}&ch={spanTotalH}";

        if (item is not null &&
            Directory.Exists(item.FolderPath) &&
            AppPaths.IsSafeRelativeSubPath(item.FolderPath, item.EntryFile, out string fullEntry) &&
            File.Exists(fullEntry))
        {
            string assetHost = $"{AppPaths.SanitizeHostToken(item.Id)}.auradesk.local";
            webView.SetVirtualHostNameToFolderMapping(assetHost, item.FolderPath, CoreWebView2HostResourceAccessKind.Allow);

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

    public static string BuildCursorMessageJson(int x, int y, double nx, double ny, bool active)
    {
        const char q = '"';
        StringBuilder sb = new(96);
        sb.Append('{').Append(q).Append("type").Append(q).Append(':').Append(q).Append("cursor").Append(q)
          .Append(',').Append(q).Append('x').Append(q).Append(':').Append(x)
          .Append(',').Append(q).Append('y').Append(q).Append(':').Append(y)
          .Append(',').Append(q).Append("nx").Append(q).Append(':').Append(nx.ToString("F4", CultureInfo.InvariantCulture))
          .Append(',').Append(q).Append("ny").Append(q).Append(':').Append(ny.ToString("F4", CultureInfo.InvariantCulture))
          .Append(',').Append(q).Append("active").Append(q).Append(':').Append(active ? "true" : "false")
          .Append('}');
        return sb.ToString();
    }

    public static string BuildPropMessageJson(string key, string value)
    {
        const char q = '"';
        StringBuilder sb = new(64 + key.Length + value.Length);
        sb.Append('{').Append(q).Append("type").Append(q).Append(':').Append(q).Append("prop").Append(q)
          .Append(',').Append(q).Append("key").Append(q).Append(':').Append(q).Append(EscapeJson(key)).Append(q)
          .Append(',').Append(q).Append("value").Append(q).Append(':').Append(q).Append(EscapeJson(value)).Append(q)
          .Append('}');
        return sb.ToString();
    }

    public static string BuildSyncStateJson(WallpaperItem? item, string? latestHudJson = null)
    {
        const char q = '"';
        string hudJson = latestHudJson ?? BuildFallbackHudJsonFromDisk();
        StringBuilder sb = new(768);
        sb.Append('{').Append(q).Append("type").Append(q).Append(':').Append(q).Append("syncState").Append(q)
          .Append(',').Append(q).Append("props").Append(q).Append(':').Append('{');
        bool first = true;

        void AppendPair(string k, string v)
        {
            if (!first) sb.Append(',');
            first = false;
            sb.Append(q).Append(EscapeJson(k)).Append(q).Append(':').Append(q).Append(EscapeJson(v)).Append(q);
        }

        AppendPair("__aura_suppress_clock", (item?.SuppressDesktopClock == true) ? "true" : "false");
        AppendPair("__aura_hud", hudJson);

        if (item is not null)
        {
            bool playSound = item.EnableAcAudio && item.SupportsVideoAudio;
            float vol = Math.Clamp(item.AcVolume, 0f, 1f);
            string fit = item.FitMode switch
            {
                WallpaperFitMode.Contain => "contain",
                WallpaperFitMode.Fill => "fill",
                _ => "cover"
            };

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
        }

        sb.Append("}}");
        return sb.ToString();
    }

    private static string BuildFallbackHudJsonFromDisk()
    {
        AppConfig cfg = ConfigStore.LoadOrDefault();
        bool allow = cfg.PowerMode != PowerOverrideMode.ForcePaused &&
                     (cfg.ShowBatteryClockOverlay || cfg.ShowBatteryPillOverlay || cfg.ShowNowPlayingOverlay);

        DesktopHudState hud = new(
            Allow: allow,
            Clock: cfg.ShowBatteryClockOverlay,
            Battery: cfg.ShowBatteryPillOverlay,
            BatteryPercent: 100,
            OnBattery: false,
            Media: string.Empty,
            Anchor: cfg.HudAnchor.ToString(),
            Use12Hour: cfg.Use12HourClock,
            Scale: Math.Clamp(cfg.HudScalePercent, AppConfig.HudScaleMin, AppConfig.HudScaleMax),
            Opacity: Math.Clamp(cfg.HudOpacityPercent, AppConfig.HudOpacityMin, AppConfig.HudOpacityMax),
            Luminance: 0.18,
            OffsetX: 0f,
            OffsetY: 0f);

        return JsonSerializer.Serialize(hud, AuraDeskPipeJsonContext.Default.DesktopHudState);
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
            window.__auraCursor = { x: 0, y: 0, nx: 0.5, ny: 0.5, active: false };

            const hasSpan = params.has('ox');
            const ox = parseInt(params.get('ox') || '0', 10);
            const oy = parseInt(params.get('oy') || '0', 10);
            const cw = parseInt(params.get('cw') || '0', 10);
            const ch = parseInt(params.get('ch') || '0', 10);

            const storedProps = Object.create(null);
            const visualState = { fit: 'cover', b: 100, c: 100, s: 100, dim: 0, audioOn: false, vol: 0.5, suppressClock: false };
            let hudCfg = null, hudShadow = null, hudHostEl = null, hudMinuteTimer = 0;
            let auraListener = typeof window.auraPropertyListener === 'function' ? window.auraPropertyListener : null;
            let livelyListener = typeof window.livelyPropertyListener === 'function' ? window.livelyPropertyListener : null;
            let cursorListener = typeof window.auraCursorListener === 'function' ? window.auraCursorListener : null;
            let wasCursorActive = false;

            function dispatchDesktopCursor(msg) {
                const x = Number(msg.x || 0), y = Number(msg.y || 0);
                const nx = Number(msg.nx ?? 0.5), ny = Number(msg.ny ?? 0.5);
                const active = !!msg.active;
                window.__auraCursor = { x, y, nx, ny, active };
                if (typeof cursorListener === 'function') {
                    try { cursorListener(x, y, nx, ny, active); } catch {}
                }
                if (active) {
                    wasCursorActive = true;
                    const init = { clientX: x, clientY: y, screenX: x, screenY: y, bubbles: true };
                    try {
                        const target = document.elementFromPoint(x, y) || document.body || window;
                        if (typeof PointerEvent === 'function')
                            target.dispatchEvent(new PointerEvent('pointermove', Object.assign({ pointerId: 1, pointerType: 'mouse', isPrimary: true }, init)));
                        target.dispatchEvent(new MouseEvent('mousemove', init));
                    } catch {}
                } else if (wasCursorActive) {
                    wasCursorActive = false;
                    try { window.dispatchEvent(new MouseEvent('mouseleave', { bubbles: false })); } catch {}
                }
            }

            function ensureHudMounted() {
                const root = document.documentElement;
                if (!root) return false;
                if (!hudHostEl || !hudHostEl.isConnected) {
                    hudHostEl = document.getElementById('__aura_hud_host');
                    if (!hudHostEl) {
                        hudHostEl = document.createElement('div');
                        hudHostEl.id = '__aura_hud_host';
                        hudHostEl.setAttribute('data-hud-visible', 'false');
                        hudHostEl.style.cssText = 'position:fixed;inset:0;pointer-events:none;z-index:2147483647;margin:0;padding:0;border:0;background:transparent;';
                        root.appendChild(hudHostEl);
                    }
                    hudShadow = hudHostEl.attachShadow({ mode: 'closed' });
                    hudShadow.innerHTML = `<style>
                        :host{all:initial;pointer-events:none}
                        .card{position:fixed;display:none;box-sizing:border-box;min-width:190px;padding:10px 18px 10px 22px;border-radius:8px;border:1.2px solid rgba(42,51,66,0.85);box-shadow:0 10px 28px rgba(0,0,0,0.40),inset 0 1px 0 rgba(255,255,255,0.165);backdrop-filter:blur(14px) saturate(135%);color:#F3F1EA;font-family:'Cascadia Mono','Consolas',monospace;pointer-events:none;user-select:none}
                        .bar{position:absolute;left:8px;top:10px;bottom:10px;width:3.5px;border-radius:1.8px;background:#3898FF}
                        .time{font-size:38px;font-weight:600;line-height:1.05;letter-spacing:-0.4px;color:#F3F1EA;white-space:nowrap}
                        .meta{display:flex;align-items:center;gap:7px;margin-top:6px;font-size:11.5px;font-weight:500;letter-spacing:0.35px;color:#B0BAC9;white-space:nowrap}
                        .cells{display:inline-flex;gap:1.6px;align-items:center}
                        .cell{width:3.6px;height:8.5px;border-radius:1px}
                        .media{margin-top:8px;padding-top:6px;border-top:1px solid rgba(42,51,66,0.62);font-family:'Segoe UI Variable Text','Segoe UI',sans-serif;font-size:13px;color:#F3F1EA;max-width:310px;overflow:hidden;text-overflow:ellipsis;white-space:nowrap}
                    </style><div class="card" id="c"><div class="bar" id="b"></div><div class="time" id="t"></div><div class="meta" id="m"><span class="cells" id="g"></span><span id="ml"></span></div><div class="media" id="md"></div></div>`;
                }
                return !!hudShadow;
            }

            function scheduleNextHudMinuteTick() {
                if (hudMinuteTimer) { clearTimeout(hudMinuteTimer); hudMinuteTimer = 0; }
                if (window.__auraSoftFrozen || !hudCfg || !hudCfg.allow) return;
                const now = new Date();
                const delay = Math.max(250, 60000 - (now.getSeconds() * 1000 + now.getMilliseconds()) + 25);
                hudMinuteTimer = setTimeout(() => {
                    hudMinuteTimer = 0;
                    if (!window.__auraSoftFrozen && hudCfg && hudCfg.allow) renderHud();
                    scheduleNextHudMinuteTick();
                }, delay);
            }

            function renderHud() {
                if (!ensureHudMounted() || !hudShadow) return;
                const card = hudShadow.getElementById('c');
                if (!card) return;

                const showClock = !!(hudCfg && hudCfg.allow && hudCfg.clock && !visualState.suppressClock);
                const showBat = !!(hudCfg && hudCfg.allow && hudCfg.bat && (!visualState.suppressClock || hudCfg.clock === false));
                const mediaTxt = (hudCfg && hudCfg.allow && hudCfg.media) ? String(hudCfg.media).trim() : '';
                const hasMedia = mediaTxt.length > 0 && !visualState.suppressClock;

                if (!showClock && !showBat && !hasMedia) {
                    card.style.display = 'none';
                    hudHostEl.setAttribute('data-hud-visible', 'false');
                    if (hudMinuteTimer) { clearTimeout(hudMinuteTimer); hudMinuteTimer = 0; }
                    return;
                }

                const now = new Date();
                let hrs = now.getHours();
                const mins = String(now.getMinutes()).padStart(2, '0');
                let timeStr = '';
                if (hudCfg.use12h) {
                    const suffix = hrs >= 12 ? 'PM' : 'AM';
                    hrs = hrs % 12 || 12;
                    timeStr = `${hrs}:${mins} ${suffix}`;
                } else {
                    timeStr = `${String(hrs).padStart(2, '0')}:${mins}`;
                }

                const days = ['SUN','MON','TUE','WED','THU','FRI','SAT'];
                const months = ['JAN','FEB','MAR','APR','MAY','JUN','JUL','AUG','SEP','OCT','NOV','DEC'];
                const datePart = showClock ? `${days[now.getDay()]}, ${months[now.getMonth()]} ${now.getDate()}` : '';
                const batPct = Math.max(0, Math.min(100, Number(hudCfg.batPct ?? 100)));
                const batPart = showBat ? `${hudCfg.onBat ? 'BAT' : 'AC'} ${batPct}%` : '';
                const metaLine = (datePart && batPart) ? `${datePart}  \u2022  ${batPart}` : (datePart || batPart);

                const accent = (hudCfg.onBat && batPct <= 20) ? '#F5A524' : (hudCfg.onBat ? '#2AD88E' : '#3898FF');
                const lumBoost = Number(hudCfg.lum || 0.18) > 0.42 ? 0.055 : 0;
                const alpha = Math.min(0.98, Math.max(0.47, (Number(hudCfg.opacity || 86) / 100) + lumBoost));
                card.style.background = `rgba(11, 14, 19, ${alpha.toFixed(2)})`;
                hudShadow.getElementById('b').style.background = accent;

                const tEl = hudShadow.getElementById('t');
                tEl.textContent = timeStr;
                tEl.style.display = showClock ? 'block' : 'none';

                const gEl = hudShadow.getElementById('g');
                if (showBat) {
                    const lit = Math.max(1, Math.min(5, Math.ceil(batPct / 20)));
                    let cellsHtml = '';
                    for (let i = 0; i < 5; i++) cellsHtml += `<span class="cell" style="background:${i < lit ? accent : 'rgba(58,70,88,0.78)'}"></span>`;
                    gEl.innerHTML = cellsHtml;
                    gEl.style.display = 'inline-flex';
                } else gEl.style.display = 'none';

                const mWrap = hudShadow.getElementById('m');
                hudShadow.getElementById('ml').textContent = metaLine;
                mWrap.style.display = metaLine ? 'flex' : 'none';
                mWrap.style.marginTop = showClock ? '6px' : '0px';

                const mdEl = hudShadow.getElementById('md');
                mdEl.textContent = mediaTxt;
                mdEl.style.display = hasMedia ? 'block' : 'none';

                const panelScale = Math.max(0.76, Math.min(2.25, (window.innerHeight || 1080) / 1080));
                const totalScale = panelScale * (Math.max(80, Math.min(135, Number(hudCfg.scale || 100))) / 100);
                const padX = Math.round(46 * panelScale), padTop = Math.round(44 * panelScale), padBot = Math.round(82 * panelScale);
                const dx = Number(hudCfg.dx || 0), dy = Number(hudCfg.dy || 0);
                const anchor = String(hudCfg.anchor || 'BottomLeft');

                card.style.left = ''; card.style.right = ''; card.style.top = ''; card.style.bottom = '';
                let tx = `${dx.toFixed(1)}px`;
                if (anchor === 'BottomCenter' || anchor === 'TopCenter') {
                    card.style.left = '50%';
                    tx = `calc(-50% + ${dx.toFixed(1)}px)`;
                    card.style.transformOrigin = anchor.startsWith('Top') ? 'top center' : 'bottom center';
                } else if (anchor === 'BottomRight' || anchor === 'TopRight') {
                    card.style.right = `${padX}px`;
                    card.style.transformOrigin = anchor.startsWith('Top') ? 'top right' : 'bottom right';
                } else {
                    card.style.left = `${padX}px`;
                    card.style.transformOrigin = anchor.startsWith('Top') ? 'top left' : 'bottom left';
                }
                if (anchor.startsWith('Top')) card.style.top = `${padTop}px`;
                else card.style.bottom = `${padBot}px`;
                card.style.transform = `translate(${tx}, ${dy.toFixed(1)}px) scale(${totalScale.toFixed(3)})`;
                card.style.display = 'block';
                hudHostEl.setAttribute('data-hud-visible', 'true');
                scheduleNextHudMinuteTick();
            }

            function applyVisualAndAudioDom() {
                const root = document.documentElement;
                if (!root) return;
                if (hasSpan) {
                    root.style.setProperty('--auradesk-offset-x', ox + 'px');
                    root.style.setProperty('--auradesk-offset-y', oy + 'px');
                    if (cw > 0) root.style.setProperty('--auradesk-canvas-w', cw + 'px');
                    if (ch > 0) root.style.setProperty('--auradesk-canvas-h', ch + 'px');
                }
                root.style.setProperty('--auradesk-fit', visualState.fit);
                if (document.body) {
                    const isDef = visualState.b === 100 && visualState.c === 100 && visualState.s === 100;
                    document.body.style.filter = isDef ? '' : `brightness(${visualState.b}%) contrast(${visualState.c}%) saturate(${visualState.s}%)`;
                    let veil = document.getElementById('__aura_dim_veil');
                    if (visualState.dim > 0) {
                        if (!veil) {
                            veil = document.createElement('div');
                            veil.id = '__aura_dim_veil';
                            veil.style.cssText = 'position:fixed;inset:0;pointer-events:none;z-index:2147483645;background:#07090d;transition:opacity 80ms linear;';
                            document.body.appendChild(veil);
                        }
                        veil.style.opacity = String(Math.min(0.85, Math.max(0, visualState.dim / 100)));
                    } else if (veil) veil.style.opacity = '0';

                    document.querySelectorAll('video,img.__aura_media').forEach(el => {
                        el.style.objectFit = visualState.fit;
                        if (cw > 0 && ch > 0 && (ox !== 0 || oy !== 0 || cw > window.innerWidth + 4 || ch > window.innerHeight + 4)) {
                            el.style.position = 'fixed'; el.style.left = (-ox) + 'px'; el.style.top = (-oy) + 'px';
                            el.style.width = cw + 'px'; el.style.height = ch + 'px';
                        }
                    });
                    document.querySelectorAll('video').forEach(v => {
                        v.volume = Math.min(1, Math.max(0, visualState.vol));
                        v.muted = !visualState.audioOn;
                        if (!window.__auraSoftFrozen && v.paused) v.play().catch(() => {});
                    });
                }
                renderHud();
            }

            function handleSingleProp(key, val) {
                if (!key) return;
                const sVal = val == null ? '' : String(val);
                if (key === '__aura_suppress_clock') { visualState.suppressClock = (sVal === 'true' || sVal === '1'); renderHud(); return; }
                if (key === '__aura_hud') { try { hudCfg = JSON.parse(sVal); renderHud(); } catch {} return; }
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
                for (const k of Object.keys(storedProps)) { try { fn(k, storedProps[k]); } catch {} }
            }

            try {
                Object.defineProperty(window, 'auraPropertyListener', {
                    configurable: true, enumerable: true,
                    get() { return auraListener; },
                    set(fn) { auraListener = fn; replayCustomProps(fn); }
                });
                Object.defineProperty(window, 'livelyPropertyListener', {
                    configurable: true, enumerable: true,
                    get() { return livelyListener; },
                    set(fn) { livelyListener = fn; replayCustomProps(fn); }
                });
                Object.defineProperty(window, 'auraCursorListener', {
                    configurable: true, enumerable: true,
                    get() { return cursorListener; },
                    set(fn) {
                        cursorListener = fn;
                        if (typeof fn === 'function' && window.__auraCursor.active) {
                            const c = window.__auraCursor;
                            try { fn(c.x, c.y, c.nx, c.ny, c.active); } catch {}
                        }
                    }
                });
            } catch {}

            document.addEventListener('readystatechange', applyVisualAndAudioDom);
            window.addEventListener('DOMContentLoaded', () => {
                applyVisualAndAudioDom();
                replayCustomProps(auraListener);
                replayCustomProps(livelyListener);
            });
            window.addEventListener('load', applyVisualAndAudioDom);
            window.addEventListener('resize', renderHud);

            const nativeRaf = window.requestAnimationFrame.bind(window);
            let pendingCbs = [], loopScheduled = false, lastFrameTime = 0;
            function pumpRaf(now) {
                loopScheduled = false;
                if (window.__auraSoftFrozen) return;
                if ((now - lastFrameTime) < (window.__auraTargetInterval - 1.5)) {
                    loopScheduled = true; nativeRaf(pumpRaf); return;
                }
                lastFrameTime = now;
                const batch = pendingCbs; pendingCbs = [];
                for (let i = 0; i < batch.length; i++) { try { batch[i](now); } catch {} }
            }
            window.requestAnimationFrame = function(cb) {
                pendingCbs.push(cb);
                if (!loopScheduled && !window.__auraSoftFrozen) { loopScheduled = true; nativeRaf(pumpRaf); }
                return pendingCbs.length;
            };

            if (window.chrome && window.chrome.webview) {
                window.chrome.webview.addEventListener('message', (ev) => {
                    const msg = ev.data;
                    if (!msg) return;
                    if (msg.type === 'cursor') {
                        dispatchDesktopCursor(msg);
                    } else if (msg.type === 'freeze') {
                        window.__auraSoftFrozen = !!msg.frozen;
                        if (window.__auraSoftFrozen && hudMinuteTimer) { clearTimeout(hudMinuteTimer); hudMinuteTimer = 0; }
                        document.querySelectorAll('video').forEach(v => {
                            if (window.__auraSoftFrozen) v.pause();
                            else v.play().catch(() => {});
                        });
                        if (!window.__auraSoftFrozen) {
                            renderHud();
                            if (pendingCbs.length > 0 && !loopScheduled) { loopScheduled = true; nativeRaf(pumpRaf); }
                        }
                    } else if (msg.type === 'releaseMedia') {
                        document.querySelectorAll('video').forEach(v => { v.pause(); v.removeAttribute('src'); v.load(); });
                    } else if (msg.type === 'prop') {
                        handleSingleProp(msg.key, msg.value);
                    } else if (msg.type === 'syncState' && msg.props) {
                        for (const k of Object.keys(msg.props)) handleSingleProp(k, msg.props[k]);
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
        bool playSound = item.EnableAcAudio && item.SupportsVideoAudio;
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
