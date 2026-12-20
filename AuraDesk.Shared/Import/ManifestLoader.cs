using System.Text.Json;
using AuraDesk.Shared.Models;
using AuraDesk.Shared.Paths;

namespace AuraDesk.Shared.Import;

public sealed class NativeAuraManifest
{
    public string? Title { get; set; }
    public string? Author { get; set; }
    public string? EntryFile { get; set; }
    public string? PosterFile { get; set; }
    public bool AllowExternalNetwork { get; set; }
    public int? TargetFps { get; set; }
}

public sealed class LivelyInfoDto
{
    public string? Title { get; set; }
    public string? Author { get; set; }
    public string? FileName { get; set; }
    public string? Thumbnail { get; set; }
}

public sealed class WallpaperEngineProjectDto
{
    public string? Title { get; set; }
    public string? File { get; set; }
    public string? Type { get; set; }
    public string? Preview { get; set; }
}

public static class ManifestLoader
{
    public static WallpaperItem? TryLoadFromDirectory(string directoryPath)
    {
        if (!Directory.Exists(directoryPath)) return null;

        string auraManifest = Path.Combine(directoryPath, "auradesk.json");
        if (File.Exists(auraManifest))
        {
            using FileStream fs = File.OpenRead(auraManifest);
            var dto = JsonSerializer.Deserialize(fs, AuraDeskJsonContext.Default.NativeAuraManifest);
            if (dto?.EntryFile is not null && AppPaths.IsSafeRelativeSubPath(directoryPath, dto.EntryFile, out string entryFull) && File.Exists(entryFull))
            {
                return BuildItem(directoryPath, dto.Title, dto.Author, dto.EntryFile, dto.PosterFile, dto.AllowExternalNetwork, dto.TargetFps ?? 30);
            }
        }

        string livelyManifest = Path.Combine(directoryPath, "LivelyInfo.json");
        if (File.Exists(livelyManifest))
        {
            using FileStream fs = File.OpenRead(livelyManifest);
            var dto = JsonSerializer.Deserialize(fs, AuraDeskJsonContext.Default.LivelyInfoDto);
            if (dto?.FileName is not null && AppPaths.IsSafeRelativeSubPath(directoryPath, dto.FileName, out string entryFull) && File.Exists(entryFull))
            {
                return BuildItem(directoryPath, dto.Title, dto.Author, dto.FileName, dto.Thumbnail, false, 30);
            }
        }

        string weManifest = Path.Combine(directoryPath, "project.json");
        if (File.Exists(weManifest))
        {
            using FileStream fs = File.OpenRead(weManifest);
            var dto = JsonSerializer.Deserialize(fs, AuraDeskJsonContext.Default.WallpaperEngineProjectDto);
            if (dto?.File is not null && AppPaths.IsSafeRelativeSubPath(directoryPath, dto.File, out string entryFull) && File.Exists(entryFull))
            {
                // Skip proprietary compiled WE .pkg scenes; support standard web & video packages
                if (!string.Equals(dto.Type, "scene", StringComparison.OrdinalIgnoreCase))
                {
                    return BuildItem(directoryPath, dto.Title, "Workshop", dto.File, dto.Preview, false, 30);
                }
            }
        }

        return null;
    }

    public static WallpaperKind InferKindFromExtension(string filePath) =>
        Path.GetExtension(filePath).ToLowerInvariant() switch
        {
            ".mp4" or ".webm" or ".mkv" or ".mov" => WallpaperKind.Video,
            ".gif" => WallpaperKind.Gif,
            ".html" or ".htm" => WallpaperKind.Web,
            _ => WallpaperKind.StaticImage
        };

    private static WallpaperItem BuildItem(
        string folder,
        string? title,
        string? author,
        string entryRelative,
        string? posterRelative,
        bool allowNet,
        int fps)
    {
        string? validPoster = null;
        if (!string.IsNullOrWhiteSpace(posterRelative) &&
            AppPaths.IsSafeRelativeSubPath(folder, posterRelative, out string posterFull) &&
            File.Exists(posterFull))
        {
            validPoster = posterFull;
        }

        return new WallpaperItem
        {
            Title = string.IsNullOrWhiteSpace(title) ? Path.GetFileName(folder) : title,
            Author = string.IsNullOrWhiteSpace(author) ? "Local" : author,
            FolderPath = Path.GetFullPath(folder),
            EntryFile = entryRelative,
            Kind = InferKindFromExtension(entryRelative),
            CustomPosterPath = validPoster,
            AllowExternalNetwork = allowNet,
            TargetFps = fps is 60 ? 60 : 30
        };
    }
}