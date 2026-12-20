using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using AuraDesk.Manager.Services;
using AuraDesk.Shared.Models;

namespace AuraDesk.Manager.Views;

public partial class LibraryPage : UserControl
{
    private readonly LibraryManagerService _service;
    private readonly Action<WallpaperItem?> _onSelectionChanged;
    private WallpaperItem? _selected;

    public LibraryPage(LibraryManagerService service, Action<WallpaperItem?> onSelectionChanged)
    {
        InitializeComponent();
        _service = service;
        _onSelectionChanged = onSelectionChanged;
        _ = RefreshGalleryAsync();
    }

    public async Task RefreshGalleryAsync()
    {
        CardsWrapPanel.Children.Clear();
        _service.ReloadFromDisk();

        foreach (WallpaperItem item in _service.Config.Wallpapers)
        {
            ImageSource thumb = await ThumbnailService.LoadZeroLockThumbnailAsync(item, 280);
            bool isActive = string.Equals(_service.Config.DefaultWallpaperId, item.Id, StringComparison.OrdinalIgnoreCase);

            Border card = new()
            {
                Margin = new Thickness(0, 0, 12, 12),
                CornerRadius = new CornerRadius(10),
                Background = new SolidColorBrush(Color.FromArgb(190, 22, 30, 46)),
                BorderThickness = new Thickness(isActive ? 2 : 1),
                BorderBrush = isActive
                    ? new SolidColorBrush(Color.FromRgb(56, 189, 248))
                    : new SolidColorBrush(Color.FromArgb(50, 255, 255, 255)),
                Cursor = Cursors.Hand,
                ClipToBounds = true,
                Tag = item
            };

            Grid layout = new();
            layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(116) });
            layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

            Image img = new() { Source = thumb, Stretch = Stretch.UniformToFill };
            Grid.SetRow(img, 0);
            layout.Children.Add(img);

            StackPanel meta = new() { Margin = new Thickness(10, 6, 10, 6) };
            meta.Children.Add(new TextBlock
            {
                Text = item.Title,
                FontWeight = FontWeights.SemiBold,
                Foreground = Brushes.White,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            meta.Children.Add(new TextBlock
            {
                Text = $"{item.Kind} • {item.TargetFps} FPS{(isActive ? " • ACTIVE" : "")}",
                FontSize = 11,
                Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184))
            });
            Grid.SetRow(meta, 1);
            layout.Children.Add(meta);

            card.Child = layout;
            card.MouseLeftButtonUp += async (_, _) =>
            {
                _selected = item;
                _onSelectionChanged(item);
                _service.Config.PowerMode = PowerOverrideMode.Automatic;
                long ms = await _service.ActivateWallpaperAsync(item.Id);
                SubtitleText.Text = $"Switched to '{item.Title}' in {ms} ms";
                await RefreshGalleryAsync();
            };

            CardsWrapPanel.Children.Add(card);
        }

        _selected ??= _service.Config.Wallpapers.FirstOrDefault(w => w.Id == _service.Config.DefaultWallpaperId)
                      ?? _service.Config.Wallpapers.FirstOrDefault();
        _onSelectionChanged(_selected);
    }

    private async void OnImportMediaClick(object sender, RoutedEventArgs e)
    {
        OpenFileDialog dlg = new()
        {
            Title = "Import Wallpaper Media",
            Filter = "Supported Media (*.mp4;*.webm;*.gif;*.jpg;*.png;*.webp)|*.mp4;*.webm;*.gif;*.jpg;*.png;*.webp"
        };
        if (dlg.ShowDialog() == true)
        {
            WallpaperItem added = await _service.ImportMediaFileAsync(dlg.FileName);
            _selected = added;
            _ = await _service.ActivateWallpaperAsync(added.Id);
            await RefreshGalleryAsync();
        }
    }

    private async void OnImportFolderClick(object sender, RoutedEventArgs e)
    {
        OpenFolderDialog dlg = new() { Title = "Select Lively / Wallpaper Engine / AuraDesk Scene Folder" };
        if (dlg.ShowDialog() == true)
        {
            WallpaperItem? added = await _service.ImportPackageDirectoryAsync(dlg.FolderName);
            if (added is not null)
            {
                _selected = added;
                _ = await _service.ActivateWallpaperAsync(added.Id);
                await RefreshGalleryAsync();
            }
            else
            {
                SubtitleText.Text = "No valid auradesk.json, LivelyInfo.json, or web/video project.json found in folder.";
            }
        }
    }

    private async void OnRestoreOsWallpaperClick(object sender, RoutedEventArgs e)
    {
        _service.Config.PowerMode = PowerOverrideMode.ForcePaused;
        _service.SaveSettingsAndNotify();
        SubtitleText.Text = "Paused live engine and restored original Windows desktop wallpaper.";
        await RefreshGalleryAsync();
    }

    private async void OnDeleteSelectedClick(object sender, RoutedEventArgs e)
    {
        if (_selected is null) return;
        string deletedTitle = _selected.Title;
        await _service.DeleteWallpaperZeroLockAsync(_selected.Id, deleteLibraryFiles: true);
        _selected = null;
        SubtitleText.Text = $"Deleted '{deletedTitle}' cleanly (0 file locks).";
        await RefreshGalleryAsync();
    }
}