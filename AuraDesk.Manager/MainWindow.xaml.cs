using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Microsoft.Win32;
using AuraDesk.Manager.Services;
using AuraDesk.Manager.Views;
using AuraDesk.Shared.Ipc;
using AuraDesk.Shared.Models;
using AuraDesk.Shared.Paths;
using FluentWindow = Wpf.Ui.Controls.FluentWindow;
using ShapePath = System.Windows.Shapes.Path;

namespace AuraDesk.Manager;

public partial class MainWindow : FluentWindow
{
    private static readonly HashSet<string> DirectMediaExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".webm", ".mkv", ".mov", ".gif", ".jpg", ".jpeg", ".png", ".webp", ".bmp"
    };

    private readonly LibraryManagerService _libraryService = new();
    private readonly TelemetryMmfStore _telemetryStore = new();
    private readonly PropertySchemaRenderer _inspectorRenderer;
    private readonly DispatcherTimer _telemetryTimer;
    private readonly DispatcherTimer _toastTimer;

    private readonly LibraryPage _libraryPage;
    private readonly OverlaysPage _overlaysPage;
    private readonly PowerRulesPage _powerPage;

    private int _activeBayIndex;
    private bool _inspectorOpen;
    private bool _disposedHeadless;
    private long _lastKnownConfigTicks;
    private Action? _pendingToastUndo;
    private Func<Task>? _pendingToastCommit;

    public LibraryManagerService Service => _libraryService;

    public MainWindow(bool autoLaunchCoreDaemon = true)
    {
        InitializeComponent();
        ClampStartupDimensionsToWorkArea();
        if (autoLaunchCoreDaemon)
            EnsureCoreDaemonRunning();

        _inspectorRenderer = new PropertySchemaRenderer(_libraryService, msg => ShowToast(msg));
        _libraryPage = new LibraryPage(_libraryService, OnWallpaperSelectedForInspector);
        _overlaysPage = new OverlaysPage(_libraryService);
        _powerPage = new PowerRulesPage(_libraryService);

        PageHost.Content = _libraryPage;
        ApplyNavVisualState(0);
        UpdateClockButtonVisual();

        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(6) };
        _toastTimer.Tick += async (_, _) => await CommitAndHideToastAsync();

        _telemetryTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(500)
        };
        _telemetryTimer.Tick += (_, _) => RefreshShellStatus();
        if (autoLaunchCoreDaemon)
            _telemetryTimer.Start();

        RefreshShellStatus();
        Closed += OnWindowClosed;
    }

    internal async Task DisposeForHeadlessTestAsync()
    {
        if (_disposedHeadless) return;
        _disposedHeadless = true;
        _telemetryTimer.Stop();
        await CommitAndHideToastAsync();
        await _inspectorRenderer.DisposeAsync();
        _telemetryStore.Dispose();
        _libraryService.Dispose();
    }

    private void ClampStartupDimensionsToWorkArea()
    {
        Rect wa = SystemParameters.WorkArea;
        if (wa.Width <= 0 || wa.Height <= 0) return;

        double maxW = Math.Max(640.0, wa.Width - 16.0);
        double maxH = Math.Max(480.0, wa.Height - 16.0);
        double minW = Math.Min(MinWidth, maxW);
        double minH = Math.Min(MinHeight, maxH);

        double targetW = Math.Min(1200.0, Math.Floor(wa.Width * 0.92));
        double targetH = Math.Min(750.0, Math.Floor(wa.Height * 0.91));
        Width  = Math.Clamp(targetW, minW, maxW);
        Height = Math.Clamp(targetH, minH, maxH);
    }

    public async void ShowToast(string message, string? actionLabel = null, Action? onAction = null, Func<Task>? onExpireCommit = null, bool isWarning = false)
    {
        await CommitAndHideToastAsync();
        _pendingToastUndo = onAction;
        _pendingToastCommit = onExpireCommit;

        ToastDot.Fill = (Brush)FindResource(isWarning ? "OchreAmberBrush" : "PhosphorJadeBrush");
        ToastMessageText.Text = message;

        if (!string.IsNullOrWhiteSpace(actionLabel) && onAction is not null)
        {
            ToastActionBtn.Content = actionLabel;
            ToastActionBtn.Visibility = Visibility.Visible;
        }
        else
        {
            ToastActionBtn.Visibility = Visibility.Collapsed;
        }

        ToastBanner.Visibility = Visibility.Visible;
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    private async void OnToastActionClick(object sender, RoutedEventArgs e)
    {
        _toastTimer.Stop();
        Action? undo = _pendingToastUndo;
        _pendingToastUndo = null;
        _pendingToastCommit = null;
        ToastBanner.Visibility = Visibility.Collapsed;
        undo?.Invoke();
        await _libraryPage.RefreshGalleryAsync();
    }

    private async Task CommitAndHideToastAsync()
    {
        _toastTimer.Stop();
        ToastBanner.Visibility = Visibility.Collapsed;
        _pendingToastUndo = null;
        Func<Task>? commit = _pendingToastCommit;
        _pendingToastCommit = null;
        if (commit is not null)
        {
            try { await commit(); } catch { }
        }
    }

    private void OnToggleDesktopClockClick(object sender, RoutedEventArgs e)
    {
        _libraryService.ReloadFromDisk();
        bool nextState = !_libraryService.Config.ShowBatteryClockOverlay;
        _libraryService.Config.ShowBatteryClockOverlay = nextState;
        _libraryService.SaveSettingsAndNotify();
        _lastKnownConfigTicks = GetConfigFileTicks();

        UpdateClockButtonVisual();
        if (_activeBayIndex == 1)
            SwitchToBay(1);

        ShowToast(
            nextState
                ? "Desktop Clock enabled on your wallpaper."
                : "Desktop Clock hidden.",
            "Clock Settings",
            () => SwitchToBay(1));
    }

    private void UpdateClockButtonVisual()
    {
        bool clockOn = _libraryService.Config.ShowBatteryClockOverlay;
        ToggleClockLabel.Text = clockOn ? "Clock: On" : "Clock: Off";
        ToggleClockIcon.Stroke = (Brush)FindResource(clockOn ? "PhosphorJadeBrush" : "InkSecondaryBrush");
        ToggleClockBtn.BorderBrush = (Brush)FindResource(clockOn ? "PhosphorJadeBorderBrush" : "ModuleBorderBrush");
    }

    private static long GetConfigFileTicks()
    {
        try { return File.Exists(AppPaths.ConfigPath) ? File.GetLastWriteTimeUtc(AppPaths.ConfigPath).Ticks : 0L; }
        catch { return 0L; }
    }

    private void OnWallpaperSelectedForInspector(WallpaperItem? item)
    {
        _inspectorRenderer.PopulateInspectorControls(InspectorStack, item);
    }

    public void OpenInspectorForWallpaper(WallpaperItem? item)
    {
        if (_activeBayIndex != 0) SwitchToBay(0);
        _inspectorRenderer.PopulateInspectorControls(InspectorStack, item);
        SetInspectorDrawerOpen(true);
    }

    private void SetInspectorDrawerOpen(bool open)
    {
        _inspectorOpen = open;
        bool visible = open && _activeBayIndex == 0;
        InspectorColumn.Width = visible ? new GridLength(304) : new GridLength(0);
        InspectorBayBorder.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        ToggleInspectorBtn.Background = (Brush)FindResource(visible ? "CobaltPulseBrush" : "KeycapRestBrush");
    }

    private void OnToggleInspectorClick(object sender, RoutedEventArgs e)
    {
        if (_activeBayIndex != 0) SwitchToBay(0);
        SetInspectorDrawerOpen(!_inspectorOpen);
    }

    private void OnCloseInspectorClick(object sender, RoutedEventArgs e) => SetInspectorDrawerOpen(false);

    public static string ResolveCoreDaemonExePath()
    {
        string corePath = Path.Combine(AppContext.BaseDirectory, "AuraDesk.Core.exe");
        if (!File.Exists(corePath))
        {
            string cfg = AppContext.BaseDirectory.Contains("Release", StringComparison.OrdinalIgnoreCase) ? "Release" : "Debug";
            corePath = Path.GetFullPath(Path.Combine(
                AppContext.BaseDirectory, "..", "..", "..", "..",
                "AuraDesk.Core", "bin", cfg, "net10.0-windows", "AuraDesk.Core.exe"));
        }
        return corePath;
    }

    private static void EnsureCoreDaemonRunning()
    {
        if (Mutex.TryOpenExisting(@"Local\AuraDesk_Core_SingleInstance", out Mutex? existing))
        {
            existing.Dispose();
            return;
        }
        string corePath = ResolveCoreDaemonExePath();
        if (File.Exists(corePath))
        {
            // UseShellExecute = true ensures Core never inherits redirected parent stdout/stderr pipes!
            _ = Process.Start(new ProcessStartInfo(corePath, "--silent")
            {
                UseShellExecute = true,
                WindowStyle = ProcessWindowStyle.Hidden
            });
        }
    }

    private void RefreshShellStatus()
    {
        long diskTicks = GetConfigFileTicks();
        if (diskTicks != 0 && diskTicks != _lastKnownConfigTicks)
        {
            _lastKnownConfigTicks = diskTicks;
            _libraryService.ReloadFromDisk();
        }
        UpdateClockButtonVisual();

        Brush jade   = (Brush)FindResource("PhosphorJadeBrush");
        Brush cobalt = (Brush)FindResource("CobaltPulseBrush");
        Brush amber  = (Brush)FindResource("OchreAmberBrush");

        if (_telemetryStore.TryRead(out RuntimeStatusSnapshot snap))
        {
            double coreMb = snap.CoreWorkingSetBytes / (1024.0 * 1024.0);
            bool paused = _libraryService.Config.PowerMode == PowerOverrideMode.ForcePaused;

            if (paused)
            {
                StatusLedPip.Fill = amber;
                DeckStateText.Text = "Paused \u2014 Showing Windows Wallpaper";
                BatteryNoticeBar.Visibility = Visibility.Collapsed;
            }
            else
            {
                (StatusLedPip.Fill, DeckStateText.Text) = snap.State switch
                {
                    OperatingState.AcLive => (cobalt, snap.IsOnBattery != 0 ? "Playing Live on Battery" : "Live Motion Active"),
                    OperatingState.BatteryLivingStill => (jade, snap.IsOnBattery != 0 ? "Battery Saver \u2014 Static Clock" : "Static Clock Mode"),
                    OperatingState.AcOccludedSoftFreeze or OperatingState.AcOccludedDeepSuspend => (jade, "Paused Behind Open Windows"),
                    OperatingState.FocusHubActive => (amber, "25m Focus Timer Active"),
                    OperatingState.SafeMode => (amber, "Safe Mode \u2014 Click Tray to Resume"),
                    _ => (jade, "Ready")
                };

                bool showBatteryChoiceBar = snap.IsOnBattery != 0
                                            && snap.State == OperatingState.BatteryLivingStill
                                            && _libraryService.Config.PowerMode == PowerOverrideMode.Automatic;
                BatteryNoticeBar.Visibility = showBatteryChoiceBar ? Visibility.Visible : Visibility.Collapsed;
            }

            TeleRamText.Text  = $"{coreMb:F1} MB (Target < 25 MB)";
            TeleWebText.Text  = snap.WebWorkerProcessId > 0 ? $"Running (PID {snap.WebWorkerProcessId})" : "Off (0 MB RAM)";
            TeleOcclText.Text = snap.MaxOcclusionTileCount >= 61 ? "Covered (0% GPU)" : $"Visible ({snap.MaxOcclusionTileCount}/64)";
            TeleGpuText.Text  = snap.IsDgpuMuxOnly != 0 ? "Discrete GPU Only" : "Integrated Eco GPU";
        }
        else
        {
            StatusLedPip.Fill = amber;
            DeckStateText.Text = "Starting Background Service...";
            BatteryNoticeBar.Visibility = Visibility.Collapsed;
        }
    }

    private void OnPreviewLive20sClick(object sender, RoutedEventArgs e)
    {
        _libraryService.ReloadFromDisk();
        _libraryService.Config.PreviewLiveUntilUtcTicks = DateTime.UtcNow.AddSeconds(20).Ticks;
        _libraryService.SaveSettingsAndNotify();
        ShowToast("Previewing live motion on your desktop for 20 seconds...");
    }

    private void OnAllowOnBatteryClick(object sender, RoutedEventArgs e)
    {
        _libraryService.ReloadFromDisk();
        _libraryService.Config.BatteryPolicy = BatteryMotionPolicy.PlayUntilBatterySaver;
        _libraryService.SaveSettingsAndNotify();

        ShowToast("Live wallpapers enabled on battery (auto-pauses in Battery Saver).", "Undo", () =>
        {
            _libraryService.ReloadFromDisk();
            _libraryService.Config.BatteryPolicy = BatteryMotionPolicy.EcoStillOnBattery;
            _libraryService.SaveSettingsAndNotify();
        });
    }

    private void OnStartFocusNowClick(object sender, RoutedEventArgs e)
    {
        _libraryService.ReloadFromDisk();
        _libraryService.Config.ForceFocusSessionUntilUtcTicks = DateTime.UtcNow.AddMinutes(25).Ticks;
        _libraryService.SaveSettingsAndNotify();
    }

    private void OnToggleTelemetryDrawerClick(object sender, RoutedEventArgs e)
    {
        bool opening = TelemetryDrawer.Visibility != Visibility.Visible;
        TelemetryDrawer.Visibility = opening ? Visibility.Visible : Visibility.Collapsed;
        DrawerChevron.Text = opening ? "  \u25B4" : "  \u25BE";
    }

    private void OnNavBayClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && int.TryParse(btn.Tag?.ToString(), out int bayIndex))
            SwitchToBay(bayIndex);
    }

    public void SwitchToBay(int bayIndex)
    {
        _activeBayIndex = bayIndex;
        ApplyNavVisualState(bayIndex);

        PageHost.Content = bayIndex switch
        {
            1 => new OverlaysPage(_libraryService),
            2 => _powerPage,
            _ => _libraryPage
        };

        ToggleInspectorBtn.Visibility = bayIndex == 0 ? Visibility.Visible : Visibility.Collapsed;
        SetInspectorDrawerOpen(_inspectorOpen && bayIndex == 0);

        DoubleAnimation fade = new(0.4, 1.0, TimeSpan.FromMilliseconds(130));
        DoubleAnimation slide = new(6.0, 0.0, TimeSpan.FromMilliseconds(130))
        {
            EasingFunction = new QuinticEase { EasingMode = EasingMode.EaseOut }
        };
        PageHost.BeginAnimation(OpacityProperty, fade);
        PageSlideTransform.BeginAnimation(TranslateTransform.YProperty, slide);
    }

    private void ApplyNavVisualState(int selectedIndex)
    {
        Button[] buttons = [NavBtn0, NavBtn1, NavBtn2];
        Brush surface    = (Brush)FindResource("ModuleSurfaceBrush");
        Brush catchlight = (Brush)FindResource("ModuleTopCatchlightBrush");
        Brush vermilion  = (Brush)FindResource("SignalVermilionBrush");
        Brush inkPrimary = (Brush)FindResource("InkPrimaryBrush");
        Brush inkSec     = (Brush)FindResource("InkSecondaryBrush");

        for (int i = 0; i < buttons.Length; i++)
        {
            Button b = buttons.ElementAt(i);
            b.ApplyTemplate();
            if (b.Template.FindName("NavCard", b) is Border card &&
                b.Template.FindName("ActiveBar", b) is Border bar &&
                b.Template.FindName("NavIcon", b) is ShapePath icon &&
                b.Template.FindName("NavLabel", b) is TextBlock label)
            {
                bool active = (i == selectedIndex);
                card.Background  = active ? surface : Brushes.Transparent;
                card.BorderBrush = active ? catchlight : Brushes.Transparent;
                bar.Background   = active ? vermilion : Brushes.Transparent;
                icon.Stroke      = active ? vermilion : inkSec;
                label.Foreground = active ? inkPrimary : inkSec;
                label.FontWeight = active ? FontWeights.SemiBold : FontWeights.Medium;
            }
        }
    }

    public async void PromptUnifiedImportDialog()
    {
        OpenFileDialog dlg = new()
        {
            Title = "Add Wallpaper (Video, Image, HTML Scene, or .ZIP Pack)",
            Multiselect = true,
            Filter = "All Supported Wallpapers|*.mp4;*.webm;*.mkv;*.mov;*.gif;*.jpg;*.jpeg;*.png;*.webp;*.bmp;*.zip;*.html;*.htm|Videos (*.mp4;*.webm;*.mov;*.mkv)|*.mp4;*.webm;*.mov;*.mkv|Images & GIFs (*.jpg;*.png;*.webp;*.gif)|*.jpg;*.jpeg;*.png;*.webp;*.gif;*.bmp|Web Scenes & Packs (*.zip;*.html)|*.zip;*.html;*.htm"
        };
        if (dlg.ShowDialog(this) == true)
            await ImportUniversalPathsAsync(dlg.FileNames);
    }

    private void OnQuickImportClick(object sender, RoutedEventArgs e) => PromptUnifiedImportDialog();

    private void OnRestoreWallpaperClick(object sender, RoutedEventArgs e)
    {
        _libraryService.ReloadFromDisk();
        PowerOverrideMode prev = _libraryService.Config.PowerMode;
        _libraryService.Config.PowerMode = PowerOverrideMode.ForcePaused;
        _libraryService.SaveSettingsAndNotify();
        RefreshShellStatus();

        ShowToast("Paused AuraDesk and restored your Windows wallpaper.", "Resume", () =>
        {
            _libraryService.ReloadFromDisk();
            _libraryService.Config.PowerMode = prev == PowerOverrideMode.ForcePaused ? PowerOverrideMode.Automatic : prev;
            _libraryService.SaveSettingsAndNotify();
            RefreshShellStatus();
        });
    }

    private void OnWindowPreviewDragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.Copy;
            DropZoneOverlay.Visibility = Visibility.Visible;
            e.Handled = true;
        }
    }

    private void OnWindowDragLeave(object sender, DragEventArgs e) =>
        DropZoneOverlay.Visibility = Visibility.Collapsed;

    private async void OnWindowDrop(object sender, DragEventArgs e)
    {
        DropZoneOverlay.Visibility = Visibility.Collapsed;
        if (e.Data.GetData(DataFormats.FileDrop) is string[] dropped && dropped.Length > 0)
            await ImportUniversalPathsAsync(dropped);
    }

    public async Task ImportUniversalPathsAsync(IEnumerable<string> paths)
    {
        _libraryService.ReloadFromDisk();
        if (_libraryService.Config.PowerMode == PowerOverrideMode.ForcePaused)
            _libraryService.Config.PowerMode = PowerOverrideMode.Automatic;

        WallpaperItem? lastImported = null;
        int unsupportedCount = 0;

        foreach (string p in paths)
        {
            if (Directory.Exists(p))
            {
                WallpaperItem? pkg = await _libraryService.ImportPackageDirectoryAsync(p, allowSingleHtmlFallback: true);
                if (pkg is not null) lastImported = pkg;
                else unsupportedCount++;
            }
            else if (File.Exists(p))
            {
                string ext = Path.GetExtension(p);
                if (string.Equals(ext, ".zip", StringComparison.OrdinalIgnoreCase))
                {
                    WallpaperItem? zipped = await ImportZipArchiveAsync(p);
                    if (zipped is not null) lastImported = zipped;
                    else unsupportedCount++;
                }
                else if (string.Equals(ext, ".html", StringComparison.OrdinalIgnoreCase) || string.Equals(ext, ".htm", StringComparison.OrdinalIgnoreCase))
                {
                    WallpaperItem? htmlItem = await _libraryService.ImportStandaloneHtmlFileAsync(p);
                    if (htmlItem is not null) lastImported = htmlItem;
                    else unsupportedCount++;
                }
                else if (DirectMediaExtensions.Contains(ext))
                {
                    lastImported = await _libraryService.ImportMediaFileAsync(p);
                }
                else unsupportedCount++;
            }
        }

        if (lastImported is not null)
        {
            _ = await _libraryService.ActivateWallpaperAsync(lastImported.Id);
            await _libraryPage.RefreshGalleryAsync();
            SwitchToBay(0);
            OnWallpaperSelectedForInspector(_libraryService.GetWallpaperById(lastImported.Id) ?? lastImported);
            ShowToast($"Applied '{lastImported.Title}' to your desktop.");
        }
        else if (unsupportedCount > 0)
        {
            ShowToast("Unsupported file or folder — try MP4, WebM, GIF, PNG, JPG, HTML, or a .ZIP wallpaper pack.", isWarning: true);
        }
    }

    private async Task<WallpaperItem?> ImportZipArchiveAsync(string zipPath)
    {
        string extractDir = Path.Combine(Path.GetTempPath(), $"auradesk_zip_{Guid.NewGuid():N}");
        Directory.CreateDirectory(extractDir);
        try
        {
            ZipFile.ExtractToDirectory(zipPath, extractDir);
            WallpaperItem? pkg = await _libraryService.ImportPackageDirectoryAsync(extractDir, allowSingleHtmlFallback: true);
            if (pkg is not null)
            {
                if (pkg.Title == "Untitled Wallpaper" || pkg.Title.StartsWith("auradesk_zip_", StringComparison.OrdinalIgnoreCase))
                    _ = _libraryService.MutateWallpaper(pkg.Id, w => w.Title = Path.GetFileNameWithoutExtension(zipPath));
                return _libraryService.GetWallpaperById(pkg.Id) ?? pkg;
            }

            string[] subDirs = Directory.GetDirectories(extractDir);
            if (subDirs.Length == 1)
            {
                pkg = await _libraryService.ImportPackageDirectoryAsync(subDirs[0], allowSingleHtmlFallback: true);
                if (pkg is not null) return pkg;
            }

            string? media = Directory.EnumerateFiles(extractDir, "*.*", SearchOption.AllDirectories)
                .FirstOrDefault(f => DirectMediaExtensions.Contains(Path.GetExtension(f)));
            if (media is not null)
            {
                WallpaperItem item = await _libraryService.ImportMediaFileAsync(media);
                _ = _libraryService.MutateWallpaper(item.Id, w => w.Title = Path.GetFileNameWithoutExtension(zipPath));
                return _libraryService.GetWallpaperById(item.Id) ?? item;
            }
            return null;
        }
        catch { return null; }
        finally { try { Directory.Delete(extractDir, recursive: true); } catch { } }
    }

    private async void OnWindowClosed(object? sender, EventArgs e)
    {
        if (_disposedHeadless) return;
        _telemetryTimer.Stop();
        await CommitAndHideToastAsync();
        await _inspectorRenderer.DisposeAsync();
        _telemetryStore.Dispose();
        _libraryService.Dispose();
        Application.Current.Shutdown(0);
    }
}
