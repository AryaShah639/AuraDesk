namespace AuraDesk.Shared.Paths;

public static class AppPaths
{
    public const string ProfileEnvVar = "AURADESK_PROFILE_DIR";

    public static string RootDir { get; } = ResolveRootDirectory();
    public static bool IsHermeticTestProfile { get; } =
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(ProfileEnvVar));

    public static string ConfigPath => Path.Combine(RootDir, "config.json");
    public static string TempConfigPath => Path.Combine(RootDir, "config.tmp");
    public static string LibraryDir => Path.Combine(RootDir, "Library");
    public static string CacheDir => Path.Combine(RootDir, "Cache");
    public static string WebHostCacheDir => Path.Combine(CacheDir, "WebHost");
    public static string LogsDir => Path.Combine(RootDir, "Logs");
    public static string WebViewLiveWorkerDir => Path.Combine(RootDir, "WebViewData", "LiveWorker");

    private static string ResolveRootDirectory()
    {
        string? envOverride = Environment.GetEnvironmentVariable(ProfileEnvVar);
        if (!string.IsNullOrWhiteSpace(envOverride))
            return Path.GetFullPath(envOverride);

        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AuraDesk");
    }

    public static void EnsureDirectories()
    {
        Directory.CreateDirectory(RootDir);
        Directory.CreateDirectory(LibraryDir);
        Directory.CreateDirectory(CacheDir);
        Directory.CreateDirectory(WebHostCacheDir);
        Directory.CreateDirectory(LogsDir);
        Directory.CreateDirectory(WebViewLiveWorkerDir);
    }

    public static string ResolveCoreDaemonExePath() =>
        ResolveExecutablePath("AuraDesk.Core.exe", "AuraDesk.Core", "net10.0-windows");

    public static string ResolveWebWorkerExePath() =>
        ResolveExecutablePath("AuraDesk.Worker.Web.exe", "AuraDesk.Worker.Web", "net10.0-windows");

    private static string ResolveExecutablePath(string exeFileName, string projectDirName, string tfm)
    {
        string sibling = Path.Combine(AppContext.BaseDirectory, exeFileName);
        if (File.Exists(sibling))
            return sibling;

        string cfg = AppContext.BaseDirectory.Contains("Release", StringComparison.OrdinalIgnoreCase)
            ? "Release"
            : "Debug";

        return Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..",
            projectDirName, "bin", cfg, tfm, exeFileName));
    }

    public static string SanitizeHostToken(string rawId)
    {
        Span<char> clean = stackalloc char[Math.Min(rawId.Length, 48)];
        int idx = 0;
        foreach (char c in rawId)
        {
            if (char.IsAsciiLetterOrDigit(c))
            {
                clean[idx++] = char.ToLowerInvariant(c);
                if (idx == clean.Length) break;
            }
        }
        return idx > 0 ? new string(clean[..idx]) : "default";
    }

    public static string GetPosterCachePath(string wallpaperId) =>
        Path.Combine(CacheDir, $"{SanitizeHostToken(wallpaperId)}_poster.jpg");

    public static bool IsSafeRelativeSubPath(string baseDirectory, string relativePath, out string resolvedFullPath)
    {
        resolvedFullPath = string.Empty;
        if (string.IsNullOrWhiteSpace(baseDirectory) || string.IsNullOrWhiteSpace(relativePath) || Path.IsPathRooted(relativePath))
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
