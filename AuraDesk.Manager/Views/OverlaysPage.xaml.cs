using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using AuraDesk.Manager.Services;
using AuraDesk.Shared.Models;

namespace AuraDesk.Manager.Views;

public partial class OverlaysPage : UserControl
{
    private readonly LibraryManagerService _service;
    private bool _previewingFocusHub;

    public OverlaysPage(LibraryManagerService service)
    {
        InitializeComponent();
        _service = service;
        Loaded += OnPageLoaded;
    }

    private async void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        _service.ReloadFromDisk();
        ClockSwitch.IsChecked       = _service.Config.ShowBatteryClockOverlay;
        BatteryPillSwitch.IsChecked = _service.Config.ShowBatteryPillOverlay;
        NowPlayingSwitch.IsChecked  = _service.Config.ShowNowPlayingOverlay;
        OledOrbitSwitch.IsChecked   = _service.Config.EnableOledOrbitShift;
        FocusHubSwitch.IsChecked    = _service.Config.EnableStandbyFocusHub;

        WallpaperItem? active = _service.Config.Wallpapers.FirstOrDefault(
            w => string.Equals(w.Id, _service.Config.DefaultWallpaperId, StringComparison.OrdinalIgnoreCase))
            ?? _service.Config.Wallpapers.FirstOrDefault();

        if (active is not null)
            PreviewBackdropImg.Source = await ThumbnailService.LoadZeroLockThumbnailAsync(active, 340);

        RefreshLivePreview();
    }

    private void OnPreviewStillClick(object sender, RoutedEventArgs e)
    {
        _previewingFocusHub = false;
        RefreshLivePreview();
    }

    private void OnPreviewFocusClick(object sender, RoutedEventArgs e)
    {
        _previewingFocusHub = true;
        RefreshLivePreview();
    }

    private void OnIdleMinutesClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && int.TryParse(b.Tag?.ToString(), out int mins))
        {
            _service.Config.FocusHubIdleMinutes = mins;
            _service.SaveSettingsAndNotify();
            RefreshLivePreview();
        }
    }

    private void OnSettingToggled(object sender, RoutedEventArgs e)
    {
        _service.Config.ShowBatteryClockOverlay = ClockSwitch.IsChecked == true;
        _service.Config.ShowBatteryPillOverlay  = BatteryPillSwitch.IsChecked == true;
        _service.Config.ShowNowPlayingOverlay   = NowPlayingSwitch.IsChecked == true;
        _service.Config.EnableOledOrbitShift    = OledOrbitSwitch.IsChecked == true;
        _service.Config.EnableStandbyFocusHub   = FocusHubSwitch.IsChecked == true;
        _service.SaveSettingsAndNotify();

        if (ReferenceEquals(sender, FocusHubSwitch) && FocusHubSwitch.IsChecked == true)
            _previewingFocusHub = true;
        else if (!ReferenceEquals(sender, FocusHubSwitch))
            _previewingFocusHub = false;

        RefreshLivePreview();
    }

    private void RefreshLivePreview()
    {
        Brush jade    = (Brush)FindResource("PhosphorJadeBrush");
        Brush vermil  = (Brush)FindResource("SignalVermilionBrush");
        Brush restCap = (Brush)FindResource("KeycapRestBrush");
        DateTime now  = DateTime.Now;

        PreviewStillBtn.Background = !_previewingFocusHub ? jade : restCap;
        PreviewFocusBtn.Background = _previewingFocusHub ? vermil : restCap;
        StillPreviewLayer.Visibility = !_previewingFocusHub ? Visibility.Visible : Visibility.Collapsed;
        FocusPreviewLayer.Visibility = _previewingFocusHub ? Visibility.Visible : Visibility.Collapsed;

        // Update Living Still Badge Preview
        bool showClock = ClockSwitch.IsChecked == true;
        bool showBat   = BatteryPillSwitch.IsChecked == true;
        bool showMedia = NowPlayingSwitch.IsChecked == true;
        bool orbit     = OledOrbitSwitch.IsChecked == true;

        SimFieldBadge.Visibility = (showClock || showBat || showMedia) ? Visibility.Visible : Visibility.Collapsed;
        SimFieldBadge.Margin = orbit ? new Thickness(20, 0, 0, 17) : new Thickness(15, 0, 0, 13);
        SimClockText.Text = now.ToString("HH:mm");
        SimClockText.Visibility = showClock ? Visibility.Visible : Visibility.Collapsed;

        string datePart = showClock ? $"{now:ddd, MMM d}".ToUpperInvariant() : string.Empty;
        string batPart  = showBat ? "BAT 86% ECO" : string.Empty;
        string combined = (showClock && showBat) ? $"{datePart}  \u2022  {batPart}" : (showClock ? datePart : batPart);
        SimMetaText.Text = combined;
        SimMetaText.Visibility = string.IsNullOrEmpty(combined) ? Visibility.Collapsed : Visibility.Visible;
        SimMediaText.Visibility = showMedia ? Visibility.Visible : Visibility.Collapsed;

        // Update Focus Chronometer Preview & Threshold Keycaps
        SimFocusTimeText.Text = now.ToString("HH:mm");
        int curIdle = _service.Config.FocusHubIdleMinutes;
        foreach (Button ib in new[] { Idle5Btn, Idle10Btn, Idle15Btn })
            ib.Background = (int.TryParse(ib.Tag?.ToString(), out int m) && m == curIdle) ? vermil : restCap;

        if (_previewingFocusHub)
        {
            PreviewTitleText.Text = "STANDBY FOCUS CHRONOMETER";
            PreviewTitleText.Foreground = vermil;
            PreviewDescText.Text = $"After {curIdle} minutes of desktop idle, AuraDesk projects an OLED-safe chronometer dial. Moving the mouse or pressing any key wakes your workspace in < 6 ms without stealing window focus.";
            PreviewSlaBadge.Text = "WAKE LATENCY: 5.3 MS  \u2022  FOCUS THEFT: ZERO";
        }
        else
        {
            PreviewTitleText.Text = "ZERO-GPU 'LIVING STILL' MODE";
            PreviewTitleText.Foreground = jade;
            PreviewDescText.Text = "When unplugged or in Battery Saver, AuraDesk reaps all browser processes (0 MB Edge RAM) and paints this crisp field badge on demand—waking only once per minute.";
            PreviewSlaBadge.Text = "MEASURED OVERHEAD: 0.0% GPU  \u2022  1 TICK / MIN";
        }
    }
}