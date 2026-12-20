using System.Globalization;
using System.IO;
using System.Windows;
using Velopack;
using AuraDesk.Manager.Services;
using AuraDesk.Shared.Paths;
using Windows.Storage;

namespace AuraDesk.Manager;

public partial class App : Application
{
    private const string MutexName = @"Local\AuraDesk_Manager_SingleInstance";
    private const string ActivateEventName = @"Local\AuraDesk_Manager_Activate";

    private Mutex? _instanceMutex;
    private EventWaitHandle? _activateEvent;
    private RegisteredWaitHandle? _activateRegistration;

    static App()
    {
        VelopackApp.Build().Run();
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        _instanceMutex = new Mutex(initiallyOwned: true, MutexName, out bool createdNew);
        _activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateEventName);

        if (!createdNew)
        {
            _activateEvent.Set();
            Shutdown(0);
            return;
        }

        base.OnStartup(e);

        MainWindow window = new();
        MainWindow = window;
        window.Show();

        _activateRegistration = ThreadPool.RegisterWaitForSingleObject(
            _activateEvent,
            (_, _) => Dispatcher.BeginInvoke(() =>
            {
                if (MainWindow is { } w)
                {
                    if (w.WindowState == WindowState.Minimized)
                        w.WindowState = WindowState.Normal;
                    w.Activate();
                }
            }),
            null,
            Timeout.Infinite,
            executeOnlyOnce: false);

#if DEBUG
        if (e.Args.Length >= 3 && string.Equals(e.Args[0], "--gate2-verify", StringComparison.OrdinalIgnoreCase))
        {
            await RunGate2VerificationAsync(window, e.Args[1], e.Args[2]);
        }
        else if (e.Args.Length >= 2 && string.Equals(e.Args[0], "--gate3-verify", StringComparison.OrdinalIgnoreCase))
        {
            await RunGate3VerificationAsync(window, e.Args[1]);
        }
#endif
    }

#if DEBUG
    private static async Task RunGate2VerificationAsync(MainWindow window, string sourceMp4A, string sourceMp4B)
    {
        string reportPath = Path.Combine(AppPaths.LogsDir, "gate2_report.txt");
        try
        {
            await Task.Delay(250);
            var wpA = await window.Service.ImportMediaFileAsync(sourceMp4A);
            var wpB = await window.Service.ImportMediaFileAsync(sourceMp4B);

            _ = await window.Service.ActivateWallpaperAsync(wpA.Id);
            await Task.Delay(800);

            long switchMs = await window.Service.ActivateWallpaperAsync(wpB.Id);
            await Task.Delay(800);

            string activeFolder = wpB.FolderPath;
            await window.Service.DeleteWallpaperZeroLockAsync(wpB.Id, deleteLibraryFiles: true);
            bool folderDeleted = !Directory.Exists(activeFolder);

            File.WriteAllText(reportPath, $"PASS|SwitchMs={switchMs}|ActiveFolderDeleted={folderDeleted}");
        }
        catch (Exception ex)
        {
            File.WriteAllText(reportPath, $"FAIL|{ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            window.Close();
        }
    }

    private static async Task RunGate3VerificationAsync(MainWindow window, string raw4k60Path)
    {
        string reportPath = Path.Combine(AppPaths.LogsDir, "gate3_report.txt");
        try
        {
            await Task.Delay(250);

            // Measure raw un-looped seam jump first (bright cyan head vs crimson tail -> huge delta!)
            StorageFile rawFile = await StorageFile.GetFileFromPathAsync(Path.GetFullPath(raw4k60Path));
            double rawSeamDelta = await LaptopOptimizerService.MeasureBoundaryMeanRgbDeltaAsync(rawFile, TimeSpan.FromSeconds(5.0));

            // Run full 2-stage 4K60 -> Native Panel 30fps H.264 + 1.0s Head-Trimmed Seamless Loop!
            TranscodeMetrics m = await LaptopOptimizerService.OptimizeAndImportAsync(
                raw4k60Path,
                window.Service,
                new TranscodeOptions(UseHevc: false, TargetFps: 30, BakeSeamlessOneSecondLoop: true));

            _ = await window.Service.ActivateWallpaperAsync(m.ImportedItem.Id);

            File.WriteAllText(
                reportPath,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"PASS|Src={m.SourceWidth}x{m.SourceHeight}@{m.SourceFps:F0}({m.SourceDuration.TotalSeconds:F2}s)|" +
                    $"Out={m.OutputWidth}x{m.OutputHeight}@{m.OutputFps:F0}({m.OutputDuration.TotalSeconds:F2}s)|" +
                    $"ReductionPct={m.PixelRateReductionPercent:F1}|AudioStripped={m.AudioStripped}|" +
                    $"RawSeamDelta={rawSeamDelta:F1}|LoopSeamDelta={m.LoopSeamMeanRgbDelta:F1}"));
        }
        catch (Exception ex)
        {
            File.WriteAllText(reportPath, $"FAIL|{ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            window.Close();
        }
    }
#endif

    protected override void OnExit(ExitEventArgs e)
    {
        _activateRegistration?.Unregister(null);
        _activateEvent?.Dispose();
        _instanceMutex?.Dispose();
        base.OnExit(e);
    }
}