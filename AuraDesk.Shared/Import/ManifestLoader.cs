using System.Globalization;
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
    public bool SuppressDesktopClock { get; set; }
    public bool? IsInteractive { get; set; }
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
    private static readonly string[] InteractiveTokens =
    [
        "auraCursorListener",
        "pointermove",
        "mousemove",
        "onmousemove",
        "onpointermove"
    ];

    public static WallpaperItem? TryLoadFromDirectory(string directoryPath, bool allowInferredSingleEntry = false)
    {
        if (!Directory.Exists(directoryPath)) return null;

        WallpaperItem? item = null;
        bool? explicitInteractive = null;

        string auraManifest = Path.Combine(directoryPath, "auradesk.json");
        if (File.Exists(auraManifest))
        {
            try
            {
                using FileStream fs = File.OpenRead(auraManifest);
                var dto = JsonSerializer.Deserialize(fs, AuraDeskJsonContext.Default.NativeAuraManifest);
                if (dto?.EntryFile is not null && AppPaths.IsSafeRelativeSubPath(directoryPath, dto.EntryFile, out string entryFull) && File.Exists(entryFull))
                {
                    item = BuildItem(directoryPath, dto.Title, dto.Author, dto.EntryFile, dto.PosterFile, dto.AllowExternalNetwork, dto.TargetFps ?? 30);
                    item.SuppressDesktopClock = dto.SuppressDesktopClock;
                    explicitInteractive = dto.IsInteractive;
                }
            }
            catch { }
        }

        if (item is null)
        {
            string livelyManifest = Path.Combine(directoryPath, "LivelyInfo.json");
            if (File.Exists(livelyManifest))
            {
                try
                {
                    using FileStream fs = File.OpenRead(livelyManifest);
                    var dto = JsonSerializer.Deserialize(fs, AuraDeskJsonContext.Default.LivelyInfoDto);
                    if (dto?.FileName is not null && AppPaths.IsSafeRelativeSubPath(directoryPath, dto.FileName, out string entryFull) && File.Exists(entryFull))
                        item = BuildItem(directoryPath, dto.Title, dto.Author, dto.FileName, dto.Thumbnail, false, 30);
                }
                catch { }
            }
        }

        string weManifest = Path.Combine(directoryPath, "project.json");
        if (item is null && File.Exists(weManifest))
        {
            try
            {
                using FileStream fs = File.OpenRead(weManifest);
                var dto = JsonSerializer.Deserialize(fs, AuraDeskJsonContext.Default.WallpaperEngineProjectDto);
                if (dto?.File is not null && AppPaths.IsSafeRelativeSubPath(directoryPath, dto.File, out string entryFull) && File.Exists(entryFull))
                {
                    if (!string.Equals(dto.Type, "scene", StringComparison.OrdinalIgnoreCase))
                        item = BuildItem(directoryPath, dto.Title, "Workshop", dto.File, dto.Preview, false, 30);
                }
            }
            catch { }
        }

        if (item is null && allowInferredSingleEntry)
        {
            string indexHtml = Path.Combine(directoryPath, "index.html");
            if (File.Exists(indexHtml))
            {
                item = BuildItem(directoryPath, Path.GetFileName(directoryPath), "Local", "index.html", FindConventionalPoster(directoryPath), false, 30);
            }
            else
            {
                string? singleHtml = Directory.EnumerateFiles(directoryPath, "*.html", SearchOption.TopDirectoryOnly).FirstOrDefault();
                if (singleHtml is not null)
                    item = BuildItem(directoryPath, Path.GetFileNameWithoutExtension(singleHtml), "Local", Path.GetFileName(singleHtml), FindConventionalPoster(directoryPath), false, 30);
            }
        }

        if (item is not null)
        {
            if (item.Kind == WallpaperKind.Web)
                item.IsInteractive = explicitInteractive ?? DetectWebInteractivity(directoryPath, item.EntryFile);

            LoadCustomPropertiesSchema(directoryPath, item);
        }

        return item;
    }

    public static bool DetectWebInteractivity(string directoryPath, string entryRelative)
    {
        try
        {
            if (AppPaths.IsSafeRelativeSubPath(directoryPath, entryRelative, out string entryFull) &&
                File.Exists(entryFull) &&
                FileContainsInteractiveToken(entryFull))
            {
                return true;
            }

            foreach (string jsFile in Directory.EnumerateFiles(directoryPath, "*.js", SearchOption.AllDirectories).Take(8))
            {
                if (FileContainsInteractiveToken(jsFile))
                    return true;
            }
        }
        catch { }
        return false;
    }

    private static bool FileContainsInteractiveToken(string path)
    {
        FileInfo fi = new(path);
        if (!fi.Exists || fi.Length <= 0 || fi.Length > 512 * 1024)
            return false;

        string text = File.ReadAllText(path);
        foreach (string token in InteractiveTokens)
        {
            if (text.Contains(token, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public static void LoadCustomPropertiesSchema(string directoryPath, WallpaperItem item)
    {
        string propPath = Path.Combine(directoryPath, "Properties.json");
        if (!File.Exists(propPath))
            propPath = Path.Combine(directoryPath, "LivelyProperties.json");

        if (File.Exists(propPath))
        {
            try
            {
                using FileStream fs = File.OpenRead(propPath);
                using JsonDocument doc = JsonDocument.Parse(fs);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                    ParsePropertiesObject(doc.RootElement, item);
            }
            catch { }
            return;
        }

        string weManifest = Path.Combine(directoryPath, "project.json");
        if (File.Exists(weManifest))
        {
            try
            {
                using FileStream fs = File.OpenRead(weManifest);
                using JsonDocument doc = JsonDocument.Parse(fs);
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("general", out JsonElement genEl) &&
                    genEl.ValueKind == JsonValueKind.Object &&
                    genEl.TryGetProperty("properties", out JsonElement propsEl) &&
                    propsEl.ValueKind == JsonValueKind.Object)
                {
                    ParsePropertiesObject(propsEl, item);
                }
            }
            catch { }
        }
    }

    private static void ParsePropertiesObject(JsonElement propsRoot, WallpaperItem item)
    {
        foreach (JsonProperty prop in propsRoot.EnumerateObject())
        {
            if (string.Equals(prop.Name, "schemecolor", StringComparison.OrdinalIgnoreCase)) continue;
            if (prop.Value.ValueKind != JsonValueKind.Object) continue;

            JsonElement obj = prop.Value;
            string typeStr = obj.TryGetProperty("type", out var tEl) && tEl.ValueKind == JsonValueKind.String
                ? tEl.GetString() ?? "slider" : "slider";

            WallpaperPropertyKind kind = typeStr.ToLowerInvariant() switch
            {
                "color" => WallpaperPropertyKind.Color,
                "checkbox" or "bool" => WallpaperPropertyKind.Checkbox,
                "dropdown" or "folderdropdown" or "combo" => WallpaperPropertyKind.Dropdown,
                "textbox" or "text" or "textinput" => WallpaperPropertyKind.Text,
                _ => WallpaperPropertyKind.Slider
            };

            string label = obj.TryGetProperty("text", out var lblEl) && lblEl.ValueKind == JsonValueKind.String
                ? StripHtmlTags(lblEl.GetString() ?? prop.Name) : prop.Name;

            string[]? options = ExtractDropdownOptions(obj);
            string valStr = ExtractInitialValueString(obj, kind, options);
            string existingVal = item.Properties.TryGetValue(prop.Name, out WallpaperPropertyDef? prev) && !string.IsNullOrEmpty(prev.Value)
                ? prev.Value : valStr;

            item.Properties[prop.Name] = new WallpaperPropertyDef
            {
                Key = prop.Name,
                Label = string.IsNullOrWhiteSpace(label) ? prop.Name : label,
                Kind = kind,
                Value = existingVal,
                DefaultValue = valStr,
                Min = obj.TryGetProperty("min", out var minEl) && minEl.ValueKind == JsonValueKind.Number ? minEl.GetDouble() : null,
                Max = obj.TryGetProperty("max", out var maxEl) && maxEl.ValueKind == JsonValueKind.Number ? maxEl.GetDouble() : null,
                Step = obj.TryGetProperty("step", out var stEl) && stEl.ValueKind == JsonValueKind.Number ? stEl.GetDouble() : null,
                Options = options
            };
        }
    }

    private static string[]? ExtractDropdownOptions(JsonElement obj)
    {
        JsonElement arrEl = default;
        bool found = (obj.TryGetProperty("options", out arrEl) && arrEl.ValueKind == JsonValueKind.Array)
                  || (obj.TryGetProperty("items", out arrEl) && arrEl.ValueKind == JsonValueKind.Array);
        if (!found) return null;

        List<string> list = [];
        foreach (JsonElement el in arrEl.EnumerateArray())
        {
            if (el.ValueKind == JsonValueKind.String)
            {
                string? s = el.GetString();
                if (!string.IsNullOrWhiteSpace(s)) list.Add(s);
            }
            else if (el.ValueKind == JsonValueKind.Object)
            {
                string? v = el.TryGetProperty("value", out var vProp) && vProp.ValueKind is JsonValueKind.String or JsonValueKind.Number
                    ? (vProp.ValueKind == JsonValueKind.String ? vProp.GetString() : vProp.GetDouble().ToString(CultureInfo.InvariantCulture))
                    : (el.TryGetProperty("label", out var lProp) && lProp.ValueKind == JsonValueKind.String ? lProp.GetString() : null);
                if (!string.IsNullOrWhiteSpace(v)) list.Add(v);
            }
        }
        return list.Count > 0 ? list.ToArray() : null;
    }

    private static string ExtractInitialValueString(JsonElement obj, WallpaperPropertyKind kind, string[]? options)
    {
        if (!obj.TryGetProperty("value", out var vEl))
            return options is { Length: > 0 } ? options[0] : string.Empty;

        if (kind == WallpaperPropertyKind.Color && vEl.ValueKind == JsonValueKind.String)
        {
            string rawColor = (vEl.GetString() ?? string.Empty).Trim();
            if (!rawColor.StartsWith('#') && rawColor.Contains(' '))
            {
                string[] parts = rawColor.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 3 &&
                    double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double r) &&
                    double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double g) &&
                    double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double b))
                {
                    byte rb = (byte)Math.Clamp((int)Math.Round(r <= 1.0 ? r * 255.0 : r), 0, 255);
                    byte gb = (byte)Math.Clamp((int)Math.Round(g <= 1.0 ? g * 255.0 : g), 0, 255);
                    byte bb = (byte)Math.Clamp((int)Math.Round(b <= 1.0 ? b * 255.0 : b), 0, 255);
                    return $"#{rb:X2}{gb:X2}{bb:X2}";
                }
            }
            return rawColor;
        }

        if (kind == WallpaperPropertyKind.Dropdown && vEl.ValueKind == JsonValueKind.Number && options is { Length: > 0 })
        {
            int idx = (int)Math.Round(vEl.GetDouble());
            if (idx >= 0 && idx < options.Length)
                return options[idx];
        }

        return vEl.ValueKind switch
        {
            JsonValueKind.Number => vEl.GetDouble().ToString(CultureInfo.InvariantCulture),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            JsonValueKind.String => vEl.GetString() ?? string.Empty,
            _ => options is { Length: > 0 } ? options[0] : string.Empty
        };
    }

    private static string StripHtmlTags(string input)
    {
        if (!input.Contains('<')) return input;
        Span<char> buf = input.Length <= 256 ? stackalloc char[input.Length] : new char[input.Length];
        int pos = 0;
        bool inTag = false;
        foreach (char ch in input)
        {
            if (ch == '<') { inTag = true; continue; }
            if (ch == '>') { inTag = false; continue; }
            if (!inTag) buf[pos++] = ch;
        }
        return new string(buf[..pos]).Trim();
    }

    private static string? FindConventionalPoster(string directoryPath)
    {
        foreach (string candidate in new[] { "poster.png", "poster.jpg", "preview.jpg", "preview.png", "thumbnail.jpg", "thumbnail.png" })
        {
            if (File.Exists(Path.Combine(directoryPath, candidate))) return candidate;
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
        string folder, string? title, string? author,
        string entryRelative, string? posterRelative, bool allowNet, int fps)
    {
        string? validPoster = null;
        if (!string.IsNullOrWhiteSpace(posterRelative) &&
            AppPaths.IsSafeRelativeSubPath(folder, posterRelative, out string posterFull) &&
            File.Exists(posterFull))
        {
            validPoster = posterFull;
        }

        string resolvedTitle = string.IsNullOrWhiteSpace(title) ? Path.GetFileName(folder) : title;
        return new WallpaperItem
        {
            Title = resolvedTitle,
            Author = string.IsNullOrWhiteSpace(author) ? "Local" : author,
            FolderPath = Path.GetFullPath(folder),
            EntryFile = entryRelative,
            Kind = InferKindFromExtension(entryRelative),
            SuppressDesktopClock = resolvedTitle.Contains("Clock", StringComparison.OrdinalIgnoreCase),
            CustomPosterPath = validPoster,
            AllowExternalNetwork = allowNet,
            TargetFps = fps is 60 ? 60 : 30
        };
    }
}
