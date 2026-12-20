namespace AuraDesk.Shared.Paths;

public static class AppPaths
{
    public static string RootDir { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AuraDesk");

    public static string ConfigPath => Path.Combine(RootDir, "config.json");
    public static string TempConfigPath => Path.Combine(RootDir, "config.tmp");
    public static string LibraryDir => Path.Combine(RootDir, "Library");
    public static string CacheDir => Path.Combine(RootDir, "Cache");
    public static string LogsDir => Path.Combine(RootDir, "Logs");
    public static string WebViewLiveWorkerDir => Path.Combine(RootDir, "WebViewData", "LiveWorker");

    public static void EnsureDirectories()
    {
        Directory.CreateDirectory(RootDir);
        Directory.CreateDirectory(LibraryDir);
        Directory.CreateDirectory(CacheDir);
        Directory.CreateDirectory(LogsDir);
        Directory.CreateDirectory(WebViewLiveWorkerDir);
    }

    public static string GetPosterCachePath(string wallpaperId)
    {
        Span<char> clean = stackalloc char[Math.Min(wallpaperId.Length, 64)];
        int idx = 0;
        foreach (char c in wallpaperId)
        {
            if (char.IsLetterOrDigit(c) || c is '-' or '_')
            {
                clean[idx++] = c;
                if (idx == clean.Length) break;
            }
        }
        string safeId = idx > 0 ? new string(clean[..idx]) : "default";
        return Path.Combine(CacheDir, $"{safeId}_poster.jpg");
    }

    public static bool IsSafeRelativeSubPath(string baseDirectory, string relativePath, out string resolvedFullPath)
    {
        resolvedFullPath = string.Empty;
        if (string.IsNullOrWhiteSpace(relativePath) || Path.IsPathRooted(relativePath))
            return false;

        string rootFull = Path.GetFullPath(baseDirectory);
        if (!rootFull.EndsWith(Path.DirectorySeparatorChar))
            rootFull += Path.DirectorySeparatorChar;

        string candidate = Path.GetFullPath(Path.Combine(rootFull, relativePath));
        if (!candidate.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase))
            return false;

        resolvedFullPath = candidate;
        return true;
    }
}