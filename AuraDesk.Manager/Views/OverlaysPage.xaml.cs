using System.Windows;
using System.Windows.Controls;
using AuraDesk.Manager.Services;

namespace AuraDesk.Manager.Views;

public partial class OverlaysPage : UserControl
{
    private readonly LibraryManagerService _service;

    public OverlaysPage(LibraryManagerService service)
    {
        InitializeComponent();
        _service = service;
        ClockSwitch.IsChecked = _service.Config.ShowBatteryClockOverlay;
        BatteryPillSwitch.IsChecked = _service.Config.ShowBatteryPillOverlay;
        NowPlayingSwitch.IsChecked = _service.Config.ShowNowPlayingOverlay;
        OledOrbitSwitch.IsChecked = _service.Config.EnableOledOrbitShift;
        FocusHubSwitch.IsChecked = _service.Config.EnableStandbyFocusHub;
    }

    private void OnSettingToggled(object sender, RoutedEventArgs e)
    {
        _service.Config.ShowBatteryClockOverlay = ClockSwitch.IsChecked == true;
        _service.Config.ShowBatteryPillOverlay = BatteryPillSwitch.IsChecked == true;
        _service.Config.ShowNowPlayingOverlay = NowPlayingSwitch.IsChecked == true;
        _service.Config.EnableOledOrbitShift = OledOrbitSwitch.IsChecked == true;
        _service.Config.EnableStandbyFocusHub = FocusHubSwitch.IsChecked == true;
        _service.SaveSettingsAndNotify();
    }
}