using System.Globalization;
using Microsoft.Win32;
using SkiaSharp;
using AuraDesk.Core.Desktop;
using AuraDesk.Core.Interop;
using AuraDesk.Core.Monitors;
using AuraDesk.Shared.Diagnostics;
using AuraDesk.Shared.Models;
using AuraDesk.Shared.Paths;

namespace AuraDesk.Core.Rendering;

internal enum BackdropPaintMode : byte
{
    AcCleanUnderlay = 0,
    BatteryLivingStill = 1
}

internal sealed unsafe class BatteryScenePainter : IDesktopSurfacePainter, IDisposable
{
    private sealed record MonitorVisualSpec(
        string? SourcePath,
        WallpaperFitMode FitMode,
        int Brightness,
        int Contrast,
        int Saturation,
        int DimOverlay,
        int SpanOffsetX,
        int SpanOffsetY,
        int SpanTotalW,
        int SpanTotalH,
        bool IsSpan,
        bool SuppressClock);

    private sealed record CachedMonitorBackdrop(int Width, int Height, byte[] JpegBytes, double[] AnchorLuminances);

    private readonly BoundedLogWriter _log;
    private readonly Dictionary<string, MonitorVisualSpec> _specs = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, CachedMonitorBackdrop> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _sync = new();
    private readonly SKTypeface _monoBoldFace;
    private readonly SKTypeface _monoMedFace;
    private readonly SKTypeface _sansRegFace;
    private MonitorVisualSpec _defaultSpec;

    public BackdropPaintMode PaintMode { get; set; } = BackdropPaintMode.AcCleanUnderlay;
    public bool ShowClockOverlay { get; set; } = true;
    public bool ShowBatteryPill { get; set; } = true;
    public bool ShowNowPlaying { get; set; }
    public bool EnableOledShift { get; set; } = true;
    public DesktopHudAnchor Anchor { get; set; } = DesktopHudAnchor.BottomLeft;
    public bool Use12HourClock { get; set; }
    public int ScalePercent { get; set; } = 100;
    public int OpacityPercent { get; set; } = 86;
    public int BatteryPercent { get; set; } = 100;
    public bool IsOnBattery { get; set; } = true;

    public BatteryScenePainter(BoundedLogWriter log)
    {
        _log = log;
        SKGraphics.SetFontCacheLimit(512 * 1024);
        SKGraphics.SetResourceCacheTotalByteLimit(0);

        using SKFontStyle semiBold = new(SKFontStyleWeight.SemiBold, SKFontStyleWidth.Normal, SKFontStyleSlant.Upright);
        using SKFontStyle medium   = new(SKFontStyleWeight.Medium, SKFontStyleWidth.Normal, SKFontStyleSlant.Upright);
        _monoBoldFace = SKTypeface.FromFamilyName("Cascadia Mono", semiBold) ?? SKTypeface.Default;
        _monoMedFace  = SKTypeface.FromFamilyName("Cascadia Mono", medium) ?? SKTypeface.Default;
        _sansRegFace  = SKTypeface.FromFamilyName("Segoe UI Variable Text", SKFontStyle.Normal) ?? SKTypeface.Default;

        _defaultSpec = BuildSpecFromItem(null, 0, 0, 0, 0, false);
    }

    public void RefreshBackdropSource(WallpaperItem? activeItem)
    {
        MonitorVisualSpec next = BuildSpecFromItem(activeItem, 0, 0, 0, 0, false);
        lock (_sync)
        {
            if (_defaultSpec != next)
            {
                _defaultSpec = next;
                _specs.Clear();
                _cache.Clear();
            }
        }
    }

    public void ConfigureMonitorBackdrops(AppConfig config, IReadOnlyList<MonitorDescriptor> monitors)
    {
        int minX = 0, minY = 0, maxR = 1920, maxB = 1080;
        if (monitors.Count > 0)
        {
            minX = int.MaxValue; minY = int.MaxValue; maxR = int.MinValue; maxB = int.MinValue;
            foreach (var m in monitors)
            {
                if (m.ScreenRect.Left < minX) minX = m.ScreenRect.Left;
                if (m.ScreenRect.Top < minY) minY = m.ScreenRect.Top;
                if (m.ScreenRect.Right > maxR) maxR = m.ScreenRect.Right;
                if (m.ScreenRect.Bottom > maxB) maxB = m.ScreenRect.Bottom;
            }
        }

        WallpaperItem? defWp = ResolveItem(config, null);
        MonitorVisualSpec nextDef = BuildSpecFromItem(defWp, 0, 0, 0, 0, false);

        lock (_sync)
        {
            if (_defaultSpec != nextDef)
            {
                _defaultSpec = nextDef;
                _cache.Remove("HONEST_4K_AUDIT");
            }

            bool isSpan = config.MonitorLayout == MultiMonitorMode.Span && monitors.Count > 0;
            int spanW = Math.Max(1, maxR - minX);
            int spanH = Math.Max(1, maxB - minY);

            foreach (var mon in monitors)
            {
                WallpaperItem? wp = config.MonitorLayout == MultiMonitorMode.PerMonitor
                    ? ResolveItem(config, mon.DeviceName)
                    : defWp;

                MonitorVisualSpec spec = BuildSpecFromItem(
                    wp,
                    isSpan ? (mon.ScreenRect.Left - minX) : 0,
                    isSpan ? (mon.ScreenRect.Top - minY) : 0,
                    isSpan ? spanW : mon.ScreenRect.Width,
                    isSpan ? spanH : mon.ScreenRect.Height,
                    isSpan);

                if (!_specs.TryGetValue(mon.DeviceName, out MonitorVisualSpec? prev) || prev != spec)
                {
                    _specs[mon.DeviceName] = spec;
                    _cache.Remove(mon.DeviceName);
                }
            }
        }
    }

    public bool IsClockSuppressedOnMonitor(string deviceName)
    {
        lock (_sync)
        {
            return _specs.TryGetValue(deviceName, out var s) ? s.SuppressClock : _defaultSpec.SuppressClock;
        }
    }

    public double GetAnchorLuminance(string deviceName, DesktopHudAnchor anchor)
    {
        int idx = Math.Clamp((int)anchor, 0, 5);
        lock (_sync)
        {
            if (_cache.TryGetValue(deviceName, out var c) && c.AnchorLuminances.Length == 6)
                return c.AnchorLuminances[idx];
        }
        return 0.18;
    }

    public void PaintSurface(nint hdc, string monitorDeviceName, int width, int height)
    {
        if (hdc == 0 || width <= 0 || height <= 0) return;

        CachedMonitorBackdrop backdrop = GetOrBuildCompressedBackdrop(monitorDeviceName, width, height);
        int rowBytes = width * 4;
        nuint byteSize = (nuint)((long)rowBytes * height);

        void* pixelBuf = Win32Native.VirtualAlloc(null, byteSize, Win32Native.MEM_COMMIT | Win32Native.MEM_RESERVE, Win32Native.PAGE_READWRITE);
        if (pixelBuf == null) return;

        try
        {
            SKImageInfo info = new(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
            using (MemoryStream ms = new(backdrop.JpegBytes, writable: false))
            using (SKCodec? codec = SKCodec.Create(ms))
            {
                codec?.GetPixels(info, (nint)pixelBuf);
            }

            if (PaintMode == BackdropPaintMode.BatteryLivingStill && (ShowClockOverlay || ShowBatteryPill || ShowNowPlaying))
            {
                using SKSurface? surface = SKSurface.Create(info, (nint)pixelBuf, rowBytes);
                if (surface is not null)
                {
                    double lum = backdrop.AnchorLuminances[Math.Clamp((int)Anchor, 0, 5)];
                    DrawHudOnCanvas(surface.Canvas, width, height, lum, suppressClockForMonitor: IsClockSuppressedOnMonitor(monitorDeviceName));
                    surface.Canvas.Flush();
                }
            }

            BlitTopDownBgraToHdc(hdc, width, height, pixelBuf);
        }
        finally
        {
            SKGraphics.PurgeAllCaches();
            _ = Win32Native.VirtualFree(pixelBuf, 0, Win32Native.MEM_RELEASE);
        }
    }

    public bool TryComputeHudWindowLayout(
        string monitorDeviceName,
        int screenW,
        int screenH,
        out int winX,
        out int winY,
        out int winW,
        out int winH,
        out string? mediaLabel)
    {
        winX = 0; winY = 0; winW = 0; winH = 0;
        mediaLabel = null;

        bool effectiveClock = ShowClockOverlay && !IsClockSuppressedOnMonitor(monitorDeviceName);
        if (!effectiveClock && !ShowBatteryPill && !ShowNowPlaying)
            return false;

        mediaLabel = SmTcComInterop.TryQueryAmbientMediaLabel(ShowNowPlaying);
        bool hasMedia = !string.IsNullOrWhiteSpace(mediaLabel);
        if (!effectiveClock && !ShowBatteryPill && !hasMedia)
            return false;

        DateTime now = DateTime.Now;
        var (dx, dy) = OledOrbitShifter.GetOffset(now, EnableOledShift);
        float panelScale = Math.Clamp(screenH / 1080f, 0.76f, 2.25f);
        float scale = panelScale * (Math.Clamp(ScalePercent, 80, 135) / 100f);

        MeasureBadgeDimensions(now, effectiveClock, hasMedia, mediaLabel, scale, out float cardW, out float cardH);

        float padX = 46f * panelScale;
        float cardLeft = Anchor switch
        {
            DesktopHudAnchor.BottomCenter or DesktopHudAnchor.TopCenter => ((screenW - cardW) * 0.5f) + dx,
            DesktopHudAnchor.BottomRight or DesktopHudAnchor.TopRight   => screenW - cardW - padX + dx,
            _                                                           => padX + dx
        };
        float cardTop = Anchor switch
        {
            DesktopHudAnchor.TopLeft or DesktopHudAnchor.TopCenter or DesktopHudAnchor.TopRight => (44f * panelScale) + dy,
            _ => screenH - (82f * panelScale) - cardH + dy
        };

        const int margin = 6;
        winX = Math.Max(0, (int)Math.Floor(cardLeft) - margin);
        winY = Math.Max(0, (int)Math.Floor(cardTop) - margin);
        winW = Math.Min(screenW - winX, (int)Math.Ceiling(cardW) + margin * 2);
        winH = Math.Min(screenH - winY, (int)Math.Ceiling(cardH) + margin * 2);
        return winW > 8 && winH > 8;
    }

    public void DrawHudIntoOverlaySurface(
        SKCanvas canvas,
        string monitorDeviceName,
        int screenW,
        int screenH,
        int winX,
        int winY,
        string? prequeriedMediaLabel)
    {
        canvas.Clear(SKColors.Transparent);
        canvas.Save();
        canvas.Translate(-winX, -winY);
        double lum = GetAnchorLuminance(monitorDeviceName, Anchor);
        DrawHudOnCanvas(
            canvas,
            screenW,
            screenH,
            lum,
            suppressClockForMonitor: IsClockSuppressedOnMonitor(monitorDeviceName),
            overrideMediaLabel: prequeriedMediaLabel,
            usePreQueriedMedia: true);
        canvas.Restore();
    }

    private void MeasureBadgeDimensions(DateTime now, bool showClock, bool hasMedia, string? mediaLabel, float scale, out float cardW, out float cardH)
    {
        using SKFont clockFont = new(_monoBoldFace, 38f * scale);
        using SKFont metaFont  = new(_monoMedFace, 11.5f * scale);
        using SKFont mediaFont = new(_sansRegFace, 13f * scale);

        string timeStr  = Use12HourClock ? now.ToString("h:mm tt", CultureInfo.InvariantCulture) : now.ToString("HH:mm", CultureInfo.InvariantCulture);
        string datePart = showClock ? now.ToString("ddd, MMM d", CultureInfo.InvariantCulture).ToUpperInvariant() : string.Empty;
        string batPart  = ShowBatteryPill ? $"{(IsOnBattery ? "BAT" : "AC")} {BatteryPercent}%" : string.Empty;
        string metaLine = (showClock && ShowBatteryPill) ? $"{datePart}  \u2022  {batPart}" : (showClock ? datePart : batPart);

        float gaugeWidth = ShowBatteryPill ? (34f * scale) : 0f;
        float timeW  = showClock ? clockFont.MeasureText(timeStr) : 0f;
        float metaW  = metaFont.MeasureText(metaLine) + gaugeWidth;
        float mediaW = hasMedia ? mediaFont.MeasureText(mediaLabel!) : 0f;

        float contentW = Math.Max(timeW, Math.Max(metaW, mediaW));
        cardW = Math.Max(190f * scale, contentW + (48f * scale));
        float baseH = showClock ? 88f : (ShowBatteryPill ? 44f : 18f);
        cardH = (baseH + (hasMedia ? 30f : 0f)) * scale;
    }

    private void DrawHudOnCanvas(
        SKCanvas canvas,
        int width,
        int height,
        double backdropLum,
        bool suppressClockForMonitor,
        string? overrideMediaLabel = null,
        bool usePreQueriedMedia = false)
    {
        bool showClock = ShowClockOverlay && !suppressClockForMonitor;
        string? mediaLabel = usePreQueriedMedia ? overrideMediaLabel : SmTcComInterop.TryQueryAmbientMediaLabel(ShowNowPlaying);
        bool hasMedia = !string.IsNullOrWhiteSpace(mediaLabel);
        if (!showClock && !ShowBatteryPill && !hasMedia) return;

        DateTime now = DateTime.Now;
        var (dx, dy) = OledOrbitShifter.GetOffset(now, EnableOledShift);
        float panelScale = Math.Clamp(height / 1080f, 0.76f, 2.25f);
        float scale = panelScale * (Math.Clamp(ScalePercent, 80, 135) / 100f);

        MeasureBadgeDimensions(now, showClock, hasMedia, mediaLabel, scale, out float cardW, out float cardH);

        bool lowBat = IsOnBattery && BatteryPercent <= 20;
        SKColor signalColor = lowBat
            ? new SKColor(245, 165, 36, 245)
            : (IsOnBattery ? new SKColor(42, 216, 142, 245) : new SKColor(56, 152, 255, 245));

        int clampedOpacity = Math.Clamp(OpacityPercent, 50, 98);
        byte glassAlpha = (byte)Math.Clamp((int)Math.Round(255.0 * clampedOpacity / 100.0) + (backdropLum > 0.42 ? 14 : 0), 120, 250);

        using SKFont clockFont = new(_monoBoldFace, 38f * scale) { Edging = SKFontEdging.Antialias, Subpixel = true };
        using SKFont metaFont  = new(_monoMedFace, 11.5f * scale) { Edging = SKFontEdging.Antialias, Subpixel = true };
        using SKFont mediaFont = new(_sansRegFace, 13f * scale) { Edging = SKFontEdging.Antialias, Subpixel = true };

        string timeStr  = Use12HourClock ? now.ToString("h:mm tt", CultureInfo.InvariantCulture) : now.ToString("HH:mm", CultureInfo.InvariantCulture);
        string datePart = showClock ? now.ToString("ddd, MMM d", CultureInfo.InvariantCulture).ToUpperInvariant() : string.Empty;
        string batPart  = ShowBatteryPill ? $"{(IsOnBattery ? "BAT" : "AC")} {BatteryPercent}%" : string.Empty;
        string metaLine = (showClock && ShowBatteryPill) ? $"{datePart}  \u2022  {batPart}" : (showClock ? datePart : batPart);

        float padX = 46f * panelScale;
        float cardLeft = Anchor switch
        {
            DesktopHudAnchor.BottomCenter or DesktopHudAnchor.TopCenter => ((width - cardW) * 0.5f) + dx,
            DesktopHudAnchor.BottomRight or DesktopHudAnchor.TopRight   => width - cardW - padX + dx,
            _                                                           => padX + dx
        };
        float cardTop = Anchor switch
        {
            DesktopHudAnchor.TopLeft or DesktopHudAnchor.TopCenter or DesktopHudAnchor.TopRight => (44f * panelScale) + dy,
            _ => height - (82f * panelScale) - cardH + dy
        };

        float bottomY = cardTop + cardH;
        float radius  = 8f * scale;
        SKRect cardRect = new(cardLeft, cardTop, cardLeft + cardW, bottomY);

        using SKPaint fillPaint   = new() { Color = new SKColor(11, 14, 19, glassAlpha), IsAntialias = true, Style = SKPaintStyle.Fill };
        using SKPaint borderPaint = new() { Color = new SKColor(42, 51, 66, 215), IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 1.2f * scale };
        using SKPaint specPaint   = new() { Color = new SKColor(255, 255, 255, 42), IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 1f * scale };
        using SKPaint signalPaint = new() { Color = signalColor, IsAntialias = true, Style = SKPaintStyle.Fill };
        using SKPaint bonePaint   = new() { Color = new SKColor(243, 241, 234, 248), IsAntialias = true };
        using SKPaint pewterPaint = new() { Color = new SKColor(176, 186, 201, 235), IsAntialias = true };

        canvas.DrawRoundRect(cardRect, radius, radius, fillPaint);
        canvas.DrawRoundRect(cardRect, radius, radius, borderPaint);
        canvas.DrawLine(cardLeft + radius, cardTop + (0.8f * scale), cardLeft + cardW - radius, cardTop + (0.8f * scale), specPaint);

        SKRect accentBar = new(cardLeft + (8f * scale), cardTop + (10f * scale), cardLeft + (11.5f * scale), bottomY - (10f * scale));
        canvas.DrawRoundRect(accentBar, 1.8f * scale, 1.8f * scale, signalPaint);

        float textX = cardLeft + (22f * scale);
        float metaY = showClock ? cardTop + (72f * scale) : cardTop + (27f * scale);

        if (showClock)
            canvas.DrawText(timeStr, textX, cardTop + (47f * scale), SKTextAlign.Left, clockFont, bonePaint);

        float metaTextX = textX;
        if (ShowBatteryPill)
        {
            int litCells = Math.Clamp((int)Math.Ceiling(BatteryPercent / 20.0), 1, 5);
            using SKPaint unlitPaint = new() { Color = new SKColor(58, 70, 88, 180), IsAntialias = true, Style = SKPaintStyle.Fill };
            float gx = textX;
            float gy = metaY - (8.5f * scale);
            for (int c = 0; c < 5; c++)
            {
                SKRect cell = new(gx + (c * 5.2f * scale), gy, gx + ((c * 5.2f + 3.6f) * scale), gy + (8.5f * scale));
                canvas.DrawRoundRect(cell, 1f * scale, 1f * scale, c < litCells ? signalPaint : unlitPaint);
            }
            metaTextX += 31f * scale;
        }

        if (!string.IsNullOrEmpty(metaLine))
            canvas.DrawText(metaLine, metaTextX, metaY, SKTextAlign.Left, metaFont, pewterPaint);

        if (hasMedia)
        {
            float sepY = (showClock || ShowBatteryPill) ? (metaY + (9f * scale)) : (cardTop + (6f * scale));
            if (showClock || ShowBatteryPill)
            {
                using SKPaint divPaint = new() { Color = new SKColor(42, 51, 66, 155), StrokeWidth = 1f * scale };
                canvas.DrawLine(textX, sepY, cardLeft + cardW - (16f * scale), sepY, divPaint);
            }
            canvas.DrawText(mediaLabel!, textX, sepY + (17f * scale), SKTextAlign.Left, mediaFont, bonePaint);
        }
    }

    private CachedMonitorBackdrop GetOrBuildCompressedBackdrop(string deviceName, int width, int height)
    {
        MonitorVisualSpec spec;
        lock (_sync)
        {
            if (_cache.TryGetValue(deviceName, out CachedMonitorBackdrop? existing) &&
                existing.Width == width && existing.Height == height)
                return existing;
            spec = _specs.TryGetValue(deviceName, out var s) ? s : _defaultSpec;
        }

        CachedMonitorBackdrop built = BuildScaledJpegAndFreeRaw(width, height, spec);
        lock (_sync) { _cache[deviceName] = built; }
        _log.Info($"Cached JPEG for {deviceName} ({width}x{height}): {built.JpegBytes.Length / 1024} KB");
        return built;
    }

    private static CachedMonitorBackdrop BuildScaledJpegAndFreeRaw(int targetW, int targetH, MonitorVisualSpec spec)
    {
        int dstRowBytes = targetW * 4;
        void* dstBuf = Win32Native.VirtualAlloc(null, (nuint)((long)dstRowBytes * targetH), Win32Native.MEM_COMMIT | Win32Native.MEM_RESERVE, Win32Native.PAGE_READWRITE);
        if (dstBuf == null) return new CachedMonitorBackdrop(targetW, targetH, [], [0.15, 0.15, 0.15, 0.15, 0.15, 0.15]);

        void* srcBuf = null;
        try
        {
            SKImageInfo dstInfo = new(targetW, targetH, SKColorType.Bgra8888, SKAlphaType.Premul);
            using SKSurface dstSurface = SKSurface.Create(dstInfo, (nint)dstBuf, dstRowBytes);
            SKCanvas canvas = dstSurface.Canvas;
            canvas.Clear(new SKColor(11, 14, 19));
            bool drewImage = false;

            if (!string.IsNullOrWhiteSpace(spec.SourcePath) && File.Exists(spec.SourcePath))
            {
                using SKCodec? srcCodec = SKCodec.Create(spec.SourcePath);
                if (srcCodec is not null && srcCodec.Info.Width > 0 && srcCodec.Info.Height > 0)
                {
                    int srcW = srcCodec.Info.Width, srcH = srcCodec.Info.Height, srcRowBytes = srcW * 4;
                    SKImageInfo srcInfo = new(srcW, srcH, SKColorType.Bgra8888, SKAlphaType.Premul);
                    srcBuf = Win32Native.VirtualAlloc(null, (nuint)((long)srcRowBytes * srcH), Win32Native.MEM_COMMIT | Win32Native.MEM_RESERVE, Win32Native.PAGE_READWRITE);
                    if (srcBuf != null && srcCodec.GetPixels(srcInfo, (nint)srcBuf) == SKCodecResult.Success)
                    {
                        using SKImage srcImg = SKImage.FromPixels(srcInfo, (nint)srcBuf, srcRowBytes);
                        int virtW = spec.IsSpan && spec.SpanTotalW > 0 ? spec.SpanTotalW : targetW;
                        int virtH = spec.IsSpan && spec.SpanTotalH > 0 ? spec.SpanTotalH : targetH;
                        float offX = spec.IsSpan ? -spec.SpanOffsetX : 0f;
                        float offY = spec.IsSpan ? -spec.SpanOffsetY : 0f;

                        SKRect destRect;
                        if (spec.FitMode == WallpaperFitMode.Fill)
                        {
                            destRect = new SKRect(offX, offY, offX + virtW, offY + virtH);
                        }
                        else
                        {
                            float scale = spec.FitMode == WallpaperFitMode.Contain
                                ? Math.Min((float)virtW / srcW, (float)virtH / srcH)
                                : Math.Max((float)virtW / srcW, (float)virtH / srcH);
                            float drawW = srcW * scale, drawH = srcH * scale;
                            float ox = offX + (virtW - drawW) * 0.5f, oy = offY + (virtH - drawH) * 0.5f;
                            destRect = new SKRect(ox, oy, ox + drawW, oy + drawH);
                        }

                        canvas.DrawImage(srcImg, destRect, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None));
                        drewImage = true;
                    }
                }
            }

            if (!drewImage)
            {
                using SKShader shader = SKShader.CreateLinearGradient(
                    new SKPoint(0, 0), new SKPoint(targetW, targetH),
                    [new SKColor(11, 14, 19), new SKColor(18, 22, 29), new SKColor(25, 31, 40)],
                    [0f, 0.55f, 1f], SKShaderTileMode.Clamp);
                using SKPaint bgPaint = new() { Shader = shader };
                canvas.DrawRect(0, 0, targetW, targetH, bgPaint);
            }

            canvas.Flush();
            ApplyVisualFiltersInPlace((byte*)dstBuf, targetW, targetH, dstRowBytes, spec.Brightness, spec.Contrast, spec.Saturation, spec.DimOverlay);
            double[] lums = ContrastAnalyzer.SampleAllAnchors((byte*)dstBuf, targetW, targetH, dstRowBytes);
            using SKImage snapshot = dstSurface.Snapshot();
            using SKData encoded = snapshot.Encode(SKEncodedImageFormat.Jpeg, 90);
            return new CachedMonitorBackdrop(targetW, targetH, encoded.ToArray(), lums);
        }
        finally
        {
            if (srcBuf != null) _ = Win32Native.VirtualFree(srcBuf, 0, Win32Native.MEM_RELEASE);
            _ = Win32Native.VirtualFree(dstBuf, 0, Win32Native.MEM_RELEASE);
            SKGraphics.PurgeAllCaches();
        }
    }

    private static void ApplyVisualFiltersInPlace(byte* bgraBase, int width, int height, int rowBytes, int brightnessPct, int contrastPct, int saturationPct, int dimPct)
    {
        if (brightnessPct == 100 && contrastPct == 100 && saturationPct == 100 && dimPct <= 0) return;
        float bMul = Math.Clamp(brightnessPct, 40, 160) / 100f;
        float cMul = Math.Clamp(contrastPct, 40, 160) / 100f;
        float sMul = Math.Clamp(saturationPct, 0, 200) / 100f;
        float veilKeep = 1f - (Math.Clamp(dimPct, 0, 80) / 100f);

        for (int y = 0; y < height; y++)
        {
            byte* row = bgraBase + (long)y * rowBytes;
            for (int x = 0; x < width; x++)
            {
                int idx = x * 4;
                float b = row[idx + 0] * bMul;
                float g = row[idx + 1] * bMul;
                float r = row[idx + 2] * bMul;

                b = (b - 127.5f) * cMul + 127.5f;
                g = (g - 127.5f) * cMul + 127.5f;
                r = (r - 127.5f) * cMul + 127.5f;

                if (saturationPct != 100)
                {
                    float lum = 0.2126f * r + 0.7152f * g + 0.0722f * b;
                    r = lum + (r - lum) * sMul;
                    g = lum + (g - lum) * sMul;
                    b = lum + (b - lum) * sMul;
                }

                if (dimPct > 0)
                {
                    float inv = 1f - veilKeep;
                    r = r * veilKeep + 7f * inv;
                    g = g * veilKeep + 9f * inv;
                    b = b * veilKeep + 13f * inv;
                }

                row[idx + 0] = (byte)Math.Clamp((int)(b + 0.5f), 0, 255);
                row[idx + 1] = (byte)Math.Clamp((int)(g + 0.5f), 0, 255);
                row[idx + 2] = (byte)Math.Clamp((int)(r + 0.5f), 0, 255);
            }
        }
    }

    private static WallpaperItem? ResolveItem(AppConfig config, string? deviceName)
    {
        string? targetId = null;
        if (!string.IsNullOrEmpty(deviceName) && config.MonitorAssignments.TryGetValue(deviceName, out string? assigned))
            targetId = assigned;
        targetId ??= config.DefaultWallpaperId;

        if (!string.IsNullOrWhiteSpace(targetId))
        {
            foreach (WallpaperItem item in config.Wallpapers)
                if (string.Equals(item.Id, targetId, StringComparison.OrdinalIgnoreCase)) return item;
        }
        return config.Wallpapers.FirstOrDefault();
    }

    private static MonitorVisualSpec BuildSpecFromItem(WallpaperItem? item, int ox, int oy, int cw, int ch, bool isSpan)
    {
        string? candidate = null;
        if (item is not null)
        {
            if (!string.IsNullOrWhiteSpace(item.CustomPosterPath) && File.Exists(item.CustomPosterPath))
                candidate = item.CustomPosterPath;
            else if (item.Kind == WallpaperKind.StaticImage &&
                     AppPaths.IsSafeRelativeSubPath(item.FolderPath, item.EntryFile, out string imgFull) &&
                     File.Exists(imgFull))
                candidate = imgFull;
            else
            {
                string posterCache = AppPaths.GetPosterCachePath(item.Id);
                if (File.Exists(posterCache)) candidate = posterCache;
            }
        }

        if (candidate is null)
        {
            try
            {
                using RegistryKey? deskKey = Registry.CurrentUser.OpenSubKey(@"Control Panel\Desktop");
                string? osWp = deskKey?.GetValue("WallPaper") as string;
                if (!string.IsNullOrWhiteSpace(osWp) && File.Exists(osWp))
                {
                    string ext = Path.GetExtension(osWp).ToLowerInvariant();
                    if (ext is ".jpg" or ".jpeg" or ".png" or ".bmp" or ".webp")
                        candidate = osWp;
                }
            }
            catch { }
        }

        return new MonitorVisualSpec(
            candidate,
            item?.FitMode ?? WallpaperFitMode.Cover,
            item?.BrightnessPercent ?? 100,
            item?.ContrastPercent ?? 100,
            item?.SaturationPercent ?? 100,
            item?.DimOverlayPercent ?? 0,
            ox, oy, cw, ch, isSpan,
            item?.SuppressDesktopClock ?? false);
    }

    private static void BlitTopDownBgraToHdc(nint hdc, int width, int height, void* bits)
    {
        Win32Native.BITMAPINFO bmi = default;
        bmi.bmiHeader.biSize = (uint)sizeof(Win32Native.BITMAPINFOHEADER);
        bmi.bmiHeader.biWidth = width;
        bmi.bmiHeader.biHeight = -height;
        bmi.bmiHeader.biPlanes = 1;
        bmi.bmiHeader.biBitCount = 32;
        _ = Win32Native.SetDIBitsToDevice(hdc, 0, 0, (uint)width, (uint)height, 0, 0, 0, (uint)height, bits, &bmi, Win32Native.DIB_RGB_COLORS);
    }

    public void Dispose()
    {
        lock (_sync) { _specs.Clear(); _cache.Clear(); }
        if (!ReferenceEquals(_monoBoldFace, SKTypeface.Default)) _monoBoldFace.Dispose();
        if (!ReferenceEquals(_monoMedFace, SKTypeface.Default)) _monoMedFace.Dispose();
        if (!ReferenceEquals(_sansRegFace, SKTypeface.Default)) _sansRegFace.Dispose();
        SKGraphics.PurgeAllCaches();
    }
}
