using System.Text.Json.Serialization;

namespace AuraDesk.Shared.Models;

public enum PipeCommandKind : byte
{
    Ping = 0,
    ConfigureMonitorSurface = 1,
    UpdatePropertyDelta = 2,
    SetOcclusionTier = 3,
    RegisterWorkerHwnd = 4,
    SimulationOverride = 6,
    ExitDaemon = 7
}

public enum OcclusionTier : byte
{
    Unoccluded = 0,
    SoftFreeze = 1,
    DeepSuspend = 2
}

public sealed class PipeEnvelope
{
    public PipeCommandKind Command { get; set; }
    public string? MonitorDeviceName { get; set; }
    public int RelX { get; set; }
    public int RelY { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public int SpanOffsetX { get; set; }
    public int SpanOffsetY { get; set; }
    public int SpanTotalWidth { get; set; }
    public int SpanTotalHeight { get; set; }
    public WallpaperItem? Wallpaper { get; set; }
    public string? WallpaperId { get; set; }
    public string? PropertyKey { get; set; }
    public string? PropertyValue { get; set; }
    public long HwndValue { get; set; }
    public long DefViewHwndValue { get; set; }
    public int BrowserProcessId { get; set; }
    public OcclusionTier Tier { get; set; }
    public string? SimFlag { get; set; }
}

public sealed record DesktopHudState(
    [property: JsonPropertyName("allow")] bool Allow,
    [property: JsonPropertyName("clock")] bool Clock,
    [property: JsonPropertyName("bat")] bool Battery,
    [property: JsonPropertyName("batPct")] int BatteryPercent,
    [property: JsonPropertyName("onBat")] bool OnBattery,
    [property: JsonPropertyName("media")] string Media,
    [property: JsonPropertyName("anchor")] string Anchor,
    [property: JsonPropertyName("use12h")] bool Use12Hour,
    [property: JsonPropertyName("scale")] int Scale,
    [property: JsonPropertyName("opacity")] int Opacity,
    [property: JsonPropertyName("lum")] double Luminance,
    [property: JsonPropertyName("dx")] float OffsetX,
    [property: JsonPropertyName("dy")] float OffsetY);
