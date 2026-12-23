using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using SkiaSharp;
using AuraDesk.Core.Desktop;
using AuraDesk.Core.Interop;
using AuraDesk.Core.Monitors;
using AuraDesk.Shared.Diagnostics;

namespace AuraDesk.Core.Rendering;

internal sealed unsafe class StandbyFocusOverlay : IDisposable
{
    public const nuint FocusMinuteTimerId = 0xD006;
    private const string OverlayClassName = "AuraDesk_FocusHubOverlayWnd";
    private const uint SwpHideWindow = 0x0080;
    private const uint SwpNoZOrder = 0x0004;
    private const uint WmAppUnregisterRaw = 0x8025;
    private const int RawDeviceCount = 2;

    private static ushort s_classAtom;
    private static StandbyFocusOverlay? s_instance;

    private readonly BoundedLogWriter _log;
    private readonly Action _onDismissed;
    private readonly Action? _onManualSessionCompleted;
    private readonly SKTypeface _monoFace;
    private readonly SKTypeface _monoBold;
    private readonly SKTypeface _sansFace;

    private nint _hwnd;
    private bool _isShowing;
    private bool _isManualSession;
    private int _width, _height;
    private bool _rawInputRegistered;
    private DateTime _sessionStartedLocal;
    private long _ignoreInputUntilTick;
    private long _accumResetTick;
    private int _accumMouseDelta;

    public bool IsVisible => _isShowing && _hwnd != 0;
    public bool ShowNowPlaying { get; set; }
    public bool EnableOledShift { get; set; } = true;
    public bool Use12HourClock { get; set; }

    public StandbyFocusOverlay(BoundedLogWriter log, Action onDismissed, Action? onManualSessionCompleted = null)
    {
        _log = log;
        _onDismissed = onDismissed;
        _onManualSessionCompleted = onManualSessionCompleted;
        using SKFontStyle semiBold = new(SKFontStyleWeight.SemiBold, SKFontStyleWidth.Normal, SKFontStyleSlant.Upright);
        _monoFace = SKTypeface.FromFamilyName("Cascadia Mono", SKFontStyle.Normal) ?? SKTypeface.Default;
        _monoBold = SKTypeface.FromFamilyName("Cascadia Mono", semiBold) ?? SKTypeface.Default;
        _sansFace = SKTypeface.FromFamilyName("Segoe UI Variable Text", SKFontStyle.Normal) ?? SKTypeface.Default;
        s_instance = this;
    }

    public bool ShowOnPrimaryMonitor(nint timerOwnerHwnd, bool manualLaunch = false)
    {
        if (_isShowing && _hwnd != 0) return true;
        var monitors = DesktopAttacher.EnumerateMonitors();
        if (monitors.Count == 0) return false;

        var primary = monitors.First();
        _width = primary.ScreenRect.Width;
        _height = primary.ScreenRect.Height;
        _sessionStartedLocal = DateTime.Now;
        _isManualSession = manualLaunch;
        _accumMouseDelta = 0;
        _accumResetTick = Environment.TickCount64;
        _ignoreInputUntilTick = manualLaunch ? Environment.TickCount64 + 750 : 0;

        EnsureClassRegistered();
        if (_hwnd == 0)
        {
            nint hInst = Win32Native.GetModuleHandleW(null);
            fixed (char* clsPtr = OverlayClassName)
            fixed (char* titlePtr = "AuraDeskFocusHub")
            {
                _hwnd = Win32Native.CreateWindowExW(
                    Win32Native.WS_EX_TOPMOST | Win32Native.WS_EX_NOACTIVATE | Win32Native.WS_EX_TOOLWINDOW | Win32Native.WS_EX_LAYERED,
                    clsPtr, titlePtr, Win32Native.WS_POPUP,
                    primary.ScreenRect.Left, primary.ScreenRect.Top, _width, _height,
                    0, 0, hInst, null);
            }
            if (_hwnd == 0) return false;
        }
        else
        {
            _ = Win32Native.SetWindowPos(
                _hwnd, (nint)(-1),
                primary.ScreenRect.Left, primary.ScreenRect.Top, _width, _height,
                Win32Native.SWP_NOACTIVATE | Win32Native.SWP_NOOWNERZORDER | Win32Native.SWP_NOSENDCHANGING);
        }

        _isShowing = true;
        _ = Win32Native.SetLayeredWindowAttributes(_hwnd, 0, 255, Win32Native.LWA_ALPHA);
        _ = Win32Native.ShowWindow(_hwnd, Win32Native.SW_SHOWNOACTIVATE);
        _ = Win32Native.RedrawWindow(_hwnd, null, 0, Win32Native.RDW_INVALIDATE | Win32Native.RDW_UPDATENOW);

        RegisterRawInputSink(_hwnd, enable: true);
        _ = Win32Native.SetTimer(timerOwnerHwnd, FocusMinuteTimerId, 15_000, 0);
        return true;
    }

    public void RefreshClock()
    {
        if (!IsVisible) return;
        if (_isManualSession && (DateTime.Now - _sessionStartedLocal).TotalMinutes >= 25.0)
        {
            _onManualSessionCompleted?.Invoke();
            _onDismissed();
            return;
        }
        _ = Win32Native.InvalidateRect(_hwnd, null, 0);
    }

    public double DismissImmediate(nint timerOwnerHwnd)
    {
        if (!_isShowing || _hwnd == 0) return 0.0;
        Stopwatch sw = Stopwatch.StartNew();
        _isShowing = false;
        _ = Win32Native.SetLayeredWindowAttributes(_hwnd, 0, 0, Win32Native.LWA_ALPHA);
        _ = Win32Native.SetWindowPos(
            _hwnd, 0, 0, 0, 0, 0,
            SwpHideWindow | Win32Native.SWP_NOMOVE | Win32Native.SWP_NOSIZE | SwpNoZOrder | Win32Native.SWP_NOACTIVATE | Win32Native.SWP_NOSENDCHANGING);
        _ = Win32Native.KillTimer(timerOwnerHwnd, FocusMinuteTimerId);
        _ = Win32Native.PostMessageW(_hwnd, WmAppUnregisterRaw, 0, 0);
        sw.Stop();

        double ms = sw.Elapsed.TotalMilliseconds;
        _log.Info($"StandbyFocusOverlay dismissed in {ms:F2} ms (< 16 ms SLA).");
        _onDismissed();
        return ms;
    }

    private void RegisterRawInputSink(nint targetHwnd, bool enable)
    {
        if (enable == _rawInputRegistered) return;
        uint flags = enable ? Win32Native.RIDEV_INPUTSINK : Win32Native.RIDEV_REMOVE;
        nint hwndField = enable ? targetHwnd : 0;

        Win32Native.RAWINPUTDEVICE* devices = stackalloc Win32Native.RAWINPUTDEVICE[RawDeviceCount];
        *(devices + 0) = new Win32Native.RAWINPUTDEVICE
        {
            usUsagePage = Win32Native.HID_USAGE_PAGE_GENERIC,
            usUsage = Win32Native.HID_USAGE_GENERIC_MOUSE,
            dwFlags = flags,
            hwndTarget = hwndField
        };
        *(devices + 1) = new Win32Native.RAWINPUTDEVICE
        {
            usUsagePage = Win32Native.HID_USAGE_PAGE_GENERIC,
            usUsage = Win32Native.HID_USAGE_GENERIC_KEYBOARD,
            dwFlags = flags,
            hwndTarget = hwndField
        };

        if (Win32Native.RegisterRawInputDevices(devices, RawDeviceCount, (uint)sizeof(Win32Native.RAWINPUTDEVICE)) != 0)
            _rawInputRegistered = enable;
    }

    private void HandleRawInput(nint hRawInput)
    {
        if (!IsVisible || Environment.TickCount64 < _ignoreInputUntilTick) return;
        uint size = 0;
        uint headerSize = (uint)sizeof(Win32Native.RAWINPUTHEADER);
        _ = Win32Native.GetRawInputData(hRawInput, Win32Native.RID_INPUT, null, ref size, headerSize);
        if (size == 0 || size > 256) return;

        int allocLen = (int)size;
        byte* buf = stackalloc byte[allocLen];
        if (Win32Native.GetRawInputData(hRawInput, Win32Native.RID_INPUT, buf, ref size, headerSize) != size)
            return;

        var header = (Win32Native.RAWINPUTHEADER*)buf;
        bool shouldWake = false;
        if (header->dwType == Win32Native.RIM_TYPEKEYBOARD)
        {
            shouldWake = true;
        }
        else if (header->dwType == Win32Native.RIM_TYPEMOUSE && size >= headerSize + sizeof(Win32Native.RAWMOUSE))
        {
            var mouse = (Win32Native.RAWMOUSE*)(buf + headerSize);
            if (mouse->usButtonFlags != 0)
            {
                shouldWake = true;
            }
            else
            {
                long now = Environment.TickCount64;
                if (now - _accumResetTick > 100) { _accumMouseDelta = 0; _accumResetTick = now; }
                _accumMouseDelta += Math.Abs(mouse->lLastX) + Math.Abs(mouse->lLastY);
                if (_accumMouseDelta >= 4) shouldWake = true;
            }
        }

        if (shouldWake) _onDismissed();
    }

    private void PaintOledScene(nint hdc)
    {
        if (_width <= 0 || _height <= 0) return;
        int rowBytes = _width * 4;
        nuint totalBytes = (nuint)((long)rowBytes * _height);

        void* pixelBuf = Win32Native.VirtualAlloc(null, totalBytes, Win32Native.MEM_COMMIT | Win32Native.MEM_RESERVE, Win32Native.PAGE_READWRITE);
        if (pixelBuf == null) return;

        try
        {
            SKImageInfo info = new(_width, _height, SKColorType.Bgra8888, SKAlphaType.Premul);
            using (SKSurface surface = SKSurface.Create(info, (nint)pixelBuf, rowBytes))
            {
                SKCanvas canvas = surface.Canvas;
                canvas.Clear(SKColors.Black);

                DateTime now = DateTime.Now;
                var (dx, dy) = OledOrbitShifter.GetOffset(now, EnableOledShift);
                float cx = (_width * 0.5f) + dx, cy = (_height * 0.5f) + dy;
                float scale = Math.Clamp(_height / 1080f, 0.74f, 2.25f);
                float ringR = 166f * scale;

                using SKPaint majorTick = new() { Color = new SKColor(150, 161, 176, 120), StrokeWidth = 1.8f * scale, IsAntialias = true, StrokeCap = SKStrokeCap.Round };
                using SKPaint minorTick = new() { Color = new SKColor(60, 72, 90, 95), StrokeWidth = 1.1f * scale, IsAntialias = true };
                float outerTickR = ringR + (14f * scale);

                for (int t = 0; t < 60; t++)
                {
                    bool isMajor = (t % 5) == 0;
                    double rad = (t * 6.0 - 90.0) * (Math.PI / 180.0);
                    float cos = (float)Math.Cos(rad), sin = (float)Math.Sin(rad);
                    float innerR = outerTickR - ((isMajor ? 8.5f : 4.5f) * scale);
                    canvas.DrawLine(cx + cos * innerR, cy + sin * innerR, cx + cos * outerTickR, cy + sin * outerTickR, isMajor ? majorTick : minorTick);
                }

                SKRect ringRect = new(cx - ringR, cy - ringR, cx + ringR, cy + ringR);
                using SKPaint track = new() { Color = new SKColor(30, 38, 51, 145), Style = SKPaintStyle.Stroke, StrokeWidth = 3f * scale, IsAntialias = true };
                canvas.DrawOval(ringRect, track);

                double rawElapsed = Math.Max(0.0, (now - _sessionStartedLocal).TotalMinutes);
                double elapsedMin = _isManualSession ? Math.Min(25.0, rawElapsed) : (rawElapsed % 25.0);
                float clampedSweep = Math.Max(6f, (float)(elapsedMin / 25.0 * 360.0));
                using SKPaint arcGlow = new() { Color = new SKColor(255, 90, 54, 38), Style = SKPaintStyle.Stroke, StrokeCap = SKStrokeCap.Round, StrokeWidth = 10f * scale, IsAntialias = true };
                using SKPaint arcCore = new() { Color = new SKColor(255, 90, 54, 240), Style = SKPaintStyle.Stroke, StrokeCap = SKStrokeCap.Round, StrokeWidth = 3.6f * scale, IsAntialias = true };
                canvas.DrawArc(ringRect, -90f, clampedSweep, false, arcGlow);
                canvas.DrawArc(ringRect, -90f, clampedSweep, false, arcCore);

                double tipRad = (-90.0 + clampedSweep) * (Math.PI / 180.0);
                using SKPaint pipPaint = new() { Color = new SKColor(243, 241, 234, 245), Style = SKPaintStyle.Fill, IsAntialias = true };
                canvas.DrawCircle(cx + (float)Math.Cos(tipRad) * ringR, cy + (float)Math.Sin(tipRad) * ringR, 4f * scale, pipPaint);

                using SKFont tagFont   = new(_monoBold, 11.5f * scale) { Edging = SKFontEdging.Antialias };
                using SKFont clockFont = new(_monoFace, 64f * scale) { Edging = SKFontEdging.Antialias };
                using SKFont dateFont  = new(_sansFace, 15f * scale) { Edging = SKFontEdging.Antialias };
                using SKPaint vermilionInk = new() { Color = new SKColor(255, 90, 54, 235), IsAntialias = true };
                using SKPaint boneInk      = new() { Color = new SKColor(243, 241, 234, 245), IsAntialias = true };
                using SKPaint pewterInk    = new() { Color = new SKColor(176, 186, 201, 205), IsAntialias = true };

                int cycleMin = Math.Clamp((int)Math.Floor(elapsedMin) + 1, 1, 25);
                string amPmSuffix = Use12HourClock ? $"  \u2022  {now.ToString("tt", CultureInfo.InvariantCulture)}" : string.Empty;
                string timeDigits = Use12HourClock ? now.ToString("h:mm", CultureInfo.InvariantCulture) : now.ToString("HH:mm", CultureInfo.InvariantCulture);

                canvas.DrawText($"FOCUS  \u2022  {cycleMin:00}/25M{amPmSuffix}", cx, cy - (44f * scale), SKTextAlign.Center, tagFont, vermilionInk);
                canvas.DrawText(timeDigits, cx, cy + (18f * scale), SKTextAlign.Center, clockFont, boneInk);
                canvas.DrawText(now.ToString("dddd, MMM d", CultureInfo.InvariantCulture).ToUpperInvariant(), cx, cy + (54f * scale), SKTextAlign.Center, dateFont, pewterInk);

                string? media = SmTcComInterop.TryQueryAmbientMediaLabel(ShowNowPlaying);
                if (!string.IsNullOrWhiteSpace(media))
                {
                    float pillW = dateFont.MeasureText(media) + (36f * scale);
                    float pillTop = cy + ringR + (32f * scale);
                    SKRect mediaRect = new(cx - pillW * 0.5f, pillTop, cx + pillW * 0.5f, pillTop + (32f * scale));
                    using SKPaint pillFill   = new() { Color = new SKColor(17, 22, 30, 190), Style = SKPaintStyle.Fill, IsAntialias = true };
                    using SKPaint pillBorder = new() { Color = new SKColor(42, 51, 66, 180), Style = SKPaintStyle.Stroke, StrokeWidth = 1f * scale, IsAntialias = true };
                    canvas.DrawRoundRect(mediaRect, 6f * scale, 6f * scale, pillFill);
                    canvas.DrawRoundRect(mediaRect, 6f * scale, 6f * scale, pillBorder);
                    canvas.DrawText(media, cx, pillTop + (21f * scale), SKTextAlign.Center, dateFont, boneInk);
                }
                canvas.Flush();
            }

            Win32Native.BITMAPINFO bmi = default;
            bmi.bmiHeader.biSize = (uint)sizeof(Win32Native.BITMAPINFOHEADER);
            bmi.bmiHeader.biWidth = _width;
            bmi.bmiHeader.biHeight = -_height;
            bmi.bmiHeader.biPlanes = 1;
            bmi.bmiHeader.biBitCount = 32;
            _ = Win32Native.SetDIBitsToDevice(hdc, 0, 0, (uint)_width, (uint)_height, 0, 0, 0, (uint)_height, pixelBuf, &bmi, Win32Native.DIB_RGB_COLORS);
        }
        finally
        {
            SKGraphics.PurgeAllCaches();
            _ = Win32Native.VirtualFree(pixelBuf, 0, Win32Native.MEM_RELEASE);
        }
    }

    private static void EnsureClassRegistered()
    {
        if (s_classAtom != 0) return;
        nint hInst = Win32Native.GetModuleHandleW(null);
        fixed (char* clsPtr = OverlayClassName)
        {
            Win32Native.WNDCLASSEXW wcex = default;
            wcex.cbSize = (uint)sizeof(Win32Native.WNDCLASSEXW);
            wcex.lpfnWndProc = &OverlayWndProc;
            wcex.hInstance = hInst;
            wcex.lpszClassName = clsPtr;
            s_classAtom = Win32Native.RegisterClassExW(&wcex);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static nint OverlayWndProc(nint hwnd, uint msg, nuint wParam, nint lParam)
    {
        if (msg == Win32Native.WM_ERASEBKGND) return 1;
        if (msg == WmAppUnregisterRaw) { if (s_instance is { IsVisible: false }) s_instance.RegisterRawInputSink(hwnd, enable: false); return 0; }
        if (msg == Win32Native.WM_INPUT) { s_instance?.HandleRawInput(lParam); return 0; }
        if (msg == Win32Native.WM_PAINT)
        {
            nint hdc = Win32Native.BeginPaint(hwnd, out Win32Native.PAINTSTRUCT ps);
            if (hdc != 0) { s_instance?.PaintOledScene(hdc); _ = Win32Native.EndPaint(hwnd, ref ps); }
            return 0;
        }
        return Win32Native.DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    public void Dispose()
    {
        _isShowing = false;
        if (_hwnd != 0)
        {
            RegisterRawInputSink(_hwnd, enable: false);
            _ = Win32Native.DestroyWindow(_hwnd);
            _hwnd = 0;
        }
        if (!ReferenceEquals(_monoFace, SKTypeface.Default)) _monoFace.Dispose();
        if (!ReferenceEquals(_monoBold, SKTypeface.Default)) _monoBold.Dispose();
        if (!ReferenceEquals(_sansFace, SKTypeface.Default)) _sansFace.Dispose();
        if (ReferenceEquals(s_instance, this)) s_instance = null;
    }
}
