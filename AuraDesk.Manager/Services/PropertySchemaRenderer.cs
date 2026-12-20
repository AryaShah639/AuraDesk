using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using AuraDesk.Shared.Ipc;
using AuraDesk.Shared.Models;

namespace AuraDesk.Manager.Services;

public sealed class PropertySchemaRenderer : IAsyncDisposable
{
    private readonly PropertyDeltaConflator _conflator = new(ControlPipeNames.ManagerToCore);
    private readonly Action _persistToDiskCallback;

    public PropertySchemaRenderer(Action persistToDiskCallback)
    {
        _persistToDiskCallback = persistToDiskCallback;
    }

    public void PopulateInspectorControls(StackPanel hostPanel, WallpaperItem? item)
    {
        hostPanel.Children.Clear();
        if (item is null)
        {
            hostPanel.Children.Add(new TextBlock
            {
                Text = "Select a wallpaper to inspect properties.",
                Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184)),
                TextWrapping = TextWrapping.Wrap
            });
            return;
        }

        // Standard AC FPS & Audio controls
        TextBlock header = new()
        {
            Text = item.Title,
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            Foreground = Brushes.White,
            Margin = new Thickness(0, 0, 0, 8)
        };
        hostPanel.Children.Add(header);

        ComboBox fpsBox = new() { Margin = new Thickness(0, 0, 0, 12) };
        fpsBox.Items.Add("30 FPS (Eco Default)");
        fpsBox.Items.Add("60 FPS (Smooth Motion)");
        fpsBox.SelectedIndex = item.TargetFps == 60 ? 1 : 0;
        fpsBox.SelectionChanged += (_, _) =>
        {
            item.TargetFps = fpsBox.SelectedIndex == 1 ? 60 : 30;
            _persistToDiskCallback();
        };
        hostPanel.Children.Add(CreateLabeledControl("AC Frame Rate Cap", fpsBox));

        CheckBox muteToggle = new()
        {
            Content = "Enable AC Audio",
            IsChecked = item.EnableAcAudio,
            Foreground = Brushes.White,
            Margin = new Thickness(0, 0, 0, 12)
        };
        muteToggle.Click += (_, _) =>
        {
            item.EnableAcAudio = muteToggle.IsChecked == true;
            _persistToDiskCallback();
        };
        hostPanel.Children.Add(muteToggle);

        if (item.Properties.Count == 0)
        {
            hostPanel.Children.Add(new TextBlock
            {
                Text = "No custom scene properties defined.",
                FontSize = 12,
                Foreground = new SolidColorBrush(Color.FromRgb(120, 136, 158)),
                Margin = new Thickness(0, 4, 0, 0)
            });
            return;
        }

        // Dynamic Properties.json controls streaming at 60Hz via conflator (0 disk writes while dragging!)
        foreach (WallpaperPropertyDef prop in item.Properties.Values)
        {
            switch (prop.Kind)
            {
                case WallpaperPropertyKind.Slider:
                    Slider slider = new()
                    {
                        Minimum = prop.Min ?? 0,
                        Maximum = prop.Max ?? 100,
                        SmallChange = prop.Step ?? 1,
                        Value = double.TryParse(prop.Value, CultureInfo.InvariantCulture, out double v) ? v : (prop.Min ?? 0),
                        Margin = new Thickness(0, 0, 0, 10)
                    };
                    slider.ValueChanged += (_, e) =>
                    {
                        prop.Value = e.NewValue.ToString("F2", CultureInfo.InvariantCulture);
                        _conflator.EnqueueLatest(item.Id, prop.Key, prop.Value);
                    };
                    slider.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler((_, _) => _persistToDiskCallback()));
                    hostPanel.Children.Add(CreateLabeledControl(prop.Label, slider));
                    break;

                case WallpaperPropertyKind.Color:
                    Slider hueSlider = new() { Minimum = 0, Maximum = 360, Value = 200, Margin = new Thickness(0, 0, 0, 10) };
                    hueSlider.ValueChanged += (_, e) =>
                    {
                        prop.Value = $"hsl({(int)e.NewValue}, 85%, 55%)";
                        _conflator.EnqueueLatest(item.Id, prop.Key, prop.Value);
                    };
                    hueSlider.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler((_, _) => _persistToDiskCallback()));
                    hostPanel.Children.Add(CreateLabeledControl($"{prop.Label} (Live 60Hz Color)", hueSlider));
                    break;

                case WallpaperPropertyKind.Checkbox:
                    CheckBox cb = new()
                    {
                        Content = prop.Label,
                        IsChecked = string.Equals(prop.Value, "true", StringComparison.OrdinalIgnoreCase),
                        Foreground = Brushes.White,
                        Margin = new Thickness(0, 0, 0, 10)
                    };
                    cb.Click += (_, _) =>
                    {
                        prop.Value = cb.IsChecked == true ? "true" : "false";
                        _conflator.EnqueueLatest(item.Id, prop.Key, prop.Value);
                        _persistToDiskCallback();
                    };
                    hostPanel.Children.Add(cb);
                    break;

                default:
                    TextBox tb = new() { Text = prop.Value, Margin = new Thickness(0, 0, 0, 10) };
                    tb.TextChanged += (_, _) => _conflator.EnqueueLatest(item.Id, prop.Key, tb.Text);
                    tb.LostFocus += (_, _) =>
                    {
                        prop.Value = tb.Text;
                        _persistToDiskCallback();
                    };
                    hostPanel.Children.Add(CreateLabeledControl(prop.Label, tb));
                    break;
            }
        }
    }

    private static StackPanel CreateLabeledControl(string label, UIElement element)
    {
        StackPanel sp = new();
        sp.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 12,
            Foreground = new SolidColorBrush(Color.FromRgb(176, 190, 210)),
            Margin = new Thickness(0, 0, 0, 4)
        });
        sp.Children.Add(element);
        return sp;
    }

    public void StreamLiveDeltaWithoutDiskWrite(string wallpaperId, string key, string value) =>
        _conflator.EnqueueLatest(wallpaperId, key, value);

    public ValueTask DisposeAsync() => _conflator.DisposeAsync();
}