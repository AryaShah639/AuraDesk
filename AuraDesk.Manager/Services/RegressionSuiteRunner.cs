#if DEBUG
using System.IO;
using System.IO.Compression;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AuraDesk.Manager.ViewModels;
using AuraDesk.Shared.Import;
using AuraDesk.Shared.Ipc;
using AuraDesk.Shared.Models;
using AuraDesk.Shared.Paths;
using Windows.Media.Editing;
using Windows.Media.MediaProperties;
using Windows.Storage;

namespace AuraDesk.Manager.Services;

internal static class RegressionSuiteRunner
{
    public static async Task RunAllStudioChecksAsync(MainWindow window)
    {
        AppPaths.EnsureDirectories();
        string reportPath = Path.Combine(AppPaths.LogsDir, "studio_regression.txt");
        string scratchRoot = Path.Combine(Path.GetTempPath(), $"auradesk_reg_{Guid.NewGuid():N}");
        Directory.CreateDirectory(scratchRoot);
        string stage = "0_Init";

        void MarkStage(string nextStage)
        {
            stage = nextStage;
            File.WriteAllText(reportPath, $"STAGE|{stage}");
        }

        try
        {
            if (!AppPaths.IsHermeticTestProfile)
                throw new InvalidOperationException("Regression runner requires AURADESK_PROFILE_DIR isolation!");

            await Task.Delay(150);

            // 0. Compact WorkArea Clamping Check (1366x768 laptop fit)
            MarkStage("0_WorkArea");
            Rect wa = SystemParameters.WorkArea;
            if (wa.Width > 0 && wa.Height > 0 && (window.Width > wa.Width || window.Height > wa.Height))
                throw new InvalidOperationException($"MainWindow ({window.Width}x{window.Height}) overflows WorkArea ({wa.Width}x{wa.Height})!");

            // 1. StarterSceneSeeder: Verify all 5 built-in scenes, posters, JS/WebGL string escaping, and honest labels
            MarkStage("1_StarterPostersAndLabels");
            await StarterSceneSeeder.EnsureFirstRunStartersAsync(window.Service, forceReseed: true);

            AssertValidSingleLineJsStrings(StarterSceneSeeder.BuildTopographicWebGlHtml(), "Topographic Field");
            AssertValidSingleLineJsStrings(StarterSceneSeeder.BuildSolarisWebGlHtml(), "Solaris Twilight");

            foreach (string interactiveTitle in new[] { "Topographic Field", "Solaris Twilight", "Kinetic Dot Matrix" })
            {
                WallpaperItem scene = window.Service.Config.Wallpapers.FirstOrDefault(
                    w => string.Equals(w.Title, interactiveTitle, StringComparison.OrdinalIgnoreCase))
                    ?? throw new InvalidOperationException($"{interactiveTitle} starter missing!");

                if (!scene.IsInteractive || scene.WebSceneTypeLabel != "Interactive Scene" || scene.Properties.Count != 3)
                    throw new InvalidOperationException($"{interactiveTitle} metadata mismatch: Interactive={scene.IsInteractive}, Label={scene.WebSceneTypeLabel}, Props={scene.Properties.Count}");

                if (string.IsNullOrWhiteSpace(scene.CustomPosterPath) || !File.Exists(scene.CustomPosterPath) || !File.Exists(AppPaths.GetPosterCachePath(scene.Id)))
                    throw new InvalidOperationException($"{interactiveTitle} preview poster missing!");
            }

            WallpaperItem braunClock = window.Service.Config.Wallpapers.FirstOrDefault(
                w => string.Equals(w.Title, "Braun Studio Clock", StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException("Braun Studio Clock starter missing!");
            if (!braunClock.SuppressDesktopClock)
                throw new InvalidOperationException("Braun Studio Clock must set SuppressDesktopClock=true!");
            if (braunClock.IsInteractive || braunClock.WebSceneTypeLabel != "Live Clock" || braunClock.Properties.Count != 2 || braunClock.Properties.ContainsKey("motionSpeed"))
                throw new InvalidOperationException($"Braun Studio Clock must be non-interactive 2-control Live Clock! Interactive={braunClock.IsInteractive}, Props={braunClock.Properties.Count}");

            WallpaperCardViewModel braunVm = new(braunClock);
            if (!braunVm.KindSubtitle.StartsWith("Live Clock", StringComparison.Ordinal))
                throw new InvalidOperationException($"Braun card subtitle mismatch: {braunVm.KindSubtitle}");

            // 2. Synthesize a real H.264 MP4 clip with decodable video frames (bounded at 8s)
            MarkStage("2_RealH264Mp4");
            string realMp4Out = Path.Combine(AppPaths.RootDir, "gate3_real_probe.mp4");
            await GenerateRealDecodableMp4Async(scratchRoot, realMp4Out);
            if (!File.Exists(realMp4Out) || new FileInfo(realMp4Out).Length < 512)
                throw new InvalidOperationException("Failed generating real H.264 MP4 probe clip!");

            // 3. Bidirectional Color Studio (#HEX <-> HSL without Hue jump or low-saturation corruption)
            MarkStage("3_ColorStudio");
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

            // 4. ManifestLoader: Ambient vs Interactive Web Detection + Dropdown + WE Normalized Colors
            MarkStage("4_ManifestLoader");
            string livelyDir = Path.Combine(scratchRoot, "lively_pkg");
            Directory.CreateDirectory(livelyDir);
            File.WriteAllText(Path.Combine(livelyDir, "LivelyInfo.json"), "{\"Title\":\"Lively Grid\",\"FileName\":\"index.html\"}");
            File.WriteAllText(Path.Combine(livelyDir, "LivelyProperties.json"),
                "{\"gridMode\":{\"type\":\"dropdown\",\"text\":\"Grid Mode\",\"value\":1,\"items\":[\"Minimal\",\"Dense\",\"Ultra\"]},\"accent\":{\"type\":\"color\",\"text\":\"Accent\",\"value\":\"#2AD88E\"}}");
            File.WriteAllText(Path.Combine(livelyDir, "index.html"), "<!DOCTYPE html><html><body></body></html>");

            WallpaperItem livelyLoaded = ManifestLoader.TryLoadFromDirectory(livelyDir)
                ?? throw new InvalidOperationException("Failed loading Lively package.");
            if (livelyLoaded.IsInteractive || livelyLoaded.WebSceneTypeLabel != "Live Scene")
                throw new InvalidOperationException($"Ambient Lively scene mislabeled interactive: {livelyLoaded.WebSceneTypeLabel}");

            WallpaperPropertyDef ddProp = livelyLoaded.Properties["gridMode"];
            if (ddProp.Kind != WallpaperPropertyKind.Dropdown || ddProp.Options is not { Length: 3 } || ddProp.Value != "Dense" || ddProp.DefaultValue != "Dense")
                throw new InvalidOperationException($"Dropdown parse mismatch: Kind={ddProp.Kind}, Val={ddProp.Value}");

            string weDir = Path.Combine(scratchRoot, "we_pkg");
            Directory.CreateDirectory(weDir);
            File.WriteAllText(Path.Combine(weDir, "project.json"),
                "{\"title\":\"Workshop Nebula\",\"file\":\"scene.html\",\"type\":\"web\",\"general\":{\"properties\":{\"tint\":{\"type\":\"color\",\"text\":\"Nebula Tint\",\"value\":\"0.0 0.5 1.0\"}}}}");
            File.WriteAllText(Path.Combine(weDir, "scene.html"), "<!DOCTYPE html><html><body><script>window.addEventListener('mousemove',()=>{});</script></body></html>");

            WallpaperItem weLoaded = ManifestLoader.TryLoadFromDirectory(weDir)
                ?? throw new InvalidOperationException("Failed loading Wallpaper Engine package.");
            if (!weLoaded.IsInteractive || weLoaded.WebSceneTypeLabel != "Interactive Scene")
                throw new InvalidOperationException("Mouse-listening Workshop scene failed IsInteractive auto-detection!");
            if (weLoaded.Properties["tint"].Value != "#0080FF")
                throw new InvalidOperationException($"WE float color conversion failed: {weLoaded.Properties["tint"].Value}");

            // 5. ReloadFromDisk VM Rebinding, ComboBox Rendering, Audio-Preserved Video Inspector & Zero-Disk Drag
            MarkStage("5_InspectorAndZeroDiskDrag");
            WallpaperItem importedPkg = await window.Service.ImportPackageDirectoryAsync(livelyDir)
                ?? throw new InvalidOperationException("ImportPackageDirectoryAsync returned null.");

            WallpaperCardViewModel cardVm = new(importedPkg);
            window.Service.ReloadFromDisk();
            cardVm.RebindModel(window.Service.GetWallpaperById(importedPkg.Id)!);

            StackPanel testInspectorHost = new();
            await using PropertySchemaRenderer renderer = new(window.Service);
            await renderer.PopulateInspectorControlsAsync(testInspectorHost, cardVm.Model);
            if (!HasLogicalComboBox(testInspectorHost))
                throw new InvalidOperationException("PropertySchemaRenderer did not render ComboBox for Dropdown property!");

            WallpaperItem optAudioVideo = new()
            {
                Id = "opt_aud_test",
                Title = "Audio Opt Video",
                EntryFile = "optimized_loop.mp4",
                Kind = WallpaperKind.Video,
                IsLaptopOptimized = true,
                HasPreservedAudio = true,
                EnableAcAudio = true
            };
            if (!optAudioVideo.SupportsVideoAudio)
                throw new InvalidOperationException("SupportsVideoAudio must be true when HasPreservedAudio=true!");
            await renderer.PopulateInspectorControlsAsync(testInspectorHost, optAudioVideo);
            if (!HasLogicalSlider(testInspectorHost))
                throw new InvalidOperationException("Inspector failed to render audio volume slider for HasPreservedAudio video!");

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

            // 6. Standalone .html Import Safety
            MarkStage("6_StandaloneHtmlSafety");
            string messyDownloads = Path.Combine(scratchRoot, "SimulatedDownloads");
            Directory.CreateDirectory(messyDownloads);
            File.WriteAllText(Path.Combine(messyDownloads, "auradesk.json"), "{\"title\":\"Decoy\",\"entryFile\":\"standalone.html\"}");
            File.WriteAllText(Path.Combine(messyDownloads, "standalone.html"), "<!DOCTYPE html><html><body>Shader</body></html>");
            File.WriteAllBytes(Path.Combine(messyDownloads, "unrelated_iso.bin"), new byte[1024]);
            for (int d = 0; d < 85; d++)
                File.WriteAllText(Path.Combine(messyDownloads, $"junk_{d}.txt"), "x");

            WallpaperItem htmlImported = await window.Service.ImportStandaloneHtmlFileAsync(Path.Combine(messyDownloads, "standalone.html"))
                ?? throw new InvalidOperationException("Standalone HTML import failed!");

            if (File.Exists(Path.Combine(htmlImported.FolderPath, "unrelated_iso.bin")))
                throw new InvalidOperationException("SECURITY/UX BUG: Standalone HTML import copied unrelated sibling files!");

            // 7. .ZIP Archive Import & Unsupported File Resilience
            MarkStage("7_ZipAndInvalidDrop");
            string zipPath = Path.Combine(scratchRoot, "WorkshopNebulaPack.zip");
            ZipFile.CreateFromDirectory(weDir, zipPath);
            string invalidFile = Path.Combine(scratchRoot, "unsupported.exe");
            File.WriteAllText(invalidFile, "MZ");

            int countBeforeInvalid = window.Service.Config.Wallpapers.Count;
            await window.ImportUniversalPathsAsync([invalidFile]);
            if (window.Service.Config.Wallpapers.Count != countBeforeInvalid)
                throw new InvalidOperationException("Unsupported file drop modified wallpaper library!");

            await window.ImportUniversalPathsAsync([zipPath]);
            if (!window.Service.Config.Wallpapers.Any(w => w.Title.Contains("Workshop Nebula", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException(".ZIP wallpaper pack failed to import!");

            File.WriteAllText(
                reportPath,
                $"PASS|WorkAreaFit={window.Width:F0}x{window.Height:F0}|StartersAndWebGlSyntax=True|RealH264Probe=True|ColorHslSync=True|DropdownCombo=True|AudioPreservedUi=True|ZeroDiskDrag=True|CanonicalPersist=True|HtmlFolderSafe=True|ZipAndInvalidDrop=True");
        }
        catch (Exception ex)
        {
            File.WriteAllText(reportPath, $"FAIL|Stage={stage}|{ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            try { Directory.Delete(scratchRoot, recursive: true); } catch { }
        }
    }

    private static void AssertValidSingleLineJsStrings(string html, string sceneName)
    {
        if (!html.Contains("match(/\\d+/g)", StringComparison.Ordinal))
            throw new InvalidOperationException($"{sceneName} HTML has malformed digit regex in parseCol!");
        if (!html.Contains("#version 300 es\\n", StringComparison.Ordinal))
            throw new InvalidOperationException($"{sceneName} HTML is missing escaped GLSL #version newline!");
        if (html.Contains('\n') || html.Contains('\r'))
            throw new InvalidOperationException($"{sceneName} HTML contains raw unescaped newline inside single-line script!");
    }

    private static async Task GenerateRealDecodableMp4Async(string scratchRoot, string outputMp4Path)
    {
        string framePng = Path.Combine(scratchRoot, "probe_frame.png");
        DrawingVisual dv = new();
        using (DrawingContext dc = dv.RenderOpen())
        {
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(18, 28, 46)), null, new Rect(0, 0, 320, 180));
            dc.DrawEllipse(new SolidColorBrush(Color.FromRgb(56, 152, 255)), null, new Point(160, 90), 48, 48);
        }
        RenderTargetBitmap rtb = new(320, 180, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        PngBitmapEncoder pngEnc = new();
        pngEnc.Frames.Add(BitmapFrame.Create(rtb));
        await using (FileStream fs = File.Create(framePng))
            pngEnc.Save(fs);

        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(8));
        await Task.Run(async () =>
        {
            StorageFile imgFile = await StorageFile.GetFileFromPathAsync(framePng).AsTask(cts.Token);
            MediaClip imgClip = await MediaClip.CreateFromImageFileAsync(imgFile, TimeSpan.FromSeconds(1.2)).AsTask(cts.Token);
            MediaComposition comp = new();
            comp.Clips.Add(imgClip);

            using (File.Create(outputMp4Path)) { }
            StorageFile outFile = await StorageFile.GetFileFromPathAsync(outputMp4Path).AsTask(cts.Token);

            MediaEncodingProfile profile = MediaEncodingProfile.CreateMp4(VideoEncodingQuality.HD1080p);
            profile.Audio = null;
            profile.Video.Width = 320;
            profile.Video.Height = 180;
            profile.Video.FrameRate.Numerator = 30;
            profile.Video.FrameRate.Denominator = 1;
            profile.Video.Bitrate = 800_000;

            var renderRes = await comp.RenderToFileAsync(outFile, MediaTrimmingPreference.Fast, profile).AsTask(cts.Token);
            if (renderRes != Windows.Media.Transcoding.TranscodeFailureReason.None)
                throw new InvalidOperationException($"Real probe MP4 render failed: {renderRes}");
        }, cts.Token);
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

    private static bool HasLogicalSlider(DependencyObject root)
    {
        foreach (object? child in LogicalTreeHelper.GetChildren(root))
        {
            if (child is Slider s && s.Maximum == 100 && s.Minimum == 0) return true;
            if (child is DependencyObject dep && HasLogicalSlider(dep)) return true;
        }
        return false;
    }
}
#endif
