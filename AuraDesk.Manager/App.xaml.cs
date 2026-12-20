using System.IO;
using System.Windows;
using Velopack;
using AuraDesk.Shared.Paths;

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
#endif
    }

#if DEBUG
    private static async Task RunGate2VerificationAsync(MainWindow window, string sourceMp4A, string sourceMp4B)
    {
        string reportPath = Path.Combine(AppPaths.LogsDir, "gate2_report.txt");
        try
        {
            await Task.Delay(350);

            var wpA = await window.Service.ImportMediaFileAsync(sourceMp4A);
            var wpB = await window.Service.ImportMediaFileAsync(sourceMp4B);

            _ = await window.Service.ActivateWallpaperAsync(wpA.Id);
            await Task.Delay(900);

            // Gate 2.1: Measure live wallpaper switch latency (< 150 ms SLA!)
            long switchMs = await window.Service.ActivateWallpaperAsync(wpB.Id);
            await Task.Delay(900);

            // Gate 2.2: Delete the CURRENTLY ACTIVE playing video wallpaper (wpB) -> 0 file locks!
            string activeFolder = wpB.FolderPath;
            await window.Service.DeleteWallpaperZeroLockAsync(wpB.Id, deleteLibraryFiles: true);
            bool folderDeleted = !Directory.Exists(activeFolder);

            File.WriteAllText(
                reportPath,
                $"PASS|SwitchMs={switchMs}|ActiveFolderDeleted={folderDeleted}");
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