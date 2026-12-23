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
    private sealed record CachedMonitorBackdrop(int Width, int Height, byte[] JpegBytes, double AnchorLuminance);

    private readonly BoundedLogWriter _log;
    private readonly Dictionary<string, CachedMonitorBackdrop> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _sync = new();
    private readonly SKTypeface _monoBoldFace;
    private readonly SKTypeface _monoMedFace;
    private readonly SKTypeface _sansRegFace;
    private string? _sourceImagePath;

    public BackdropPaintMode PaintMode { get; set; } = BackdropPaintMode.BatteryLivingStill;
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

        RefreshBackdropSource(null);
    }

    public void RefreshBackdropSource(WallpaperItem? activeItem)
    {
        string? candidate = null;

        if (activeItem is not null)
        {
            if (!string.IsNullOrWhiteSpace(activeItem.CustomPosterPath) && File.Exists(activeItem.CustomPosterPath))
                candidate = activeItem.CustomPosterPath;
            else if (activeItem.Kind == WallpaperKind.StaticImage &&
                     AppPaths.IsSafeRelativeSubPath(activeItem.FolderPath, activeItem.EntryFile, out string imgFull) &&
                     File.Exists(imgFull))
                candidate = imgFull;
            else
            {
                string posterCache = AppPaths.GetPosterCachePath(activeItem.Id);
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

        lock (_sync)
        {
            if (!string.Equals(_sourceImagePath, candidate, StringComparison.OrdinalIgnoreCase))
            {
                _sourceImagePath = candidate;
                _cache.Clear();
            }
        }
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
                    DrawLivingStillFieldBadge(surface.Canvas, width, height, backdrop.AnchorLuminance);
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

    private CachedMonitorBackdrop GetOrBuildCompressedBackdrop(string deviceName, int width, int height)
    {
        lock (_sync)
        {
            if (_cache.TryGetValue(deviceName, out CachedMonitorBackdrop? existing) &&
                existing.Width == width && existing.Height == height)
                return existing;
        }

        CachedMonitorBackdrop built = BuildScaledJpegAndFreeRaw(width, height, _sourceImagePath);
        lock (_sync) { _cache[deviceName] = built; }
        _log.Info($"Cached JPEG for {deviceName} ({width}x{height}): {built.JpegBytes.Length / 1024} KB");
        return built;
    }

    private static CachedMonitorBackdrop BuildScaledJpegAndFreeRaw(int targetW, int targetH, string? sourcePath)
    {
        int dstRowBytes = targetW * 4;
        void* dstBuf = Win32Native.VirtualAlloc(null, (nuint)((long)dstRowBytes * targetH), Win32Native.MEM_COMMIT | Win32Native.MEM_RESERVE, Win32Native.PAGE_READWRITE);
        if (dstBuf == null) return new CachedMonitorBackdrop(targetW, targetH, [], 0.15);

        void* srcBuf = null;
        try
        {
            SKImageInfo dstInfo = new(targetW, targetH, SKColorType.Bgra8888, SKAlphaType.Premul);
            using SKSurface dstSurface = SKSurface.Create(dstInfo, (nint)dstBuf, dstRowBytes);
            SKCanvas canvas = dstSurface.Canvas;

            bool drewImage = false;
            if (!string.IsNullOrWhiteSpace(sourcePath) && File.Exists(sourcePath))
            {
                using SKCodec? srcCodec = SKCodec.Create(sourcePath);
                if (srcCodec is not null && srcCodec.Info.Width > 0 && srcCodec.Info.Height > 0)
                {
                    int srcW = srcCodec.Info.Width, srcH = srcCodec.Info.Height, srcRowBytes = srcW * 4;
                    SKImageInfo srcInfo = new(srcW, srcH, SKColorType.Bgra8888, SKAlphaType.Premul);
                    srcBuf = Win32Native.VirtualAlloc(null, (nuint)((long)srcRowBytes * srcH), Win32Native.MEM_COMMIT | Win32Native.MEM_RESERVE, Win32Native.PAGE_READWRITE);
                    if (srcBuf != null && srcCodec.GetPixels(srcInfo, (nint)srcBuf) == SKCodecResult.Success)
                    {
                        using SKImage srcImg = SKImage.FromPixels(srcInfo, (nint)srcBuf, srcRowBytes);
                        float scale = Math.Max((float)targetW / srcW, (float)targetH / srcH);
                        float drawW = srcW * scale, drawH = srcH * scale;
                        float ox = (targetW - drawW) * 0.5f, oy = (targetH - drawH) * 0.5f;
                        canvas.DrawImage(srcImg, new SKRect(ox, oy, ox + drawW, oy + drawH), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None));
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
            double lum = ContrastAnalyzer.SampleBottomLeftLuminance((byte*)dstBuf, targetW, targetH, dstRowBytes);
            using SKImage snapshot = dstSurface.Snapshot();
            using SKData encoded = snapshot.Encode(SKEncodedImageFormat.Jpeg, 90);
            return new CachedMonitorBackdrop(targetW, targetH, encoded.ToArray(), lum);
        }
        finally
        {
            if (srcBuf != null) _ = Win32Native.VirtualFree(srcBuf, 0, Win32Native.MEM_RELEASE);
            _ = Win32Native.VirtualFree(dstBuf, 0, Win32Native.MEM_RELEASE);
            SKGraphics.PurgeAllCaches();
        }
    }

    private void DrawLivingStillFieldBadge(SKCanvas canvas, int width, int height, double backdropLum)
    {
        DateTime now = DateTime.Now;
        var (dx, dy) = OledOrbitShifter.GetOffset(now, EnableOledShift);
        string? mediaLabel = SmTcComInterop.TryQueryAmbientMediaLabel(ShowNowPlaying);
        bool hasMedia = !string.IsNullOrWhiteSpace(mediaLabel);

        float panelScale = Math.Clamp(height / 1080f, 0.76f, 2.25f);
        float userScale  = Math.Clamp(ScalePercent, 80, 135) / 100f;
        float scale      = panelScale * userScale;

        bool lowBat = IsOnBattery && BatteryPercent <= 20;
        SKColor signalColor = lowBat
            ? new SKColor(245, 165, 36, 245)
            : (IsOnBattery ? new SKColor(42, 216, 142, 245) : new SKColor(56, 152, 255, 245));

        int clampedOpacity = Math.Clamp(OpacityPercent, 50, 98);
        byte glassAlpha = (byte)Math.Clamp((int)Math.Round(255.0 * clampedOpacity / 100.0) + (backdropLum > 0.42 ? 12 : 0), 120, 250);

        using SKFont clockFont = new(_monoBoldFace, 38f * scale) { Edging = SKFontEdging.Antialias, Subpixel = true };
        using SKFont metaFont  = new(_monoMedFace, 11.5f * scale) { Edging = SKFontEdging.Antialias, Subpixel = true };
        using SKFont mediaFont = new(_sansRegFace, 13f * scale) { Edging = SKFontEdging.Antialias, Subpixel = true };

        string timeStr  = Use12HourClock ? now.ToString("h:mm tt", CultureInfo.InvariantCulture) : now.ToString("HH:mm", CultureInfo.InvariantCulture);
        string datePart = ShowClockOverlay ? now.ToString("ddd, MMM d", CultureInfo.InvariantCulture).ToUpperInvariant() : string.Empty;
        string batPart  = ShowBatteryPill ? $"{(IsOnBattery ? "BAT" : "ECO")} {BatteryPercent}%" : string.Empty;
        string metaLine = (ShowClockOverlay && ShowBatteryPill) ? $"{datePart}  \u2022  {batPart}" : (ShowClockOverlay ? datePart : batPart);

        float gaugeWidth = ShowBatteryPill ? (34f * scale) : 0f;
        float timeW  = ShowClockOverlay ? clockFont.MeasureText(timeStr) : 0f;
        float metaW  = metaFont.MeasureText(metaLine) + gaugeWidth;
        float mediaW = hasMedia ? mediaFont.MeasureText(mediaLabel!) : 0f;

        float contentW = Math.Max(timeW, Math.Max(metaW, mediaW));
        float cardW = Math.Max(190f * scale, contentW + (48f * scale));
        float baseH = ShowClockOverlay ? 88f : 44f;
        float cardH = (baseH + (hasMedia ? 30f : 0f)) * scale;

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
        using SKPaint borderPaint = new() { Color = new SKColor(42, 51, 66, 210), IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 1.2f * scale };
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
        float metaY = ShowClockOverlay ? cardTop + (72f * scale) : cardTop + (27f * scale);

        if (ShowClockOverlay)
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
            float sepY = metaY + (9f * scale);
            using SKPaint divPaint = new() { Color = new SKColor(42, 51, 66, 155), StrokeWidth = 1f * scale };
            canvas.DrawLine(textX, sepY, cardLeft + cardW - (16f * scale), sepY, divPaint);
            canvas.DrawText(mediaLabel!, textX, sepY + (17f * scale), SKTextAlign.Left, mediaFont, bonePaint);
        }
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
        lock (_sync) { _cache.Clear(); }
        if (!ReferenceEquals(_monoBoldFace, SKTypeface.Default)) _monoBoldFace.Dispose();
        if (!ReferenceEquals(_monoMedFace, SKTypeface.Default)) _monoMedFace.Dispose();
        if (!ReferenceEquals(_sansRegFace, SKTypeface.Default)) _sansRegFace.Dispose();
        SKGraphics.PurgeAllCaches();
    }
}