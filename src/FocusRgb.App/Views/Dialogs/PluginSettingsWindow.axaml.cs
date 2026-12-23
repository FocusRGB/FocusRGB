using System.Globalization;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.LogicalTree;
using FocusRgb.Core.Protocol;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Platform.Storage;
using FocusRgb.App.Plugins;

namespace FocusRgb.App.Views.Dialogs
{
    public sealed partial class PluginSettingsWindow : Window
    {
        private static JsonSerializerOptions IndentedJson { get; } = new() { WriteIndented = true };
        private readonly Dictionary<string, Control> _editors = new(StringComparer.Ordinal);
        private readonly List<DevicePreview> _previews = [];
        private readonly string[] _selection = [];
        private readonly IReadOnlyList<DriverDevice> _devices = [];
        private PluginConfigurationSchema? _schema;
        private IReadOnlyDictionary<string, JsonElement>? _defaults;
        internal Action<Uri> LaunchBrowser { get; set; } = uri =>
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });

        internal Func<bool, Task<IReadOnlyList<string>>> FolderPicker { get; set; }

        public PluginSettingsWindow()
        {
            AvaloniaXamlLoader.Load(this);
            FolderPicker = PickLocalFoldersAsync;
        }

        public PluginSettingsWindow(
            InstalledPluginInfo plugin,
            PluginConfigurationSchema schema,
            IReadOnlyDictionary<string, JsonElement> values,
            IReadOnlyList<string>? notices = null,
            IReadOnlyDictionary<string, JsonElement>? defaults = null,
            IReadOnlyList<DriverDevice>? devices = null) : this()
        {
            ArgumentNullException.ThrowIfNull(plugin);
            ArgumentNullException.ThrowIfNull(schema);
            ArgumentNullException.ThrowIfNull(values);
            _schema = schema;
            _selection = plugin.SelectedDeviceIds ?? [];
            _devices = devices ?? [];
            Closed += (_, _) => ClearPreviews();
            _defaults = defaults ?? PluginConfigurationStore.Defaults(schema);
            Title = $"{SafeDisplayText(plugin.DisplayName)} settings";
            this.FindControl<TextBlock>("PluginNameText")!.Text = SafeDisplayText(plugin.DisplayName);
            this.FindControl<TextBlock>("PluginDetailsText")!.Text =
                $"{plugin.Id} · {plugin.Version ?? "unknown version"}"
                + (string.IsNullOrWhiteSpace(schema.Description) ? string.Empty : $"\n{SafeDisplayText(schema.Description)}");
            Populate(values);
            this.FindControl<TextBlock>("StatusText")!.Text = string.Join(Environment.NewLine, notices ?? []);
        }

        internal IReadOnlyDictionary<string, JsonElement>? CollectValues()
        {
            if (_schema is null) return null;
            var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var field in _schema.Fields)
            {
                if (field.ReadOnly) { continue; }
                try
                {
                    values[field.Id] = ReadValue(field, _editors[field.Id]);
                }
                catch (Exception exception) when (exception is FormatException or JsonException)
                {
                    this.FindControl<TextBlock>("StatusText")!.Text =
                        $"{SafeDisplayText(field.DisplayName)}: {exception.Message}";
                    return null;
                }
            }
            var error = PluginConfigurationStore.Validate(_schema, values);
            this.FindControl<TextBlock>("StatusText")!.Text = error;
            return error is null ? values : null;
        }

        private void Populate(IReadOnlyDictionary<string, JsonElement> values)
        {
            var panel = this.FindControl<StackPanel>("FieldsPanel")!;
            ClearPreviews();
            panel.Children.Clear();
            _editors.Clear();
            var fields = _schema!.Fields.ToDictionary(field => field.Id);
            var groups = new Dictionary<string, StackPanel>();
            var conditions = new List<(Control Target, VisibilityCondition Condition)>();
            foreach (var field in _schema.Fields)
            {
                var group = new StackPanel { Spacing = 4 };
                var label = SafeDisplayText(field.DisplayName);
                if (string.IsNullOrWhiteSpace(label)) { label = field.Id; }
                group.Children.Add(new TextBlock { Text = label, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap });
                if (!string.IsNullOrWhiteSpace(field.Description))
                    group.Children.Add(new TextBlock { Text = SafeDisplayText(field.Description), Opacity = 0.7, TextWrapping = Avalonia.Media.TextWrapping.Wrap });
                var value = values[field.Id];
                if (field.Format == "directory" && value.GetString() == ""
                    && _defaults!.TryGetValue(field.Id, out var detected) && detected.ValueKind == JsonValueKind.String)
                    value = detected;
                var editor = CreateEditor(field, value);
                editor.Name = $"PluginSetting_{field.Id}";
                Avalonia.Automation.AutomationProperties.SetName(editor,
                    field.Format == "loopback-url" ? $"Open {label}" : label);
                if (!field.ReadOnly && field.Format == "directory")
                {
                    var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
                    row.Children.Add(editor);
                    var browse = new Button { Content = "Browse…", Name = $"Browse_{field.Id}" };
                    Grid.SetColumn(browse, 1);
                    browse.Click += async (_, _) => await BrowseFoldersAsync(
                        paths => { if (paths.Count > 0) ((TextBox)editor).Text = paths[0]; }, false);
                    row.Children.Add(browse);
                    group.Children.Add(row);
                }
                else
                {
                    group.Children.Add(editor);
                }
                if (editor is Slider slider)
                {
                    var readout = new TextBlock { Text = ValueText(value) };
                    slider.ValueChanged += (_, _) =>
                    {
                        slider.Tag = null;
                        readout.Text = ValueText(ReadValue(field, slider));
                    };
                    group.Children.Add(readout);
                }
                if (field.VisibleWhen is { } condition) { conditions.Add((group, condition)); }
                groups.Add(field.Id, group);
                _editors.Add(field.Id, editor);
            }

            void Render(StackPanel parent, List<SettingsNode> nodes)
            {
                foreach (var node in nodes)
                {
                    if (node.SelectedDevice is { } model && !_selection.Contains(model)) { continue; }
                    switch (node.Type)
                    {
                        case "field":
                            parent.Children.Add(groups[node.Id!]);
                            break;
                        case "divider":
                            parent.Children.Add(new Separator());
                            break;
                        case "info":
                            parent.Children.Add(new TextBlock { Text = SafeDisplayText(node.Text!), TextWrapping = TextWrapping.Wrap });
                            break;
                        case "device-view":
                            var preview = new DevicePreview(node);
                            if (node.VisibleWhen is { } when) { conditions.Add((preview, when)); }
                            _previews.Add(preview);
                            parent.Children.Add(preview);
                            break;
                        case "section":
                            var section = new StackPanel { Spacing = 10 };
                            section.Children.Add(new TextBlock
                            {
                                Text = SafeDisplayText(node.Title!), FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap
                            });
                            if (node.Description is { } description)
                            {
                                section.Children.Add(new TextBlock { Text = SafeDisplayText(description), TextWrapping = TextWrapping.Wrap, Opacity = 0.7 });
                            }
                            var border = new Border
                            {
                                Child = section, Padding = new Thickness(14, 0, 0, 0),
                                BorderThickness = new Thickness(2, 0, 0, 0), BorderBrush = new SolidColorBrush(Colors.Gray, 0.4)
                            };
                            if (node.VisibleWhen is { } condition) { conditions.Add((border, condition)); }
                            parent.Children.Add(border);
                            Render(section, node.Items!);
                            break;
                    }
                }
            }

            if (_schema.Layout is { } layout) { Render(panel, layout); }
            else { foreach (var group in groups.Values) { panel.Children.Add(group); } }

            var initializing = true;
            foreach (var set in conditions.GroupBy(item => item.Condition.Field))
            {
                var field = fields[set.Key];
                var editor = _editors[set.Key];
                void Refresh()
                {
                    JsonElement current;
                    try { current = field.ReadOnly ? values[field.Id] : ReadValue(field, editor); }
                    catch (FormatException) { current = default; }
                    foreach (var (target, condition) in set)
                    {
                        target.IsVisible = current.ValueKind != JsonValueKind.Undefined && condition.Matches(current);
                    }
                    if (!initializing) { RefreshPreviews(); }
                }
                editor.PropertyChanged += (_, args) =>
                {
                    if (args.Property == TextBox.TextProperty || args.Property == CheckBox.IsCheckedProperty
                        || args.Property == ComboBox.SelectedIndexProperty || args.Property == Slider.ValueProperty || args.Property == TagProperty
                        || args.Property == ColorPicker.ColorProperty)
                    {
                        Refresh();
                    }
                };
                Refresh();
            }
            initializing = false;
            RefreshPreviews();
        }

        private void ClearPreviews()
        {
            foreach (var preview in _previews) { preview.UnloadAssets(); }
            _previews.Clear();
        }

        private void RefreshPreviews()
        {
            var visible = _previews.Where(view => view.IsVisible
                && view.GetLogicalAncestors().OfType<Control>().TakeWhile(parent => parent != this).All(parent => parent.IsVisible)).ToList();
            foreach (var view in _previews.Except(visible)) { view.UnloadAssets(); }
            var pixels = 2 * DeviceViewAssets.MaxPixels - visible.Sum(view => view.Pixels);
            var bytes = 8 * 1024 * 1024 - visible.Sum(view => view.MapBytes);
            foreach (var view in visible.Where(view => !view.AssetsLoaded))
            {
                view.LoadAssets(_schema!.PackageDirectory!, _devices, pixels, bytes);
                bytes -= view.MapBytes;
                pixels -= view.Pixels;
            }
        }

        private sealed class DevicePreview(SettingsNode node) : StackPanel
        {
            private Bitmap? _image;
            internal bool AssetsLoaded { get; private set; }
            internal int MapBytes { get; private set; }
            internal int Pixels => _image is null ? 0 : _image.PixelSize.Width * _image.PixelSize.Height;

            internal void UnloadAssets()
            {
                Children.Clear();
                _image?.Dispose();
                _image = null;
                MapBytes = 0;
                AssetsLoaded = false;
            }

            private TextBlock Note(string text)
            {
                var block = new TextBlock { Text = SafeDisplayText(text), TextWrapping = TextWrapping.Wrap };
                Children.Add(block);
                return block;
            }

            internal void LoadAssets(string directory, IReadOnlyList<DriverDevice> devices, int pixels, int bytes)
            {
                AssetsLoaded = true;
                Spacing = 6;
                if (node.Title is { } title) { Note(title).FontWeight = FontWeight.SemiBold; }
                if (node.Description is { } description) { Note(description); }
                if (node.Image is { } image)
                {
                    try { _image = DeviceViewAssets.Image(directory, image, pixels); }
                    catch (Exception) { Note("Device image unavailable or exceeds the image limits."); }
                }
                var readout = Note("");
                var surface = new LedSurface(_image, node.Inset, readout);
                var frame = new Border
                {
                    BorderBrush = new SolidColorBrush(Colors.Gray, 0.4),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(8),
                    Child = surface
                };
                frame.Bind(IsVisibleProperty, surface.GetObservable(IsVisibleProperty));
                Children.Insert(Children.IndexOf(readout), frame);
                if (node.LedsFile is { } file)
                {
                    try
                    {
                        surface.ShowZones(DeviceViewAssets.Zones(directory, file, bytes, out var size));
                        MapBytes = size;
                    }
                    catch (Exception)
                    {
                        surface.IsVisible = _image is not null;
                        readout.Text = "LED map unavailable or invalid.";
                    }
                }
                else if (devices.Count > 1)
                {
                    var selector = new ComboBox
                    {
                        ItemsSource = devices.Select(device => SafeDisplayText(device.DisplayName)).ToArray(),
                        SelectedIndex = 0
                    };
                    Children.Insert(Children.IndexOf(frame), selector);
                    selector.SelectionChanged += (_, _) =>
                    {
                        if (selector.SelectedIndex >= 0) { surface.ShowZones(devices[selector.SelectedIndex].Zones); }
                    };
                    surface.ShowZones(devices[0].Zones);
                }
                else
                {
                    surface.ShowZones(devices.Count == 0 ? [] : devices[0].Zones);
                }
            }
        }

        internal sealed class LedSurface(Bitmap? image, DeviceInset? inset, TextBlock readout) : Control
        {
            private readonly List<(DriverLed Led, string Zone, int Index)> _points = [];
            private static readonly Pen Outline = new(Brushes.Black, 1.5);
            private const double MarginSize = 8;
            private Rect _extent;
            private int _hovered = -1;
            private int _pinned = -1;
            internal TextBlock Readout { get; } = readout;

            internal void ShowZones(DriverZone[] zones)
            {
                _points.Clear();
                _hovered = _pinned = -1;
                var index = 0;
                foreach (var zone in zones)
                {
                    foreach (var led in zone.Leds ?? [])
                    {
                        if (_points.Count == DeviceViewAssets.MaxLeds) { break; }
                        _points.Add((led, zone.ZoneId, index++));
                    }
                    if (zone.Leds is null) { index += zone.LedCount; }
                }
                if (image is null && _points.Count > 0)
                {
                    _extent = new Rect(
                        new Point(_points.Min(p => p.Led.X), _points.Min(p => p.Led.Y)),
                        new Point(_points.Max(p => p.Led.X), _points.Max(p => p.Led.Y)));
                }
                IsVisible = image is not null || _points.Count > 0;
                Readout.Text = _points.Count == 0 ? "No 2D LEDs available. Check that the driver is running." : "";
                InvalidateMeasure();
                InvalidateVisual();
            }

            protected override Size MeasureOverride(Size availableSize)
            {
                if (image is not null) { return new Size(0, 220); }
                var width = Math.Max(0, availableSize.Width - 2 * MarginSize);
                if (_extent.Height == 0) { return new Size(0, 96); }
                if (_extent.Width == 0) { return new Size(0, 220); }
                var height = width * _extent.Height / _extent.Width;
                if (inset is not null) { height *= inset.Width / inset.Height; }
                return new Size(0, Math.Clamp(height + 2 * MarginSize, 96, 220));
            }

            private Rect Fit()
            {
                var area = new Rect(Bounds.Size);
                if (image is null) { return area.Deflate(new Thickness(MarginSize)); }
                var scale = Math.Min(area.Width / image.Size.Width, area.Height / image.Size.Height);
                return area.CenterRect(new Rect(image.Size * scale));
            }

            private Rect Map()
            {
                var area = Fit();
                if (inset is not null)
                {
                    area = new Rect(area.X + inset.X * area.Width, area.Y + inset.Y * area.Height,
                        inset.Width * area.Width, inset.Height * area.Height);
                }
                if (image is not null) { return area; }
                var scale = Math.Min(_extent.Width > 0 ? area.Width / _extent.Width : double.PositiveInfinity,
                    _extent.Height > 0 ? area.Height / _extent.Height : double.PositiveInfinity);
                if (!double.IsFinite(scale)) { scale = 0; }
                return new Rect(area.Center.X - scale * _extent.Center.X, area.Center.Y - scale * _extent.Center.Y, scale, scale);
            }

            private static Point Position(Rect area, DriverLed led) =>
                new(area.X + area.Width * led.X, area.Y + area.Height * led.Y);

            public override void Render(DrawingContext context)
            {
                context.DrawRectangle(Brushes.Transparent, null, new Rect(Bounds.Size));
                if (image is not null) { context.DrawImage(image, Fit()); }
                var area = Map();
                for (var i = 0; i < _points.Count; i++)
                {
                    var fill = i == _hovered ? Brushes.White : i == _pinned ? Brushes.Gold : Brushes.DeepSkyBlue;
                    var radius = i == _hovered || i == _pinned ? 6 : 4;
                    context.DrawEllipse(fill, Outline, Position(area, _points[i].Led), radius, radius);
                }
            }

            private int Inspect(Point cursor)
            {
                var area = Map();
                double nearest = 9;
                var hit = -1;
                for (var i = 0; i < _points.Count; i++)
                {
                    var distance = ((Vector)(Position(area, _points[i].Led) - cursor)).Length;
                    if (distance > nearest) { continue; }
                    nearest = distance;
                    hit = i;
                }
                return hit;
            }

            private void UpdateInspection(int hovered, bool pin = false)
            {
                if (_hovered == hovered && (!pin || _pinned == hovered)) { return; }
                _hovered = hovered;
                if (pin) { _pinned = hovered; }
                InvalidateVisual();
                var hit = _hovered >= 0 ? _hovered : _pinned;
                if (hit < 0) { Readout.Text = ""; return; }
                var (led, zone, index) = _points[hit];
                Readout.Text = SafeDisplayText($"{led.Label}  ID {led.Id}  Zone {zone}  Index {index}");
            }

            protected override void OnPointerMoved(Avalonia.Input.PointerEventArgs e)
            {
                base.OnPointerMoved(e);
                UpdateInspection(Inspect(e.GetPosition(this)));
            }

            protected override void OnPointerExited(Avalonia.Input.PointerEventArgs e)
            {
                base.OnPointerExited(e);
                UpdateInspection(-1);
            }

            protected override void OnPointerPressed(Avalonia.Input.PointerPressedEventArgs e)
            {
                base.OnPointerPressed(e);
                UpdateInspection(Inspect(e.GetPosition(this)), pin: true);
            }
        }

        internal static Uri? LoopbackUrl(string text)
        {
            const string prefix = "http://127.0.0.1:";
            if (!text.StartsWith(prefix, StringComparison.Ordinal) || text.Contains('\\')
                || text.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
            {
                return null;
            }
            var authority = text.AsSpan(prefix.Length);
            var end = authority.IndexOfAny('/', '?', '#');
            var port = end < 0 ? authority : authority[..end];
            return ushort.TryParse(port, NumberStyles.None, CultureInfo.InvariantCulture, out var number)
                && number > 0 && Uri.TryCreate(text, UriKind.Absolute, out var uri)
                && uri.IsWellFormedOriginalString() && uri.Host == "127.0.0.1" && uri.Port == number
                && uri.UserInfo.Length == 0 ? uri : null;
        }

        private Control CreateEditor(PluginConfigurationField field, JsonElement value)
        {
            if (field.Format == "loopback-url")
            {
                var url = value.GetString()!;
                var open = new Button { Content = "Open", IsEnabled = LoopbackUrl(url) is not null };
                open.Click += (_, _) =>
                {
                    if (LoopbackUrl(url) is not { } uri) { return; }
                    try { LaunchBrowser(uri); }
                    catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException)
                    {
                        this.FindControl<TextBlock>("StatusText")!.Text = "Could not open the default browser.";
                    }
                };
                return open;
            }
            if (field.Options is { } options)
            {
                return new ComboBox
                {
                    ItemsSource = options.Select(option => SafeDisplayText(option.Label ?? ValueText(option.Value))).ToArray(),
                    SelectedIndex = options.FindIndex(option => JsonElement.DeepEquals(option.Value, value)),
                    IsEnabled = !field.ReadOnly
                };
            }
            if (field.Format == "color")
            {
                return new ColorPicker
                {
                    IsAlphaEnabled = false, Color = Color.Parse(value.GetString()!), IsEnabled = !field.ReadOnly, Tag = value
                };
            }
            if (field.Format == "slider")
            {
                var step = field.Step ?? (field.Type == "integer" ? 1 : 0);
                return new Slider
                {
                    Minimum = field.Type == "integer" ? Math.Ceiling(field.Minimum!.Value) : field.Minimum!.Value,
                    Maximum = field.Type == "integer" ? Math.Floor(field.Maximum!.Value) : field.Maximum!.Value,
                    Value = value.GetDouble(),
                    IsSnapToTickEnabled = step > 0, TickFrequency = step,
                    SmallChange = step > 0 ? step : (field.Maximum.Value - field.Minimum.Value) / 100,
                    IsEnabled = !field.ReadOnly, Tag = value
                };
            }
            if (!field.ReadOnly && field.Format == "directory-list")
            {
                var list = new FolderListEditor(value.EnumerateArray().Select(item => item.GetString()!));
                var add = new Button { Content = "Add folder…", Name = $"AddFolders_{field.Id}" };
                add.Click += async (_, _) => await BrowseFoldersAsync(list.AddFolders, true);
                list.Children.Add(add);
                return list;
            }
            return field.Type switch
        {
            "boolean" => new CheckBox { IsEnabled = !field.ReadOnly, IsChecked = value.GetBoolean() },
            "json" => new TextBox
            {
                IsReadOnly = field.ReadOnly,
                Text = JsonSerializer.Serialize(value, IndentedJson),
                AcceptsReturn = true,
                MinHeight = 100,
                TextWrapping = Avalonia.Media.TextWrapping.Wrap
            },
            _ => new TextBox { IsReadOnly = field.ReadOnly, Text = ValueText(value) }
            };
        }

        private async Task<IReadOnlyList<string>> PickLocalFoldersAsync(bool multiple)
        {
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "Choose plugin folders", AllowMultiple = multiple
            });
            return folders.Select(folder => folder.TryGetLocalPath()).OfType<string>().ToArray();
        }

        private async Task BrowseFoldersAsync(Action<IReadOnlyList<string>> apply, bool multiple)
        {
            try
            {
                apply(await FolderPicker(multiple));
            }
            catch (Exception exception)
            {
                this.FindControl<TextBlock>("StatusText")!.Text = $"Could not choose a folder: {SafeDisplayText(exception.Message)}";
            }
        }

        private sealed class FolderListEditor : StackPanel
        {
            private readonly StackPanel _rows = new() { Spacing = 4 };
            public List<string> Folders { get; } = [];

            public FolderListEditor(IEnumerable<string> folders)
            {
                Spacing = 8;
                Children.Add(_rows);
                AddFolders(folders.ToArray());
            }

            public void AddFolders(IReadOnlyList<string> folders)
            {
                foreach (var path in folders)
                {
                    if (Folders.Contains(path, StringComparer.OrdinalIgnoreCase)) continue;
                    Folders.Add(path);
                    var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
                    row.Children.Add(new TextBlock { Text = SafeDisplayText(path), TextWrapping = Avalonia.Media.TextWrapping.Wrap });
                    var remove = new Button { Content = "Remove" };
                    Avalonia.Automation.AutomationProperties.SetName(remove, $"Remove folder {SafeDisplayText(path)}");
                    Grid.SetColumn(remove, 1);
                    remove.Click += (_, _) => { Folders.Remove(path); _rows.Children.Remove(row); };
                    row.Children.Add(remove);
                    _rows.Children.Add(row);
                }
            }
        }

        private static JsonElement ReadValue(PluginConfigurationField field, Control editor)
        {
            if (editor is ComboBox combo)
            {
                if (combo.SelectedIndex < 0) { throw new FormatException("Select an option."); }
                return field.Options![combo.SelectedIndex].Value;
            }
            if (editor is ColorPicker picker)
            {
                var color = picker.Color;
                var hex = $"#{color.R:X2}{color.G:X2}{color.B:X2}";
                if (picker.Tag is JsonElement original && hex.Equals(original.GetString(), StringComparison.OrdinalIgnoreCase))
                {
                    return original;
                }
                return JsonSerializer.SerializeToElement(hex);
            }
            if (editor is Slider slider)
            {
                if (slider.Tag is JsonElement original) { return original; }
                return field.Type == "integer" ? JsonSerializer.SerializeToElement(long.CreateSaturating(Math.Round(slider.Value)))
                    : JsonSerializer.SerializeToElement(slider.Value);
            }
            if (field.Type == "boolean") return JsonSerializer.SerializeToElement(((CheckBox)editor).IsChecked == true);
            if (editor is FolderListEditor folders) return JsonSerializer.SerializeToElement(folders.Folders);
            var text = ((TextBox)editor).Text ?? string.Empty;
            return field.Type switch
            {
                "string" => JsonSerializer.SerializeToElement(text),
                "integer" when long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var integer)
                    => JsonSerializer.SerializeToElement(integer),
                "integer" => throw new FormatException("Enter a whole number within the 64-bit integer range."),
                "number" when double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
                    && double.IsFinite(number) => JsonSerializer.SerializeToElement(number),
                "number" => throw new FormatException("Enter a finite number."),
                "json" => JsonDocument.Parse(text).RootElement.Clone(),
                _ => throw new FormatException("Unsupported field type.")
            };
        }

        private static string ValueText(JsonElement value) => value.ValueKind == JsonValueKind.String
            ? value.GetString()!
            : value.GetRawText();

        private static string SafeDisplayText(string text)
        {
            var safe = new StringBuilder(text.Length);
            foreach (var rune in text.EnumerateRunes())
            {
                if (Rune.GetUnicodeCategory(rune) is not (UnicodeCategory.Control or UnicodeCategory.Format))
                {
                    safe.Append(rune.ToString());
                }
            }
            return safe.ToString();
        }

        private void Reset_OnClick(object? sender, RoutedEventArgs e)
        {
            Populate(_defaults!);
            this.FindControl<TextBlock>("StatusText")!.Text = "Defaults restored in the editor. Save to apply them.";
        }

        private void Cancel_OnClick(object? sender, RoutedEventArgs e) =>
            Close((IReadOnlyDictionary<string, JsonElement>?)null);

        private void Save_OnClick(object? sender, RoutedEventArgs e)
        {
            var values = CollectValues();
            if (values is not null) Close(values);
        }
    }
}
