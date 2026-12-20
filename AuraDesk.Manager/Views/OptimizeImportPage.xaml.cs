using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using AuraDesk.Manager.Services;
using AuraDesk.Shared.Models;

namespace AuraDesk.Manager.Views;

public partial class OptimizeImportPage : UserControl
{
    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".webm", ".mov", ".mkv"
    };

    private readonly LibraryManagerService _libraryService;
    private readonly Func<Task> _onLibraryUpdated;
    private string? _ytDlpPath;
    private bool _useHevc;
    private int _targetFps = 30;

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
        PanelDetectedText.Text = $"{w}\u00D7{h} \u2022 {hz}HZ";

        bool hevcOk = await LaptopOptimizerService.IsHevcHardwareEncoderAvailableAsync();
        CodecHevcBtn.IsEnabled = hevcOk;
        if (!hevcOk) _useHevc = false;

        _ytDlpPath = LaptopOptimizerService.FindExternalYtDlpOnPath();
        YtDlpCard.Visibility = _ytDlpPath is not null ? Visibility.Visible : Visibility.Collapsed;
        SyncSelectorVisuals();
    }

    private void SyncSelectorVisuals()
    {
        Brush cobalt  = (Brush)FindResource("CobaltPulseBrush");
        Brush vermil  = (Brush)FindResource("SignalVermilionBrush");
        Brush restCap = (Brush)FindResource("KeycapRestBrush");

        CodecH264Btn.Background = !_useHevc ? cobalt : restCap;
        CodecHevcBtn.Background = _useHevc ? cobalt : restCap;
        Fps30Btn.Background     = _targetFps == 30 ? vermil : restCap;
        Fps60Btn.Background     = _targetFps == 60 ? vermil : restCap;
    }

    private void OnCodecH264Click(object sender, RoutedEventArgs e) { _useHevc = false; SyncSelectorVisuals(); }
    private void OnCodecHevcClick(object sender, RoutedEventArgs e) { _useHevc = true; SyncSelectorVisuals(); }
    private void OnFps30Click(object sender, RoutedEventArgs e) { _targetFps = 30; SyncSelectorVisuals(); }
    private void OnFps60Click(object sender, RoutedEventArgs e) { _targetFps = 60; SyncSelectorVisuals(); }

    private async void OnSelectAndOptimizeClick(object sender, RoutedEventArgs e)
    {
        OpenFileDialog dlg = new()
        {
            Title = "Select Video Clip to Calibrate",
            Filter = "Video Files (*.mp4;*.webm;*.mov;*.mkv)|*.mp4;*.webm;*.mov;*.mkv"
        };

        if (dlg.ShowDialog() == true)
            await RunOptimizationWorkflowAsync(dlg.FileName);
    }

    private void OnTranscodeDragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
        }
    }

    private async void OnTranscodeDrop(object sender, DragEventArgs e)
    {
        if (!OptimizeFileBtn.IsEnabled) return;
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files)
        {
            string? vid = files.FirstOrDefault(f => File.Exists(f) && VideoExtensions.Contains(Path.GetExtension(f)));
            if (vid is not null)
            {
                e.Handled = true;
                await RunOptimizationWorkflowAsync(vid);
            }
        }
    }

    private async void OnFetchUrlClick(object sender, RoutedEventArgs e)
    {
        if (_ytDlpPath is null || string.IsNullOrWhiteSpace(VideoUrlBox.Text)) return;

        OptimizeFileBtn.IsEnabled = false;
        FetchUrlBtn.IsEnabled = false;
        ResultSummaryText.Text = "FETCHING STREAM VIA YT-DLP...";

        string? downloaded = null;
        try
        {
            downloaded = await LaptopOptimizerService.DownloadViaExternalYtDlpAsync(_ytDlpPath, VideoUrlBox.Text.Trim());
            await RunOptimizationWorkflowAsync(downloaded);
        }
        catch (Exception ex)
        {
            ResultSummaryText.Text = $"FETCH ERROR  \u2022  {ex.Message}";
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
        DiffResultGrid.Visibility = Visibility.Collapsed;
        TranscodeProgress.Value = 0;
        TranscodeProgress.Visibility = Visibility.Visible;
        ProgressPctText.Text = "0%";
        ResultSummaryText.Text = $"CALIBRATING '{Path.GetFileName(inputPath).ToUpperInvariant()}' ON iGPU...";

        try
        {
            TranscodeOptions opts = new(
                UseHevc: _useHevc,
                TargetFps: _targetFps,
                BakeSeamlessOneSecondLoop: LoopSwitch.IsChecked == true);

            Progress<double> prog = new(p =>
            {
                TranscodeProgress.Value = p;
                ProgressPctText.Text = $"{p:F0}%";
            });

            TranscodeMetrics m = await LaptopOptimizerService.OptimizeAndImportAsync(inputPath, _libraryService, opts, prog);
            _libraryService.Config.PowerMode = PowerOverrideMode.Automatic;
            _ = await _libraryService.ActivateWallpaperAsync(m.ImportedItem.Id);
            await _onLibraryUpdated();

            DiffSourceText.Text  = $"{m.SourceWidth}\u00D7{m.SourceHeight} @ {m.SourceFps:F0} FPS";
            DiffOutputText.Text  = $"{m.OutputWidth}\u00D7{m.OutputHeight} @ {m.OutputFps:F0} FPS ({m.OutputDuration.TotalSeconds:F1}s)";
            DiffSavingsText.Text = $"-{Math.Max(0, m.PixelRateReductionPercent):F1}% DECODE LOAD  \u2022  LIVE";
            DiffResultGrid.Visibility = Visibility.Visible;
            ResultSummaryText.Text = "CALIBRATION COMPLETE  \u2022  SEAMLESS CARTRIDGE ENGAGED ON DESKTOP";
            ProgressPctText.Text = "100%";
        }
        catch (Exception ex)
        {
            ResultSummaryText.Text = $"CALIBRATION FAILED  \u2022  {ex.Message}";
            ProgressPctText.Text = "ERR";
        }
        finally
        {
            TranscodeProgress.Visibility = Visibility.Collapsed;
            OptimizeFileBtn.IsEnabled = true;
        }
    }
}