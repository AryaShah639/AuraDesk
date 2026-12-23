using System.Diagnostics;
using System.IO;
using System.Text.Json;
using AuraDesk.Shared.Import;
using AuraDesk.Shared.Ipc;
using AuraDesk.Shared.Models;
using AuraDesk.Shared.Paths;

namespace AuraDesk.Manager.Services;

public sealed class LibraryManagerService : IDisposable
{
    private const int MaxPackageFileCount = 400;
    private static readonly int[] DeleteBackoffMs = [25, 50, 100, 200, 350];
    private readonly ReloadSignal _reloadSignal = new();

    public AppConfig Config { get; private set; }

    public LibraryManagerService()
    {
        AppPaths.EnsureDirectories();
        Config = ConfigStore.LoadOrDefault();
    }

    public void ReloadFromDisk() => Config = ConfigStore.LoadOrDefault();

    public WallpaperItem? GetWallpaperById(string? wallpaperId)
    {
        if (string.IsNullOrWhiteSpace(wallpaperId)) return null;
        return Config.Wallpapers.FirstOrDefault(w => string.Equals(w.Id, wallpaperId, StringComparison.OrdinalIgnoreCase));
    }

    public WallpaperItem? MutateWallpaper(string wallpaperId, Action<WallpaperItem> mutator, bool persistAndNotify = true)
    {
        WallpaperItem? live = GetWallpaperById(wallpaperId);
        if (live is null)
        {
            ReloadFromDisk();
            live = GetWallpaperById(wallpaperId);
            if (live is null) return null;
        }

        mutator(live);
        if (persistAndNotify)
            SaveSettingsAndNotify();
        return live;
    }

    public async Task<long> ActivateWallpaperAsync(string wallpaperId, string? specificMonitor = null)
    {
        Stopwatch sw = Stopwatch.StartNew();

        if (!string.IsNullOrWhiteSpace(specificMonitor) && Config.MonitorLayout == MultiMonitorMode.PerMonitor)
            Config.MonitorAssignments[specificMonitor] = wallpaperId;
        else
            Config.DefaultWallpaperId = wallpaperId;

        ConfigStore.SaveAtomic(Config);
        _reloadSignal.Pulse();

        try
        {
            await ControlPipeChannel.SendOnceAsync(
                ControlPipeNames.ManagerToCore,
                new PipeEnvelope { Command = PipeCommandKind.ConfigureMonitorSurface, WallpaperId = wallpaperId },
                connectTimeoutMs: 120).ConfigureAwait(false);
        }
        catch
        {
            // Core daemon picks up ReloadSignal automatically if pipe is busy
        }

        sw.Stop();
        return sw.ElapsedMilliseconds;
    }

    public void SaveSettingsAndNotify()
    {
        ConfigStore.SaveAtomic(Config);
        _reloadSignal.Pulse();
        _ = Task.Run(async () =>
        {
            try
            {
                await ControlPipeChannel.SendOnceAsync(
                    ControlPipeNames.ManagerToCore,
                    new PipeEnvelope { Command = PipeCommandKind.ConfigureMonitorSurface },
                    connectTimeoutMs: 120).ConfigureAwait(false);
            }
            catch { }
        });
    }

    public async Task<WallpaperItem> ImportMediaFileAsync(string sourceFilePath)
    {
        string ext = Path.GetExtension(sourceFilePath);
        string id = Guid.NewGuid().ToString("N")[..12];
        string itemDir = Path.Combine(AppPaths.LibraryDir, $"wp_{id}");
        Directory.CreateDirectory(itemDir);

        string entryName = $"media{ext.ToLowerInvariant()}";
        string destFile = Path.Combine(itemDir, entryName);
        File.Copy(sourceFilePath, destFile, overwrite: true);

        WallpaperItem item = new()
        {
            Id = id,
            Title = Path.GetFileNameWithoutExtension(sourceFilePath),
            Author = "Imported",
            FolderPath = itemDir,
            EntryFile = entryName,
            Kind = ManifestLoader.InferKindFromExtension(entryName),
            TargetFps = Config.DefaultAcFpsCap
        };

        _ = await ThumbnailService.EnsurePosterCachedAsync(item).ConfigureAwait(false);
        Config.Wallpapers.Add(item);
        Config.DefaultWallpaperId ??= item.Id;
        SaveSettingsAndNotify();
        return item;
    }

    public async Task<WallpaperItem?> ImportStandaloneHtmlFileAsync(string htmlFilePath)
    {
        if (!File.Exists(htmlFilePath)) return null;
        string? parentDir = Path.GetDirectoryName(htmlFilePath);

        if (parentDir is not null && IsDedicatedSmallPackageFolder(parentDir))
        {
            WallpaperItem? asPkg = await ImportPackageDirectoryAsync(parentDir).ConfigureAwait(false);
            if (asPkg is not null) return asPkg;
        }

        string id = Guid.NewGuid().ToString("N")[..12];
        string destDir = Path.Combine(AppPaths.LibraryDir, $"pkg_{id}");
        Directory.CreateDirectory(destDir);

        string title = Path.GetFileNameWithoutExtension(htmlFilePath);
        if (string.IsNullOrWhiteSpace(title) || string.Equals(title, "index", StringComparison.OrdinalIgnoreCase))
            title = "Custom Web Scene";

        File.Copy(htmlFilePath, Path.Combine(destDir, "index.html"), overwrite: true);
        NativeAuraManifest manifest = new()
        {
            Title = title,
            Author = "Imported",
            EntryFile = "index.html",
            TargetFps = Config.DefaultAcFpsCap
        };
        File.WriteAllText(
            Path.Combine(destDir, "auradesk.json"),
            JsonSerializer.Serialize(manifest, AuraDeskJsonContext.Default.NativeAuraManifest));

        WallpaperItem? loaded = ManifestLoader.TryLoadFromDirectory(destDir);
        if (loaded is null) return null;

        loaded.Id = id;
        loaded.FolderPath = destDir;
        _ = await ThumbnailService.EnsurePosterCachedAsync(loaded).ConfigureAwait(false);

        Config.Wallpapers.Add(loaded);
        Config.DefaultWallpaperId ??= loaded.Id;
        SaveSettingsAndNotify();
        return loaded;
    }

    public async Task<WallpaperItem?> ImportPackageDirectoryAsync(string packageFolder, bool allowSingleHtmlFallback = false)
    {
        if (!Directory.Exists(packageFolder) || IsUserShellRootFolder(packageFolder)) return null;
        if (Directory.EnumerateFiles(packageFolder, "*", SearchOption.AllDirectories).Skip(MaxPackageFileCount).Any())
            return null;

        WallpaperItem? loaded = ManifestLoader.TryLoadFromDirectory(packageFolder, allowInferredSingleEntry: allowSingleHtmlFallback);
        if (loaded is null) return null;

        string id = Guid.NewGuid().ToString("N")[..12];
        string destDir = Path.Combine(AppPaths.LibraryDir, $"pkg_{id}");
        CopyDirectoryRecursive(packageFolder, destDir);

        loaded.Id = id;
        loaded.FolderPath = destDir;
        if (!string.IsNullOrWhiteSpace(loaded.CustomPosterPath))
        {
            string relPoster = Path.GetRelativePath(packageFolder, loaded.CustomPosterPath);
            if (AppPaths.IsSafeRelativeSubPath(destDir, relPoster, out string copiedPoster) && File.Exists(copiedPoster))
                loaded.CustomPosterPath = copiedPoster;
        }

        _ = await ThumbnailService.EnsurePosterCachedAsync(loaded).ConfigureAwait(false);

        Config.Wallpapers.Add(loaded);
        Config.DefaultWallpaperId ??= loaded.Id;
        SaveSettingsAndNotify();
        return loaded;
    }

    public async Task DeleteWallpaperZeroLockAsync(string wallpaperId, bool deleteLibraryFiles = true)
    {
        WallpaperItem? target = GetWallpaperById(wallpaperId);
        if (target is null) return;

        bool wasActive = string.Equals(Config.DefaultWallpaperId, wallpaperId, StringComparison.OrdinalIgnoreCase) ||
                         Config.MonitorAssignments.Values.Any(v => string.Equals(v, wallpaperId, StringComparison.OrdinalIgnoreCase));

        Config.Wallpapers.Remove(target);
        foreach (string key in Config.MonitorAssignments.Keys.ToArray())
        {
            if (string.Equals(Config.MonitorAssignments[key], wallpaperId, StringComparison.OrdinalIgnoreCase))
                Config.MonitorAssignments.Remove(key);
        }

        if (string.Equals(Config.DefaultWallpaperId, wallpaperId, StringComparison.OrdinalIgnoreCase))
            Config.DefaultWallpaperId = Config.Wallpapers.FirstOrDefault()?.Id;

        ConfigStore.SaveAtomic(Config);
        _reloadSignal.Pulse();

        if (wasActive)
        {
            try
            {
                await ControlPipeChannel.SendOnceAsync(
                    ControlPipeNames.ManagerToCore,
                    new PipeEnvelope { Command = PipeCommandKind.ConfigureMonitorSurface },
                    connectTimeoutMs: 200).ConfigureAwait(false);
            }
            catch { }
            await Task.Delay(120).ConfigureAwait(false);
        }

        string posterPath = AppPaths.GetPosterCachePath(wallpaperId);
        if (File.Exists(posterPath))
        {
            try { File.Delete(posterPath); } catch { }
        }

        if (deleteLibraryFiles &&
            !string.IsNullOrWhiteSpace(target.FolderPath) &&
            Directory.Exists(target.FolderPath) &&
            Path.GetFullPath(target.FolderPath).StartsWith(Path.GetFullPath(AppPaths.LibraryDir), StringComparison.OrdinalIgnoreCase))
        {
            for (int attempt = 0; attempt <= DeleteBackoffMs.Length; attempt++)
            {
                try
                {
                    Directory.Delete(target.FolderPath, recursive: true);
                    return;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    if (attempt == DeleteBackoffMs.Length) throw;
                    await Task.Delay(DeleteBackoffMs[attempt]).ConfigureAwait(false);
                }
            }
        }
    }

    private static bool IsDedicatedSmallPackageFolder(string dir)
    {
        if (IsUserShellRootFolder(dir)) return false;
        bool hasManifest = File.Exists(Path.Combine(dir, "auradesk.json"))
                        || File.Exists(Path.Combine(dir, "LivelyInfo.json"))
                        || File.Exists(Path.Combine(dir, "project.json"));
        if (!hasManifest) return false;
        return !Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Skip(80).Any();
    }

    private static bool IsUserShellRootFolder(string dir)
    {
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir));
        string profile = Path.TrimEndingDirectorySeparator(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        string downloads = Path.Combine(profile, "Downloads");
        string desktop = Path.TrimEndingDirectorySeparator(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
        string docs = Path.TrimEndingDirectorySeparator(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));
        string temp = Path.TrimEndingDirectorySeparator(Path.GetTempPath());

        return string.Equals(full, profile, StringComparison.OrdinalIgnoreCase)
            || string.Equals(full, downloads, StringComparison.OrdinalIgnoreCase)
            || string.Equals(full, desktop, StringComparison.OrdinalIgnoreCase)
            || string.Equals(full, docs, StringComparison.OrdinalIgnoreCase)
            || string.Equals(full, temp, StringComparison.OrdinalIgnoreCase)
            || Path.GetPathRoot(full)?.TrimEnd('\\', '/') == full.TrimEnd('\\', '/');
    }

    private static void CopyDirectoryRecursive(string srcDir, string dstDir)
    {
        Directory.CreateDirectory(dstDir);
        foreach (string file in Directory.GetFiles(srcDir))
            File.Copy(file, Path.Combine(dstDir, Path.GetFileName(file)), overwrite: true);
        foreach (string sub in Directory.GetDirectories(srcDir))
            CopyDirectoryRecursive(sub, Path.Combine(dstDir, Path.GetFileName(sub)));
    }

    public void Dispose() => _reloadSignal.Dispose();
}
