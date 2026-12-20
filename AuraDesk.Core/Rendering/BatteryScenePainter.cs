using Microsoft.Win32;
using SkiaSharp;
using AuraDesk.Core.Desktop;
using AuraDesk.Core.Interop;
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

    private string? _sourceImagePath;

    public BackdropPaintMode PaintMode { get; set; } = BackdropPaintMode.BatteryLivingStill;
    public bool ShowClockOverlay { get; set; } = true;
    public bool ShowBatteryPill { get; set; } = true;
    public bool EnableOledShift { get; set; } = true;
    public int BatteryPercent { get; set; } = 100;
    public bool IsOnBattery { get; set; } = true;

    public BatteryScenePainter(BoundedLogWriter log)
    {
        _log = log;
        SKGraphics.SetFontCacheLimit(512 * 1024); // Strictly cap Skia glyph cache to 512 KB
        SKGraphics.SetResourceCacheTotalByteLimit(0);
        RefreshBackdropSource(null);
    }

    public void RefreshBackdropSource(WallpaperItem? activeItem)
    {
        string? candidate = null;

        if (activeItem is not null)
        {
            if (!string.IsNullOrWhiteSpace(activeItem.CustomPosterPath) && File.Exists(activeItem.CustomPosterPath))
            {
                candidate = activeItem.CustomPosterPath;
            }
            else if (activeItem.Kind == WallpaperKind.StaticImage &&
                     AppPaths.IsSafeRelativeSubPath(activeItem.FolderPath, activeItem.EntryFile, out string imgFull) &&
                     File.Exists(imgFull))
            {
                candidate = imgFull;
            }
            else
            {
                string posterCache = AppPaths.GetPosterCachePath(activeItem.Id);
                if (File.Exists(posterCache))
                    candidate = posterCache;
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
            catch
            {
            }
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

            // Decode pre-scaled JPEG directly into VirtualAlloc buffer (zero intermediate SKBitmap C++ heap alloc!)
            using (MemoryStream ms = new(backdrop.JpegBytes, writable: false))
            using (SKCodec? codec = SKCodec.Create(ms))
            {
                codec?.GetPixels(info, (nint)pixelBuf);
            }

            if (PaintMode == BackdropPaintMode.BatteryLivingStill && (ShowClockOverlay || ShowBatteryPill))
            {
                using SKSurface? surface = SKSurface.Create(info, (nint)pixelBuf, rowBytes);
                if (surface is not null)
                {
                    DrawLivingStillOverlays(surface.Canvas, width, height, backdrop.AnchorLuminance);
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
            {
                return existing;
            }
        }

        CachedMonitorBackdrop built = BuildScaledJpegAndFreeRaw(width, height, _sourceImagePath);

        lock (_sync)
        {
            _cache[deviceName] = built;
        }

        _log.Info($"BatteryScenePainter cached compressed JPEG for {deviceName} ({width}x{height}): {built.JpegBytes.Length / 1024} KB, lum={built.AnchorLuminance:F2}");
        return built;
    }

    private static CachedMonitorBackdrop BuildScaledJpegAndFreeRaw(int targetW, int targetH, string? sourcePath)
    {
        int dstRowBytes = targetW * 4;
        nuint dstBytes = (nuint)((long)dstRowBytes * targetH);
        void* dstBuf = Win32Native.VirtualAlloc(null, dstBytes, Win32Native.MEM_COMMIT | Win32Native.MEM_RESERVE, Win32Native.PAGE_READWRITE);
        if (dstBuf == null)
            return new CachedMonitorBackdrop(targetW, targetH, [], 0.15);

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
                    int srcW = srcCodec.Info.Width;
                    int srcH = srcCodec.Info.Height;
                    int srcRowBytes = srcW * 4;
                    SKImageInfo srcInfo = new(srcW, srcH, SKColorType.Bgra8888, SKAlphaType.Premul);

                    srcBuf = Win32Native.VirtualAlloc(null, (nuint)((long)srcRowBytes * srcH), Win32Native.MEM_COMMIT | Win32Native.MEM_RESERVE, Win32Native.PAGE_READWRITE);
                    if (srcBuf != null && srcCodec.GetPixels(srcInfo, (nint)srcBuf) == SKCodecResult.Success)
                    {
                        using SKImage srcImg = SKImage.FromPixels(srcInfo, (nint)srcBuf, srcRowBytes);
                        float scale = Math.Max((float)targetW / srcW, (float)targetH / srcH);
                        float drawW = srcW * scale;
                        float drawH = srcH * scale;
                        float ox = (targetW - drawW) * 0.5f;
                        float oy = (targetH - drawH) * 0.5f;

                        SKSamplingOptions sampling = new(SKFilterMode.Linear, SKMipmapMode.None);
                        canvas.DrawImage(srcImg, new SKRect(ox, oy, ox + drawW, oy + drawH), sampling);
                        drewImage = true;
                    }
                }
            }

            if (!drewImage)
            {
                using SKShader shader = SKShader.CreateLinearGradient(
                    new SKPoint(0, 0),
                    new SKPoint(targetW, targetH),
                    [new SKColor(14, 21, 38), new SKColor(22, 43, 68), new SKColor(15, 28, 46)],
                    [0f, 0.55f, 1f],
                    SKShaderTileMode.Clamp);
                using SKPaint bgPaint = new() { Shader = shader };
                canvas.DrawRect(0, 0, targetW, targetH, bgPaint);
            }

            canvas.Flush();
            double lum = ContrastAnalyzer.SampleBottomLeftLuminance((byte*)dstBuf, targetW, targetH, dstRowBytes);

            using SKImage snapshot = dstSurface.Snapshot();
            using SKData encoded = snapshot.Encode(SKEncodedImageFormat.Jpeg, 90);
            byte[] jpegBytes = encoded.ToArray();

            return new CachedMonitorBackdrop(targetW, targetH, jpegBytes, lum);
        }
        finally
        {
            if (srcBuf != null) _ = Win32Native.VirtualFree(srcBuf, 0, Win32Native.MEM_RELEASE);
            _ = Win32Native.VirtualFree(dstBuf, 0, Win32Native.MEM_RELEASE);
            SKGraphics.PurgeAllCaches();
        }
    }

    private void DrawLivingStillOverlays(SKCanvas canvas, int width, int height, double backdropLum)
    {
        DateTime now = DateTime.Now;
        var (dx, dy) = OledOrbitShifter.GetOffset(now, EnableOledShift);

        float scale = Math.Clamp(height / 1080f, 0.72f, 2.2f);
        float marginX = 48f * scale + dx;
        float bottomY = height - (88f * scale) + dy;

        bool brightBackdrop = backdropLum > 0.45;
        SKColor pillBg = brightBackdrop ? new SKColor(16, 20, 28, 205) : new SKColor(18, 24, 34, 178);
        SKColor pillBorder = brightBackdrop ? new SKColor(255, 255, 255, 42) : new SKColor(255, 255, 255, 34);
        SKColor primaryFg = new(246, 249, 255, 245);
        SKColor secondaryFg = new(186, 198, 218, 225);
        SKColor accentDot = IsOnBattery ? new SKColor(110, 231, 183, 245) : new SKColor(96, 165, 250, 245);

        using SKFontStyle semiBoldStyle = new(SKFontStyleWeight.SemiBold, SKFontStyleWidth.Normal, SKFontStyleSlant.Upright);
        using SKTypeface? boldFace = SKTypeface.FromFamilyName("Segoe UI Variable Display", semiBoldStyle);
        using SKTypeface? regFace = SKTypeface.FromFamilyName("Segoe UI Variable Text", SKFontStyle.Normal);
        using SKFont clockFont = new(boldFace ?? SKTypeface.Default, 44f * scale) { Edging = SKFontEdging.Antialias, Subpixel = true };
        using SKFont metaFont = new(regFace ?? SKTypeface.Default, 15f * scale) { Edging = SKFontEdging.Antialias, Subpixel = true };

        string timeStr = now.ToString("HH:mm");
        string dateStr = now.ToString("ddd, MMM d");
        string batStr = ShowBatteryPill ? $"  •  {(IsOnBattery ? "Battery" : "AC")} {BatteryPercent}%" : string.Empty;
        string subLine = ShowClockOverlay ? $"{dateStr}{batStr}" : batStr.TrimStart(' ', '•');

        float timeW = ShowClockOverlay ? clockFont.MeasureText(timeStr) : 0f;
        float subW = metaFont.MeasureText(subLine);
        float cardW = Math.Max(timeW, subW) + (44f * scale);
        float cardH = (ShowClockOverlay ? 92f : 44f) * scale;
        float cardTop = bottomY - cardH;

        SKRect cardRect = new(marginX, cardTop, marginX + cardW, bottomY);
        float radius = 18f * scale;

        using SKPaint bgPaint = new() { Color = pillBg, IsAntialias = true, Style = SKPaintStyle.Fill };
        using SKPaint borderPaint = new() { Color = pillBorder, IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 1.2f * scale };
        using SKPaint fgPaint = new() { Color = primaryFg, IsAntialias = true };
        using SKPaint subPaint = new() { Color = secondaryFg, IsAntialias = true };
        using SKPaint dotPaint = new() { Color = accentDot, IsAntialias = true };

        canvas.DrawRoundRect(cardRect, radius, radius, bgPaint);
        canvas.DrawRoundRect(cardRect, radius, radius, borderPaint);

        float textX = marginX + (22f * scale);
        if (ShowClockOverlay)
        {
            canvas.DrawText(timeStr, textX, cardTop + (50f * scale), SKTextAlign.Left, clockFont, fgPaint);
            canvas.DrawCircle(textX + (5f * scale), cardTop + (71f * scale), 4f * scale, dotPaint);
            canvas.DrawText(subLine, textX + (15f * scale), cardTop + (76f * scale), SKTextAlign.Left, metaFont, subPaint);
        }
        else
        {
            canvas.DrawCircle(textX + (5f * scale), cardTop + (22f * scale), 4f * scale, dotPaint);
            canvas.DrawText(subLine, textX + (15f * scale), cardTop + (27f * scale), SKTextAlign.Left, metaFont, subPaint);
        }
    }

    private static void BlitTopDownBgraToHdc(nint hdc, int width, int height, void* bits)
    {
        Win32Native.BITMAPINFO bmi = default;
        bmi.bmiHeader.biSize = (uint)sizeof(Win32Native.BITMAPINFOHEADER);
        bmi.bmiHeader.biWidth = width;
        bmi.bmiHeader.biHeight = -height; // Negative = top-down DIB matching Skia row layout
        bmi.bmiHeader.biPlanes = 1;
        bmi.bmiHeader.biBitCount = 32;
        bmi.bmiHeader.biCompression = 0; // BI_RGB

        _ = Win32Native.SetDIBitsToDevice(
            hdc, 0, 0, (uint)width, (uint)height,
            0, 0, 0, (uint)height,
            bits, &bmi, Win32Native.DIB_RGB_COLORS);
    }

    public void Dispose()
    {
        lock (_sync)
        {
            _cache.Clear();
        }
        SKGraphics.PurgeAllCaches();
    }
}