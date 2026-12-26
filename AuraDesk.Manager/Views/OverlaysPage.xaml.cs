using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using AuraDesk.Manager.Services;
using AuraDesk.Shared.Models;

namespace AuraDesk.Manager.Views;

public partial class OverlaysPage : UserControl
{
    private readonly LibraryManagerService _service;
    private bool _previewingFocusHub;
    private bool _isDraggingAnchor;
    private bool _loading = true;

    public OverlaysPage(LibraryManagerService service)
    {
        InitializeComponent();
        _service = service;
        Loaded += OnPageLoaded;
    }

    public void RefreshFromConfig() => _ = RefreshFromConfigAsync();

    public async Task RefreshFromConfigAsync()
    {
        _loading = true;
        _service.ReloadFromDisk();
        ClockSwitch.IsChecked       = _service.Config.ShowBatteryClockOverlay;
        BatteryPillSwitch.IsChecked = _service.Config.ShowBatteryPillOverlay;
        NowPlayingSwitch.IsChecked  = _service.Config.ShowNowPlayingOverlay;
        OledOrbitSwitch.IsChecked   = _service.Config.EnableOledOrbitShift;
        FocusHubSwitch.IsChecked    = _service.Config.EnableStandbyFocusHub;
        ScaleSlider.Value           = Math.Clamp(_service.Config.HudScalePercent, AppConfig.HudScaleMin, AppConfig.HudScaleMax);
        OpacitySlider.Value         = Math.Clamp(_service.Config.HudOpacityPercent, AppConfig.HudOpacityMin, AppConfig.HudOpacityMax);
        _loading = false;

        WallpaperItem? active = _service.Config.Wallpapers.FirstOrDefault(w => w.Id == _service.Config.DefaultWallpaperId)
                                ?? _service.Config.Wallpapers.FirstOrDefault();
        if (active is not null)
            PreviewBackdropImg.Source = await ThumbnailService.LoadZeroLockThumbnailAsync(active, 380);

        RefreshLivePreview();
    }

    private async void OnPageLoaded(object sender, RoutedEventArgs e) =>
        await RefreshFromConfigAsync();

    private void OnPreviewMonitorPointerDown(object sender, MouseButtonEventArgs e)
    {
        _isDraggingAnchor = true;
        StillPreviewSurface.CaptureMouse();
        SnapAnchorFromPoint(e.GetPosition(StillPreviewSurface));
    }

    private void OnPreviewMonitorPointerMove(object sender, MouseEventArgs e)
    {
        if (_isDraggingAnchor && e.LeftButton == MouseButtonState.Pressed)
            SnapAnchorFromPoint(e.GetPosition(StillPreviewSurface));
    }

    private void OnPreviewMonitorPointerUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDraggingAnchor) return;
        _isDraggingAnchor = false;
        StillPreviewSurface.ReleaseMouseCapture();
        _service.SaveSettingsAndNotify();
    }

    private void SnapAnchorFromPoint(Point pt)
    {
        double nx = pt.X / Math.Max(1.0, StillPreviewSurface.ActualWidth);
        double ny = pt.Y / Math.Max(1.0, StillPreviewSurface.ActualHeight);
        bool top = ny < 0.48;

        DesktopHudAnchor chosen = nx switch
        {
            < 0.34 => top ? DesktopHudAnchor.TopLeft : DesktopHudAnchor.BottomLeft,
            > 0.66 => top ? DesktopHudAnchor.TopRight : DesktopHudAnchor.BottomRight,
            _      => top ? DesktopHudAnchor.TopCenter : DesktopHudAnchor.BottomCenter
        };

        if (_service.Config.HudAnchor != chosen)
        {
            _service.Config.HudAnchor = chosen;
            RefreshLivePreview();
            if (!_isDraggingAnchor) _service.SaveSettingsAndNotify();
        }
    }

    private void OnFormat24Click(object sender, RoutedEventArgs e) { _service.Config.Use12HourClock = false; _service.SaveSettingsAndNotify(); RefreshLivePreview(); }
    private void OnFormat12Click(object sender, RoutedEventArgs e) { _service.Config.Use12HourClock = true;  _service.SaveSettingsAndNotify(); RefreshLivePreview(); }
    private void OnPreviewStillClick(object sender, RoutedEventArgs e) { _previewingFocusHub = false; RefreshLivePreview(); }
    private void OnPreviewFocusClick(object sender, RoutedEventArgs e) { _previewingFocusHub = true;  RefreshLivePreview(); }

    private void OnLaunchFocusNowClick(object sender, RoutedEventArgs e)
    {
        _service.ReloadFromDisk();
        _service.Config.ForceFocusSessionUntilUtcTicks = DateTime.UtcNow.AddMinutes(25).Ticks;
        _service.SaveSettingsAndNotify();
    }

    private void OnAppearanceSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading || !IsLoaded || ScaleSlider is null || OpacitySlider is null) return;
        _service.Config.HudScalePercent   = Math.Clamp((int)Math.Round(ScaleSlider.Value), AppConfig.HudScaleMin, AppConfig.HudScaleMax);
        _service.Config.HudOpacityPercent = Math.Clamp((int)Math.Round(OpacitySlider.Value), AppConfig.HudOpacityMin, AppConfig.HudOpacityMax);
        RefreshLivePreview();
    }

    private void OnAppearanceDragCompleted(object sender, DragCompletedEventArgs e)
    {
        if (_loading || !IsLoaded) return;
        _service.SaveSettingsAndNotify();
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
        if (_loading || !IsLoaded) return;
        _service.Config.ShowBatteryClockOverlay = ClockSwitch.IsChecked == true;
        _service.Config.ShowBatteryPillOverlay  = BatteryPillSwitch.IsChecked == true;
        _service.Config.ShowNowPlayingOverlay   = NowPlayingSwitch.IsChecked == true;
        _service.Config.EnableOledOrbitShift    = OledOrbitSwitch.IsChecked == true;
        _service.Config.EnableStandbyFocusHub   = FocusHubSwitch.IsChecked == true;
        _service.SaveSettingsAndNotify();
        RefreshLivePreview();
    }

    private void RefreshLivePreview()
    {
        if (!IsLoaded) return;

        Brush jade    = (Brush)FindResource("PhosphorJadeBrush");
        Brush cobalt  = (Brush)FindResource("CobaltPulseBrush");
        Brush vermil  = (Brush)FindResource("SignalVermilionBrush");
        Brush restCap = (Brush)FindResource("KeycapRestBrush");
        DateTime now  = DateTime.Now;

        PreviewStillBtn.Background     = !_previewingFocusHub ? jade : restCap;
        PreviewFocusBtn.Background     = _previewingFocusHub ? vermil : restCap;
        StillPreviewSurface.Visibility = !_previewingFocusHub ? Visibility.Visible : Visibility.Collapsed;
        FocusPreviewLayer.Visibility   = _previewingFocusHub ? Visibility.Visible : Visibility.Collapsed;

        Fmt24Btn.Background = !_service.Config.Use12HourClock ? cobalt : restCap;
        Fmt12Btn.Background = _service.Config.Use12HourClock ? cobalt : restCap;

        int clampedScale   = Math.Clamp(_service.Config.HudScalePercent, AppConfig.HudScaleMin, AppConfig.HudScaleMax);
        int clampedOpacity = Math.Clamp(_service.Config.HudOpacityPercent, AppConfig.HudOpacityMin, AppConfig.HudOpacityMax);

        ScaleValueText.Text   = $"{clampedScale}%";
        OpacityValueText.Text = $"{clampedOpacity}%";

        double previewScale = clampedScale / 100.0;
        SimBadgeScale.ScaleX = previewScale;
        SimBadgeScale.ScaleY = previewScale;

        byte alpha = (byte)Math.Clamp((int)Math.Round(255.0 * clampedOpacity / 100.0), 120, 248);
        SimFieldBadge.Background = new SolidColorBrush(Color.FromArgb(alpha, 11, 14, 19));

        (SimFieldBadge.HorizontalAlignment, SimFieldBadge.VerticalAlignment, string anchorName) = _service.Config.HudAnchor switch
        {
            DesktopHudAnchor.BottomCenter => (HorizontalAlignment.Center, VerticalAlignment.Bottom, "Bottom Center"),
            DesktopHudAnchor.BottomRight  => (HorizontalAlignment.Right,  VerticalAlignment.Bottom, "Bottom Right"),
            DesktopHudAnchor.TopLeft      => (HorizontalAlignment.Left,   VerticalAlignment.Top,    "Top Left"),
            DesktopHudAnchor.TopCenter    => (HorizontalAlignment.Center, VerticalAlignment.Top,    "Top Center"),
            DesktopHudAnchor.TopRight     => (HorizontalAlignment.Right,  VerticalAlignment.Top,    "Top Right"),
            _                             => (HorizontalAlignment.Left,   VerticalAlignment.Bottom, "Bottom Left")
        };
        AnchorReadoutText.Text = $"Clock Position: {anchorName}";

        bool showClock = ClockSwitch.IsChecked == true;
        bool showBat   = BatteryPillSwitch.IsChecked == true;
        bool showMedia = NowPlayingSwitch.IsChecked == true;
        SimFieldBadge.Visibility = (showClock || showBat || showMedia) ? Visibility.Visible : Visibility.Collapsed;

        string timeFmt = _service.Config.Use12HourClock
            ? now.ToString("h:mm tt", CultureInfo.InvariantCulture)
            : now.ToString("HH:mm", CultureInfo.InvariantCulture);
        SimClockText.Text = timeFmt;
        SimClockText.Visibility = showClock ? Visibility.Visible : Visibility.Collapsed;
        SimFocusTimeText.Text = _service.Config.Use12HourClock
            ? now.ToString("h:mm", CultureInfo.InvariantCulture)
            : now.ToString("HH:mm", CultureInfo.InvariantCulture);

        string datePart = showClock ? now.ToString("ddd, MMM d", CultureInfo.InvariantCulture).ToUpperInvariant() : string.Empty;
        string batPart  = showBat ? "BAT 86%" : string.Empty;
        string meta     = (showClock && showBat) ? $"{datePart}  \u2022  {batPart}" : (showClock ? datePart : batPart);
        SimMetaText.Text = meta;
        SimMetaText.Visibility  = string.IsNullOrEmpty(meta) ? Visibility.Collapsed : Visibility.Visible;
        SimMediaText.Visibility = showMedia ? Visibility.Visible : Visibility.Collapsed;

        int curIdle = _service.Config.FocusHubIdleMinutes;
        foreach (Button ib in new[] { Idle5Btn, Idle10Btn, Idle15Btn })
            ib.Background = (int.TryParse(ib.Tag?.ToString(), out int m) && m == curIdle) ? vermil : restCap;
    }
}
