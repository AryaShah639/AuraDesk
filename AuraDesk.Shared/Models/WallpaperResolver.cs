namespace AuraDesk.Shared.Models;

public static class WallpaperResolver
{
    public static WallpaperItem? ResolveDefault(AppConfig config) =>
        ResolveByIdOrFallback(config, config.DefaultWallpaperId);

    public static WallpaperItem? ResolveForMonitor(AppConfig config, string? deviceName)
    {
        string? targetId = null;
        if (config.MonitorLayout == MultiMonitorMode.PerMonitor &&
            !string.IsNullOrEmpty(deviceName) &&
            config.MonitorAssignments.TryGetValue(deviceName, out string? assignedId))
        {
            targetId = assignedId;
        }

        return ResolveByIdOrFallback(config, targetId ?? config.DefaultWallpaperId);
    }

    private static WallpaperItem? ResolveByIdOrFallback(AppConfig config, string? targetId)
    {
        if (!string.IsNullOrWhiteSpace(targetId))
        {
            foreach (WallpaperItem item in config.Wallpapers)
            {
                if (string.Equals(item.Id, targetId, StringComparison.OrdinalIgnoreCase))
                    return item;
            }
        }

        return config.Wallpapers.Count > 0 ? config.Wallpapers[0] : null;
    }
}
