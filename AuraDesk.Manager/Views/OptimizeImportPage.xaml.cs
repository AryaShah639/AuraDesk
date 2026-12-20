using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using AuraDesk.Manager.Services;

namespace AuraDesk.Manager.Views;

public partial class OptimizeImportPage : UserControl
{
    private readonly LibraryManagerService _libraryService;
    private readonly Func<Task> _onLibraryUpdated;
    private string? _ytDlpPath;

    public OptimizeImportPage(LibraryManagerService libraryService, Func<Task> onLibraryUpdated)
    {
        InitializeComponent();
        _libraryService = libraryService;
        _onLibraryUpdated = onLibraryUpdated;
        Loaded += OnPageLoaded;
    }

    private async void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        var (w, h, hz) = LaptopOptimizerService.GetNativePrimaryPanelMode();
        PanelDetectedText.Text = $"Target Panel Ceiling: {w}x{h} ({hz} Hz native) • Hardware iGPU MediaTranscoder";

        CodecBox.Items.Clear();
        CodecBox.Items.Add("H.264 / AVC (Universal iGPU Default)");
        if (await LaptopOptimizerService.IsHevcHardwareEncoderAvailableAsync())
            CodecBox.Items.Add("HEVC / H.265 (Hardware Probed)");
        CodecBox.SelectedIndex = 0;

        _ytDlpPath = LaptopOptimizerService.FindExternalYtDlpOnPath();
        YtDlpCard.Visibility = _ytDlpPath is not null ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void OnSelectAndOptimizeClick(object sender, RoutedEventArgs e)
    {
        OpenFileDialog dlg = new()
        {
            Title = "Select Video Clip to Optimize",
            Filter = "Video Files (*.mp4;*.webm;*.mov;*.mkv)|*.mp4;*.webm;*.mov;*.mkv"
        };
        if (dlg.ShowDialog() == true)
            await RunOptimizationWorkflowAsync(dlg.FileName);
    }

    private async void OnFetchUrlClick(object sender, RoutedEventArgs e)
    {
        if (_ytDlpPath is null || string.IsNullOrWhiteSpace(VideoUrlBox.Text)) return;
        OptimizeFileBtn.IsEnabled = false;
        FetchUrlBtn.IsEnabled = false;
        ResultSummaryText.Text = "Downloading clip via external yt-dlp.exe...";

        string? downloaded = null;
        try
        {
            downloaded = await LaptopOptimizerService.DownloadViaExternalYtDlpAsync(_ytDlpPath, VideoUrlBox.Text.Trim());
            await RunOptimizationWorkflowAsync(downloaded);
        }
        catch (Exception ex)
        {
            ResultSummaryText.Text = $"Download error: {ex.Message}";
        }
        finally
        {
            if (downloaded is not null && File.Exists(downloaded))
            {
                try { File.Delete(downloaded); } catch { }
            }
            OptimizeFileBtn.IsEnabled = true;
            FetchUrlBtn.IsEnabled = true;
        }
    }

    private async Task RunOptimizationWorkflowAsync(string inputPath)
    {
        OptimizeFileBtn.IsEnabled = false;
        TranscodeProgress.Value = 0;
        TranscodeProgress.Visibility = Visibility.Visible;
        ResultSummaryText.Text = "Running hardware-accelerated panel-matched transcode...";

        try
        {
            TranscodeOptions opts = new(
                UseHevc: CodecBox.SelectedIndex == 1,
                TargetFps: FpsBox.SelectedIndex == 1 ? 60 : 30,
                BakeSeamlessOneSecondLoop: LoopSwitch.IsChecked == true);

            Progress<double> prog = new(p => TranscodeProgress.Value = p);
            TranscodeMetrics m = await LaptopOptimizerService.OptimizeAndImportAsync(inputPath, _libraryService, opts, prog);

            _ = await _libraryService.ActivateWallpaperAsync(m.ImportedItem.Id);
            await _onLibraryUpdated();

            ResultSummaryText.Text =
                $"Optimized {m.SourceWidth}x{m.SourceHeight}@{m.SourceFps:F0}fps -> {m.OutputWidth}x{m.OutputHeight}@{m.OutputFps:F0}fps " +
                $"({m.PixelRateReductionPercent:F1}% iGPU decode load reduction, AudioStripped={m.AudioStripped}, Duration={m.OutputDuration.TotalSeconds:F1}s).";
        }
        catch (Exception ex)
        {
            ResultSummaryText.Text = $"Optimization failed: {ex.Message}";
        }
        finally
        {
            TranscodeProgress.Visibility = Visibility.Collapsed;
            OptimizeFileBtn.IsEnabled = true;
        }
    }
}