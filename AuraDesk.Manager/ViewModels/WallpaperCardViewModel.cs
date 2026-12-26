using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;
using AuraDesk.Shared.Models;

namespace AuraDesk.Manager.ViewModels;

public sealed class WallpaperCardViewModel : INotifyPropertyChanged
{
    private ImageSource? _thumbnail;
    private string _title;
    private bool _isActiveOnDesktop;
    private bool _isSelected;
    private bool _isFavorite;
    private bool _isOptimizing;
    private string _optimizeStatusText = "Optimize";

    public WallpaperItem Model { get; private set; }
    public string Id => Model.Id;

    public event PropertyChangedEventHandler? PropertyChanged;

    public WallpaperCardViewModel(WallpaperItem model)
    {
        Model = model;
        _title = model.Title;
        _isFavorite = model.IsFavorite;
    }

    public void RebindModel(WallpaperItem latestModel)
    {
        Model = latestModel;
        if (_title != latestModel.Title)
        {
            _title = latestModel.Title;
            Notify(nameof(Title));
        }
        if (_isFavorite != latestModel.IsFavorite)
        {
            _isFavorite = latestModel.IsFavorite;
            Notify(nameof(IsFavorite));
            Notify(nameof(StarFillBrush));
            Notify(nameof(StarStrokeBrush));
        }
        RefreshComputedState();
    }

    public ImageSource? Thumbnail
    {
        get => _thumbnail;
        set { if (!ReferenceEquals(_thumbnail, value)) { _thumbnail = value; Notify(); } }
    }

    public string Title
    {
        get => _title;
        set
        {
            if (_title != value)
            {
                _title = value;
                Model.Title = value;
                Notify();
            }
        }
    }

    public bool IsActiveOnDesktop
    {
        get => _isActiveOnDesktop;
        set
        {
            if (_isActiveOnDesktop != value)
            {
                _isActiveOnDesktop = value;
                Notify();
                Notify(nameof(ActivePillVisibility));
                Notify(nameof(CardBorderBrush));
                Notify(nameof(CardBorderThickness));
            }
        }
    }

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected != value)
            {
                _isSelected = value;
                Notify();
                Notify(nameof(CardBorderBrush));
            }
        }
    }

    public bool IsFavorite
    {
        get => _isFavorite;
        set
        {
            if (_isFavorite != value)
            {
                _isFavorite = value;
                Model.IsFavorite = value;
                Notify();
                Notify(nameof(StarFillBrush));
                Notify(nameof(StarStrokeBrush));
            }
        }
    }

    public bool IsOptimizing
    {
        get => _isOptimizing;
        set
        {
            if (_isOptimizing != value)
            {
                _isOptimizing = value;
                Notify();
                Notify(nameof(OptimizeActionVisibility));
                Notify(nameof(BadgeLabel));
            }
        }
    }

    public string OptimizeStatusText
    {
        get => _optimizeStatusText;
        set { if (_optimizeStatusText != value) { _optimizeStatusText = value; Notify(); Notify(nameof(BadgeLabel)); } }
    }

    public bool IsVideo =>
        Model.Kind == WallpaperKind.Video ||
        Path.GetExtension(Model.EntryFile).ToLowerInvariant() is ".mp4" or ".webm" or ".mov" or ".mkv";

    public bool IsShader =>
        Model.Kind == WallpaperKind.Web ||
        Path.GetExtension(Model.EntryFile).ToLowerInvariant() is ".html" or ".htm";

    public bool NeedsOptimization =>
        IsVideo && !Model.IsLaptopOptimized && !Model.Author.Contains("Optimizer", StringComparison.OrdinalIgnoreCase);

    public Visibility ActivePillVisibility => IsActiveOnDesktop ? Visibility.Visible : Visibility.Collapsed;
    public Visibility OptimizeActionVisibility => (NeedsOptimization || IsOptimizing) ? Visibility.Visible : Visibility.Collapsed;
    public Visibility CustomizeBadgeVisibility => Model.Properties.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

    public string KindSubtitle =>
        Model.Kind == WallpaperKind.StaticImage
            ? "Still Image  \u2022  0% GPU"
            : (IsShader
                ? (Model.Properties.Count > 0 ? $"{Model.WebSceneTypeLabel}  \u2022  {Model.Properties.Count} Controls" : Model.WebSceneTypeLabel)
                : (NeedsOptimization
                    ? $"Video  \u2022  {Model.TargetFps} FPS"
                    : (Model.HasPreservedAudio
                        ? $"Optimized Video + Audio  \u2022  {Model.TargetFps} FPS"
                        : $"Battery-Optimized Video  \u2022  {Model.TargetFps} FPS")));

    public string BadgeLabel
    {
        get
        {
            if (IsOptimizing) return OptimizeStatusText;
            if (Model.Kind == WallpaperKind.StaticImage) return "Eco Still";
            if (IsShader) return $"{Model.TargetFps} Hz";
            if (NeedsOptimization) return "Raw Video";
            return Model.HasPreservedAudio ? "Eco + Audio" : "Eco Loop";
        }
    }

    public Brush BadgeForeground =>
        IsOptimizing
            ? LookupBrush("OchreAmberBrush", Color.FromRgb(245, 165, 36))
            : (NeedsOptimization
                ? LookupBrush("InkSecondaryBrush", Color.FromRgb(176, 186, 201))
                : (IsShader
                    ? LookupBrush("CobaltPulseBrush", Color.FromRgb(56, 152, 255))
                    : LookupBrush("PhosphorJadeBrush", Color.FromRgb(42, 216, 142))));

    public Thickness CardBorderThickness => new(IsActiveOnDesktop ? 2.0 : 1.0);

    public Brush CardBorderBrush =>
        IsActiveOnDesktop
            ? LookupBrush("SignalVermilionBrush", Color.FromRgb(255, 90, 54))
            : (IsSelected
                ? LookupBrush("CobaltPulseBrush", Color.FromRgb(56, 152, 255))
                : LookupBrush("ModuleTopCatchlightBrush", Color.FromRgb(44, 54, 70)));

    public Brush StarFillBrush =>
        IsFavorite ? LookupBrush("OchreAmberBrush", Color.FromRgb(245, 165, 36)) : Brushes.Transparent;

    public Brush StarStrokeBrush =>
        IsFavorite
            ? LookupBrush("OchreAmberBrush", Color.FromRgb(245, 165, 36))
            : LookupBrush("InkSecondaryBrush", Color.FromRgb(176, 186, 201));

    public void RefreshComputedState()
    {
        Notify(nameof(NeedsOptimization));
        Notify(nameof(OptimizeActionVisibility));
        Notify(nameof(CustomizeBadgeVisibility));
        Notify(nameof(KindSubtitle));
        Notify(nameof(BadgeLabel));
        Notify(nameof(BadgeForeground));
    }

    private static Brush LookupBrush(string key, Color fallback) =>
        Application.Current?.TryFindResource(key) as Brush ?? new SolidColorBrush(fallback);

    private void Notify([CallerMemberName] string? prop = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));
}
