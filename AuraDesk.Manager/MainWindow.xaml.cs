using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using Wpf.Ui.Controls;
using AuraDesk.Manager.Services;
using AuraDesk.Manager.Views;
using AuraDesk.Shared.Ipc;
using AuraDesk.Shared.Models;

namespace AuraDesk.Manager;

public partial class MainWindow : FluentWindow
{
    private readonly LibraryManagerService _libraryService = new();
    private readonly TelemetryMmfStore _telemetryStore = new();
    private readonly PropertySchemaRenderer _inspectorRenderer;
    private readonly DispatcherTimer _telemetryTimer;

    private readonly LibraryPage _libraryPage;
    private readonly OptimizeImportPage _optimizerPage;
    private readonly OverlaysPage _overlaysPage;
    private readonly PowerRulesPage _powerPage;

    public LibraryManagerService Service => _libraryService;

    public MainWindow()
    {
        InitializeComponent();
        EnsureCoreDaemonRunning();

        _inspectorRenderer = new PropertySchemaRenderer(() => _libraryService.SaveSettingsAndNotify());
        _libraryPage = new LibraryPage(_libraryService, item => _inspectorRenderer.PopulateInspectorControls(InspectorStack, item));
        _optimizerPage = new OptimizeImportPage(_libraryService, () => _libraryPage.RefreshGalleryAsync());
        _overlaysPage = new OverlaysPage(_libraryService);
        _powerPage = new PowerRulesPage(_libraryService);

        PageHost.Content = _libraryPage;

        _telemetryTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(500)
        };
        _telemetryTimer.Tick += (_, _) => RefreshTelemetryFooter();
        _telemetryTimer.Start();
        RefreshTelemetryFooter();

        Closed += OnWindowClosed;
    }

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
        {
            _ = Process.Start(new ProcessStartInfo(corePath) { UseShellExecute = false });
        }
    }

    private void RefreshTelemetryFooter()
    {
        if (_telemetryStore.TryRead(out RuntimeStatusSnapshot snap))
        {
            double coreMb = snap.CoreWorkingSetBytes / (1024.0 * 1024.0);
            string webStr = snap.WebWorkerProcessId > 0 ? $"WebPID {snap.WebWorkerProcessId}" : "0 Edge Processes";
            StatusStateText.Text = $"Daemon: {snap.State} • {(snap.IsOnBattery != 0 ? "Battery" : "AC Power")}";
            StatusMetricsText.Text = $"Core RAM: {coreMb:F2} MB • {webStr} • Occlusion: {snap.MaxOcclusionTileCount}/64";
        }
        else
        {
            StatusStateText.Text = "AuraDesk.Core Daemon Offline";
            StatusMetricsText.Text = "Launch AuraDesk.Core.exe to activate live desktop";
        }
    }

    private void OnNavLibraryClick(object sender, RoutedEventArgs e) => PageHost.Content = _libraryPage;
    private void OnNavOptimizerClick(object sender, RoutedEventArgs e) => PageHost.Content = _optimizerPage;
    private void OnNavOverlaysClick(object sender, RoutedEventArgs e) => PageHost.Content = _overlaysPage;
    private void OnNavPowerClick(object sender, RoutedEventArgs e) => PageHost.Content = _powerPage;

    private async void OnWindowClosed(object? sender, EventArgs e)
    {
        _telemetryTimer.Stop();
        await _inspectorRenderer.DisposeAsync();
        _telemetryStore.Dispose();
        _libraryService.Dispose();

        // Strict SLA: Manager.exe exits 100% on window close -> 0 MB UI RAM!
        Application.Current.Shutdown(0);
    }
}