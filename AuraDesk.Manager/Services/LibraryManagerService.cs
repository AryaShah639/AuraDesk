using System.Diagnostics;
using System.IO;
using AuraDesk.Shared.Import;
using AuraDesk.Shared.Ipc;
using AuraDesk.Shared.Models;
using AuraDesk.Shared.Paths;

namespace AuraDesk.Manager.Services;

public sealed class LibraryManagerService : IDisposable
{
    private static readonly int[] DeleteBackoffMs = [25, 50, 100, 200, 350];
    private readonly ReloadSignal _reloadSignal = new();

    public AppConfig Config { get; private set; }

    public LibraryManagerService()
    {
        AppPaths.EnsureDirectories();
        Config = ConfigStore.LoadOrDefault();
    }

    public void ReloadFromDisk() => Config = ConfigStore.LoadOrDefault();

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

    public async Task<WallpaperItem?> ImportPackageDirectoryAsync(string packageFolder)
    {
        WallpaperItem? loaded = ManifestLoader.TryLoadFromDirectory(packageFolder);
        if (loaded is null) return null;

        string id = Guid.NewGuid().ToString("N")[..12];
        string destDir = Path.Combine(AppPaths.LibraryDir, $"pkg_{id}");
        CopyDirectoryRecursive(packageFolder, destDir);

        loaded.Id = id;
        loaded.FolderPath = destDir;
        _ = await ThumbnailService.EnsurePosterCachedAsync(loaded).ConfigureAwait(false);

        Config.Wallpapers.Add(loaded);
        Config.DefaultWallpaperId ??= loaded.Id;
        SaveSettingsAndNotify();
        return loaded;
    }

    public async Task DeleteWallpaperZeroLockAsync(string wallpaperId, bool deleteLibraryFiles = true)
    {
        WallpaperItem? target = Config.Wallpapers.FirstOrDefault(w => string.Equals(w.Id, wallpaperId, StringComparison.OrdinalIgnoreCase));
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

        // 1. Switch Core & Worker.Web away FIRST so Chromium unmaps virtual host & closes <video> stream!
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
            catch
            {
            }
            await Task.Delay(120).ConfigureAwait(false);
        }

        // 2. Delete cached poster
        string posterPath = AppPaths.GetPosterCachePath(wallpaperId);
        if (File.Exists(posterPath))
        {
            try { File.Delete(posterPath); } catch { }
        }

        // 3. Delete folder inside %LocalAppData%\AuraDesk\Library with brief backoff while Chromium closes handle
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