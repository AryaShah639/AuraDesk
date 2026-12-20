using System.Text.Json;
using AuraDesk.Shared.Models;
using AuraDesk.Shared.Paths;

namespace AuraDesk.Shared.Ipc;

public static class ConfigStore
{
    private static readonly int[] RetryDelaysMs = [20, 40, 80, 160, 320];

    public static AppConfig LoadOrDefault()
    {
        AppPaths.EnsureDirectories();
        if (!File.Exists(AppPaths.ConfigPath))
            return new AppConfig();

        for (int attempt = 0; attempt <= RetryDelaysMs.Length; attempt++)
        {
            try
            {
                using FileStream fs = new(
                    AppPaths.ConfigPath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);

                return JsonSerializer.Deserialize(fs, AuraDeskJsonContext.Default.AppConfig)
                       ?? new AppConfig();
            }
            catch (JsonException)
            {
                return new AppConfig();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt == RetryDelaysMs.Length) break;
                Thread.Sleep(RetryDelaysMs[attempt]);
            }
        }

        return new AppConfig();
    }

    public static void SaveAtomic(AppConfig config)
    {
        AppPaths.EnsureDirectories();

        for (int attempt = 0; attempt <= RetryDelaysMs.Length; attempt++)
        {
            try
            {
                using (FileStream tmpStream = new(
                    AppPaths.TempConfigPath,
                    FileMode.Create,
                    FileAccess.Write,
                    FileShare.None,
                    bufferSize: 4096,
                    FileOptions.WriteThrough))
                {
                    JsonSerializer.Serialize(tmpStream, config, AuraDeskJsonContext.Default.AppConfig);
                    tmpStream.Flush(flushToDisk: true);
                }

                File.Move(AppPaths.TempConfigPath, AppPaths.ConfigPath, overwrite: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt == RetryDelaysMs.Length) throw;
                Thread.Sleep(RetryDelaysMs[attempt]);
            }
        }
    }
}