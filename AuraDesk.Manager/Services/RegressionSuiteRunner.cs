#if DEBUG
using System.IO;
using System.IO.Compression;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using AuraDesk.Manager.ViewModels;
using AuraDesk.Shared.Import;
using AuraDesk.Shared.Ipc;
using AuraDesk.Shared.Models;
using AuraDesk.Shared.Paths;

namespace AuraDesk.Manager.Services;

internal static class RegressionSuiteRunner
{
    public static async Task RunAllStudioChecksAsync(MainWindow window)
    {
        string reportPath = Path.Combine(AppPaths.LogsDir, "studio_regression.txt");
        if (File.Exists(reportPath)) File.Delete(reportPath);

        string scratchRoot = Path.Combine(Path.GetTempPath(), $"auradesk_reg_{Guid.NewGuid():N}");
        Directory.CreateDirectory(scratchRoot);

        try
        {
            if (!AppPaths.IsHermeticTestProfile)
                throw new InvalidOperationException("Regression runner requires AURADESK_PROFILE_DIR isolation!");

            // 1. Bidirectional Color Studio (#HEX <-> HSL without Hue jump or low-saturation corruption)
            if (!PropertySchemaRenderer.TryParseHexColor("#3898FF", out Color cobalt))
                throw new InvalidOperationException("Failed parsing #3898FF.");
            var (ch, cs, _) = PropertySchemaRenderer.RgbToHsl(cobalt);
            Color nudgedCobalt = PropertySchemaRenderer.HslToRgb(ch, cs, 0.64);
            var (chAfter, _, _) = PropertySchemaRenderer.RgbToHsl(nudgedCobalt);
            if (Math.Abs(ch - chAfter) > 2.0)
                throw new InvalidOperationException($"Cobalt hue jumped from {ch:F1} to {chAfter:F1}!");

            if (!PropertySchemaRenderer.TryParseHexColor("#F3F1EA", out Color warmBone))
                throw new InvalidOperationException("Failed parsing #F3F1EA.");
            var (_, boneSat, _) = PropertySchemaRenderer.RgbToHsl(warmBone);
            if (boneSat > 0.35)
                throw new InvalidOperationException($"Warm Bone saturation unexpectedly high: {boneSat:F2}");

            // 2. ManifestLoader: Lively Dropdown Options + Wallpaper Engine project.json Normalized Colors
            string livelyDir = Path.Combine(scratchRoot, "lively_pkg");
            Directory.CreateDirectory(livelyDir);
            File.WriteAllText(Path.Combine(livelyDir, "LivelyInfo.json"), """{"Title":"Lively Grid","FileName":"index.html"}""");
            File.WriteAllText(Path.Combine(livelyDir, "LivelyProperties.json"), """
                {
                  "gridMode": { "type": "dropdown", "text": "Grid Mode", "value": 1, "items": ["Minimal", "Dense", "Ultra"] },
                  "accent": { "type": "color", "text": "Accent", "value": "#2AD88E" }
                }
                """);
            File.WriteAllText(Path.Combine(livelyDir, "index.html"), "<!DOCTYPE html><html><body></body></html>");

            WallpaperItem livelyLoaded = ManifestLoader.TryLoadFromDirectory(livelyDir)
                ?? throw new InvalidOperationException("Failed loading Lively package.");
            WallpaperPropertyDef ddProp = livelyLoaded.Properties["gridMode"];
            if (ddProp.Kind != WallpaperPropertyKind.Dropdown || ddProp.Options is not { Length: 3 } || ddProp.Value != "Dense" || ddProp.DefaultValue != "Dense")
                throw new InvalidOperationException($"Dropdown parse mismatch: Kind={ddProp.Kind}, Val={ddProp.Value}");

            string weDir = Path.Combine(scratchRoot, "we_pkg");
            Directory.CreateDirectory(weDir);
            File.WriteAllText(Path.Combine(weDir, "project.json"), """
                {
                  "title": "Workshop Nebula",
                  "file": "scene.html",
                  "type": "web",
                  "general": {
                    "properties": {
                      "tint": { "type": "color", "text": "Nebula Tint", "value": "0.0 0.5 1.0" }
                    }
                  }
                }
                """);
            File.WriteAllText(Path.Combine(weDir, "scene.html"), "<!DOCTYPE html><html><body></body></html>");

            WallpaperItem weLoaded = ManifestLoader.TryLoadFromDirectory(weDir)
                ?? throw new InvalidOperationException("Failed loading Wallpaper Engine package.");
            if (weLoaded.Properties["tint"].Value != "#0080FF")
                throw new InvalidOperationException($"WE float color conversion failed: {weLoaded.Properties["tint"].Value}");

            // 3. ReloadFromDisk VM Rebinding, ComboBox Rendering, Canonical Persist & Zero-Disk Drag
            WallpaperItem importedPkg = await window.Service.ImportPackageDirectoryAsync(livelyDir)
                ?? throw new InvalidOperationException("ImportPackageDirectoryAsync returned null.");
            WallpaperCardViewModel cardVm = new(importedPkg);
            window.Service.ReloadFromDisk();
            cardVm.RebindModel(window.Service.GetWallpaperById(importedPkg.Id)!);

            StackPanel testInspectorHost = new();
            await using PropertySchemaRenderer renderer = new(window.Service);
            renderer.PopulateInspectorControls(testInspectorHost, cardVm.Model);
            await Task.Delay(220);

            if (!HasLogicalComboBox(testInspectorHost))
                throw new InvalidOperationException("PropertySchemaRenderer did not render ComboBox for Dropdown property!");

            DateTime cfgBeforeDrag = File.GetLastWriteTimeUtc(AppPaths.ConfigPath);
            for (int i = 0; i < 60; i++)
            {
                renderer.StreamLiveDeltaWithoutDiskWrite(importedPkg.Id, "accent", $"#3898{i:X2}");
                await Task.Delay(8);
            }
            DateTime cfgDuringDrag = File.GetLastWriteTimeUtc(AppPaths.ConfigPath);
            if (cfgBeforeDrag != cfgDuringDrag)
                throw new InvalidOperationException("Disk config.json was written during live 60Hz property drag!");

            _ = window.Service.MutateWallpaper(importedPkg.Id, w =>
            {
                w.TargetFps = 60;
                w.DimOverlayPercent = 35;
                w.BrightnessPercent = 115;
                w.Properties["gridMode"].Value = "Ultra";
                w.Properties["accent"].Value = "#3898FF";
            });

            AppConfig diskCfg = ConfigStore.LoadOrDefault();
            WallpaperItem persisted = diskCfg.Wallpapers.First(w => w.Id == importedPkg.Id);
            if (persisted.TargetFps != 60 || persisted.DimOverlayPercent != 35 || persisted.BrightnessPercent != 115 || persisted.Properties["gridMode"].Value != "Ultra")
                throw new InvalidOperationException("Canonical MutateWallpaper edits failed to persist to disk!");

            // 4. Standalone .html Import Safety (Never copies unrelated sibling files in large/messy parent folders)
            string messyDownloads = Path.Combine(scratchRoot, "SimulatedDownloads");
            Directory.CreateDirectory(messyDownloads);
            File.WriteAllText(Path.Combine(messyDownloads, "auradesk.json"), """{"title":"Decoy","entryFile":"standalone.html"}""");
            File.WriteAllText(Path.Combine(messyDownloads, "standalone.html"), "<!DOCTYPE html><html><body>Shader</body></html>");
            File.WriteAllBytes(Path.Combine(messyDownloads, "unrelated_iso.bin"), new byte[1024]);
            for (int d = 0; d < 85; d++)
                File.WriteAllText(Path.Combine(messyDownloads, $"junk_{d}.txt"), "x");

            WallpaperItem htmlImported = await window.Service.ImportStandaloneHtmlFileAsync(Path.Combine(messyDownloads, "standalone.html"))
                ?? throw new InvalidOperationException("Standalone HTML import failed!");
            if (File.Exists(Path.Combine(htmlImported.FolderPath, "unrelated_iso.bin")))
                throw new InvalidOperationException("SECURITY/UX BUG: Standalone HTML import copied unrelated sibling files!");

            // 5. .ZIP Archive Import
            string zipPath = Path.Combine(scratchRoot, "WorkshopNebulaPack.zip");
            ZipFile.CreateFromDirectory(weDir, zipPath);
            await window.ImportUniversalPathsAsync([zipPath]);
            if (!window.Service.Config.Wallpapers.Any(w => w.Title.Contains("Workshop Nebula", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException(".ZIP wallpaper pack failed to import!");

            File.WriteAllText(
                reportPath,
                "PASS|ColorHslSync=True|DropdownCombo=True|WeProjectJson=True|ZeroDiskDrag=True|CanonicalPersist=True|HtmlFolderSafe=True|ZipImport=True");
        }
        catch (Exception ex)
        {
            File.WriteAllText(reportPath, $"FAIL|{ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            try { Directory.Delete(scratchRoot, recursive: true); } catch { }
            window.Close();
        }
    }

    private static bool HasLogicalComboBox(DependencyObject root)
    {
        foreach (object? child in LogicalTreeHelper.GetChildren(root))
        {
            if (child is ComboBox) return true;
            if (child is DependencyObject dep && HasLogicalComboBox(dep)) return true;
        }
        return false;
    }
}
#endif
