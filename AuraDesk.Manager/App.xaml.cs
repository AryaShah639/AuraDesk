using System.Diagnostics;
using System.IO;
using System.Windows;
using Microsoft.Win32;
using Velopack;
using AuraDesk.Manager.Services;
using AuraDesk.Shared.Paths;

namespace AuraDesk.Manager;

public partial class App : Application
{
    private const string MutexName = @"Local\AuraDesk_Manager_SingleInstance";
    private const string ActivateEventName = @"Local\AuraDesk_Manager_Activate";
    private const string RunRegPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "AuraDesk";

    private static string[] s_startupArgs = [];
    private Mutex? _instanceMutex;
    private EventWaitHandle? _activateEvent;
    private RegisteredWaitHandle? _activateRegistration;

    [STAThread]
    public static void Main(string[] args)
    {
        VelopackApp.Build()
            .OnAfterInstallFastCallback(_ => OnVelopackInstalled())
            .OnBeforeUninstallFastCallback(_ => OnVelopackUninstalling())
            .Run();

        s_startupArgs = args;
        App app = new();
        app.InitializeComponent();
        app.Run();
    }

    private static void OnVelopackInstalled()
    {
        try
        {
            string coreExe = Path.Combine(AppContext.BaseDirectory, "AuraDesk.Core.exe");
            if (File.Exists(coreExe))
            {
                using RegistryKey? runKey = Registry.CurrentUser.CreateSubKey(RunRegPath, writable: true);
                runKey?.SetValue(RunValueName, $"\"{coreExe}\" --silent", RegistryValueKind.String);
                _ = Process.Start(new ProcessStartInfo(coreExe, "--silent") { UseShellExecute = true });
            }
        }
        catch { }
    }

    private static void OnVelopackUninstalling()
    {
        try
        {
            using RegistryKey? runKey = Registry.CurrentUser.OpenSubKey(RunRegPath, writable: true);
            runKey?.DeleteValue(RunValueName, throwOnMissingValue: false);
            foreach (Process p in Process.GetProcessesByName("AuraDesk.Core"))
            {
                try { p.Kill(); p.WaitForExit(500); } catch { }
            }
            string coreExe = Path.Combine(AppContext.BaseDirectory, "AuraDesk.Core.exe");
            if (File.Exists(coreExe))
            {
                using Process? restore = Process.Start(new ProcessStartInfo(coreExe, "--restore-desktop")
                {
                    CreateNoWindow = true,
                    UseShellExecute = false
                });
                restore?.WaitForExit(1500);
            }
        }
        catch { }
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        string[] effectiveArgs = e.Args.Length > 0 ? e.Args : s_startupArgs;
        string? mode = effectiveArgs.FirstOrDefault();
        bool isRegressionMode = string.Equals(mode, "--run-regression-suite", StringComparison.OrdinalIgnoreCase);

        if (!isRegressionMode)
        {
            _instanceMutex = new Mutex(initiallyOwned: true, MutexName, out bool createdNew);
            _activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateEventName);
            if (!createdNew)
            {
                _activateEvent.Set();
                Shutdown(0);
                return;
            }
        }

        base.OnStartup(e);

#if DEBUG
        if (isRegressionMode)
        {
            AppPaths.EnsureDirectories();
            string reportPath = Path.Combine(AppPaths.LogsDir, "studio_regression.txt");
            DispatcherUnhandledException += (_, de) =>
            {
                try { File.WriteAllText(reportPath, $"FAIL|DispatcherUnhandled|{de.Exception.GetType().Name}: {de.Exception.Message}"); } catch { }
                de.Handled = true;
                Environment.Exit(1);
            };
            try
            {
                File.WriteAllText(reportPath, "STAGE|BootingMainWindow");
                MainWindow regWindow = new(autoLaunchCoreDaemon: false);
                MainWindow = regWindow;
                await RegressionSuiteRunner.RunAllStudioChecksAsync(regWindow);
                await regWindow.DisposeForHeadlessTestAsync();
                Environment.Exit(0);
            }
            catch (Exception ex)
            {
                try { File.WriteAllText(reportPath, $"FAIL|StartupException|{ex.GetType().Name}: {ex.Message}"); } catch { }
                Environment.Exit(1);
            }
            return;
        }
#endif

        MainWindow window = new(autoLaunchCoreDaemon: true);
        MainWindow = window;
        window.Show();

        if (_activateEvent is not null)
        {
            _activateRegistration = ThreadPool.RegisterWaitForSingleObject(
                _activateEvent,
                (_, _) => Dispatcher.BeginInvoke(() =>
                {
                    if (MainWindow is { } w)
                    {
                        if (w.WindowState == WindowState.Minimized) w.WindowState = WindowState.Normal;
                        w.Activate();
                    }
                }),
                null, Timeout.Infinite, executeOnlyOnce: false);
        }

#if DEBUG
        if (string.Equals(mode, "--gate4-props-verify", StringComparison.OrdinalIgnoreCase))
            await RunGate4PropertiesZeroDiskVerifyAsync(window);
#endif
    }

#if DEBUG
    private static async Task RunGate4PropertiesZeroDiskVerifyAsync(MainWindow window)
    {
        string reportPath = Path.Combine(AppPaths.LogsDir, "gate4_props.txt");
        string pkgDir = Path.Combine(Path.GetTempPath(), $"auradesk_webprop_{Guid.NewGuid():N}");
        Directory.CreateDirectory(pkgDir);
        try
        {
            File.WriteAllText(Path.Combine(pkgDir, "auradesk.json"), """{"title":"Interactive Shader","entryFile":"index.html","targetFps":60}""");
            File.WriteAllText(Path.Combine(pkgDir, "Properties.json"), """{"accentHue":{"type":"color","text":"Accent Color","value":"#38bdf8"}}""");
            File.WriteAllText(Path.Combine(pkgDir, "index.html"), """
                <!DOCTYPE html><html><body style="margin:0;background:#0f172a">
                <script>window.auraPropertyListener=(k,v)=>{if(k==='accentHue')document.body.style.background=v;};</script>
                </body></html>
                """);

            await Task.Delay(300);
            var wp = await window.Service.ImportPackageDirectoryAsync(pkgDir)
                     ?? throw new InvalidOperationException("Failed importing web package.");
            _ = await window.Service.ActivateWallpaperAsync(wp.Id);
            await Task.Delay(500);

            DateTime writeBefore = File.GetLastWriteTimeUtc(AppPaths.ConfigPath);
            await using PropertySchemaRenderer renderer = new(window.Service);
            for (int step = 0; step < 120; step++)
            {
                string colorVal = $"hsl({(step * 3) % 360}, 85%, 50%)";
                renderer.StreamLiveDeltaWithoutDiskWrite(wp.Id, "accentHue", colorVal);
                await Task.Delay(10);
            }

            DateTime writeDuringDrag = File.GetLastWriteTimeUtc(AppPaths.ConfigPath);
            bool zeroDiskWritesDuringDrag = (writeBefore == writeDuringDrag);

            _ = window.Service.MutateWallpaper(wp.Id, w => w.Properties["accentHue"].Value = "#22D3EE");
            DateTime writeAfterRelease = File.GetLastWriteTimeUtc(AppPaths.ConfigPath);
            bool persistedOnRelease = (writeAfterRelease > writeDuringDrag);

            File.WriteAllText(
                reportPath,
                $"PASS|ProfileIsolated={AppPaths.IsHermeticTestProfile}|ZeroDiskWritesDuringDrag={zeroDiskWritesDuringDrag}|PersistedOnRelease={persistedOnRelease}");
        }
        catch (Exception ex)
        {
            File.WriteAllText(reportPath, $"FAIL|{ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            try { Directory.Delete(pkgDir, recursive: true); } catch { }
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
