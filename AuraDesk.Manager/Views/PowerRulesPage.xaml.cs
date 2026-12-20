using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using AuraDesk.Manager.Services;
using AuraDesk.Shared.Models;

namespace AuraDesk.Manager.Views;

public partial class PowerRulesPage : UserControl
{
    private readonly LibraryManagerService _service;

    public PowerRulesPage(LibraryManagerService service)
    {
        InitializeComponent();
        _service = service;
        Loaded += (_, _) =>
        {
            _service.ReloadFromDisk();
            RefreshGovernanceVisuals();
        };
    }

    private void OnModeAutoClick(object sender, MouseButtonEventArgs e) => SetPowerMode(PowerOverrideMode.Automatic);
    private void OnModeEcoClick(object sender, MouseButtonEventArgs e) => SetPowerMode(PowerOverrideMode.ForceBatteryStill);
    private void OnModePauseClick(object sender, MouseButtonEventArgs e) => SetPowerMode(PowerOverrideMode.ForcePaused);

    private void SetPowerMode(PowerOverrideMode mode)
    {
        _service.Config.PowerMode = mode;
        _service.SaveSettingsAndNotify();
        RefreshGovernanceVisuals();
    }

    private void OnReapMinutesClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && int.TryParse(b.Tag?.ToString(), out int mins))
        {
            _service.Config.OcclusionKillMinutes = mins;
            _service.SaveSettingsAndNotify();
            RefreshGovernanceVisuals();
        }
    }

    private void OnDefaultFpsClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && int.TryParse(b.Tag?.ToString(), out int fps))
        {
            _service.Config.DefaultAcFpsCap = fps;
            _service.SaveSettingsAndNotify();
            RefreshGovernanceVisuals();
        }
    }

    private void OnLayoutBroadcastClick(object sender, RoutedEventArgs e)
    {
        _service.Config.MonitorLayout = (MultiMonitorMode)0;
        _service.SaveSettingsAndNotify();
        RefreshGovernanceVisuals();
    }

    private void OnLayoutPerMonitorClick(object sender, RoutedEventArgs e)
    {
        _service.Config.MonitorLayout = MultiMonitorMode.PerMonitor;
        _service.SaveSettingsAndNotify();
        RefreshGovernanceVisuals();
    }

    private void RefreshGovernanceVisuals()
    {
        Brush cobalt     = (Brush)FindResource("CobaltPulseBrush");
        Brush jade       = (Brush)FindResource("PhosphorJadeBrush");
        Brush amber      = (Brush)FindResource("OchreAmberBrush");
        Brush vermil     = (Brush)FindResource("SignalVermilionBrush");
        Brush catchlight = (Brush)FindResource("ModuleTopCatchlightBrush");
        Brush restCap    = (Brush)FindResource("KeycapRestBrush");
        Brush unlitLed   = new SolidColorBrush(Color.FromRgb(74, 85, 101));

        PowerOverrideMode pm = _service.Config.PowerMode;
        ModeAutoCard.BorderBrush  = pm == PowerOverrideMode.Automatic ? cobalt : catchlight;
        ModeAutoCard.BorderThickness = new Thickness(pm == PowerOverrideMode.Automatic ? 1.5 : 1.0);
        ModeAutoLed.Fill = pm == PowerOverrideMode.Automatic ? cobalt : unlitLed;

        ModeEcoCard.BorderBrush   = pm == PowerOverrideMode.ForceBatteryStill ? jade : catchlight;
        ModeEcoCard.BorderThickness = new Thickness(pm == PowerOverrideMode.ForceBatteryStill ? 1.5 : 1.0);
        ModeEcoLed.Fill = pm == PowerOverrideMode.ForceBatteryStill ? jade : unlitLed;

        ModePauseCard.BorderBrush = pm == PowerOverrideMode.ForcePaused ? amber : catchlight;
        ModePauseCard.BorderThickness = new Thickness(pm == PowerOverrideMode.ForcePaused ? 1.5 : 1.0);
        ModePauseLed.Fill = pm == PowerOverrideMode.ForcePaused ? amber : unlitLed;

        int reap = _service.Config.OcclusionKillMinutes;
        foreach (Button rb in new[] { Reap2Btn, Reap5Btn, Reap10Btn })
            rb.Background = (int.TryParse(rb.Tag?.ToString(), out int m) && m == reap) ? vermil : restCap;

        int defFps = _service.Config.DefaultAcFpsCap;
        DefFps30Btn.Background = defFps != 60 ? cobalt : restCap;
        DefFps60Btn.Background = defFps == 60 ? cobalt : restCap;

        bool perMon = _service.Config.MonitorLayout == MultiMonitorMode.PerMonitor;
        LayoutAllBtn.Background = !perMon ? cobalt : restCap;
        LayoutPerBtn.Background = perMon ? cobalt : restCap;
    }
}