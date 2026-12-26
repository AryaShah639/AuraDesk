using System.Text.Json.Serialization;

namespace AuraDesk.Shared.Models;

public enum WallpaperKind : byte
{
    StaticImage = 0,
    Video = 1,
    Gif = 2,
    Web = 3
}

public enum WallpaperFitMode : byte
{
    Cover = 0,
    Contain = 1,
    Fill = 2
}

public enum MultiMonitorMode : byte
{
    PerMonitor = 0,
    Clone = 1,
    Span = 2
}

public enum PowerOverrideMode : byte
{
    Automatic = 0,
    ForceBatteryStill = 1,
    ForcePaused = 2
}

public enum BatteryMotionPolicy : byte
{
    EcoStillOnBattery = 0,
    PlayUntilBatterySaver = 1,
    AlwaysPlayLive = 2
}

public enum DesktopHudAnchor : byte
{
    BottomLeft = 0,
    BottomCenter = 1,
    BottomRight = 2,
    TopLeft = 3,
    TopCenter = 4,
    TopRight = 5
}

public enum WallpaperPropertyKind : byte
{
    Slider = 0,
    Color = 1,
    Checkbox = 2,
    Dropdown = 3,
    Text = 4
}

public sealed class WallpaperPropertyDef
{
    public string Key { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public WallpaperPropertyKind Kind { get; set; } = WallpaperPropertyKind.Slider;
    public string Value { get; set; } = string.Empty;
    public string DefaultValue { get; set; } = string.Empty;
    public double? Min { get; set; } = null;
    public double? Max { get; set; } = null;
    public double? Step { get; set; } = null;
    public string[]? Options { get; set; } = null;
}

public sealed class WallpaperItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Title { get; set; } = "Untitled Wallpaper";
    public string Author { get; set; } = "Local";
    public string FolderPath { get; set; } = string.Empty;
    public string EntryFile { get; set; } = string.Empty;
    public WallpaperKind Kind { get; set; } = WallpaperKind.StaticImage;
    public WallpaperFitMode FitMode { get; set; } = WallpaperFitMode.Cover;

    public int BrightnessPercent { get; set; } = 100;
    public int ContrastPercent { get; set; } = 100;
    public int SaturationPercent { get; set; } = 100;
    public int DimOverlayPercent { get; set; } = 0;
    public bool SuppressDesktopClock { get; set; } = false;

    public string? CustomPosterPath { get; set; } = null;
    public double AnchorLuminance { get; set; } = 0.25;

    public bool AllowExternalNetwork { get; set; } = false;
    public bool IsInteractive { get; set; } = false;
    public bool EnableAcAudio { get; set; } = false;
    public float AcVolume { get; set; } = 0.5f;
    public int TargetFps { get; set; } = 30;
    public bool IsFavorite { get; set; } = false;
    public bool IsLaptopOptimized { get; set; } = false;
    public bool HasPreservedAudio { get; set; } = false;

    public Dictionary<string, WallpaperPropertyDef> Properties { get; set; } = new();

    [JsonIgnore]
    public bool SupportsVideoAudio => Kind == WallpaperKind.Video && (!IsLaptopOptimized || HasPreservedAudio);

    [JsonIgnore]
    public string WebSceneTypeLabel =>
        IsInteractive
            ? "Interactive Scene"
            : (Title.Contains("Clock", StringComparison.OrdinalIgnoreCase) ? "Live Clock" : "Live Scene");
}
