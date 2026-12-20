using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Microsoft.Win32;
using AuraDesk.Manager.Services;
using AuraDesk.Shared.Models;

namespace AuraDesk.Manager.Views;

public partial class LibraryPage : UserControl
{
    private readonly LibraryManagerService _service;
    private readonly Action<WallpaperItem?> _onSelectionChanged;
    private IReadOnlyList<ConnectedMonitorInfo> _monitors = [];
    private string? _targetMonitorDevice;
    private string _activeFilter = "ALL";
    private WallpaperItem? _selected;
    private bool _startersChecked;

    public LibraryPage(LibraryManagerService service, Action<WallpaperItem?> onSelectionChanged)
    {
        InitializeComponent();
        _service = service;
        _onSelectionChanged = onSelectionChanged;
        _ = RefreshGalleryAsync();
    }

    public async Task RefreshGalleryAsync()
    {
        if (!_startersChecked)
        {
            _startersChecked = true;
            await StarterSceneSeeder.EnsureFirstRunStartersAsync(_service);
        }

        _service.ReloadFromDisk();
        _monitors = DisplayTopologyScanner.QueryConnectedMonitors();
        _targetMonitorDevice ??= _monitors.FirstOrDefault()?.DeviceName;

        UpdateToolbarVisuals();
        await RenderMonitorStageAsync();
        await RenderCartridgeGridAsync();
    }

    private void UpdateToolbarVisuals()
    {
        Brush cobalt   = (Brush)FindResource("CobaltPulseBrush");
        Brush vermil   = (Brush)FindResource("SignalVermilionBrush");
        Brush restCap  = (Brush)FindResource("KeycapRestBrush");
        bool perScreen = _service.Config.MonitorLayout == MultiMonitorMode.PerMonitor;

        ModeBroadcastBtn.Background  = !perScreen ? cobalt : restCap;
        ModePerDisplayBtn.Background = perScreen ? cobalt : restCap;
        StageHintText.Text = perScreen && _targetMonitorDevice is not null
            ? $"Targeting {_targetMonitorDevice}"
            : $"Broadcasting Across {_monitors.Count} Connected {(_monitors.Count == 1 ? "Display" : "Displays")}";

        foreach (Button fb in new[] { FilterAllBtn, FilterShaderBtn, FilterVideoBtn, FilterStillBtn })
            fb.Background = string.Equals(fb.Tag?.ToString(), _activeFilter, StringComparison.OrdinalIgnoreCase) ? vermil : restCap;
    }

    private async Task RenderMonitorStageAsync()
    {
        MonitorStagePanel.Children.Clear();
        Brush cobalt = (Brush)FindResource("CobaltPulseBrush");
        Brush jade   = (Brush)FindResource("PhosphorJadeBrush");
        Brush inkPri = (Brush)FindResource("InkPrimaryBrush");
        Brush inkMut = (Brush)FindResource("InkEtchedBrush");
        FontFamily mono = (FontFamily)FindResource("InstrumentMonoFont");
        bool perScreen = _service.Config.MonitorLayout == MultiMonitorMode.PerMonitor;

        foreach (ConnectedMonitorInfo mon in _monitors)
        {
            string? assignedId = perScreen && _service.Config.MonitorAssignments.TryGetValue(mon.DeviceName, out string? customId)
                ? customId
                : _service.Config.DefaultWallpaperId;

            WallpaperItem? activeWp = _service.Config.Wallpapers.FirstOrDefault(
                w => string.Equals(w.Id, assignedId, StringComparison.OrdinalIgnoreCase));

            bool isTargeted = !perScreen || string.Equals(_targetMonitorDevice, mon.DeviceName, StringComparison.OrdinalIgnoreCase);
            double bezelH = 82.0;
            double bezelW = Math.Clamp(bezelH * mon.Width / Math.Max(1.0, mon.Height), 116.0, 196.0);

            StackPanel unit = new() { Margin = new Thickness(10, 4, 10, 4), Cursor = Cursors.Hand };

            Border bezel = new()
            {
                Width = bezelW,
                Height = bezelH,
                CornerRadius = new CornerRadius(6),
                Background = new SolidColorBrush(Color.FromRgb(20, 26, 36)),
                BorderThickness = new Thickness(isTargeted ? 2 : 1),
                BorderBrush = isTargeted ? cobalt : new SolidColorBrush(Color.FromRgb(42, 52, 68)),
                Padding = new Thickness(3)
            };

            Grid screenInner = new() { ClipToBounds = true };
            Border viewport = new() { CornerRadius = new CornerRadius(3), ClipToBounds = true, Background = Brushes.Black };
            if (activeWp is not null)
            {
                ImageSource thumb = await ThumbnailService.LoadZeroLockThumbnailAsync(activeWp, 220);
                viewport.Child = new Image { Source = thumb, Stretch = Stretch.UniformToFill };
            }
            screenInner.Children.Add(viewport);

            Border badge = new()
            {
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(5),
                Padding = new Thickness(5, 2, 5, 2),
                CornerRadius = new CornerRadius(3),
                Background = new SolidColorBrush(Color.FromArgb(210, 11, 14, 19)),
                Child = new TextBlock
                {
                    Text = $"D0{mon.Index}",
                    FontFamily = mono,
                    FontSize = 9.5,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = isTargeted ? cobalt : inkPri
                }
            };
            screenInner.Children.Add(badge);
            bezel.Child = screenInner;

            // Machined monitor stand chin + status pip
            Border stand = new()
            {
                Width = 28, Height = 4, CornerRadius = new CornerRadius(2),
                Background = isTargeted ? jade : new SolidColorBrush(Color.FromRgb(45, 55, 72)),
                Margin = new Thickness(0, 4, 0, 4)
            };

            TextBlock specText = new()
            {
                Text = $"{mon.Width}\u00D7{mon.Height} \u2022 {mon.RefreshHz}HZ",
                FontFamily = mono,
                FontSize = 10,
                Foreground = inkMut,
                HorizontalAlignment = HorizontalAlignment.Center
            };

            TextBlock wpTitle = new()
            {
                Text = activeWp?.Title ?? "OS Default",
                FontSize = 11,
                MaxWidth = bezelW,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Foreground = inkPri,
                HorizontalAlignment = HorizontalAlignment.Center
            };

            unit.Children.Add(bezel);
            unit.Children.Add(stand);
            unit.Children.Add(specText);
            unit.Children.Add(wpTitle);

            unit.MouseLeftButtonUp += async (_, _) =>
            {
                _targetMonitorDevice = mon.DeviceName;
                if (_service.Config.MonitorLayout != MultiMonitorMode.PerMonitor && _monitors.Count > 1)
                {
                    _service.Config.MonitorLayout = MultiMonitorMode.PerMonitor;
                    _service.SaveSettingsAndNotify();
                }
                UpdateToolbarVisuals();
                await RenderMonitorStageAsync();
            };

            MonitorStagePanel.Children.Add(unit);
        }
    }

    private async Task RenderCartridgeGridAsync()
    {
        CardsWrapPanel.Children.Clear();
        Brush moduleBg   = (Brush)FindResource("ModuleSurfaceBrush");
        Brush catchlight = (Brush)FindResource("ModuleTopCatchlightBrush");
        Brush vermilion  = (Brush)FindResource("SignalVermilionBrush");
        Brush jade       = (Brush)FindResource("PhosphorJadeBrush");
        Brush jadeWell   = (Brush)FindResource("PhosphorJadeWellBrush");
        Brush cobalt     = (Brush)FindResource("CobaltPulseBrush");
        Brush inkPri     = (Brush)FindResource("InkPrimaryBrush");
        Brush inkSec     = (Brush)FindResource("InkSecondaryBrush");
        FontFamily mono  = (FontFamily)FindResource("InstrumentMonoFont");

        List<WallpaperItem> filtered = _service.Config.Wallpapers.Where(MatchesActiveFilter).ToList();

        foreach (WallpaperItem item in filtered)
        {
            ImageSource thumb = await ThumbnailService.LoadZeroLockThumbnailAsync(item, 320);
            bool isActive = IsItemActiveOnCurrentTarget(item.Id);
            var (kindBadge, badgeBrush) = ClassifyMediaBadge(item, jade, cobalt, inkPri);

            ScaleTransform scale = new(1.0, 1.0);
            Border card = new()
            {
                Width = 242,
                Margin = new Thickness(0, 0, 14, 14),
                Padding = new Thickness(6),
                CornerRadius = new CornerRadius(8),
                Background = moduleBg,
                BorderThickness = new Thickness(isActive ? 1.5 : 1.0),
                BorderBrush = isActive ? vermilion : catchlight,
                Cursor = Cursors.Hand,
                RenderTransformOrigin = new Point(0.5, 0.5),
                RenderTransform = scale
            };

            StackPanel body = new();

            // 16:10 Inner Viewport (Concentric R=4 inside R=8 with Padding=6)
            Grid viewportHost = new() { Height = 138 };
            Border imgFrame = new()
            {
                CornerRadius = new CornerRadius(4),
                ClipToBounds = true,
                Background = Brushes.Black,
                Child = new Image { Source = thumb, Stretch = Stretch.UniformToFill }
            };
            viewportHost.Children.Add(imgFrame);

            if (isActive)
            {
                Border activePill = new()
                {
                    HorizontalAlignment = HorizontalAlignment.Left,
                    VerticalAlignment = VerticalAlignment.Top,
                    Margin = new Thickness(6),
                    Padding = new Thickness(6, 2, 6, 2),
                    CornerRadius = new CornerRadius(3),
                    Background = jadeWell,
                    BorderBrush = jade,
                    BorderThickness = new Thickness(1),
                    Child = new TextBlock
                    {
                        Text = "\u25CF ON DECK",
                        FontFamily = mono,
                        FontSize = 9.5,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = jade
                    }
                };
                viewportHost.Children.Add(activePill);
            }

            Border techBadge = new()
            {
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(6),
                Padding = new Thickness(6, 2, 6, 2),
                CornerRadius = new CornerRadius(3),
                Background = new SolidColorBrush(Color.FromArgb(215, 11, 14, 19)),
                Child = new TextBlock
                {
                    Text = kindBadge,
                    FontFamily = mono,
                    FontSize = 9.5,
                    FontWeight = FontWeights.Medium,
                    Foreground = badgeBrush
                }
            };
            viewportHost.Children.Add(techBadge);
            body.Children.Add(viewportHost);

            // Cartridge Metadata Deck
            StackPanel meta = new() { Margin = new Thickness(4, 8, 4, 3) };
            meta.Children.Add(new TextBlock
            {
                Text = item.Title,
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                Foreground = inkPri,
                TextTrimming = TextTrimming.CharacterEllipsis
            });

            string propHint = item.Properties.Count > 0 ? $"{item.Properties.Count} LIVE PARAMS" : "ECO READY";
            meta.Children.Add(new TextBlock
            {
                Text = $"{item.Author.ToUpperInvariant()}  \u2022  {propHint}",
                FontFamily = mono,
                FontSize = 10,
                Foreground = inkSec,
                Margin = new Thickness(0, 2, 0, 0)
            });
            body.Children.Add(meta);
            card.Child = body;

            // Tactile 130ms hover lift
            card.MouseEnter += (_, _) =>
            {
                if (!isActive) card.BorderBrush = new SolidColorBrush(Color.FromRgb(64, 79, 102));
                DoubleAnimation anim = new(1.018, TimeSpan.FromMilliseconds(130));
                scale.BeginAnimation(ScaleTransform.ScaleXProperty, anim);
                scale.BeginAnimation(ScaleTransform.ScaleYProperty, anim);
            };
            card.MouseLeave += (_, _) =>
            {
                if (!isActive) card.BorderBrush = catchlight;
                DoubleAnimation anim = new(1.0, TimeSpan.FromMilliseconds(130));
                scale.BeginAnimation(ScaleTransform.ScaleXProperty, anim);
                scale.BeginAnimation(ScaleTransform.ScaleYProperty, anim);
            };

            card.MouseLeftButtonUp += async (_, _) =>
            {
                _selected = item;
                _onSelectionChanged(item);
                _service.Config.PowerMode = PowerOverrideMode.Automatic;
                string? targetMon = _service.Config.MonitorLayout == MultiMonitorMode.PerMonitor ? _targetMonitorDevice : null;
                long ms = await _service.ActivateWallpaperAsync(item.Id, targetMon);
                SubtitleText.Text = $"{filtered.Count} CARTRIDGES  \u2022  ENGAGED '{item.Title.ToUpperInvariant()}' IN {ms} MS";
                await RenderMonitorStageAsync();
                await RenderCartridgeGridAsync();
            };

            CardsWrapPanel.Children.Add(card);
        }

        _selected ??= filtered.FirstOrDefault(w => IsItemActiveOnCurrentTarget(w.Id)) ?? filtered.FirstOrDefault();
        _onSelectionChanged(_selected);
        DeleteBtn.IsEnabled = _selected is not null;

        if (!SubtitleText.Text.Contains("ENGAGED", StringComparison.Ordinal))
            SubtitleText.Text = $"{filtered.Count} OF {_service.Config.Wallpapers.Count} CARTRIDGES LOADED  \u2022  DROP FILES ANYWHERE TO ADD";
    }

    private bool IsItemActiveOnCurrentTarget(string id)
    {
        if (_service.Config.MonitorLayout == MultiMonitorMode.PerMonitor &&
            _targetMonitorDevice is not null &&
            _service.Config.MonitorAssignments.TryGetValue(_targetMonitorDevice, out string? monId))
        {
            return string.Equals(monId, id, StringComparison.OrdinalIgnoreCase);
        }
        return string.Equals(_service.Config.DefaultWallpaperId, id, StringComparison.OrdinalIgnoreCase);
    }

    private bool MatchesActiveFilter(WallpaperItem item)
    {
        if (_activeFilter == "ALL") return true;
        bool isStill = item.Kind == WallpaperKind.StaticImage;
        string ext = Path.GetExtension(item.EntryFile).ToLowerInvariant();
        bool isShader = ext is ".html" or ".htm";
        return _activeFilter switch
        {
            "STILL" => isStill,
            "SHADER" => isShader,
            "VIDEO" => !isStill && !isShader,
            _ => true
        };
    }

    private static (string Label, Brush Accent) ClassifyMediaBadge(WallpaperItem item, Brush jade, Brush cobalt, Brush inkPri)
    {
        if (item.Kind == WallpaperKind.StaticImage)
            return ("STILL \u2022 0% GPU", jade);
        string ext = Path.GetExtension(item.EntryFile).ToLowerInvariant();
        if (ext is ".html" or ".htm")
            return ($"SHADER \u2022 {item.TargetFps}HZ", cobalt);
        return ($"VIDEO \u2022 {item.TargetFps}FPS", inkPri);
    }

    private async void OnTargetBroadcastClick(object sender, RoutedEventArgs e)
    {
        _service.Config.MonitorLayout = (MultiMonitorMode)0;
        _service.SaveSettingsAndNotify();
        await RefreshGalleryAsync();
    }

    private async void OnTargetPerMonitorClick(object sender, RoutedEventArgs e)
    {
        _service.Config.MonitorLayout = MultiMonitorMode.PerMonitor;
        _service.SaveSettingsAndNotify();
        await RefreshGalleryAsync();
    }

    private async void OnFilterClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is string f)
        {
            _activeFilter = f;
            UpdateToolbarVisuals();
            await RenderCartridgeGridAsync();
        }
    }

    private async void OnImportFolderClick(object sender, RoutedEventArgs e)
    {
        OpenFolderDialog dlg = new() { Title = "Select Wallpaper Scene Folder (AuraDesk / Lively / Web)" };
        if (dlg.ShowDialog() == true)
        {
            WallpaperItem? added = await _service.ImportPackageDirectoryAsync(dlg.FolderName);
            if (added is not null)
            {
                _selected = added;
                _service.Config.PowerMode = PowerOverrideMode.Automatic;
                _ = await _service.ActivateWallpaperAsync(added.Id);
                await RefreshGalleryAsync();
            }
            else
            {
                SubtitleText.Text = "INVALID FOLDER  \u2022  NO SCENE MANIFEST OR INDEX.HTML FOUND";
            }
        }
    }

    private async void OnLoadStarterPackClick(object sender, RoutedEventArgs e)
    {
        await StarterSceneSeeder.EnsureFirstRunStartersAsync(_service, forceReseed: true);
        SubtitleText.Text = "STARTER PACK LOADED  \u2022  2 INTERACTIVE 60HZ SCENES READY";
        await RefreshGalleryAsync();
    }

    private async void OnDeleteSelectedClick(object sender, RoutedEventArgs e)
    {
        if (_selected is null) return;
        string deletedTitle = _selected.Title;
        await _service.DeleteWallpaperZeroLockAsync(_selected.Id, deleteLibraryFiles: true);
        _selected = null;
        SubtitleText.Text = $"EJECTED '{deletedTitle.ToUpperInvariant()}'  \u2022  ZERO FILE LOCKS";
        await RefreshGalleryAsync();
    }
}