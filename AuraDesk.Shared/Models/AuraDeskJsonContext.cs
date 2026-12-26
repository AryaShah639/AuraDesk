using System.Text.Json.Serialization;
using AuraDesk.Shared.Import;

namespace AuraDesk.Shared.Models;

[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNameCaseInsensitive = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(AppConfig))]
[JsonSerializable(typeof(WallpaperItem))]
[JsonSerializable(typeof(WallpaperFitMode))]
[JsonSerializable(typeof(WallpaperPropertyDef))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(NativeAuraManifest))]
[JsonSerializable(typeof(LivelyInfoDto))]
[JsonSerializable(typeof(WallpaperEngineProjectDto))]
[JsonSerializable(typeof(Dictionary<string, string>))]
public partial class AuraDeskJsonContext : JsonSerializerContext
{
}

[JsonSourceGenerationOptions(
    WriteIndented = false,
    PropertyNameCaseInsensitive = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(PipeEnvelope))]
[JsonSerializable(typeof(DesktopHudState))]
[JsonSerializable(typeof(WallpaperItem))]
[JsonSerializable(typeof(WallpaperFitMode))]
[JsonSerializable(typeof(WallpaperPropertyDef))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(Dictionary<string, string>))]
public partial class AuraDeskPipeJsonContext : JsonSerializerContext
{
}
