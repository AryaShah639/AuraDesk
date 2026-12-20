namespace AuraDesk.Shared.Models;

public sealed class AppConfig
{
    public int SchemaVersion { get; set; } = 2;
    public MultiMonitorMode MonitorLayout { get; set; } = MultiMonitorMode.PerMonitor;
    public PowerOverrideMode PowerMode { get; set; } = PowerOverrideMode.Automatic;
    public string? DefaultWallpaperId { get; set; }
    public Dictionary<string, string> MonitorAssignments { get; set; } = new();

    public int DefaultAcFpsCap { get; set; } = 30;
    public int OcclusionKillMinutes { get; set; } = 5;

    public bool ShowBatteryClockOverlay { get; set; } = true;
    public bool ShowBatteryPillOverlay { get; set; } = true;
    public bool ShowNowPlayingOverlay { get; set; }
    public bool EnableOledOrbitShift { get; set; } = true;

    public bool EnableStandbyFocusHub { get; set; } = true;
    public int FocusHubIdleMinutes { get; set; } = 10;

    public string? SavedOsWallpaperPath { get; set; }
    public List<WallpaperItem> Wallpapers { get; set; } = [];
}