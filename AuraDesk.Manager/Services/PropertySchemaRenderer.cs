using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using AuraDesk.Shared.Ipc;
using AuraDesk.Shared.Models;

namespace AuraDesk.Manager.Services;

public sealed class PropertySchemaRenderer : IAsyncDisposable
{
    private static readonly (string Name, string Hex)[] CuratedSwatches =
    [
        ("Signal Vermilion", "#FF5A36"),
        ("Phosphor Jade",    "#2AD88E"),
        ("Cobalt Pulse",     "#3898FF"),
        ("Solar Amber",      "#F5A524"),
        ("Synth Violet",     "#A855F7"),
        ("Rose Coral",       "#FB7185"),
        ("Arctic Cyan",      "#22D3EE"),
        ("Warm Bone",        "#F3F1EA")
    ];

    private readonly PropertyDeltaConflator _conflator = new(ControlPipeNames.ManagerToCore);
    private readonly LibraryManagerService _libraryService;
    private readonly Action<string>? _onToast;
    private int _renderVersion;
    private bool _disposed;

    public PropertySchemaRenderer(LibraryManagerService libraryService, Action<string>? onToast = null)
    {
        _libraryService = libraryService;
        _onToast = onToast;
    }

    public async void PopulateInspectorControls(StackPanel hostPanel, WallpaperItem? snapshotItem)
    {
        try
        {
            await PopulateInspectorControlsAsync(hostPanel, snapshotItem);
        }
        catch
        {
        }
    }

    public async Task PopulateInspectorControlsAsync(StackPanel hostPanel, WallpaperItem? snapshotItem)
    {
        if (_disposed) return;
        int myVersion = Interlocked.Increment(ref _renderVersion);
        hostPanel.Children.Clear();

        Brush wellBg     = GetBrush("WellRecessedBrush", Color.FromRgb(11, 14, 19));
        Brush wellBorder = GetBrush("WellBorderBrush", Color.FromRgb(32, 41, 56));
        Brush moduleBg   = GetBrush("ModuleSurfaceBrush", Color.FromRgb(25, 31, 40));
        Brush catchlight = GetBrush("ModuleTopCatchlightBrush", Color.FromRgb(44, 54, 70));
        Brush inkPri     = GetBrush("InkPrimaryBrush", Color.FromRgb(243, 241, 234));
        Brush inkSec     = GetBrush("InkSecondaryBrush", Color.FromRgb(176, 186, 201));
        Brush cobalt     = GetBrush("CobaltPulseBrush", Color.FromRgb(56, 152, 255));
        Brush jade       = GetBrush("PhosphorJadeBrush", Color.FromRgb(42, 216, 142));
        Brush amber      = GetBrush("OchreAmberBrush", Color.FromRgb(245, 165, 36));
        Brush restCap    = GetBrush("KeycapRestBrush", Color.FromRgb(35, 43, 56));
        FontFamily mono  = Application.Current?.TryFindResource("InstrumentMonoFont") as FontFamily ?? new FontFamily("Cascadia Mono, Consolas");

        Style? secBtnStyle = Application.Current?.TryFindResource("FieldSecondaryKeycapStyle") as Style;
        Style? switchStyle = Application.Current?.TryFindResource("FieldSlideSwitchStyle") as Style;
        Style? faderStyle  = Application.Current?.TryFindResource("FieldFaderSliderStyle") as Style;
        Style? inputStyle  = Application.Current?.TryFindResource("FieldInputBoxStyle") as Style;
        Style? comboStyle  = Application.Current?.TryFindResource("FieldComboBoxStyle") as Style;

        WallpaperItem? item = snapshotItem is not null ? (_libraryService.GetWallpaperById(snapshotItem.Id) ?? snapshotItem) : null;
        if (item is null)
        {
            hostPanel.Children.Add(new Border
            {
                Background = wellBg, BorderBrush = wellBorder, BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8), Padding = new Thickness(14),
                Child = new TextBlock
                {
                    Text = "Select any wallpaper to adjust its motion smoothness, sound, visual legibility, or live colors.",
                    Foreground = inkSec, FontSize = 12.5, TextWrapping = TextWrapping.Wrap
                }
            });
            return;
        }

        string itemId = item.Id;
        ImageSource thumb = await ThumbnailService.LoadZeroLockThumbnailAsync(item, 260);
        if (_disposed || myVersion != Volatile.Read(ref _renderVersion)) return;

        // 1. Preview Header + Actions
        Border previewWell = new()
        {
            Background = wellBg, BorderBrush = wellBorder, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8), Padding = new Thickness(10), Margin = new Thickness(0, 0, 0, 10)
        };
        StackPanel previewStack = new();
        previewStack.Children.Add(new Border
        {
            Height = 102, CornerRadius = new CornerRadius(5), ClipToBounds = true,
            Background = Brushes.Black, Margin = new Thickness(0, 0, 0, 8),
            Child = new Image { Source = thumb, Stretch = Stretch.UniformToFill }
        });
        previewStack.Children.Add(new TextBlock
        {
            Text = item.Title, FontSize = 14, FontWeight = FontWeights.SemiBold,
            Foreground = inkPri, TextTrimming = TextTrimming.CharacterEllipsis
        });

        string ext = Path.GetExtension(item.EntryFile).ToLowerInvariant();
        bool isVideo = item.Kind == WallpaperKind.Video || ext is ".mp4" or ".webm" or ".mkv" or ".mov";
        previewStack.Children.Add(new TextBlock
        {
            Text = item.Kind == WallpaperKind.StaticImage ? "Still Image (0% GPU)" : (isVideo ? "Video Wallpaper" : "Interactive Scene"),
            FontSize = 12, Foreground = item.Kind == WallpaperKind.StaticImage ? jade : inkSec,
            Margin = new Thickness(0, 2, 0, 8)
        });

        UniformGrid actionGrid = new() { Rows = 1, Columns = 2 };
        Button revealBtn = new() { Content = "Show Files", FontSize = 11.5, Padding = new Thickness(8, 5, 8, 5), Margin = new Thickness(0, 0, 4, 0) };
        Button resetBtn  = new() { Content = "Reset Defaults", FontSize = 11.5, Padding = new Thickness(8, 5, 8, 5), Margin = new Thickness(4, 0, 0, 0) };
        if (secBtnStyle is not null) { revealBtn.Style = secBtnStyle; resetBtn.Style = secBtnStyle; }

        revealBtn.IsEnabled = !string.IsNullOrWhiteSpace(item.FolderPath) && Directory.Exists(item.FolderPath);
        revealBtn.Click += (_, _) =>
        {
            WallpaperItem? cur = _libraryService.GetWallpaperById(itemId) ?? item;
            if (!string.IsNullOrWhiteSpace(cur.FolderPath) && Directory.Exists(cur.FolderPath))
            {
                try { _ = Process.Start(new ProcessStartInfo("explorer.exe", $"\"{cur.FolderPath}\"") { UseShellExecute = true }); } catch { }
            }
        };

        resetBtn.Click += (_, _) =>
        {
            WallpaperItem? updated = _libraryService.MutateWallpaper(itemId, w =>
            {
                w.FitMode = WallpaperFitMode.Cover;
                w.BrightnessPercent = 100;
                w.ContrastPercent = 100;
                w.SaturationPercent = 100;
                w.DimOverlayPercent = 0;
                w.SuppressDesktopClock = w.Title.Contains("Clock", StringComparison.OrdinalIgnoreCase);
                foreach (WallpaperPropertyDef p in w.Properties.Values)
                {
                    if (!string.IsNullOrEmpty(p.DefaultValue))
                        p.Value = p.DefaultValue;
                }
            }, persistAndNotify: true);

            if (updated is not null)
            {
                _conflator.EnqueueLatest(itemId, "__aura_fit", "cover");
                _conflator.EnqueueLatest(itemId, "__aura_brightness", "100");
                _conflator.EnqueueLatest(itemId, "__aura_contrast", "100");
                _conflator.EnqueueLatest(itemId, "__aura_saturation", "100");
                _conflator.EnqueueLatest(itemId, "__aura_dim", "0");
                foreach (WallpaperPropertyDef p in updated.Properties.Values)
                    _conflator.EnqueueLatest(itemId, p.Key, p.Value);

                PopulateInspectorControls(hostPanel, updated);
                _onToast?.Invoke($"Reset '{updated.Title}' to default settings.");
            }
        };

        actionGrid.Children.Add(revealBtn);
        actionGrid.Children.Add(resetBtn);
        previewStack.Children.Add(actionGrid);
        previewWell.Child = previewStack;
        hostPanel.Children.Add(previewWell);

        // 2. Smoothness, Desktop Clock & Audio Card
        Border hwCard = new()
        {
            Background = moduleBg, BorderBrush = catchlight, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8), Padding = new Thickness(12, 10, 12, 10), Margin = new Thickness(0, 0, 0, 10)
        };
        StackPanel hwStack = new();

        if (item.Kind != WallpaperKind.StaticImage)
        {
            hwStack.Children.Add(new TextBlock
            {
                Text = "Motion Smoothness", FontSize = 12.5, FontWeight = FontWeights.SemiBold,
                Foreground = inkPri, Margin = new Thickness(0, 0, 0, 6)
            });

            UniformGrid fpsGrid = new() { Rows = 1, Columns = 2, Margin = new Thickness(0, 0, 0, 10) };
            Button btn30 = new() { Content = "30 FPS (Eco)", FontSize = 11.5, Padding = new Thickness(8, 5, 8, 5), Margin = new Thickness(0, 0, 4, 0) };
            Button btn60 = new() { Content = "60 FPS (Smooth)", FontSize = 11.5, Padding = new Thickness(8, 5, 8, 5), Margin = new Thickness(4, 0, 0, 0) };
            if (secBtnStyle is not null) { btn30.Style = secBtnStyle; btn60.Style = secBtnStyle; }

            int currentFps = item.TargetFps;
            void SyncFpsButtons()
            {
                btn30.Background = currentFps != 60 ? cobalt : restCap;
                btn60.Background = currentFps == 60 ? cobalt : restCap;
            }
            SyncFpsButtons();

            btn30.Click += (_, _) => { currentFps = 30; SyncFpsButtons(); _ = _libraryService.MutateWallpaper(itemId, w => w.TargetFps = 30); };
            btn60.Click += (_, _) => { currentFps = 60; SyncFpsButtons(); _ = _libraryService.MutateWallpaper(itemId, w => w.TargetFps = 60); };

            fpsGrid.Children.Add(btn30);
            fpsGrid.Children.Add(btn60);
            hwStack.Children.Add(fpsGrid);
        }

        DockPanel clockRow = new() { LastChildFill = false, Margin = new Thickness(0, 0, 0, isVideo ? 10 : 0) };
        TextBlock clockLbl = new() { Text = "Show Desktop Clock", FontSize = 12.5, Foreground = inkPri, VerticalAlignment = VerticalAlignment.Center };
        CheckBox clockToggle = new() { IsChecked = !item.SuppressDesktopClock };
        if (switchStyle is not null) clockToggle.Style = switchStyle;
        DockPanel.SetDock(clockLbl, Dock.Left);
        DockPanel.SetDock(clockToggle, Dock.Right);
        clockToggle.Click += (_, _) =>
        {
            bool suppress = clockToggle.IsChecked != true;
            _conflator.EnqueueLatest(itemId, "__aura_suppress_clock", suppress ? "true" : "false");
            _ = _libraryService.MutateWallpaper(itemId, w => w.SuppressDesktopClock = suppress);
        };
        clockRow.Children.Add(clockLbl);
        clockRow.Children.Add(clockToggle);
        hwStack.Children.Add(clockRow);

        if (isVideo)
        {
            if (item.IsLaptopOptimized && !item.HasPreservedAudio)
            {
                hwStack.Children.Add(new Border
                {
                    Background = wellBg, BorderBrush = wellBorder, BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(5), Padding = new Thickness(8, 6, 8, 6),
                    Child = new TextBlock
                    {
                        Text = "Audio was removed for a silent seamless battery loop. Turn on 'Keep Video Audio' in Preferences and re-add the clip to enable sound.",
                        FontSize = 11.5, Foreground = amber, TextWrapping = TextWrapping.Wrap
                    }
                });
            }
            else
            {
                StackPanel volPanel = new() { Visibility = item.EnableAcAudio ? Visibility.Visible : Visibility.Collapsed, Margin = new Thickness(0, 8, 0, 0) };
                DockPanel audioRow = new() { LastChildFill = false };
                TextBlock audioLbl = new() { Text = "Play Wallpaper Sound", FontSize = 12.5, Foreground = inkPri, VerticalAlignment = VerticalAlignment.Center };
                CheckBox audioToggle = new() { IsChecked = item.EnableAcAudio };
                if (switchStyle is not null) audioToggle.Style = switchStyle;
                DockPanel.SetDock(audioLbl, Dock.Left);
                DockPanel.SetDock(audioToggle, Dock.Right);
                audioRow.Children.Add(audioLbl);
                audioRow.Children.Add(audioToggle);
                hwStack.Children.Add(audioRow);

                int initVolPct = (int)Math.Round(Math.Clamp(item.AcVolume * 100f, 0f, 100f));
                DockPanel volHdr = new() { LastChildFill = false, Margin = new Thickness(0, 0, 0, 4) };
                TextBlock volTitle = new() { Text = "Volume", FontSize = 12, Foreground = inkSec };
                TextBlock volBadge = new() { Text = $"{initVolPct}%", FontFamily = mono, FontSize = 11.5, Foreground = cobalt };
                DockPanel.SetDock(volTitle, Dock.Left);
                DockPanel.SetDock(volBadge, Dock.Right);
                volHdr.Children.Add(volTitle);
                volHdr.Children.Add(volBadge);

                bool volReady = false;
                Slider volSlider = new() { Minimum = 0, Maximum = 100, SmallChange = 5, Value = initVolPct };
                if (faderStyle is not null) volSlider.Style = faderStyle;
                volReady = true;

                volSlider.ValueChanged += (_, ve) =>
                {
                    if (!volReady) return;
                    float norm = (float)Math.Clamp(ve.NewValue / 100.0, 0.0, 1.0);
                    volBadge.Text = $"{ve.NewValue:F0}%";
                    _conflator.EnqueueLatest(itemId, "__aura_audio_volume", norm.ToString("F3", CultureInfo.InvariantCulture));
                };
                volSlider.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler((_, _) =>
                {
                    float norm = (float)Math.Clamp(volSlider.Value / 100.0, 0.0, 1.0);
                    _ = _libraryService.MutateWallpaper(itemId, w => w.AcVolume = norm);
                }));

                volPanel.Children.Add(volHdr);
                volPanel.Children.Add(volSlider);
                hwStack.Children.Add(volPanel);

                audioToggle.Click += (_, _) =>
                {
                    bool on = audioToggle.IsChecked == true;
                    volPanel.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
                    _conflator.EnqueueLatest(itemId, "__aura_audio_enabled", on ? "true" : "false");
                    _ = _libraryService.MutateWallpaper(itemId, w => w.EnableAcAudio = on);
                };
            }
        }

        hwCard.Child = hwStack;
        hostPanel.Children.Add(hwCard);

        // 3. Universal Visual Adjustments
        Border visCard = new()
        {
            Background = moduleBg, BorderBrush = catchlight, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8), Padding = new Thickness(12, 10, 12, 10), Margin = new Thickness(0, 0, 0, 10)
        };
        StackPanel visStack = new();
        visStack.Children.Add(new TextBlock
        {
            Text = "Visual Adjustments", FontSize = 12.5, FontWeight = FontWeights.SemiBold,
            Foreground = inkPri, Margin = new Thickness(0, 0, 0, 8)
        });

        if (item.Kind != WallpaperKind.Web)
        {
            UniformGrid fitGrid = new() { Rows = 1, Columns = 3, Margin = new Thickness(0, 0, 0, 10) };
            Button fitCover   = new() { Content = "Cover", FontSize = 11.5, Padding = new Thickness(6, 4, 6, 4), Margin = new Thickness(0, 0, 3, 0) };
            Button fitContain = new() { Content = "Contain", FontSize = 11.5, Padding = new Thickness(6, 4, 6, 4), Margin = new Thickness(3, 0, 3, 0) };
            Button fitFill    = new() { Content = "Fill", FontSize = 11.5, Padding = new Thickness(6, 4, 6, 4), Margin = new Thickness(3, 0, 0, 0) };
            if (secBtnStyle is not null) { fitCover.Style = secBtnStyle; fitContain.Style = secBtnStyle; fitFill.Style = secBtnStyle; }

            WallpaperFitMode curFit = item.FitMode;
            void SyncFitButtons()
            {
                fitCover.Background   = curFit == WallpaperFitMode.Cover ? cobalt : restCap;
                fitContain.Background = curFit == WallpaperFitMode.Contain ? cobalt : restCap;
                fitFill.Background    = curFit == WallpaperFitMode.Fill ? cobalt : restCap;
            }
            SyncFitButtons();

            void ApplyFit(WallpaperFitMode mode, string cssToken)
            {
                curFit = mode;
                SyncFitButtons();
                _conflator.EnqueueLatest(itemId, "__aura_fit", cssToken);
                _ = _libraryService.MutateWallpaper(itemId, w => w.FitMode = mode);
            }

            fitCover.Click   += (_, _) => ApplyFit(WallpaperFitMode.Cover, "cover");
            fitContain.Click += (_, _) => ApplyFit(WallpaperFitMode.Contain, "contain");
            fitFill.Click    += (_, _) => ApplyFit(WallpaperFitMode.Fill, "fill");

            fitGrid.Children.Add(fitCover);
            fitGrid.Children.Add(fitContain);
            fitGrid.Children.Add(fitFill);
            visStack.Children.Add(fitGrid);
        }

        AddPercentFilterFader(visStack, "Dim Background", "__aura_dim", 0, 70, item.DimOverlayPercent,
            (w, v) => w.DimOverlayPercent = v, itemId, inkPri, cobalt, mono, faderStyle);
        AddPercentFilterFader(visStack, "Brightness", "__aura_brightness", 50, 150, item.BrightnessPercent,
            (w, v) => w.BrightnessPercent = v, itemId, inkPri, cobalt, mono, faderStyle);
        AddPercentFilterFader(visStack, "Contrast", "__aura_contrast", 50, 150, item.ContrastPercent,
            (w, v) => w.ContrastPercent = v, itemId, inkPri, cobalt, mono, faderStyle);
        AddPercentFilterFader(visStack, "Saturation", "__aura_saturation", 0, 180, item.SaturationPercent,
            (w, v) => w.SaturationPercent = v, itemId, inkPri, cobalt, mono, faderStyle, isLast: true);

        visCard.Child = visStack;
        hostPanel.Children.Add(visCard);

        // 4. Scene-Specific Custom Properties
        if (item.Properties.Count == 0)
            return;

        foreach (WallpaperPropertyDef prop in item.Properties.Values)
        {
            string propKey = prop.Key;
            Border propCard = new()
            {
                Background = moduleBg, BorderBrush = catchlight, BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8), Padding = new Thickness(12, 10, 12, 10), Margin = new Thickness(0, 0, 0, 10)
            };

            switch (prop.Kind)
            {
                case WallpaperPropertyKind.Slider:
                {
                    StackPanel sp = new();
                    DockPanel header = new() { LastChildFill = false, Margin = new Thickness(0, 0, 0, 6) };
                    TextBlock lbl = new() { Text = prop.Label, FontSize = 12.5, FontWeight = FontWeights.Medium, Foreground = inkPri };

                    double minV = prop.Min ?? 0.0;
                    double maxV = prop.Max ?? 100.0;
                    double stepV = prop.Step ?? 1.0;
                    bool fractional = stepV < 1.0;
                    double initVal = Math.Clamp(double.TryParse(prop.Value, CultureInfo.InvariantCulture, out double v) ? v : minV, minV, maxV);

                    TextBlock valBadge = new()
                    {
                        Text = initVal.ToString(fractional ? "F2" : "F0", CultureInfo.InvariantCulture),
                        FontFamily = mono, FontSize = 11.5, Foreground = cobalt
                    };
                    DockPanel.SetDock(lbl, Dock.Left);
                    DockPanel.SetDock(valBadge, Dock.Right);
                    header.Children.Add(lbl);
                    header.Children.Add(valBadge);

                    bool sliderReady = false;
                    Slider slider = new() { Minimum = minV, Maximum = maxV, SmallChange = stepV, Value = initVal };
                    if (faderStyle is not null) slider.Style = faderStyle;
                    sliderReady = true;

                    slider.ValueChanged += (_, e) =>
                    {
                        if (!sliderReady) return;
                        string formatted = e.NewValue.ToString("F2", CultureInfo.InvariantCulture);
                        valBadge.Text = e.NewValue.ToString(fractional ? "F2" : "F0", CultureInfo.InvariantCulture);
                        _conflator.EnqueueLatest(itemId, propKey, formatted);
                    };
                    slider.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler((_, _) =>
                    {
                        string formatted = slider.Value.ToString("F2", CultureInfo.InvariantCulture);
                        _ = _libraryService.MutateWallpaper(itemId, w =>
                        {
                            if (w.Properties.TryGetValue(propKey, out var p)) p.Value = formatted;
                        });
                    }));

                    sp.Children.Add(header);
                    sp.Children.Add(slider);
                    propCard.Child = sp;
                    break;
                }

                case WallpaperPropertyKind.Color:
                {
                    StackPanel sp = new();
                    Color initialRgb = TryParseHexColor(prop.Value, out Color parsedInit) ? parsedInit : Color.FromRgb(255, 90, 54);
                    (double curH, double curS, double curL) = RgbToHsl(initialRgb);
                    string normalizedHex = $"#{initialRgb.R:X2}{initialRgb.G:X2}{initialRgb.B:X2}";

                    DockPanel header = new() { LastChildFill = false, Margin = new Thickness(0, 0, 0, 8) };
                    TextBlock lbl = new() { Text = prop.Label, FontSize = 12.5, FontWeight = FontWeights.Medium, Foreground = inkPri, VerticalAlignment = VerticalAlignment.Center };
                    Border liveSwatch = new()
                    {
                        Width = 20, Height = 20, CornerRadius = new CornerRadius(4),
                        Background = new SolidColorBrush(initialRgb),
                        BorderBrush = new SolidColorBrush(Color.FromArgb(95, 255, 255, 255)), BorderThickness = new Thickness(1)
                    };
                    DockPanel.SetDock(lbl, Dock.Left);
                    DockPanel.SetDock(liveSwatch, Dock.Right);
                    header.Children.Add(lbl);
                    header.Children.Add(liveSwatch);
                    sp.Children.Add(header);

                    bool syncingColorUi = true;
                    TextBox hexBox = new() { Text = normalizedHex, Margin = new Thickness(0, 8, 0, 0) };
                    if (inputStyle is not null) hexBox.Style = inputStyle;
                    Slider hueFader = new() { Minimum = 0, Maximum = 360, Value = curH };
                    Slider lumFader = new() { Minimum = 12, Maximum = 95, Value = Math.Clamp(curL * 100.0, 12.0, 95.0), Margin = new Thickness(0, 6, 0, 0) };
                    if (faderStyle is not null) { hueFader.Style = faderStyle; lumFader.Style = faderStyle; }
                    syncingColorUi = false;

                    void PersistHex(string hex)
                    {
                        _ = _libraryService.MutateWallpaper(itemId, w =>
                        {
                            if (w.Properties.TryGetValue(propKey, out var p)) p.Value = hex;
                        });
                    }

                    void ApplyExplicitRgb(Color rgb, bool persistNow)
                    {
                        syncingColorUi = true;
                        try
                        {
                            (curH, curS, curL) = RgbToHsl(rgb);
                            hueFader.Value = curH;
                            lumFader.Value = Math.Clamp(curL * 100.0, 12.0, 95.0);
                            string hex = $"#{rgb.R:X2}{rgb.G:X2}{rgb.B:X2}";
                            hexBox.Text = hex;
                            liveSwatch.Background = new SolidColorBrush(rgb);
                            _conflator.EnqueueLatest(itemId, propKey, hex);
                            if (persistNow) PersistHex(hex);
                        }
                        finally
                        {
                            syncingColorUi = false;
                        }
                    }

                    UniformGrid swatchGrid = new() { Rows = 2, Columns = 4, Margin = new Thickness(0, 0, 0, 8) };
                    foreach (var (swName, swHex) in CuratedSwatches)
                    {
                        Color swRgb = TryParseHexColor(swHex, out Color sc) ? sc : Colors.Coral;
                        Border swCap = new()
                        {
                            Height = 24, Margin = new Thickness(2), CornerRadius = new CornerRadius(4),
                            Background = new SolidColorBrush(swRgb),
                            BorderBrush = new SolidColorBrush(Color.FromArgb(75, 255, 255, 255)),
                            BorderThickness = new Thickness(1), Cursor = Cursors.Hand, ToolTip = swName
                        };
                        swCap.MouseLeftButtonUp += (_, _) => ApplyExplicitRgb(swRgb, persistNow: true);
                        swatchGrid.Children.Add(swCap);
                    }
                    sp.Children.Add(swatchGrid);

                    void PushSliderColorLive(bool hueMoved)
                    {
                        if (syncingColorUi) return;
                        curH = hueFader.Value;
                        curL = lumFader.Value / 100.0;
                        if (hueMoved && curS < 0.25) curS = 0.86;
                        Color rgb = HslToRgb(curH, curS, curL);
                        string hex = $"#{rgb.R:X2}{rgb.G:X2}{rgb.B:X2}";
                        syncingColorUi = true;
                        hexBox.Text = hex;
                        syncingColorUi = false;
                        liveSwatch.Background = new SolidColorBrush(rgb);
                        _conflator.EnqueueLatest(itemId, propKey, hex);
                    }

                    hueFader.ValueChanged += (_, _) => PushSliderColorLive(hueMoved: true);
                    lumFader.ValueChanged += (_, _) => PushSliderColorLive(hueMoved: false);
                    hueFader.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler((_, _) => PersistHex(hexBox.Text.Trim())));
                    lumFader.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler((_, _) => PersistHex(hexBox.Text.Trim())));

                    void CommitHexInput()
                    {
                        if (syncingColorUi) return;
                        if (TryParseHexColor(hexBox.Text.Trim(), out Color parsed))
                            ApplyExplicitRgb(parsed, persistNow: true);
                    }
                    hexBox.KeyDown += (_, ke) => { if (ke.Key == Key.Enter) { CommitHexInput(); ke.Handled = true; } };
                    hexBox.LostFocus += (_, _) => CommitHexInput();

                    sp.Children.Add(new TextBlock { Text = "Hue & Brightness", FontSize = 11.5, Foreground = inkSec, Margin = new Thickness(0, 0, 0, 4) });
                    sp.Children.Add(hueFader);
                    sp.Children.Add(lumFader);
                    sp.Children.Add(hexBox);
                    propCard.Child = sp;
                    break;
                }

                case WallpaperPropertyKind.Dropdown when prop.Options is { Length: > 0 }:
                {
                    StackPanel sp = new();
                    sp.Children.Add(new TextBlock { Text = prop.Label, FontSize = 12.5, FontWeight = FontWeights.Medium, Foreground = inkPri, Margin = new Thickness(0, 0, 0, 6) });

                    bool comboReady = false;
                    ComboBox combo = new();
                    if (comboStyle is not null) combo.Style = comboStyle;
                    foreach (string opt in prop.Options)
                        combo.Items.Add(opt);

                    int selIdx = Array.FindIndex(prop.Options, o => string.Equals(o, prop.Value, StringComparison.OrdinalIgnoreCase));
                    combo.SelectedIndex = selIdx >= 0 ? selIdx : 0;
                    comboReady = true;

                    combo.SelectionChanged += (_, _) =>
                    {
                        if (!comboReady || combo.SelectedItem is not string chosen) return;
                        _conflator.EnqueueLatest(itemId, propKey, chosen);
                        _ = _libraryService.MutateWallpaper(itemId, w =>
                        {
                            if (w.Properties.TryGetValue(propKey, out var p)) p.Value = chosen;
                        });
                    };

                    sp.Children.Add(combo);
                    propCard.Child = sp;
                    break;
                }

                case WallpaperPropertyKind.Checkbox:
                {
                    DockPanel row = new() { LastChildFill = false };
                    TextBlock lbl = new() { Text = prop.Label, FontSize = 12.5, FontWeight = FontWeights.Medium, Foreground = inkPri, VerticalAlignment = VerticalAlignment.Center };
                    CheckBox cb = new() { IsChecked = string.Equals(prop.Value, "true", StringComparison.OrdinalIgnoreCase) };
                    if (switchStyle is not null) cb.Style = switchStyle;
                    DockPanel.SetDock(lbl, Dock.Left);
                    DockPanel.SetDock(cb, Dock.Right);
                    cb.Click += (_, _) =>
                    {
                        string val = cb.IsChecked == true ? "true" : "false";
                        _conflator.EnqueueLatest(itemId, propKey, val);
                        _ = _libraryService.MutateWallpaper(itemId, w =>
                        {
                            if (w.Properties.TryGetValue(propKey, out var p)) p.Value = val;
                        });
                    };
                    row.Children.Add(lbl);
                    row.Children.Add(cb);
                    propCard.Child = row;
                    break;
                }

                default:
                {
                    StackPanel sp = new();
                    sp.Children.Add(new TextBlock { Text = prop.Label, FontSize = 12.5, Foreground = inkSec, Margin = new Thickness(0, 0, 0, 4) });
                    TextBox tb = new() { Text = prop.Value };
                    if (inputStyle is not null) tb.Style = inputStyle;
                    tb.TextChanged += (_, _) => _conflator.EnqueueLatest(itemId, propKey, tb.Text);
                    tb.LostFocus += (_, _) =>
                    {
                        string val = tb.Text;
                        _ = _libraryService.MutateWallpaper(itemId, w =>
                        {
                            if (w.Properties.TryGetValue(propKey, out var p)) p.Value = val;
                        });
                    };
                    sp.Children.Add(tb);
                    propCard.Child = sp;
                    break;
                }
            }

            hostPanel.Children.Add(propCard);
        }
    }

    private void AddPercentFilterFader(
        StackPanel parent,
        string label,
        string auraPropKey,
        int min,
        int max,
        int current,
        Action<WallpaperItem, int> setter,
        string itemId,
        Brush inkPri,
        Brush cobalt,
        FontFamily mono,
        Style? faderStyle,
        bool isLast = false)
    {
        int clamped = Math.Clamp(current, min, max);
        DockPanel hdr = new() { LastChildFill = false, Margin = new Thickness(0, 0, 0, 3) };
        TextBlock lbl = new() { Text = label, FontSize = 12, Foreground = inkPri };
        TextBlock badge = new() { Text = $"{clamped}%", FontFamily = mono, FontSize = 11, Foreground = cobalt };
        DockPanel.SetDock(lbl, Dock.Left);
        DockPanel.SetDock(badge, Dock.Right);
        hdr.Children.Add(lbl);
        hdr.Children.Add(badge);

        bool ready = false;
        Slider fader = new()
        {
            Minimum = min, Maximum = max, SmallChange = 5, Value = clamped,
            Margin = new Thickness(0, 0, 0, isLast ? 0 : 8)
        };
        if (faderStyle is not null) fader.Style = faderStyle;
        ready = true;

        fader.ValueChanged += (_, e) =>
        {
            if (!ready) return;
            int v = (int)Math.Round(e.NewValue);
            badge.Text = $"{v}%";
            _conflator.EnqueueLatest(itemId, auraPropKey, v.ToString(CultureInfo.InvariantCulture));
        };
        fader.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler((_, _) =>
        {
            int v = (int)Math.Round(fader.Value);
            _ = _libraryService.MutateWallpaper(itemId, w => setter(w, v));
        }));

        parent.Children.Add(hdr);
        parent.Children.Add(fader);
    }

    private static Brush GetBrush(string key, Color fallback) =>
        Application.Current?.TryFindResource(key) as Brush ?? new SolidColorBrush(fallback);

    public static bool TryParseHexColor(string? raw, out Color color)
    {
        color = default;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        ReadOnlySpan<char> s = raw.AsSpan().Trim();
        if (s.StartsWith("#")) s = s[1..];

        if (s.Length == 6 &&
            byte.TryParse(s[0..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte r) &&
            byte.TryParse(s[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte g) &&
            byte.TryParse(s[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte b))
        {
            color = Color.FromRgb(r, g, b);
            return true;
        }

        if (s.Length == 8 &&
            byte.TryParse(s[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte r8) &&
            byte.TryParse(s[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte g8) &&
            byte.TryParse(s[6..8], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte b8))
        {
            color = Color.FromRgb(r8, g8, b8);
            return true;
        }
        return false;
    }

    public static (double H, double S, double L) RgbToHsl(Color c)
    {
        double r = c.R / 255.0, g = c.G / 255.0, b = c.B / 255.0;
        double max = Math.Max(r, Math.Max(g, b));
        double min = Math.Min(r, Math.Min(g, b));
        double d = max - min;
        double l = (max + min) * 0.5;
        if (d < 1e-6) return (0.0, 0.0, l);

        double s = d / (1.0 - Math.Abs(2.0 * l - 1.0));
        double h = max == r
            ? 60.0 * (((g - b) / d) % 6.0)
            : (max == g ? 60.0 * (((b - r) / d) + 2.0) : 60.0 * (((r - g) / d) + 4.0));
        if (h < 0.0) h += 360.0;
        return (Math.Clamp(h, 0.0, 360.0), Math.Clamp(s, 0.0, 1.0), Math.Clamp(l, 0.0, 1.0));
    }

    public static Color HslToRgb(double h, double s, double l)
    {
        h = ((h % 360.0) + 360.0) % 360.0;
        s = Math.Clamp(s, 0.0, 1.0);
        l = Math.Clamp(l, 0.0, 1.0);
        double c = (1.0 - Math.Abs(2.0 * l - 1.0)) * s;
        double x = c * (1.0 - Math.Abs((h / 60.0) % 2.0 - 1.0));
        double m = l - c / 2.0;

        (double r1, double g1, double b1) = h switch
        {
            < 60  => (c, x, 0.0),
            < 120 => (x, c, 0.0),
            < 180 => (0.0, c, x),
            < 240 => (0.0, x, c),
            < 300 => (x, 0.0, c),
            _     => (c, 0.0, x)
        };

        return Color.FromRgb(
            (byte)Math.Clamp((int)Math.Round((r1 + m) * 255.0), 0, 255),
            (byte)Math.Clamp((int)Math.Round((g1 + m) * 255.0), 0, 255),
            (byte)Math.Clamp((int)Math.Round((b1 + m) * 255.0), 0, 255));
    }

    public void StreamLiveDeltaWithoutDiskWrite(string wallpaperId, string key, string value) =>
        _conflator.EnqueueLatest(wallpaperId, key, value);

    public ValueTask DisposeAsync()
    {
        _disposed = true;
        return _conflator.DisposeAsync();
    }
}
