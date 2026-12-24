using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using AuraDesk.Shared.Models;
using AuraDesk.Shared.Paths;
using Windows.Graphics.Imaging;
using Windows.Media.Core;
using Windows.Media.Editing;
using Windows.Media.MediaProperties;
using Windows.Media.Transcoding;
using Windows.Storage;

namespace AuraDesk.Manager.Services;

public sealed record TranscodeOptions(
    bool UseHevc = false,
    int TargetFps = 30,
    bool BakeSeamlessOneSecondLoop = true,
    bool PreserveAudio = false);

public sealed record TranscodeMetrics(
    WallpaperItem ImportedItem,
    uint SourceWidth,
    uint SourceHeight,
    double SourceFps,
    TimeSpan SourceDuration,
    uint OutputWidth,
    uint OutputHeight,
    double OutputFps,
    TimeSpan OutputDuration,
    bool AudioStripped,
    double PixelRateReductionPercent,
    double LoopSeamMeanRgbDelta);

public static partial class LaptopOptimizerService
{
    private const int EnumCurrentSettings = -1;
    private const int CrossfadeSteps = 15;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private unsafe struct DEVMODEW
    {
        public fixed char dmDeviceName[32];
        public ushort dmSpecVersion, dmDriverVersion, dmSize, dmDriverExtra;
        public uint dmFields;
        public int dmPositionX, dmPositionY;
        public uint dmDisplayOrientation, dmDisplayFixedOutput;
        public short dmColor, dmDuplex, dmYResolution, dmTTOption, dmCollate;
        public fixed char dmFormName[32];
        public ushort dmLogPixels;
        public uint dmBitsPerPel, dmPelsWidth, dmPelsHeight, dmDisplayFlags, dmDisplayFrequency;
        public uint dmICMMethod, dmICMIntent, dmMediaType, dmDitherType, dmReserved1, dmReserved2, dmPanningWidth, dmPanningHeight;
    }

    [LibraryImport("user32.dll", EntryPoint = "EnumDisplaySettingsW", StringMarshalling = StringMarshalling.Utf16)]
    private static unsafe partial int EnumDisplaySettingsW(string? lpszDeviceName, int iModeNum, DEVMODEW* lpDevMode);

    public static (uint Width, uint Height, uint RefreshHz) GetNativePrimaryPanelMode() =>
        GetNativeDisplayMode(null);

    public static unsafe (uint Width, uint Height, uint RefreshHz) GetNativeDisplayMode(string? deviceName)
    {
        DEVMODEW dm = default;
        dm.dmSize = (ushort)sizeof(DEVMODEW);
        if (EnumDisplaySettingsW(deviceName, EnumCurrentSettings, &dm) != 0 && dm.dmPelsWidth >= 640 && dm.dmPelsHeight >= 480)
        {
            uint evenW = dm.dmPelsWidth & ~1u;
            uint evenH = dm.dmPelsHeight & ~1u;
            return (evenW, evenH, dm.dmDisplayFrequency > 0 ? dm.dmDisplayFrequency : 60u);
        }
        return (1920u, 1080u, 60u);
    }

    public static (uint Width, uint Height) GetBestTargetPanelDimensions()
    {
        var (maxW, maxH, _) = GetNativePrimaryPanelMode();
        try
        {
            foreach (var mon in DisplayTopologyScanner.QueryConnectedMonitors())
            {
                var (mw, mh, _) = GetNativeDisplayMode(mon.DeviceName);
                if ((ulong)mw * mh > (ulong)maxW * maxH)
                {
                    maxW = mw;
                    maxH = mh;
                }
            }
        }
        catch { }
        return (Math.Min(maxW, 3840u), Math.Min(maxH, 2160u));
    }

    public static async Task<bool> IsHevcHardwareEncoderAvailableAsync()
    {
        try
        {
            CodecQuery query = new();
            var encoders = await query.FindAllAsync(CodecKind.Video, CodecCategory.Encoder, CodecSubtypes.VideoFormatHevc);
            return encoders.Count > 0;
        }
        catch { return false; }
    }

    public static async Task<bool> IsWebmDecoderAvailableAsync()
    {
        try
        {
            CodecQuery query = new();
            var vp9 = await query.FindAllAsync(CodecKind.Video, CodecCategory.Decoder, "{30395056-0000-0010-8000-00AA00389B71}");
            return vp9.Count > 0;
        }
        catch { return false; }
    }

    public static string? FindExternalYtDlpOnPath()
    {
        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathEnv)) return null;
        foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                string candidate = Path.Combine(dir.Trim(), "yt-dlp.exe");
                if (File.Exists(candidate)) return candidate;
            }
            catch { }
        }
        return null;
    }

    public static async Task<string> DownloadViaExternalYtDlpAsync(string ytDlpPath, string url, CancellationToken ct = default)
    {
        AppPaths.EnsureDirectories();
        string tempOut = Path.Combine(Path.GetTempPath(), $"auradesk_ytdlp_{Guid.NewGuid():N}.mp4");
        ProcessStartInfo psi = new(ytDlpPath)
        {
            Arguments = $"--no-playlist -f \"bestvideo[ext=mp4]/best[ext=mp4]/best\" -o \"{tempOut}\" \"{url}\"",
            CreateNoWindow = true,
            UseShellExecute = false
        };
        using Process proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed starting yt-dlp.exe.");
        await proc.WaitForExitAsync(ct).ConfigureAwait(false);
        if (proc.ExitCode != 0 || !File.Exists(tempOut))
            throw new InvalidOperationException($"yt-dlp exited with code {proc.ExitCode}.");
        return tempOut;
    }

    private static async Task<bool> ProbeHasAudioTrackAsync(StorageFile srcFile)
    {
        try
        {
            using var stream = await srcFile.OpenReadAsync();
            MediaSource ms = MediaSource.CreateFromStream(stream, srcFile.ContentType);
            await ms.OpenAsync();
            try
            {
                return (ms.CustomProperties.Count >= 0) && FileHasAudioStreamViaBasicProps(srcFile);
            }
            finally { ms.Dispose(); }
        }
        catch { return true; }
    }

    private static bool FileHasAudioStreamViaBasicProps(StorageFile srcFile)
    {
        try
        {
            var props = srcFile.Properties.GetMusicPropertiesAsync().AsTask().GetAwaiter().GetResult();
            return props.Bitrate > 0;
        }
        catch { return true; }
    }

    public static async Task<double> OptimizeExistingItemInPlaceAsync(
        WallpaperItem target,
        LibraryManagerService libraryService,
        IProgress<double>? progress = null,
        bool preserveAudio = false,
        CancellationToken ct = default)
    {
        string sourcePath = Path.Combine(target.FolderPath, target.EntryFile);
        if (!File.Exists(sourcePath))
            throw new FileNotFoundException("Wallpaper video file not found.", sourcePath);

        string ext = Path.GetExtension(sourcePath).ToLowerInvariant();
        if (ext == ".webm" && !await IsWebmDecoderAvailableAsync())
            throw new NotSupportedException("Install 'VP9 Video Extensions' from Microsoft Store to optimize WebM clips.");

        StorageFile srcFile = await StorageFile.GetFileFromPathAsync(Path.GetFullPath(sourcePath));
        MediaClip probeClip = await MediaClip.CreateFromFileAsync(srcFile);
        VideoEncodingProperties srcProps = probeClip.GetVideoEncodingProperties();

        uint srcW = srcProps.Width;
        uint srcH = srcProps.Height;
        double srcFps = srcProps.FrameRate.Denominator > 0
            ? (double)srcProps.FrameRate.Numerator / srcProps.FrameRate.Denominator
            : 60.0;
        TimeSpan srcDuration = probeClip.OriginalDuration;

        bool keepAudio = preserveAudio && await ProbeHasAudioTrackAsync(srcFile);
        // Seamless 1.0s head-trim crossfade alters timeline length and mutes overlays; skip head-trim when preserving continuous audio.
        bool bakeLoop = !keepAudio && srcDuration >= TimeSpan.FromSeconds(3.2);

        var (panelW, panelH) = GetBestTargetPanelDimensions();
        var (outW, outH) = ComputeAspectPreservingEvenDimensions(srcW, srcH, panelW, panelH);
        uint targetFps = target.TargetFps == 60 ? 60u : 30u;

        AppPaths.EnsureDirectories();
        string oldFolder = target.FolderPath;
        string newDir = Path.Combine(AppPaths.LibraryDir, $"opt_{Guid.NewGuid():N}"[..16]);
        Directory.CreateDirectory(newDir);
        const string entryName = "optimized_loop.mp4";
        string finalOutPath = Path.Combine(newDir, entryName);
        string? stage1TempPath = null;

        try
        {
            StorageFile transcodeInput = srcFile;
            if (bakeLoop)
            {
                stage1TempPath = Path.Combine(Path.GetTempPath(), $"auradesk_inplace_{Guid.NewGuid():N}.mp4");
                using (File.Create(stage1TempPath)) { }
                StorageFile stage1File = await StorageFile.GetFileFromPathAsync(stage1TempPath);

                MediaComposition comp = await BuildHeadTrimmedSeamlessLoopCompositionAsync(srcFile, srcDuration, srcW, srcH);
                MediaEncodingProfile stage1Profile = CreateTargetProfile(useHevc: false, outW, outH, targetFps, highIntermediateBitrate: true, preserveAudio: false);
                var stage1Op = comp.RenderToFileAsync(stage1File, MediaTrimmingPreference.Precise, stage1Profile);
                stage1Op.Progress = (_, p) => progress?.Report(p * 0.55);
                var stage1Res = await stage1Op.AsTask(ct);
                if (stage1Res != TranscodeFailureReason.None)
                    throw new InvalidOperationException($"Loop composition failed: {stage1Res}");

                transcodeInput = stage1File;
            }

            MediaEncodingProfile finalProfile = CreateTargetProfile(useHevc: false, outW, outH, targetFps, highIntermediateBitrate: false, preserveAudio: keepAudio);
            using (File.Create(finalOutPath)) { }
            StorageFile finalFile = await StorageFile.GetFileFromPathAsync(finalOutPath);

            MediaTranscoder transcoder = new()
            {
                HardwareAccelerationEnabled = true,
                VideoProcessingAlgorithm = MediaVideoProcessingAlgorithm.Default
            };

            PrepareTranscodeResult prep = await transcoder.PrepareFileTranscodeAsync(transcodeInput, finalFile, finalProfile);
            if (!prep.CanTranscode && keepAudio)
            {
                // Fallback cleanly to silent transcode if source had no decodable audio stream
                keepAudio = false;
                finalProfile = CreateTargetProfile(useHevc: false, outW, outH, targetFps, highIntermediateBitrate: false, preserveAudio: false);
                prep = await transcoder.PrepareFileTranscodeAsync(transcodeInput, finalFile, finalProfile);
            }
            if (!prep.CanTranscode)
                throw new InvalidOperationException($"Hardware encoder rejected clip: {prep.FailureReason}");

            double baseProg = bakeLoop ? 55.0 : 0.0;
            double scaleProg = bakeLoop ? 0.45 : 1.0;
            var transcodeOp = prep.TranscodeAsync();
            transcodeOp.Progress = (_, p) => progress?.Report(baseProg + p * scaleProg);
            await transcodeOp.AsTask(ct);

            MediaClip outClip = await MediaClip.CreateFromFileAsync(finalFile);
            VideoEncodingProperties outProps = outClip.GetVideoEncodingProperties();
            double srcPixelRate = (double)srcW * srcH * srcFps;
            double outPixelRate = (double)outProps.Width * outProps.Height * targetFps;
            double reductionPct = srcPixelRate > 0 ? Math.Max(0.0, (1.0 - (outPixelRate / srcPixelRate)) * 100.0) : 0.0;

            bool nextEnableAudio = keepAudio && target.EnableAcAudio;
            target.FolderPath = newDir;
            target.EntryFile = entryName;
            target.Kind = WallpaperKind.Video;
            target.TargetFps = (int)targetFps;
            target.EnableAcAudio = nextEnableAudio;
            target.IsLaptopOptimized = true;
            target.HasPreservedAudio = keepAudio;

            _ = await ThumbnailService.EnsurePosterCachedAsync(target);

            libraryService.ReloadFromDisk();
            libraryService.MutateWallpaper(target.Id, w =>
            {
                w.FolderPath = newDir;
                w.EntryFile = entryName;
                w.Kind = WallpaperKind.Video;
                w.TargetFps = (int)targetFps;
                w.EnableAcAudio = keepAudio && w.EnableAcAudio;
                w.IsLaptopOptimized = true;
                w.HasPreservedAudio = keepAudio;
            }, persistAndNotify: true);

            if (!string.IsNullOrWhiteSpace(oldFolder) &&
                !string.Equals(oldFolder, newDir, StringComparison.OrdinalIgnoreCase) &&
                Directory.Exists(oldFolder) &&
                Path.GetFullPath(oldFolder).StartsWith(Path.GetFullPath(AppPaths.LibraryDir), StringComparison.OrdinalIgnoreCase))
            {
                _ = Task.Run(async () =>
                {
                    for (int attempt = 0; attempt < 6; attempt++)
                    {
                        await Task.Delay(180).ConfigureAwait(false);
                        try { Directory.Delete(oldFolder, recursive: true); break; }
                        catch { }
                    }
                });
            }

            progress?.Report(100.0);
            return reductionPct;
        }
        finally
        {
            if (stage1TempPath is not null && File.Exists(stage1TempPath))
            {
                try { File.Delete(stage1TempPath); } catch { }
            }
        }
    }

    public static async Task<TranscodeMetrics> OptimizeAndImportAsync(
        string sourceVideoPath,
        LibraryManagerService libraryService,
        TranscodeOptions options,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        if (!File.Exists(sourceVideoPath))
            throw new FileNotFoundException("Source video file not found.", sourceVideoPath);

        string ext = Path.GetExtension(sourceVideoPath).ToLowerInvariant();
        if (ext == ".webm" && !await IsWebmDecoderAvailableAsync())
            throw new NotSupportedException("Install 'VP9 Video Extensions' from Microsoft Store or import an .mp4 clip.");

        StorageFile srcFile = await StorageFile.GetFileFromPathAsync(Path.GetFullPath(sourceVideoPath));
        MediaClip probeClip = await MediaClip.CreateFromFileAsync(srcFile);
        VideoEncodingProperties srcProps = probeClip.GetVideoEncodingProperties();

        uint srcW = srcProps.Width;
        uint srcH = srcProps.Height;
        double srcFps = srcProps.FrameRate.Denominator > 0
            ? (double)srcProps.FrameRate.Numerator / srcProps.FrameRate.Denominator
            : 60.0;
        TimeSpan srcDuration = probeClip.OriginalDuration;

        bool keepAudio = options.PreserveAudio && await ProbeHasAudioTrackAsync(srcFile);
        bool bakeLoop = !keepAudio && options.BakeSeamlessOneSecondLoop;

        if (bakeLoop && srcDuration < TimeSpan.FromSeconds(3.0))
            throw new InvalidOperationException($"Seamless 1.0s loop requires a clip >= 3.0s (current: {srcDuration.TotalSeconds:F1}s).");

        var (panelW, panelH) = GetBestTargetPanelDimensions();
        var (outW, outH) = ComputeAspectPreservingEvenDimensions(srcW, srcH, panelW, panelH);
        uint targetFps = options.TargetFps == 60 ? 60u : 30u;

        AppPaths.EnsureDirectories();
        string id = Guid.NewGuid().ToString("N")[..12];
        string itemDir = Path.Combine(AppPaths.LibraryDir, $"opt_{id}");
        Directory.CreateDirectory(itemDir);
        string entryName = "optimized_loop.mp4";
        string finalOutPath = Path.Combine(itemDir, entryName);
        string? stage1TempPath = null;

        try
        {
            StorageFile transcodeInput = srcFile;
            if (bakeLoop)
            {
                stage1TempPath = Path.Combine(Path.GetTempPath(), $"auradesk_loopstage_{id}.mp4");
                using (File.Create(stage1TempPath)) { }
                StorageFile stage1File = await StorageFile.GetFileFromPathAsync(stage1TempPath);

                MediaComposition comp = await BuildHeadTrimmedSeamlessLoopCompositionAsync(srcFile, srcDuration, srcW, srcH);
                MediaEncodingProfile stage1Profile = CreateTargetProfile(useHevc: false, outW, outH, targetFps, highIntermediateBitrate: true, preserveAudio: false);
                var stage1Op = comp.RenderToFileAsync(stage1File, MediaTrimmingPreference.Precise, stage1Profile);
                stage1Op.Progress = (_, p) => progress?.Report(p * 0.55);
                var stage1Res = await stage1Op.AsTask(ct);
                if (stage1Res != TranscodeFailureReason.None)
                    throw new InvalidOperationException($"Loop composition failed: {stage1Res}");

                transcodeInput = stage1File;
            }

            bool canHevc = options.UseHevc && await IsHevcHardwareEncoderAvailableAsync();
            MediaEncodingProfile finalProfile = CreateTargetProfile(canHevc, outW, outH, targetFps, highIntermediateBitrate: false, preserveAudio: keepAudio);
            using (File.Create(finalOutPath)) { }
            StorageFile finalFile = await StorageFile.GetFileFromPathAsync(finalOutPath);

            MediaTranscoder transcoder = new()
            {
                HardwareAccelerationEnabled = true,
                VideoProcessingAlgorithm = MediaVideoProcessingAlgorithm.Default
            };

            PrepareTranscodeResult prep = await transcoder.PrepareFileTranscodeAsync(transcodeInput, finalFile, finalProfile);
            if (!prep.CanTranscode && keepAudio)
            {
                keepAudio = false;
                finalProfile = CreateTargetProfile(canHevc, outW, outH, targetFps, highIntermediateBitrate: false, preserveAudio: false);
                prep = await transcoder.PrepareFileTranscodeAsync(transcodeInput, finalFile, finalProfile);
            }
            if (!prep.CanTranscode)
                throw new InvalidOperationException($"MediaTranscoder rejected stream: {prep.FailureReason}");

            double baseProg = bakeLoop ? 55.0 : 0.0;
            double scaleProg = bakeLoop ? 0.45 : 1.0;
            var transcodeOp = prep.TranscodeAsync();
            transcodeOp.Progress = (_, p) => progress?.Report(baseProg + p * scaleProg);
            await transcodeOp.AsTask(ct);

            MediaClip outClip = await MediaClip.CreateFromFileAsync(finalFile);
            VideoEncodingProperties outProps = outClip.GetVideoEncodingProperties();
            double outFpsActual = outProps.FrameRate.Denominator > 0
                ? (double)outProps.FrameRate.Numerator / outProps.FrameRate.Denominator
                : targetFps;

            double srcPixelRate = (double)srcW * srcH * srcFps;
            double outPixelRate = (double)outProps.Width * outProps.Height * outFpsActual;
            double reductionPct = srcPixelRate > 0 ? (1.0 - (outPixelRate / srcPixelRate)) * 100.0 : 0.0;

            double seamDelta = bakeLoop
                ? await MeasureBoundaryMeanRgbDeltaAsync(finalFile, outClip.OriginalDuration)
                : 0.0;

            WallpaperItem item = new()
            {
                Id = id,
                Title = $"{Path.GetFileNameWithoutExtension(sourceVideoPath)} (Eco {outProps.Height}p{targetFps})",
                Author = canHevc ? "Optimizer HEVC" : "Optimizer H.264",
                FolderPath = itemDir,
                EntryFile = entryName,
                Kind = WallpaperKind.Video,
                TargetFps = (int)targetFps,
                IsLaptopOptimized = true,
                HasPreservedAudio = keepAudio
            };

            _ = await ThumbnailService.EnsurePosterCachedAsync(item);
            libraryService.Config.Wallpapers.Add(item);
            libraryService.Config.DefaultWallpaperId = item.Id;
            libraryService.SaveSettingsAndNotify();

            progress?.Report(100.0);
            return new TranscodeMetrics(
                item, srcW, srcH, srcFps, srcDuration,
                outProps.Width, outProps.Height, outFpsActual, outClip.OriginalDuration,
                AudioStripped: finalProfile.Audio is null,
                PixelRateReductionPercent: reductionPct,
                LoopSeamMeanRgbDelta: seamDelta);
        }
        finally
        {
            if (stage1TempPath is not null && File.Exists(stage1TempPath))
            {
                try { File.Delete(stage1TempPath); } catch { }
            }
        }
    }

    private static async Task<MediaComposition> BuildHeadTrimmedSeamlessLoopCompositionAsync(StorageFile srcFile, TimeSpan originalDuration, uint width, uint height)
    {
        TimeSpan oneSec = TimeSpan.FromSeconds(1.0);
        MediaClip mainClip = await MediaClip.CreateFromFileAsync(srcFile);
        mainClip.TrimTimeFromStart = oneSec;
        mainClip.Volume = 0.0;

        MediaClip headBase = await MediaClip.CreateFromFileAsync(srcFile);
        headBase.Volume = 0.0;

        TimeSpan tailStart = mainClip.TrimmedDuration - oneSec;
        MediaOverlayLayer overlayLayer = new();

        for (int step = 0; step < CrossfadeSteps; step++)
        {
            TimeSpan sliceStart = TimeSpan.FromTicks((step * oneSec.Ticks) / CrossfadeSteps);
            TimeSpan sliceEnd = TimeSpan.FromTicks(((step + 1) * oneSec.Ticks) / CrossfadeSteps);

            MediaClip slice = headBase.Clone();
            slice.TrimTimeFromStart = sliceStart;
            slice.TrimTimeFromEnd = originalDuration - sliceEnd;

            MediaOverlay overlay = new(slice)
            {
                Position = new Windows.Foundation.Rect(0, 0, width, height),
                Delay = tailStart + sliceStart,
                Opacity = (double)(step + 1) / CrossfadeSteps,
                AudioEnabled = false
            };
            overlayLayer.Overlays.Add(overlay);
        }

        MediaComposition comp = new();
        comp.Clips.Add(mainClip);
        comp.OverlayLayers.Add(overlayLayer);
        return comp;
    }

    private static MediaEncodingProfile CreateTargetProfile(bool useHevc, uint width, uint height, uint fps, bool highIntermediateBitrate, bool preserveAudio)
    {
        MediaEncodingProfile profile = useHevc
            ? MediaEncodingProfile.CreateHevc(VideoEncodingQuality.HD1080p)
            : MediaEncodingProfile.CreateMp4(VideoEncodingQuality.HD1080p);

        if (!preserveAudio)
        {
            profile.Audio = null;
        }
        else if (profile.Audio is not null)
        {
            profile.Audio.Bitrate = 160_000;
            profile.Audio.SampleRate = 48_000;
            profile.Audio.ChannelCount = 2;
        }

        profile.Video.Width = width;
        profile.Video.Height = height;
        profile.Video.FrameRate.Numerator = fps;
        profile.Video.FrameRate.Denominator = 1;

        double pixelsPerSec = (double)width * height * fps;
        uint targetBitrate = (uint)Math.Clamp(pixelsPerSec * (useHevc ? 0.055 : 0.075), 1_200_000, 14_000_000);
        if (highIntermediateBitrate)
            targetBitrate = Math.Min(targetBitrate * 2, 24_000_000u);

        profile.Video.Bitrate = targetBitrate;
        return profile;
    }

    private static (uint OutW, uint OutH) ComputeAspectPreservingEvenDimensions(uint srcW, uint srcH, uint maxW, uint maxH)
    {
        if (srcW == 0 || srcH == 0) return (maxW, maxH);
        double scale = Math.Min(1.0, Math.Min((double)maxW / srcW, (double)maxH / srcH));
        uint w = Math.Max(64u, (uint)Math.Round(srcW * scale) & ~1u);
        uint h = Math.Max(64u, (uint)Math.Round(srcH * scale) & ~1u);
        return (w, h);
    }

    public static async Task<double> MeasureBoundaryMeanRgbDeltaAsync(StorageFile videoFile, TimeSpan duration)
    {
        MediaClip clip = await MediaClip.CreateFromFileAsync(videoFile);
        MediaComposition comp = new();
        comp.Clips.Add(clip);

        TimeSpan tailSample = duration > TimeSpan.FromMilliseconds(80)
            ? duration - TimeSpan.FromMilliseconds(45)
            : TimeSpan.Zero;

        byte[] firstPixels = await GrabBgraThumbnailBytesAsync(comp, TimeSpan.Zero);
        byte[] lastPixels = await GrabBgraThumbnailBytesAsync(comp, tailSample);

        int len = Math.Min(firstPixels.Length, lastPixels.Length);
        if (len < 4) return 255.0;

        long diffSum = 0;
        long channels = 0;
        for (int i = 0; i <= len - 4; i += 4)
        {
            diffSum += Math.Abs(firstPixels[i + 0] - lastPixels[i + 0]);
            diffSum += Math.Abs(firstPixels[i + 1] - lastPixels[i + 1]);
            diffSum += Math.Abs(firstPixels[i + 2] - lastPixels[i + 2]);
            channels += 3;
        }
        return channels > 0 ? (double)diffSum / channels : 255.0;
    }

    private static async Task<byte[]> GrabBgraThumbnailBytesAsync(MediaComposition comp, TimeSpan ts)
    {
        using var stream = await comp.GetThumbnailAsync(ts, 160, 90, VideoFramePrecision.NearestFrame);
        var decoder = await BitmapDecoder.CreateAsync(stream);
        PixelDataProvider provider = await decoder.GetPixelDataAsync(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Ignore,
            new BitmapTransform(),
            ExifOrientationMode.IgnoreExifOrientation,
            ColorManagementMode.DoNotColorManage);
        return provider.DetachPixelData();
    }
}
