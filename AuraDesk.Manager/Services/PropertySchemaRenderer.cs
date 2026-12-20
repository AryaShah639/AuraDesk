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
        ("Ochre Amber",      "#F5A524"),
        ("Synth Violet",     "#A855F7"),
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
        Brush wellBorder = GetBrush("WellBorderBrush", Color.FromRgb(30, 38, 51));
        Brush moduleBg   = GetBrush("ModuleSurfaceBrush", Color.FromRgb(25, 31, 40));
        Brush catchlight = GetBrush("ModuleTopCatchlightBrush", Color.FromRgb(42, 51, 66));
        Brush inkPri     = GetBrush("InkPrimaryBrush", Color.FromRgb(243, 241, 234));
        Brush inkSec     = GetBrush("InkSecondaryBrush", Color.FromRgb(150, 161, 176));
        Brush inkEtch    = GetBrush("InkEtchedBrush", Color.FromRgb(92, 102, 117));
        Brush cobalt     = GetBrush("CobaltPulseBrush", Color.FromRgb(56, 152, 255));
        Brush jade       = GetBrush("PhosphorJadeBrush", Color.FromRgb(42, 216, 142));
        Brush amber      = GetBrush("OchreAmberBrush", Color.FromRgb(245, 165, 36));
        Brush amberWell  = GetBrush("OchreAmberWellBrush", Color.FromRgb(45, 34, 17));
        Brush restCap    = GetBrush("KeycapRestBrush", Color.FromRgb(35, 43, 56));
        FontFamily mono  = Application.Current?.TryFindResource("InstrumentMonoFont") as FontFamily ?? new FontFamily("Cascadia Mono, Consolas");
        Style? secBtnStyle = Application.Current?.TryFindResource("FieldSecondaryKeycapStyle") as Style;
        Style? switchStyle = Application.Current?.TryFindResource("FieldSlideSwitchStyle") as Style;

        if (item is null)
        {
            hostPanel.Children.Add(new Border
            {
                Background = wellBg,
                BorderBrush = wellBorder,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(14),
                Child = new TextBlock
                {
                    Text = "Select any cartridge in the Wallpaper Library to inspect hardware parameters or stream live 60Hz shader properties.",
                    Foreground = inkSec,
                    FontSize = 12,
                    TextWrapping = TextWrapping.Wrap
                }
            });
            return;
        }

        // 1. Cartridge Preview Header Well
        Border previewWell = new()
        {
            Background = wellBg,
            BorderBrush = wellBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10),
            Margin = new Thickness(0, 0, 0, 14)
        };

        StackPanel previewStack = new();
        ImageSource thumb = await ThumbnailService.LoadZeroLockThumbnailAsync(item, 260);
        previewStack.Children.Add(new Border
        {
            Height = 112,
            CornerRadius = new CornerRadius(5),
            ClipToBounds = true,
            Background = Brushes.Black,
            Margin = new Thickness(0, 0, 0, 9),
            Child = new Image { Source = thumb, Stretch = Stretch.UniformToFill }
        });

        previewStack.Children.Add(new TextBlock
        {
            Text = item.Title,
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            Foreground = inkPri,
            TextTrimming = TextTrimming.CharacterEllipsis
        });

        string ext = Path.GetExtension(item.EntryFile).ToLowerInvariant();
        bool isVideo = ext is ".mp4" or ".webm" or ".mkv" or ".mov";
        string kindTag = item.Kind == WallpaperKind.StaticImage
            ? "STILL IMAGE  \u2022  0% GPU"
            : (ext is ".html" or ".htm" ? "INTERACTIVE SHADER  \u2022  WEBVIEW2" : $"HARDWARE VIDEO ({ext.TrimStart('.').ToUpperInvariant()})");

        previewStack.Children.Add(new TextBlock
        {
            Text = kindTag,
            FontFamily = mono,
            FontSize = 10,
            Foreground = item.Kind == WallpaperKind.StaticImage ? jade : cobalt,
            Margin = new Thickness(0, 2, 0, 8)
        });

        if (Directory.Exists(item.FolderPath))
        {
            Button revealBtn = new() { Content = "Reveal Cartridge Files", HorizontalAlignment = HorizontalAlignment.Stretch };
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

        // 2. Smart Unoptimized Video Calibration Hint
        if (isVideo && !item.Title.Contains("Optimized", StringComparison.OrdinalIgnoreCase) &&
            !item.Author.Contains("Optimizer", StringComparison.OrdinalIgnoreCase))
        {
            hostPanel.Children.Add(new Border
            {
                Background = amberWell,
                BorderBrush = amber,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(10, 8, 10, 8),
                Margin = new Thickness(0, 0, 0, 14),
                Child = new StackPanel
                {
                    Children =
                    {
                        new TextBlock { Text = "\u25B2  POWER CALIBRATION TIP", FontFamily = mono, FontSize = 9.5, FontWeight = FontWeights.SemiBold, Foreground = amber },
                        new TextBlock
                        {
                            Text = "Run this clip through Loop & Power Lab (Bay 02) to match native panel pixels and bake a 1.0s seamless loop.",
                            FontSize = 11.5,
                            Foreground = inkPri,
                            TextWrapping = TextWrapping.Wrap,
                            Margin = new Thickness(0, 3, 0, 0)
                        }
                    }
                }
            });
        }

        // 3. Hardware Playback Module (AC FPS Detent + Audio Switch)
        if (item.Kind != WallpaperKind.StaticImage)
        {
            Border hwCard = new()
            {
                Background = moduleBg,
                BorderBrush = catchlight,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(12, 10, 12, 10),
                Margin = new Thickness(0, 0, 0, 14)
            };

            StackPanel hwStack = new();
            hwStack.Children.Add(new TextBlock
            {
                Text = "AC HARDWARE PACING",
                FontFamily = mono,
                FontSize = 10,
                FontWeight = FontWeights.SemiBold,
                Foreground = inkEtch,
                Margin = new Thickness(0, 0, 0, 8)
            });

            UniformGrid fpsGrid = new() { Rows = 1, Columns = 2, Margin = new Thickness(0, 0, 0, 10) };
            Button btn30 = new() { Content = "30 FPS ECO", Margin = new Thickness(0, 0, 4, 0) };
            Button btn60 = new() { Content = "60 FPS LIVE", Margin = new Thickness(4, 0, 0, 0) };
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
                DockPanel audioRow = new() { LastChildFill = false };
                TextBlock audioLbl = new() { Text = "AC Audio Pass-Through", FontSize = 12.5, Foreground = inkPri, VerticalAlignment = VerticalAlignment.Center };
                DockPanel.SetDock(audioLbl, Dock.Left);
                CheckBox audioToggle = new() { IsChecked = item.EnableAcAudio };
                if (switchStyle is not null) audioToggle.Style = switchStyle;
                DockPanel.SetDock(audioToggle, Dock.Right);
                audioToggle.Click += (_, _) => { item.EnableAcAudio = audioToggle.IsChecked == true; _persistToDiskCallback(); };
                audioRow.Children.Add(audioLbl);
                audioRow.Children.Add(audioToggle);
                hwStack.Children.Add(audioRow);
            }

            hwCard.Child = hwStack;
            hostPanel.Children.Add(hwCard);
        }

        // 4. Live 60Hz Custom Shader Parameters
        if (item.Properties.Count == 0)
            return;

        hostPanel.Children.Add(new TextBlock
        {
            Text = "LIVE SHADER CONTROLS  \u2022  60HZ",
            FontFamily = mono,
            FontSize = 10,
            FontWeight = FontWeights.SemiBold,
            Foreground = cobalt,
            Margin = new Thickness(2, 0, 0, 8)
        });

        foreach (WallpaperPropertyDef prop in item.Properties.Values)
        {
            Border propCard = new()
            {
                Background = moduleBg,
                BorderBrush = catchlight,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(11, 9, 11, 9),
                Margin = new Thickness(0, 0, 0, 9)
            };

            switch (prop.Kind)
            {
                case WallpaperPropertyKind.Slider:
                {
                    StackPanel sp = new();
                    DockPanel header = new() { LastChildFill = false, Margin = new Thickness(0, 0, 0, 6) };
                    TextBlock lbl = new() { Text = prop.Label, FontSize = 12.5, FontWeight = FontWeights.Medium, Foreground = inkPri };
                    double initVal = double.TryParse(prop.Value, CultureInfo.InvariantCulture, out double v) ? v : (prop.Min ?? 0);
                    TextBlock valBadge = new()
                    {
                        Text = initVal.ToString("F0", CultureInfo.InvariantCulture),
                        FontFamily = mono,
                        FontSize = 11,
                        Foreground = cobalt
                    };
                    DockPanel.SetDock(lbl, Dock.Left);
                    DockPanel.SetDock(valBadge, Dock.Right);
                    header.Children.Add(lbl);
                    header.Children.Add(valBadge);

                    Slider slider = new()
                    {
                        Minimum = prop.Min ?? 0,
                        Maximum = prop.Max ?? 100,
                        SmallChange = prop.Step ?? 1,
                        TickFrequency = Math.Max(1, ((prop.Max ?? 100) - (prop.Min ?? 0)) / 10.0),
                        TickPlacement = TickPlacement.BottomRight,
                        Value = initVal
                    };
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
                    TextBlock lbl = new() { Text = prop.Label, FontSize = 12.5, FontWeight = FontWeights.Medium, Foreground = inkPri };
                    Border liveDot = new()
                    {
                        Width = 14, Height = 14, CornerRadius = new CornerRadius(3),
                        Background = TryParseBrush(prop.Value, cobalt),
                        BorderBrush = new SolidColorBrush(Color.FromArgb(90, 255, 255, 255)),
                        BorderThickness = new Thickness(1)
                    };
                    DockPanel.SetDock(lbl, Dock.Left);
                    DockPanel.SetDock(liveDot, Dock.Right);
                    header.Children.Add(lbl);
                    header.Children.Add(liveDot);
                    sp.Children.Add(header);

                    // 6 Curated Field Chromatic Tactical Swatch Keycaps
                    UniformGrid swatchRow = new() { Rows = 1, Columns = 6, Margin = new Thickness(0, 0, 0, 8) };
                    foreach (var (swName, swHex) in CuratedSwatches)
                    {
                        Brush swBrush = TryParseBrush(swHex, cobalt);
                        Border swCap = new()
                        {
                            Height = 22,
                            Margin = new Thickness(0, 0, 4, 0),
                            CornerRadius = new CornerRadius(4),
                            Background = swBrush,
                            BorderBrush = new SolidColorBrush(Color.FromArgb(70, 255, 255, 255)),
                            BorderThickness = new Thickness(1),
                            Cursor = Cursors.Hand,
                            ToolTip = swName
                        };
                        swCap.MouseLeftButtonUp += (_, _) =>
                        {
                            prop.Value = swHex;
                            liveDot.Background = swBrush;
                            _conflator.EnqueueLatest(item.Id, prop.Key, swHex);
                            _persistToDiskCallback();
                        };
                        swatchRow.Children.Add(swCap);
                    }
                    sp.Children.Add(swatchRow);

                    Slider hueSlider = new() { Minimum = 0, Maximum = 360, Value = 195 };
                    hueSlider.ValueChanged += (_, e) =>
                    {
                        int hue = (int)e.NewValue;
                        prop.Value = $"hsl({hue}, 85%, 55%)";
                        liveDot.Background = new SolidColorBrush(HslToRgb(hue, 0.85, 0.55));
                        _conflator.EnqueueLatest(item.Id, prop.Key, prop.Value);
                    };
                    hueSlider.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler((_, _) => _persistToDiskCallback()));
                    sp.Children.Add(hueSlider);

                    propCard.Child = sp;
                    break;
                }

                case WallpaperPropertyKind.Checkbox:
                {
                    DockPanel row = new() { LastChildFill = false };
                    TextBlock lbl = new()
                    {
                        Text = prop.Label, FontSize = 12.5, FontWeight = FontWeights.Medium,
                        Foreground = inkPri, VerticalAlignment = VerticalAlignment.Center
                    };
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
                    sp.Children.Add(new TextBlock { Text = prop.Label, FontSize = 12, Foreground = inkSec, Margin = new Thickness(0, 0, 0, 4) });
                    TextBox tb = new() { Text = prop.Value };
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