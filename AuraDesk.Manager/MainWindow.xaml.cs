using System.Diagnostics;
using System.IO;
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
using FluentWindow = Wpf.Ui.Controls.FluentWindow;

namespace AuraDesk.Manager;

public partial class MainWindow : FluentWindow
{
    private static readonly HashSet<string> SupportedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".webm", ".mkv", ".mov", ".gif", ".jpg", ".jpeg", ".png", ".webp", ".bmp", ".html", ".htm"
    };

    private readonly LibraryManagerService _libraryService = new();
    private readonly TelemetryMmfStore _telemetryStore = new();
    private readonly PropertySchemaRenderer _inspectorRenderer;
    private readonly DispatcherTimer _telemetryTimer;

    private LibraryPage _libraryPage;
    private readonly OptimizeImportPage _optimizerPage;
    private readonly OverlaysPage _overlaysPage;
    private readonly PowerRulesPage _powerPage;
    private int _activeBayIndex;

    public LibraryManagerService Service => _libraryService;

    public MainWindow()
    {
        InitializeComponent();
        EnsureCoreDaemonRunning();

        _inspectorRenderer = new PropertySchemaRenderer(() => _libraryService.SaveSettingsAndNotify());
        _libraryPage = new LibraryPage(_libraryService, OnWallpaperSelectedForInspector);
        _optimizerPage = new OptimizeImportPage(_libraryService, () => _libraryPage.RefreshGalleryAsync());
        _overlaysPage = new OverlaysPage(_libraryService);
        _powerPage = new PowerRulesPage(_libraryService);

        PageHost.Content = _libraryPage;
        ApplyNavVisualState(0);

        _telemetryTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(500)
        };
        _telemetryTimer.Tick += (_, _) => RefreshInstrumentDeck();
        _telemetryTimer.Start();
        RefreshInstrumentDeck();

        Closed += OnWindowClosed;
    }

    private void OnWallpaperSelectedForInspector(WallpaperItem? item) =>
        _inspectorRenderer.PopulateInspectorControls(InspectorStack, item);

    private static void EnsureCoreDaemonRunning()
    {
        if (Mutex.TryOpenExisting(@"Local\AuraDesk_Core_SingleInstance", out Mutex? existing))
        {
            existing.Dispose();
            return;
        }

        string corePath = Path.Combine(AppContext.BaseDirectory, "AuraDesk.Core.exe");
        if (!File.Exists(corePath))
        {
            string cfg = AppContext.BaseDirectory.Contains("Release", StringComparison.OrdinalIgnoreCase) ? "Release" : "Debug";
            corePath = Path.GetFullPath(Path.Combine(
                AppContext.BaseDirectory, "..", "..", "..", "..",
                "AuraDesk.Core", "bin", cfg, "net10.0-windows", "AuraDesk.Core.exe"));
        }

        if (File.Exists(corePath))
            _ = Process.Start(new ProcessStartInfo(corePath) { UseShellExecute = false });
    }

    private void RefreshInstrumentDeck()
    {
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
                DeckStateText.Text = "ENGINE PAUSED";
                DeckSubText.Text = "OS WALLPAPER ACTIVE";
            }
            else
            {
                (StatusLedPip.Fill, DeckStateText.Text, DeckSubText.Text) = snap.State switch
                {
                    OperatingState.AcLive => (cobalt, "AC LIVE  \u2022  HARDWARE", "iGPU ACCELERATED"),
                    OperatingState.BatteryLivingStill => (jade, "LIVING STILL  \u2022  0% GPU", snap.IsOnBattery != 0 ? "BATTERY ECO" : "ECO LOCKED"),
                    OperatingState.AcOccludedSoftFreeze or OperatingState.AcOccludedDeepSuspend => (jade, "OCCLUDED  \u2022  0% GPU", "DESKTOP COVERED"),
                    OperatingState.FocusHubActive => (amber, "FOCUS HUB  \u2022  OLED", "CHRONOMETER ACTIVE"),
                    OperatingState.SafeMode => (amber, "SAFE MODE", "GUARD TRIPPED"),
                    _ => (jade, "STANDBY", "ZERO WAKE")
                };
            }

            TeleRamText.Text  = $"{coreMb:F2} MB / 25.0 MB";
            TeleWebText.Text  = snap.WebWorkerProcessId > 0 ? $"ACTIVE (PID {snap.WebWorkerProcessId})" : "TERMINATED (0 MB)";
            TeleOcclText.Text = $"{snap.MaxOcclusionTileCount} / 64 TILES";
            TeleGpuText.Text  = snap.IsDgpuMuxOnly != 0 ? "dGPU MUX ONLY" : "iGPU ECO PINNED";
        }
        else
        {
            StatusLedPip.Fill = amber;
            DeckStateText.Text = "DAEMON OFFLINE";
            DeckSubText.Text = "RECONNECTING";
        }
    }

    private void OnToggleTelemetryDrawerClick(object sender, RoutedEventArgs e)
    {
        bool opening = TelemetryDrawer.Visibility != Visibility.Visible;
        TelemetryDrawer.Visibility = opening ? Visibility.Visible : Visibility.Collapsed;
        DrawerChevron.Text = opening ? "  \u25B4" : "  \u25BE";
    }

    private void OnNavBayClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || !int.TryParse(btn.Tag?.ToString(), out int bayIndex))
            return;

        SwitchToBay(bayIndex);
    }

    public void SwitchToBay(int bayIndex)
    {
        _activeBayIndex = bayIndex;
        ApplyNavVisualState(bayIndex);

        (ActiveBayTag.Text, PageHost.Content, InspectorColumn.Width) = bayIndex switch
        {
            1 => ("02 // LOOP & POWER LAB", (object)_optimizerPage, new GridLength(0)),
            2 => ("03 // AMBIENT OVERLAYS", _overlaysPage, new GridLength(0)),
            3 => ("04 // POWER & DISPLAYS", _powerPage, new GridLength(0)),
            _ => ("01 // WALLPAPER DECK", _libraryPage, new GridLength(278))
        };

        InspectorBayBorder.Visibility = bayIndex == 0 ? Visibility.Visible : Visibility.Collapsed;

        DoubleAnimation fade = new(0.35, 1.0, TimeSpan.FromMilliseconds(140));
        DoubleAnimation slide = new(7.0, 0.0, TimeSpan.FromMilliseconds(140))
        {
            EasingFunction = new QuinticEase { EasingMode = EasingMode.EaseOut }
        };
        PageHost.BeginAnimation(OpacityProperty, fade);
        PageSlideTransform.BeginAnimation(TranslateTransform.YProperty, slide);
    }

    private void ApplyNavVisualState(int selectedIndex)
    {
        Button[] buttons = [NavBtn0, NavBtn1, NavBtn2, NavBtn3];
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
                card.Child is Grid g && g.Children.OfType<StackPanel>().FirstOrDefault() is StackPanel sp &&
                sp.Children.OfType<TextBlock>().LastOrDefault() is TextBlock title)
            {
                bool active = (i == selectedIndex);
                card.Background = active ? surface : Brushes.Transparent;
                card.BorderBrush = active ? catchlight : Brushes.Transparent;
                bar.Background = active ? vermilion : Brushes.Transparent;
                title.Foreground = active ? inkPrimary : inkSec;
                title.FontWeight = active ? FontWeights.SemiBold : FontWeights.Medium;
            }
        }
    }

    private async void OnQuickImportClick(object sender, RoutedEventArgs e)
    {
        OpenFileDialog dlg = new()
        {
            Title = "Import Wallpaper Cartridge",
            Filter = "Supported Media|*.mp4;*.webm;*.mkv;*.mov;*.gif;*.jpg;*.jpeg;*.png;*.webp;*.bmp|All Files|*.*"
        };

        if (dlg.ShowDialog(this) == true)
            await ImportAndActivatePathsAsync([dlg.FileName]);
    }

    private void OnRestoreWallpaperClick(object sender, RoutedEventArgs e)
    {
        _libraryService.Config.PowerMode = PowerOverrideMode.ForcePaused;
        _libraryService.SaveSettingsAndNotify();
        RefreshInstrumentDeck();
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
            await ImportAndActivatePathsAsync(dropped);
    }

    private async Task ImportAndActivatePathsAsync(IEnumerable<string> paths)
    {
        if (_libraryService.Config.PowerMode == PowerOverrideMode.ForcePaused)
            _libraryService.Config.PowerMode = PowerOverrideMode.Automatic;

        WallpaperItem? lastImported = null;
        foreach (string p in paths)
        {
            if (Directory.Exists(p))
                lastImported = await _libraryService.ImportPackageDirectoryAsync(p) ?? lastImported;
            else if (File.Exists(p) && SupportedExtensions.Contains(Path.GetExtension(p)))
                lastImported = await _libraryService.ImportMediaFileAsync(p);
        }

        if (lastImported is not null)
        {
            _ = await _libraryService.ActivateWallpaperAsync(lastImported.Id);
            _libraryPage = new LibraryPage(_libraryService, OnWallpaperSelectedForInspector);
            SwitchToBay(0);
            OnWallpaperSelectedForInspector(lastImported);
        }
    }

    private async void OnWindowClosed(object? sender, EventArgs e)
    {
        _telemetryTimer.Stop();
        await _inspectorRenderer.DisposeAsync();
        _telemetryStore.Dispose();
        _libraryService.Dispose();
        Application.Current.Shutdown(0);
    }
}