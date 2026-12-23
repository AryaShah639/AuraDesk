using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using AuraDesk.Manager.Services;
using AuraDesk.Manager.ViewModels;
using AuraDesk.Shared.Models;
using AuraDesk.Shared.Paths;

namespace AuraDesk.Manager.Views;

public partial class LibraryPage : UserControl
{
    private readonly LibraryManagerService _service;
    private readonly Action<WallpaperItem?> _onSelectionChanged;
    private readonly List<WallpaperCardViewModel> _allCards = [];
    private readonly ObservableCollection<WallpaperCardViewModel> _visibleCards = [];

    private IReadOnlyList<ConnectedMonitorInfo> _monitors = [];
    private string? _targetMonitorDevice;
    private string _activeFilter = "ALL";
    private WallpaperCardViewModel? _selectedVm;
    private WallpaperCardViewModel? _renamingVm;
    private bool _startersChecked;

    public LibraryPage(LibraryManagerService service, Action<WallpaperItem?> onSelectionChanged)
    {
        InitializeComponent();
        _service = service;
        _onSelectionChanged = onSelectionChanged;
        GalleryItemsControl.ItemsSource = _visibleCards;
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

        // Preserve existing ViewModel instances where possible so ongoing optimizations keep live progress!
        Dictionary<string, WallpaperCardViewModel> existingMap = _allCards.ToDictionary(c => c.Id, StringComparer.OrdinalIgnoreCase);
        _allCards.Clear();

        foreach (WallpaperItem item in _service.Config.Wallpapers)
        {
            if (!existingMap.TryGetValue(item.Id, out WallpaperCardViewModel? vm))
            {
                vm = new WallpaperCardViewModel(item);
                vm.Thumbnail = await ThumbnailService.LoadZeroLockThumbnailAsync(item, 320);
            }
            else
            {
                vm.Title = item.Title;
                vm.IsFavorite = item.IsFavorite;
                vm.RefreshComputedState();
                vm.Thumbnail ??= await ThumbnailService.LoadZeroLockThumbnailAsync(item, 320);
            }

            vm.IsActiveOnDesktop = IsItemActiveOnCurrentTarget(item.Id);
            _allCards.Add(vm);
        }

        SyncSelectionAndFilter();
        await RefreshDisplayHeaderAsync();

        // Automatically optimize newly imported raw videos in background when enabled!
        if (_service.Config.AutoOptimizeImportedVideos && !AppPaths.IsHermeticTestProfile)
        {
            WallpaperCardViewModel? newestRawVideo = _allCards.LastOrDefault(c => c.NeedsOptimization && !c.IsOptimizing && c.IsActiveOnDesktop);
            if (newestRawVideo is not null)
                _ = OptimizeCardInPlaceAsync(newestRawVideo, silentStart: true);
        }
    }

    private void SyncSelectionAndFilter()
    {
        string query = SearchBox.Text.Trim();
        SearchPlaceholder.Visibility = string.IsNullOrEmpty(SearchBox.Text) ? Visibility.Visible : Visibility.Collapsed;

        Brush vermil  = (Brush)FindResource("SignalVermilionBrush");
        Brush restCap = (Brush)FindResource("KeycapRestBrush");
        foreach (Button fb in new[] { FilterAllBtn, FilterFavBtn, FilterAnimBtn, FilterImgBtn })
            fb.Background = string.Equals(fb.Tag?.ToString(), _activeFilter, StringComparison.OrdinalIgnoreCase) ? vermil : restCap;

        List<WallpaperCardViewModel> filtered = _allCards
            .Where(vm => MatchesFilter(vm) && (string.IsNullOrEmpty(query) || vm.Title.Contains(query, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        _visibleCards.Clear();
        foreach (WallpaperCardViewModel vm in filtered)
            _visibleCards.Add(vm);

        EmptyStatePanel.Visibility = _visibleCards.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_visibleCards.Count == 0)
        {
            EmptyTitleText.Text = _allCards.Count == 0 ? "Your wallpaper library is empty" : "No matching wallpapers";
            EmptyDescText.Text = _activeFilter == "FAV"
                ? "Click the star icon on any wallpaper card to pin it to your Favorites."
                : "Drop any MP4 video, image, or .ZIP pack anywhere in this window—or restore the built-in scenes.";
        }

        if (_selectedVm is null || !_allCards.Contains(_selectedVm))
            _selectedVm = _allCards.FirstOrDefault(c => c.IsActiveOnDesktop) ?? _allCards.FirstOrDefault();

        foreach (WallpaperCardViewModel c in _allCards)
            c.IsSelected = ReferenceEquals(c, _selectedVm);

        _onSelectionChanged(_selectedVm?.Model);
    }

    private bool MatchesFilter(WallpaperCardViewModel vm) => _activeFilter switch
    {
        "FAV"  => vm.IsFavorite,
        "IMG"  => vm.Model.Kind == WallpaperKind.StaticImage,
        "ANIM" => vm.Model.Kind != WallpaperKind.StaticImage,
        _      => true
    };

    private async Task RefreshDisplayHeaderAsync()
    {
        if (_monitors.Count <= 1)
        {
            SingleDisplayStrip.Visibility = Visibility.Visible;
            MultiDisplayStage.Visibility = Visibility.Collapsed;

            ConnectedMonitorInfo? m = _monitors.FirstOrDefault();
            SingleDisplayText.Text = m is not null
                ? $"Laptop Display ({m.Width}\u00D7{m.Height} \u2022 {m.RefreshHz} Hz)"
                : "Primary Display";

            WallpaperCardViewModel? active = _allCards.FirstOrDefault(c => c.IsActiveOnDesktop);
            ActiveWallpaperLabel.Text = active is not null ? $"Active: {active.Title}" : "Showing Windows Wallpaper";
            return;
        }

        SingleDisplayStrip.Visibility = Visibility.Collapsed;
        MultiDisplayStage.Visibility = Visibility.Visible;
        MonitorStagePanel.Children.Clear();

        Brush cobalt  = (Brush)FindResource("CobaltPulseBrush");
        Brush restCap = (Brush)FindResource("KeycapRestBrush");
        Brush inkPri  = (Brush)FindResource("InkPrimaryBrush");
        bool perScreen = _service.Config.MonitorLayout == MultiMonitorMode.PerMonitor;

        ModeCloneBtn.Background     = !perScreen ? cobalt : restCap;
        ModePerScreenBtn.Background = perScreen ? cobalt : restCap;
        MultiStageTitle.Text = perScreen && _targetMonitorDevice is not null
            ? $"Choose a wallpaper for {_targetMonitorDevice}"
            : $"Showing same wallpaper on all {_monitors.Count} displays";

        foreach (ConnectedMonitorInfo mon in _monitors)
        {
            string? assignedId = perScreen && _service.Config.MonitorAssignments.TryGetValue(mon.DeviceName, out string? cid)
                ? cid
                : _service.Config.DefaultWallpaperId;

            WallpaperItem? activeWp = _service.Config.Wallpapers.FirstOrDefault(w => w.Id == assignedId);
            bool targeted = !perScreen || string.Equals(_targetMonitorDevice, mon.DeviceName, StringComparison.OrdinalIgnoreCase);

            double h = 76.0;
            double w = Math.Clamp(h * mon.Width / Math.Max(1.0, mon.Height), 112.0, 184.0);
            Border bezel = new()
            {
                Width = w, Height = h, Margin = new Thickness(8, 2, 8, 2),
                CornerRadius = new CornerRadius(6),
                Background = new SolidColorBrush(Color.FromRgb(18, 23, 31)),
                BorderBrush = targeted ? cobalt : new SolidColorBrush(Color.FromRgb(44, 54, 70)),
                BorderThickness = new Thickness(targeted ? 2 : 1),
                Padding = new Thickness(3), Cursor = Cursors.Hand
            };

            if (activeWp is not null)
            {
                ImageSource thumb = await ThumbnailService.LoadZeroLockThumbnailAsync(activeWp, 200);
                bezel.Child = new Border
                {
                    CornerRadius = new CornerRadius(3), ClipToBounds = true,
                    Child = new Image { Source = thumb, Stretch = Stretch.UniformToFill }
                };
            }

            bezel.MouseLeftButtonUp += async (_, _) =>
            {
                _targetMonitorDevice = mon.DeviceName;
                _service.Config.MonitorLayout = MultiMonitorMode.PerMonitor;
                _service.SaveSettingsAndNotify();
                foreach (var c in _allCards) c.IsActiveOnDesktop = IsItemActiveOnCurrentTarget(c.Id);
                await RefreshDisplayHeaderAsync();
            };

            MonitorStagePanel.Children.Add(bezel);
        }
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

    private async Task ApplyCardToDesktopAsync(WallpaperCardViewModel vm)
    {
        _selectedVm = vm;
        foreach (WallpaperCardViewModel c in _allCards)
        {
            c.IsSelected = ReferenceEquals(c, vm);
            c.IsActiveOnDesktop = ReferenceEquals(c, vm);
        }

        _onSelectionChanged(vm.Model);
        _service.ReloadFromDisk();
        _service.Config.PowerMode = PowerOverrideMode.Automatic;
        string? targetMon = _service.Config.MonitorLayout == MultiMonitorMode.PerMonitor ? _targetMonitorDevice : null;
        _ = await _service.ActivateWallpaperAsync(vm.Id, targetMon);
        await RefreshDisplayHeaderAsync();
    }

    private async void OnCardActivateClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is WallpaperCardViewModel vm)
            await ApplyCardToDesktopAsync(vm);
    }

    private async void OnCardOptimizeInPlaceClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if ((sender as FrameworkElement)?.DataContext is WallpaperCardViewModel vm && !vm.IsOptimizing)
            await OptimizeCardInPlaceAsync(vm, silentStart: false);
    }

    private async Task OptimizeCardInPlaceAsync(WallpaperCardViewModel vm, bool silentStart)
    {
        if (vm.IsOptimizing || !vm.NeedsOptimization) return;
        vm.IsOptimizing = true;
        vm.OptimizeStatusText = "0%";

        if (!silentStart)
            HostWindow?.ShowToast($"Optimizing '{vm.Title}' for smooth looping & battery life...");

        try
        {
            Progress<double> prog = new(p => vm.OptimizeStatusText = $"{p:F0}%");
            double savedPct = await LaptopOptimizerService.OptimizeExistingItemInPlaceAsync(vm.Model, _service, prog);
            vm.Thumbnail = await ThumbnailService.LoadZeroLockThumbnailAsync(vm.Model, 320);
            vm.IsOptimizing = false;
            vm.RefreshComputedState();

            HostWindow?.ShowToast(savedPct >= 5.0
                ? $"Optimized '{vm.Title}' — {savedPct:F0}% lower GPU power & seamless loop ready."
                : $"Optimized '{vm.Title}' with a seamless loop.");
        }
        catch (Exception ex)
        {
            vm.IsOptimizing = false;
            vm.OptimizeStatusText = "Optimize";
            vm.RefreshComputedState();
            HostWindow?.ShowToast($"Could not optimize video: {ex.Message}", isWarning: true);
        }
    }

    private void OnCardFavoriteClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if ((sender as FrameworkElement)?.DataContext is WallpaperCardViewModel vm)
            ToggleFavorite(vm);
    }

    private void ToggleFavorite(WallpaperCardViewModel vm)
    {
        vm.IsFavorite = !vm.IsFavorite;
        _service.ReloadFromDisk();
        WallpaperItem? persisted = _service.Config.Wallpapers.FirstOrDefault(w => w.Id == vm.Id);
        if (persisted is not null) persisted.IsFavorite = vm.IsFavorite;
        _service.SaveSettingsAndNotify();
        if (_activeFilter == "FAV") SyncSelectionAndFilter();
    }

    private async void OnCardDeleteClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if ((sender as FrameworkElement)?.DataContext is WallpaperCardViewModel vm)
            await StageUndoableDeleteAsync(vm);
    }

    private async Task StageUndoableDeleteAsync(WallpaperCardViewModel vm)
    {
        WallpaperItem backupItem = vm.Model;
        int originalIndex = _allCards.IndexOf(vm);
        bool wasActive = vm.IsActiveOnDesktop;

        _allCards.Remove(vm);
        _visibleCards.Remove(vm);

        // Remove from config immediately (keeping files on disk until 6s Undo window expires!)
        await _service.DeleteWallpaperZeroLockAsync(vm.Id, deleteLibraryFiles: false);

        foreach (var c in _allCards)
            c.IsActiveOnDesktop = IsItemActiveOnCurrentTarget(c.Id);

        SyncSelectionAndFilter();
        await RefreshDisplayHeaderAsync();

        HostWindow?.ShowToast(
            $"Moved '{vm.Title}' to trash.",
            actionLabel: "Undo",
            onAction: () =>
            {
                _service.ReloadFromDisk();
                int insertPos = Math.Clamp(originalIndex, 0, _service.Config.Wallpapers.Count);
                _service.Config.Wallpapers.Insert(insertPos, backupItem);
                if (wasActive) _service.Config.DefaultWallpaperId = backupItem.Id;
                _service.SaveSettingsAndNotify();
            },
            onExpireCommit: () => Task.Run(() =>
            {
                if (!string.IsNullOrWhiteSpace(backupItem.FolderPath) &&
                    Directory.Exists(backupItem.FolderPath) &&
                    Path.GetFullPath(backupItem.FolderPath).StartsWith(Path.GetFullPath(AppPaths.LibraryDir), StringComparison.OrdinalIgnoreCase))
                {
                    try { Directory.Delete(backupItem.FolderPath, recursive: true); } catch { }
                }
            }));
    }

    private void BeginInlineRename(WallpaperCardViewModel vm)
    {
        _renamingVm = vm;
        RenameInputBox.Text = vm.Title;
        RenameBar.Visibility = Visibility.Visible;
        RenameInputBox.Focus();
        RenameInputBox.SelectAll();
    }

    private void CommitInlineRename()
    {
        if (_renamingVm is not null && !string.IsNullOrWhiteSpace(RenameInputBox.Text))
        {
            string clean = RenameInputBox.Text.Trim();
            _renamingVm.Title = clean;
            _service.ReloadFromDisk();
            WallpaperItem? persisted = _service.Config.Wallpapers.FirstOrDefault(w => w.Id == _renamingVm.Id);
            if (persisted is not null) persisted.Title = clean;
            _service.SaveSettingsAndNotify();
            _ = RefreshDisplayHeaderAsync();
        }
        _renamingVm = null;
        RenameBar.Visibility = Visibility.Collapsed;
    }

    private void OnRenameCommitClick(object sender, RoutedEventArgs e) => CommitInlineRename();
    private void OnRenameCancelClick(object sender, RoutedEventArgs e) { _renamingVm = null; RenameBar.Visibility = Visibility.Collapsed; }
    private void OnRenameBoxKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { CommitInlineRename(); e.Handled = true; }
        else if (e.Key == Key.Escape) { _renamingVm = null; RenameBar.Visibility = Visibility.Collapsed; e.Handled = true; }
    }

    private static WallpaperCardViewModel? GetMenuCardVm(object sender) =>
        ((sender as MenuItem)?.Parent as ContextMenu)?.PlacementTarget is FrameworkElement fe
            ? fe.DataContext as WallpaperCardViewModel
            : null;

    private async void OnMenuApplyClick(object sender, RoutedEventArgs e) { if (GetMenuCardVm(sender) is { } vm) await ApplyCardToDesktopAsync(vm); }
    private void OnMenuFavoriteClick(object sender, RoutedEventArgs e) { if (GetMenuCardVm(sender) is { } vm) ToggleFavorite(vm); }
    private void OnMenuRenameClick(object sender, RoutedEventArgs e) { if (GetMenuCardVm(sender) is { } vm) BeginInlineRename(vm); }
    private async void OnMenuOptimizeClick(object sender, RoutedEventArgs e) { if (GetMenuCardVm(sender) is { } vm) await OptimizeCardInPlaceAsync(vm, silentStart: false); }
    private async void OnMenuDeleteClick(object sender, RoutedEventArgs e) { if (GetMenuCardVm(sender) is { } vm) await StageUndoableDeleteAsync(vm); }
    private void OnMenuRevealClick(object sender, RoutedEventArgs e)
    {
        if (GetMenuCardVm(sender) is { } vm && Directory.Exists(vm.Model.FolderPath))
        {
            try { _ = Process.Start(new ProcessStartInfo("explorer.exe", $"\"{vm.Model.FolderPath}\"") { UseShellExecute = true }); }
            catch { }
        }
    }

    private async void OnCardKeyDown(object sender, KeyEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not WallpaperCardViewModel vm) return;
        if (e.Key == Key.F2) { BeginInlineRename(vm); e.Handled = true; }
        else if (e.Key == Key.Delete) { await StageUndoableDeleteAsync(vm); e.Handled = true; }
    }

    private void OnPagePreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            SearchBox.Focus();
            SearchBox.SelectAll();
            e.Handled = true;
        }
    }

    private void OnSearchTextChanged(object sender, TextChangedEventArgs e) => SyncSelectionAndFilter();

    private void OnFilterClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is string f)
        {
            _activeFilter = f;
            SyncSelectionAndFilter();
        }
    }

    private async void OnTargetCloneClick(object sender, RoutedEventArgs e)
    {
        _service.Config.MonitorLayout = MultiMonitorMode.Clone;
        _service.SaveSettingsAndNotify();
        await RefreshGalleryAsync();
    }

    private async void OnTargetPerScreenClick(object sender, RoutedEventArgs e)
    {
        _service.Config.MonitorLayout = MultiMonitorMode.PerMonitor;
        _service.SaveSettingsAndNotify();
        await RefreshGalleryAsync();
    }

    private void OnEmptyAddClick(object sender, RoutedEventArgs e) => HostWindow?.PromptUnifiedImportDialog();

    private async void OnImportFolderClick(object sender, RoutedEventArgs e)
    {
        OpenFolderDialog dlg = new() { Title = "Select Wallpaper Folder" };
        if (dlg.ShowDialog() == true && HostWindow is { } win)
            await win.ImportUniversalPathsAsync([dlg.FolderName]);
    }

    private async void OnLoadStarterPackClick(object sender, RoutedEventArgs e)
    {
        await StarterSceneSeeder.EnsureFirstRunStartersAsync(_service, forceReseed: true);
        _activeFilter = "ALL";
        SearchBox.Text = string.Empty;
        await RefreshGalleryAsync();
        HostWindow?.ShowToast("Restored built-in wallpapers.");
    }

    private MainWindow? HostWindow => Window.GetWindow(this) as MainWindow;
}