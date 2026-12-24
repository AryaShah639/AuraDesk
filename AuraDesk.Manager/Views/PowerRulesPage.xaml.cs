using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using Microsoft.Win32;
using AuraDesk.Manager.Services;
using AuraDesk.Shared.Models;

namespace AuraDesk.Manager.Views;

public partial class PowerRulesPage : UserControl
{
    private const string RunRegPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "AuraDesk";
    private readonly LibraryManagerService _service;

    public PowerRulesPage(LibraryManagerService service)
    {
        InitializeComponent();
        _service = service;
        Loaded += (_, _) =>
        {
            _service.ReloadFromDisk();
            AutoOptimizeSwitch.IsChecked      = _service.Config.AutoOptimizeImportedVideos;
            KeepAudioOptimizeSwitch.IsChecked = _service.Config.KeepVideoAudioOnOptimize;
            StartupSwitch.IsChecked           = IsWindowsStartupEnabled();
            RefreshPreferenceVisuals();
        };
    }

    private static bool IsWindowsStartupEnabled()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunRegPath, writable: false);
            return key?.GetValue(RunValueName) is string s && !string.IsNullOrWhiteSpace(s);
        }
        catch { return false; }
    }

    private void OnStartupToggled(object sender, RoutedEventArgs e)
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.CreateSubKey(RunRegPath, writable: true);
            if (StartupSwitch.IsChecked == true)
            {
                string coreExe = MainWindow.ResolveCoreDaemonExePath();
                if (File.Exists(coreExe))
                    key?.SetValue(RunValueName, $"\"{coreExe}\" --silent", RegistryValueKind.String);
            }
            else
            {
                key?.DeleteValue(RunValueName, throwOnMissingValue: false);
            }
        }
        catch { }
    }

    private void OnAutoOptimizeToggled(object sender, RoutedEventArgs e)
    {
        _service.Config.AutoOptimizeImportedVideos = AutoOptimizeSwitch.IsChecked == true;
        _service.SaveSettingsAndNotify();
    }

    private void OnKeepAudioOptimizeToggled(object sender, RoutedEventArgs e)
    {
        _service.Config.KeepVideoAudioOnOptimize = KeepAudioOptimizeSwitch.IsChecked == true;
        _service.SaveSettingsAndNotify();
    }

    private void OnBatteryEcoClick(object sender, RoutedEventArgs e)        => SetBatteryPolicy(BatteryMotionPolicy.EcoStillOnBattery);
    private void OnBatterySmartPlayClick(object sender, RoutedEventArgs e)  => SetBatteryPolicy(BatteryMotionPolicy.PlayUntilBatterySaver);
    private void OnBatteryAlwaysPlayClick(object sender, RoutedEventArgs e) => SetBatteryPolicy(BatteryMotionPolicy.AlwaysPlayLive);

    private void SetBatteryPolicy(BatteryMotionPolicy policy)
    {
        _service.Config.PowerMode = PowerOverrideMode.Automatic;
        _service.Config.BatteryPolicy = policy;
        _service.SaveSettingsAndNotify();
        RefreshPreferenceVisuals();
    }

    private void OnDefaultFpsClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && int.TryParse(b.Tag?.ToString(), out int fps))
        {
            _service.Config.DefaultAcFpsCap = fps;
            _service.SaveSettingsAndNotify();
            RefreshPreferenceVisuals();
        }
    }

    private void OnReapMinutesClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && int.TryParse(b.Tag?.ToString(), out int mins))
        {
            _service.Config.OcclusionKillMinutes = mins;
            _service.SaveSettingsAndNotify();
            RefreshPreferenceVisuals();
        }
    }

    private void RefreshPreferenceVisuals()
    {
        Brush jade       = (Brush)FindResource("PhosphorJadeBrush");
        Brush cobalt     = (Brush)FindResource("CobaltPulseBrush");
        Brush vermil     = (Brush)FindResource("SignalVermilionBrush");
        Brush catchlight = (Brush)FindResource("ModuleTopCatchlightBrush");
        Brush restCap    = (Brush)FindResource("KeycapRestBrush");
        Brush dimPip     = new SolidColorBrush(Color.FromRgb(90, 102, 120));

        BatteryMotionPolicy bp = _service.Config.BatteryPolicy;
        StyleCardButton(BatEcoBtn,    bp == BatteryMotionPolicy.EcoStillOnBattery,     jade,   catchlight, dimPip);
        StyleCardButton(BatSmartBtn,  bp == BatteryMotionPolicy.PlayUntilBatterySaver, cobalt, catchlight, dimPip);
        StyleCardButton(BatAlwaysBtn, bp == BatteryMotionPolicy.AlwaysPlayLive,        vermil, catchlight, dimPip);

        DefFps30Btn.Background = _service.Config.DefaultAcFpsCap != 60 ? cobalt : restCap;
        DefFps60Btn.Background = _service.Config.DefaultAcFpsCap == 60 ? cobalt : restCap;

        int reap = _service.Config.OcclusionKillMinutes;
        foreach (Button rb in new[] { Reap2Btn, Reap5Btn, Reap10Btn })
            rb.Background = (int.TryParse(rb.Tag?.ToString(), out int m) && m == reap) ? vermil : restCap;
    }

    private static void StyleCardButton(Button btn, bool active, Brush accent, Brush idleBorder, Brush idlePip)
    {
        btn.ApplyTemplate();
        if (btn.Template.FindName("Card", btn) is Border card)
        {
            card.BorderBrush = active ? accent : idleBorder;
            card.BorderThickness = new Thickness(active ? 1.8 : 1.0);
        }
        if (btn.Template.FindName("Pip", btn) is Ellipse pip)
            pip.Fill = active ? accent : idlePip;
    }
}
