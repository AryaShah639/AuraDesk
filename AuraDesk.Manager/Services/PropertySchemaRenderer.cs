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
    private readonly Action _persistToDiskCallback;

    public PropertySchemaRenderer(Action persistToDiskCallback)
    {
        _persistToDiskCallback = persistToDiskCallback;
    }

    public async void PopulateInspectorControls(StackPanel hostPanel, WallpaperItem? item)
    {
        hostPanel.Children.Clear();

        Brush wellBg     = GetBrush("WellRecessedBrush", Color.FromRgb(11, 14, 19));
        Brush wellBorder = GetBrush("WellBorderBrush", Color.FromRgb(32, 41, 56));
        Brush moduleBg   = GetBrush("ModuleSurfaceBrush", Color.FromRgb(25, 31, 40));
        Brush catchlight = GetBrush("ModuleTopCatchlightBrush", Color.FromRgb(44, 54, 70));
        Brush inkPri     = GetBrush("InkPrimaryBrush", Color.FromRgb(243, 241, 234));
        Brush inkSec     = GetBrush("InkSecondaryBrush", Color.FromRgb(176, 186, 201));
        Brush cobalt     = GetBrush("CobaltPulseBrush", Color.FromRgb(56, 152, 255));
        Brush jade       = GetBrush("PhosphorJadeBrush", Color.FromRgb(42, 216, 142));
        Brush restCap    = GetBrush("KeycapRestBrush", Color.FromRgb(35, 43, 56));
        FontFamily mono  = Application.Current?.TryFindResource("InstrumentMonoFont") as FontFamily ?? new FontFamily("Cascadia Mono, Consolas");

        Style? secBtnStyle = Application.Current?.TryFindResource("FieldSecondaryKeycapStyle") as Style;
        Style? switchStyle = Application.Current?.TryFindResource("FieldSlideSwitchStyle") as Style;
        Style? faderStyle  = Application.Current?.TryFindResource("FieldFaderSliderStyle") as Style;
        Style? inputStyle  = Application.Current?.TryFindResource("FieldInputBoxStyle") as Style;

        if (item is null)
        {
            hostPanel.Children.Add(new Border
            {
                Background = wellBg, BorderBrush = wellBorder, BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8), Padding = new Thickness(14),
                Child = new TextBlock
                {
                    Text = "Select any wallpaper to adjust its motion smoothness, sound, or live colors.",
                    Foreground = inkSec, FontSize = 12.5, TextWrapping = TextWrapping.Wrap
                }
            });
            return;
        }

        // 1. Preview Header Card
        Border previewWell = new()
        {
            Background = wellBg, BorderBrush = wellBorder, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8), Padding = new Thickness(10), Margin = new Thickness(0, 0, 0, 14)
        };

        StackPanel previewStack = new();
        ImageSource thumb = await ThumbnailService.LoadZeroLockThumbnailAsync(item, 260);
        previewStack.Children.Add(new Border
        {
            Height = 112, CornerRadius = new CornerRadius(5), ClipToBounds = true,
            Background = Brushes.Black, Margin = new Thickness(0, 0, 0, 9),
            Child = new Image { Source = thumb, Stretch = Stretch.UniformToFill }
        });

        previewStack.Children.Add(new TextBlock
        {
            Text = item.Title, FontSize = 14.5, FontWeight = FontWeights.SemiBold,
            Foreground = inkPri, TextTrimming = TextTrimming.CharacterEllipsis
        });

        string ext = Path.GetExtension(item.EntryFile).ToLowerInvariant();
        bool isVideo = ext is ".mp4" or ".webm" or ".mkv" or ".mov";
        previewStack.Children.Add(new TextBlock
        {
            Text = item.Kind == WallpaperKind.StaticImage ? "Still Image (0% GPU)" : (isVideo ? "Video Wallpaper" : "Interactive Scene"),
            FontSize = 12, Foreground = item.Kind == WallpaperKind.StaticImage ? jade : inkSec,
            Margin = new Thickness(0, 2, 0, 8)
        });

        if (Directory.Exists(item.FolderPath))
        {
            Button revealBtn = new() { Content = "Show in Explorer", HorizontalAlignment = HorizontalAlignment.Stretch };
            if (secBtnStyle is not null) revealBtn.Style = secBtnStyle;
            revealBtn.Click += (_, _) =>
            {
                try { _ = Process.Start(new ProcessStartInfo("explorer.exe", $"\"{item.FolderPath}\"") { UseShellExecute = true }); }
                catch { }
            };
            previewStack.Children.Add(revealBtn);
        }

        previewWell.Child = previewStack;
        hostPanel.Children.Add(previewWell);

        // 2. Smoothness & Audio Card (For Animated Wallpapers)
        if (item.Kind != WallpaperKind.StaticImage)
        {
            Border hwCard = new()
            {
                Background = moduleBg, BorderBrush = catchlight, BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8), Padding = new Thickness(12, 10, 12, 10), Margin = new Thickness(0, 0, 0, 14)
            };

            StackPanel hwStack = new();
            hwStack.Children.Add(new TextBlock
            {
                Text = "Motion Smoothness", FontSize = 13, FontWeight = FontWeights.SemiBold,
                Foreground = inkPri, Margin = new Thickness(0, 0, 0, 8)
            });

            UniformGrid fpsGrid = new() { Rows = 1, Columns = 2, Margin = new Thickness(0, 0, 0, isVideo ? 12 : 2) };
            Button btn30 = new() { Content = "30 FPS (Battery Friendly)", FontSize = 11.5, Padding = new Thickness(8, 6, 8, 6), Margin = new Thickness(0, 0, 4, 0) };
            Button btn60 = new() { Content = "60 FPS (Smooth)", FontSize = 11.5, Padding = new Thickness(8, 6, 8, 6), Margin = new Thickness(4, 0, 0, 0) };
            if (secBtnStyle is not null) { btn30.Style = secBtnStyle; btn60.Style = secBtnStyle; }

            void SyncFpsButtons()
            {
                btn30.Background = item.TargetFps != 60 ? cobalt : restCap;
                btn60.Background = item.TargetFps == 60 ? cobalt : restCap;
            }
            SyncFpsButtons();

            btn30.Click += (_, _) => { item.TargetFps = 30; SyncFpsButtons(); _persistToDiskCallback(); };
            btn60.Click += (_, _) => { item.TargetFps = 60; SyncFpsButtons(); _persistToDiskCallback(); };
            fpsGrid.Children.Add(btn30);
            fpsGrid.Children.Add(btn60);
            hwStack.Children.Add(fpsGrid);

            if (isVideo)
            {
                StackPanel volPanel = new() { Visibility = item.EnableAcAudio ? Visibility.Visible : Visibility.Collapsed, Margin = new Thickness(0, 10, 0, 0) };
                DockPanel audioRow = new() { LastChildFill = false };
                TextBlock audioLbl = new() { Text = "Play Wallpaper Sound", FontSize = 13, Foreground = inkPri, VerticalAlignment = VerticalAlignment.Center };
                CheckBox audioToggle = new() { IsChecked = item.EnableAcAudio };
                if (switchStyle is not null) audioToggle.Style = switchStyle;
                DockPanel.SetDock(audioLbl, Dock.Left);
                DockPanel.SetDock(audioToggle, Dock.Right);
                audioRow.Children.Add(audioLbl);
                audioRow.Children.Add(audioToggle);
                hwStack.Children.Add(audioRow);

                Slider volSlider = new() { Minimum = 5, Maximum = 100, Value = Math.Clamp(item.AcVolume * 100.0, 5, 100) };
                if (faderStyle is not null) volSlider.Style = faderStyle;
                volSlider.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler((_, _) =>
                {
                    item.AcVolume = (float)(volSlider.Value / 100.0);
                    _persistToDiskCallback();
                }));
                volPanel.Children.Add(new TextBlock { Text = "Volume", FontSize = 12, Foreground = inkSec, Margin = new Thickness(0, 0, 0, 4) });
                volPanel.Children.Add(volSlider);
                hwStack.Children.Add(volPanel);

                audioToggle.Click += (_, _) =>
                {
                    item.EnableAcAudio = audioToggle.IsChecked == true;
                    volPanel.Visibility = item.EnableAcAudio ? Visibility.Visible : Visibility.Collapsed;
                    _persistToDiskCallback();
                };
            }

            hwCard.Child = hwStack;
            hostPanel.Children.Add(hwCard);
        }

        // 3. Custom Live Scene Controls (60Hz Zero-Disk-Wear Faders & Color Studio)
        if (item.Properties.Count == 0)
            return;

        foreach (WallpaperPropertyDef prop in item.Properties.Values)
        {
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
                    TextBlock lbl = new() { Text = prop.Label, FontSize = 13, FontWeight = FontWeights.Medium, Foreground = inkPri };
                    double initVal = double.TryParse(prop.Value, CultureInfo.InvariantCulture, out double v) ? v : (prop.Min ?? 0);
                    TextBlock valBadge = new()
                    {
                        Text = initVal.ToString("F0", CultureInfo.InvariantCulture),
                        FontFamily = mono, FontSize = 11.5, Foreground = cobalt
                    };
                    DockPanel.SetDock(lbl, Dock.Left);
                    DockPanel.SetDock(valBadge, Dock.Right);
                    header.Children.Add(lbl);
                    header.Children.Add(valBadge);

                    Slider slider = new() { Minimum = prop.Min ?? 0, Maximum = prop.Max ?? 100, SmallChange = prop.Step ?? 1, Value = initVal };
                    if (faderStyle is not null) slider.Style = faderStyle;
                    slider.ValueChanged += (_, e) =>
                    {
                        prop.Value = e.NewValue.ToString("F2", CultureInfo.InvariantCulture);
                        valBadge.Text = e.NewValue.ToString("F0", CultureInfo.InvariantCulture);
                        _conflator.EnqueueLatest(item.Id, prop.Key, prop.Value);
                    };
                    slider.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler((_, _) => _persistToDiskCallback()));

                    sp.Children.Add(header);
                    sp.Children.Add(slider);
                    propCard.Child = sp;
                    break;
                }

                case WallpaperPropertyKind.Color:
                {
                    StackPanel sp = new();
                    DockPanel header = new() { LastChildFill = false, Margin = new Thickness(0, 0, 0, 8) };
                    TextBlock lbl = new() { Text = prop.Label, FontSize = 13, FontWeight = FontWeights.Medium, Foreground = inkPri, VerticalAlignment = VerticalAlignment.Center };
                    Border liveSwatch = new()
                    {
                        Width = 20, Height = 20, CornerRadius = new CornerRadius(4),
                        Background = TryParseBrush(prop.Value, cobalt),
                        BorderBrush = new SolidColorBrush(Color.FromArgb(95, 255, 255, 255)), BorderThickness = new Thickness(1)
                    };
                    DockPanel.SetDock(lbl, Dock.Left);
                    DockPanel.SetDock(liveSwatch, Dock.Right);
                    header.Children.Add(lbl);
                    header.Children.Add(liveSwatch);
                    sp.Children.Add(header);

                    TextBox hexBox = new() { Text = prop.Value.StartsWith('#') ? prop.Value : "#FF5A36", Margin = new Thickness(0, 8, 0, 0) };
                    if (inputStyle is not null) hexBox.Style = inputStyle;

                    // 8 Curated Swatch Keycaps (2x4 Grid)
                    UniformGrid swatchGrid = new() { Rows = 2, Columns = 4, Margin = new Thickness(0, 0, 0, 8) };
                    foreach (var (swName, swHex) in CuratedSwatches)
                    {
                        Brush swBrush = TryParseBrush(swHex, cobalt);
                        Border swCap = new()
                        {
                            Height = 24, Margin = new Thickness(2), CornerRadius = new CornerRadius(4),
                            Background = swBrush, BorderBrush = new SolidColorBrush(Color.FromArgb(75, 255, 255, 255)),
                            BorderThickness = new Thickness(1), Cursor = Cursors.Hand, ToolTip = swName
                        };
                        swCap.MouseLeftButtonUp += (_, _) =>
                        {
                            prop.Value = swHex;
                            hexBox.Text = swHex;
                            liveSwatch.Background = swBrush;
                            _conflator.EnqueueLatest(item.Id, prop.Key, swHex);
                            _persistToDiskCallback();
                        };
                        swatchGrid.Children.Add(swCap);
                    }
                    sp.Children.Add(swatchGrid);

                    Slider hueFader = new() { Minimum = 0, Maximum = 360, Value = 18 };
                    Slider lumFader = new() { Minimum = 35, Maximum = 75, Value = 56, Margin = new Thickness(0, 6, 0, 0) };
                    if (faderStyle is not null) { hueFader.Style = faderStyle; lumFader.Style = faderStyle; }

                    void PushHslLive()
                    {
                        Color rgb = HslToRgb(hueFader.Value, 0.86, lumFader.Value / 100.0);
                        string hex = $"#{rgb.R:X2}{rgb.G:X2}{rgb.B:X2}";
                        prop.Value = hex;
                        hexBox.Text = hex;
                        liveSwatch.Background = new SolidColorBrush(rgb);
                        _conflator.EnqueueLatest(item.Id, prop.Key, hex);
                    }

                    hueFader.ValueChanged += (_, _) => PushHslLive();
                    lumFader.ValueChanged += (_, _) => PushHslLive();
                    hueFader.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler((_, _) => _persistToDiskCallback()));
                    lumFader.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler((_, _) => _persistToDiskCallback()));

                    hexBox.KeyDown += (_, ke) =>
                    {
                        if (ke.Key == Key.Enter && hexBox.Text.Trim().StartsWith('#'))
                        {
                            string candidate = hexBox.Text.Trim();
                            liveSwatch.Background = TryParseBrush(candidate, cobalt);
                            prop.Value = candidate;
                            _conflator.EnqueueLatest(item.Id, prop.Key, candidate);
                            _persistToDiskCallback();
                        }
                    };

                    sp.Children.Add(new TextBlock { Text = "Hue & Brightness", FontSize = 11.5, Foreground = inkSec, Margin = new Thickness(0, 0, 0, 4) });
                    sp.Children.Add(hueFader);
                    sp.Children.Add(lumFader);
                    sp.Children.Add(hexBox);
                    propCard.Child = sp;
                    break;
                }

                case WallpaperPropertyKind.Checkbox:
                {
                    DockPanel row = new() { LastChildFill = false };
                    TextBlock lbl = new() { Text = prop.Label, FontSize = 13, FontWeight = FontWeights.Medium, Foreground = inkPri, VerticalAlignment = VerticalAlignment.Center };
                    CheckBox cb = new() { IsChecked = string.Equals(prop.Value, "true", StringComparison.OrdinalIgnoreCase) };
                    if (switchStyle is not null) cb.Style = switchStyle;
                    DockPanel.SetDock(lbl, Dock.Left);
                    DockPanel.SetDock(cb, Dock.Right);
                    cb.Click += (_, _) =>
                    {
                        prop.Value = cb.IsChecked == true ? "true" : "false";
                        _conflator.EnqueueLatest(item.Id, prop.Key, prop.Value);
                        _persistToDiskCallback();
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
                    tb.TextChanged += (_, _) => _conflator.EnqueueLatest(item.Id, prop.Key, tb.Text);
                    tb.LostFocus += (_, _) => { prop.Value = tb.Text; _persistToDiskCallback(); };
                    sp.Children.Add(tb);
                    propCard.Child = sp;
                    break;
                }
            }

            hostPanel.Children.Add(propCard);
        }
    }

    private static Brush GetBrush(string key, Color fallback) =>
        Application.Current?.TryFindResource(key) as Brush ?? new SolidColorBrush(fallback);

    private static Brush TryParseBrush(string raw, Brush fallback)
    {
        try
        {
            if (raw.StartsWith('#'))
                return new SolidColorBrush((Color)ColorConverter.ConvertFromString(raw));
        }
        catch { }
        return fallback;
    }

    private static Color HslToRgb(double h, double s, double l)
    {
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
            (byte)Math.Clamp((r1 + m) * 255.0, 0, 255),
            (byte)Math.Clamp((g1 + m) * 255.0, 0, 255),
            (byte)Math.Clamp((b1 + m) * 255.0, 0, 255));
    }

    public void StreamLiveDeltaWithoutDiskWrite(string wallpaperId, string key, string value) =>
        _conflator.EnqueueLatest(wallpaperId, key, value);

    public ValueTask DisposeAsync() => _conflator.DisposeAsync();
}