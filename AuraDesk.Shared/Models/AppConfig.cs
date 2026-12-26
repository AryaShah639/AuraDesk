namespace AuraDesk.Shared.Models;

public sealed class AppConfig
{
    public const int HudScaleMin = 80;
    public const int HudScaleMax = 135;
    public const int HudOpacityMin = 50;
    public const int HudOpacityMax = 98;

    public int SchemaVersion { get; set; } = 3;
    public MultiMonitorMode MonitorLayout { get; set; } = MultiMonitorMode.Clone;
    public PowerOverrideMode PowerMode { get; set; } = PowerOverrideMode.Automatic;
    public BatteryMotionPolicy BatteryPolicy { get; set; } = BatteryMotionPolicy.EcoStillOnBattery;

    public long PreviewLiveUntilUtcTicks { get; set; }
    public long ForceFocusSessionUntilUtcTicks { get; set; }

    public string? DefaultWallpaperId { get; set; }
    public Dictionary<string, string> MonitorAssignments { get; set; } = new();

    public bool AutoOptimizeImportedVideos { get; set; } = true;
    public bool KeepVideoAudioOnOptimize { get; set; } = false;
    public int DefaultAcFpsCap { get; set; } = 30;
    public int OcclusionKillMinutes { get; set; } = 5;

    public bool ShowBatteryClockOverlay { get; set; } = true;
    public bool ShowBatteryPillOverlay { get; set; } = true;
    public bool ShowNowPlayingOverlay { get; set; } = true;
    public bool EnableOledOrbitShift { get; set; } = true;
    public DesktopHudAnchor HudAnchor { get; set; } = DesktopHudAnchor.BottomLeft;
    public bool Use12HourClock { get; set; }
    public int HudScalePercent { get; set; } = 100;
    public int HudOpacityPercent { get; set; } = 86;

    public bool EnableStandbyFocusHub { get; set; } = true;
    public int FocusHubIdleMinutes { get; set; } = 10;

    public string? SavedOsWallpaperPath { get; set; }
    public List<WallpaperItem> Wallpapers { get; set; } = [];
}
