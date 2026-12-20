using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AuraDesk.Shared.Models;
using AuraDesk.Shared.Paths;
using Windows.Graphics.Imaging;
using Windows.Media.Editing;
using Windows.Storage;

namespace AuraDesk.Manager.Services;

public static class ThumbnailService
{
    public static async Task<ImageSource> LoadZeroLockThumbnailAsync(WallpaperItem item, int decodeWidth = 320)
    {
        string? posterPath = await EnsurePosterCachedAsync(item).ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(posterPath) && File.Exists(posterPath))
        {
            try
            {
                byte[] rawBytes = await File.ReadAllBytesAsync(posterPath).ConfigureAwait(false);
                using MemoryStream ms = new(rawBytes, writable: false);

                BitmapImage bmp = new();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.DecodePixelWidth = decodeWidth;
                bmp.StreamSource = ms;
                bmp.EndInit();
                bmp.Freeze();
                return bmp;
            }
            catch
            {
            }
        }

        return CreateFallbackPlaceholder(item.Kind);
    }

    public static async Task<string?> EnsurePosterCachedAsync(WallpaperItem item)
    {
        AppPaths.EnsureDirectories();

        if (!string.IsNullOrWhiteSpace(item.CustomPosterPath) && File.Exists(item.CustomPosterPath))
            return item.CustomPosterPath;

        string cachedPoster = AppPaths.GetPosterCachePath(item.Id);
        if (File.Exists(cachedPoster))
            return cachedPoster;

        if (!AppPaths.IsSafeRelativeSubPath(item.FolderPath, item.EntryFile, out string fullEntry) || !File.Exists(fullEntry))
            return null;

        if (item.Kind is WallpaperKind.StaticImage or WallpaperKind.Gif)
        {
            try
            {
                File.Copy(fullEntry, cachedPoster, overwrite: true);
                return cachedPoster;
            }
            catch
            {
                return fullEntry;
            }
        }

        if (item.Kind == WallpaperKind.Video)
        {
            try
            {
                StorageFile file = await StorageFile.GetFileFromPathAsync(fullEntry);
                MediaClip clip = await MediaClip.CreateFromFileAsync(file);
                MediaComposition comp = new();
                comp.Clips.Add(clip);

                TimeSpan samplePos = clip.OriginalDuration > TimeSpan.FromSeconds(1.2)
                    ? TimeSpan.FromSeconds(1.0)
                    : TimeSpan.Zero;

                using var thumbStream = await comp.GetThumbnailAsync(samplePos, 640, 360, VideoFramePrecision.NearestKeyFrame);
                var decoder = await Windows.Graphics.Imaging.BitmapDecoder.CreateAsync(thumbStream);
                using SoftwareBitmap softBmp = await decoder.GetSoftwareBitmapAsync();

                using FileStream outFs = new(cachedPoster, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
                var encoder = await Windows.Graphics.Imaging.BitmapEncoder.CreateAsync(
                    Windows.Graphics.Imaging.BitmapEncoder.JpegEncoderId,
                    outFs.AsRandomAccessStream());
                encoder.SetSoftwareBitmap(softBmp);
                await encoder.FlushAsync();
                return cachedPoster;
            }
            catch
            {
                return null;
            }
        }

        return null;
    }

    private static ImageSource CreateFallbackPlaceholder(WallpaperKind kind)
    {
        DrawingVisual dv = new();
        using (DrawingContext dc = dv.RenderOpen())
        {
            Color c1 = kind switch
            {
                WallpaperKind.Video => Color.FromRgb(20, 46, 82),
                WallpaperKind.Web => Color.FromRgb(36, 28, 78),
                _ => Color.FromRgb(22, 38, 56)
            };
            Color c2 = Color.FromRgb(11, 18, 32);
            LinearGradientBrush brush = new(c1, c2, 35.0);
            dc.DrawRectangle(brush, null, new Rect(0, 0, 320, 180));
        }

        RenderTargetBitmap rtb = new(320, 180, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        rtb.Freeze();
        return rtb;
    }
}