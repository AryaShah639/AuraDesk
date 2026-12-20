using System.Windows.Controls;
using AuraDesk.Manager.Services;
using AuraDesk.Shared.Models;

namespace AuraDesk.Manager.Views;

public partial class PowerRulesPage : UserControl
{
    private readonly LibraryManagerService _service;
    private readonly bool _initialized;

    public PowerRulesPage(LibraryManagerService service)
    {
        InitializeComponent();
        _service = service;
        PowerModeBox.SelectedIndex = (int)_service.Config.PowerMode;
        LayoutModeBox.SelectedIndex = (int)_service.Config.MonitorLayout;
        ReapMinutesBox.SelectedIndex = _service.Config.OcclusionKillMinutes switch { 2 => 0, 10 => 2, _ => 1 };
        _initialized = true;
    }

    private void OnRuleChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_initialized) return;
        _service.Config.PowerMode = (PowerOverrideMode)Math.Clamp(PowerModeBox.SelectedIndex, 0, 2);
        _service.Config.MonitorLayout = (MultiMonitorMode)Math.Clamp(LayoutModeBox.SelectedIndex, 0, 2);
        _service.Config.OcclusionKillMinutes = ReapMinutesBox.SelectedIndex switch { 0 => 2, 2 => 10, _ => 5 };
        _service.SaveSettingsAndNotify();
    }
}