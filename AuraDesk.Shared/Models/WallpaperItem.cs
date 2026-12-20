namespace AuraDesk.Shared.Models;

public enum WallpaperKind : byte
{
    StaticImage = 0,
    Video = 1,
    Gif = 2,
    Web = 3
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
    public double? Min { get; set; }
    public double? Max { get; set; }
    public double? Step { get; set; }
    public string[]? Options { get; set; }
}

public sealed class WallpaperItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Title { get; set; } = "Untitled Wallpaper";
    public string Author { get; set; } = "Local";
    public string FolderPath { get; set; } = string.Empty;
    public string EntryFile { get; set; } = string.Empty;
    public WallpaperKind Kind { get; set; } = WallpaperKind.StaticImage;
    public string? CustomPosterPath { get; set; }
    public double AnchorLuminance { get; set; } = 0.25;
    public bool AllowExternalNetwork { get; set; }
    public bool EnableAcAudio { get; set; }
    public float AcVolume { get; set; } = 0.5f;
    public int TargetFps { get; set; } = 30;
    public Dictionary<string, WallpaperPropertyDef> Properties { get; set; } = new();
}