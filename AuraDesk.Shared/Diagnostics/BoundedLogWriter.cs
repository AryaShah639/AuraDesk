using System.Text;
using AuraDesk.Shared.Paths;

namespace AuraDesk.Shared.Diagnostics;

public sealed class BoundedLogWriter
{
    private const long MaxFileBytes = 1024 * 1024; // 1 MB per file (max 2 MB total)
    private readonly string _activeLogPath;
    private readonly string _archiveLogPath;
    private readonly Lock _sync = new();

    public BoundedLogWriter(string componentName)
    {
        AppPaths.EnsureDirectories();
        _activeLogPath = Path.Combine(AppPaths.LogsDir, $"{componentName}.log");
        _archiveLogPath = Path.Combine(AppPaths.LogsDir, $"{componentName}.1.log");
    }

    public void Info(string message) => Write("INFO", message);
    public void Warn(string message) => Write("WARN", message);
    public void Error(string message, Exception? ex = null) =>
        Write("ERR ", ex is null ? message : $"{message} | {ex.GetType().Name}: {ex.Message}");

    private void Write(string level, string message)
    {
        try
        {
            lock (_sync)
            {
                var fi = new FileInfo(_activeLogPath);
                if (fi.Exists && fi.Length >= MaxFileBytes)
                {
                    File.Move(_activeLogPath, _archiveLogPath, overwrite: true);
                }

                string line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{level}] {message}{Environment.NewLine}";
                File.AppendAllText(_activeLogPath, line, Encoding.UTF8);
            }
        }
        catch
        {
            // Never allow logging IO contention to crash an always-on daemon.
        }
    }
}