using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using FocusRgb.Core.Protocol;
using static FocusRgb.App.Plugins.Packages.PluginConfigurationStore;
using static FocusRgb.App.Views.Dialogs.PluginSettings.SettingsForm;

namespace FocusRgb.App.Views.Dialogs.PluginSettings
{
    internal sealed partial class LedSectionsEditor : StackPanel
    {
        private readonly ComboBox _selector = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
        private readonly TextBlock _hint = new() { Text = "No devices found. Add a device ID to configure sections.", TextWrapping = TextWrapping.Wrap };
        private readonly StackPanel _rows = new() { Spacing = 4 };
        private readonly TextBlock _error = new() { TextWrapping = TextWrapping.Wrap, Foreground = SolidColorBrush.Parse("#EF4444") };
        private readonly Button _add = new() { Content = "Add section" };
        private readonly Button _reset = new() { Content = "Reset device" };
        private bool _shifting;
        private Device? Selected => _selector.SelectedItem as Device;

        private sealed class Device(string id, string label)
        {
            public string Id => id;
            public List<Row> Rows { get; } = [];
            public string Label { get; set; } = label;
            public override string ToString() => Label;

            public string? Read(out LedSection[] sections)
            {
                sections = Rows.Select(row => row.Value).ToArray();
                if (sections.Any(section => section.Count == 0))
                {
                    return "Start LED and End LED must be whole numbers from 0 to 2147483646. End LED must be at least Start LED.";
                }
                return sections.Length == 0 ? null : ValidateSections(sections);
            }
        }

        private sealed class Row : Grid
        {
            private readonly TextBox _id;
            private readonly TextBox _start;
            private readonly TextBox _end;
            public LedSection Value
            {
                get
                {
                    var start = Number(_start);
                    var end = Number(_end);
                    var count = start >= 0 && end >= start && end < int.MaxValue ? end - start + 1 : 0;
                    return new LedSection(_id.Text ?? "", start, count);
                }
            }

            public void Shift(int start, int count)
            {
                _start.Text = start.ToString(CultureInfo.InvariantCulture);
                _end.Text = ((long)start + count - 1).ToString(CultureInfo.InvariantCulture);
            }

            private static int Number(TextBox box) =>
                int.TryParse(box.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : -1;

            public Row(LedSection section, Action refresh, Action<Row> rangeChanged, Action<Row> remove)
            {
                ColumnDefinitions = new ColumnDefinitions("*,*,*,Auto");
                ColumnSpacing = 6;
                TextBox Input(string label, string text, Action changed)
                {
                    var box = new TextBox { Text = text, MinWidth = 0 };
                    AutomationProperties.SetName(box, label);
                    box.PropertyChanged += (_, args) =>
                    {
                        if (args.Property == TextBox.TextProperty) { changed(); }
                    };
                    var cell = new StackPanel { Children = { new TextBlock { Text = label }, box } };
                    SetColumn(cell, Children.Count);
                    Children.Add(cell);
                    return box;
                }
                _id = Input("Section Name", section.Id, refresh);
                _start = Input("Start LED", section.Start.ToString(CultureInfo.InvariantCulture), () => rangeChanged(this));
                _end = Input("End LED", ((long)section.Start + section.Count - 1).ToString(CultureInfo.InvariantCulture), () => rangeChanged(this));
                var button = new Button { Content = "Remove", VerticalAlignment = VerticalAlignment.Bottom };
                button.Click += (_, _) => remove(this);
                SetColumn(button, 3);
                Children.Add(button);
            }
        }

        public LedSectionsEditor(JsonElement value, IReadOnlyList<DriverDevice> devices)
        {
            Spacing = 8;
            AutomationProperties.SetName(_selector, "Device");
            _selector.Items.Add("Add manually");
            var manual = new TextBox { PlaceholderText = "Device ID" };
            AutomationProperties.SetName(manual, "Device ID");
            var addDevice = new Button { Content = "Add device ID" };
            var input = new Grid { IsVisible = false, ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
            Grid.SetColumn(addDevice, 1);
            input.Children.Add(manual);
            input.Children.Add(addDevice);
            var deviceError = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = SolidColorBrush.Parse("#EF4444"), IsVisible = false };
            addDevice.Click += (_, _) =>
            {
                if (!ValidDeviceId(manual.Text))
                {
                    deviceError.Text = "Enter a device ID of 1 to 128 characters without control or format characters.";
                    deviceError.IsVisible = true;
                    return;
                }
                deviceError.IsVisible = false;
                _selector.SelectedItem = GetDevice(manual.Text!);
                manual.Clear();
            };
            Children.Add(_selector);
            Children.Add(input);
            Children.Add(deviceError);
            Children.Add(_hint);
            Children.Add(new TextBlock { Text = "The first LED is 0. Start LED and End LED are inclusive (0 to 19 is 20 LEDs).", TextWrapping = TextWrapping.Wrap });
            Children.Add(_rows);
            Children.Add(_error);
            Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { _add, _reset } });

            AddDevices(devices);
            foreach (var (id, sections) in ReadSections(value))
            {
                var device = GetDevice(id);
                foreach (var section in sections) { AddRow(device, section); }
            }
            _add.Click += (_, _) => AddSection();
            _reset.Click += (_, _) =>
            {
                Selected!.Rows.Clear();
                ShowDevice();
            };
            _selector.SelectionChanged += (_, _) =>
            {
                input.IsVisible = _selector.SelectedItem is string;
                deviceError.IsVisible = false;
                ShowDevice();
            };
            if (_selector.Items.Count > 1) { _selector.SelectedIndex = 0; }
            else { ShowDevice(); }
        }

        internal void UpdateDevices(IReadOnlyList<DriverDevice> devices)
        {
            AddDevices(devices);
            if (_selector.SelectedItem is null && _selector.Items.Count > 1) { _selector.SelectedIndex = 0; }
        }

        private void AddDevices(IReadOnlyList<DriverDevice> devices)
        {
            foreach (var device in devices.Where(device => ValidDeviceId(device.DeviceId)))
            {
                var match = SectionDeviceId().Match(device.DeviceId);
                if (!match.Success) { match = WledPhysicalId().Match(device.PhysicalId); }
                if (match.Success)
                {
                    var controller = $"mac:{match.Groups["mac"].Value}";
                    GetDevice(controller, controller);
                }
                else
                {
                    GetDevice(device.DeviceId, $"{SafeDisplayText(device.DisplayName)} ({device.DeviceId})");
                }
            }
        }

        [GeneratedRegex(@"^(?:mac:(?<mac>[0-9a-f]{12}):[a-zA-Z0-9._:-]{1,64}|wled:(?<mac>[0-9a-f]{12})(?:[:._-][a-zA-Z0-9._:-]+)?)\z")]
        private static partial Regex SectionDeviceId();

        [GeneratedRegex(@"^wled:(?<mac>[0-9a-f]{12})(?:[._-][a-z0-9._-]+)?\z")]
        private static partial Regex WledPhysicalId();

        private Device GetDevice(string id, string? label = null)
        {
            var existing = _selector.Items.OfType<Device>().FirstOrDefault(device => device.Id == id);
            if (existing is not null)
            {
                if (label is not null && label != existing.Label)
                {
                    var selected = Selected == existing;
                    existing.Label = label;
                    _selector.Items[_selector.Items.IndexOf(existing)] = existing;
                    if (selected) { _selector.SelectedItem = existing; }
                }
                return existing;
            }
            var device = new Device(id, label ?? $"{id} (offline)");
            _selector.Items.Insert(_selector.Items.Count - 1, device);
            return device;
        }

        private void ShowDevice()
        {
            _hint.IsVisible = _selector.SelectedItem is null;
            _rows.Children.Clear();
            if (Selected is { } device) { _rows.Children.AddRange(device.Rows); }
            Refresh();
        }

        private void Refresh()
        {
            _add.IsEnabled = Selected is { Rows.Count: < 64 };
            _reset.IsEnabled = Selected is { Rows.Count: > 0 };
            _error.Text = Selected?.Read(out _);
            _error.IsVisible = _error.Text is not null;
        }

        private void RangeChanged(Row row)
        {
            if (_shifting) { return; }
            var rows = Selected!.Rows;
            var previous = row.Value;
            _shifting = true;
            try
            {
                for (var i = rows.IndexOf(row) + 1; i < rows.Count && previous.Count > 0; i++)
                {
                    var next = rows[i].Value;
                    if (next.Count == 0) { break; }
                    var minimum = previous.Start + previous.Count;
                    if (next.Start < minimum)
                    {
                        rows[i].Shift(minimum, next.Count);
                    }
                    previous = rows[i].Value;
                }
            }
            finally { _shifting = false; }
            Refresh();
        }

        private void AddRow(Device device, LedSection section)
        {
            device.Rows.Add(new Row(section, Refresh, RangeChanged, row =>
            {
                device.Rows.Remove(row);
                _rows.Children.Remove(row);
                Refresh();
            }));
        }

        private void AddSection()
        {
            var device = Selected!;
            var sections = device.Rows.Select(row => row.Value).ToArray();
            var last = sections.LastOrDefault(section => section.Count > 0);
            var start = last is null ? 0 : last.Start + last.Count;
            var number = 1;
            while (sections.Any(section => section.Id == $"section-{number}")) { number++; }
            AddRow(device, new LedSection($"section-{number}", start, 1));
            _rows.Children.Add(device.Rows[^1]);
            Refresh();
        }

        internal JsonElement ReadValue()
        {
            var map = new Dictionary<string, LedSection[]>();
            foreach (var device in _selector.Items.OfType<Device>())
            {
                if (device.Read(out var sections) is { } error)
                {
                    throw new FormatException($"{device.Id}: {error}");
                }
                if (sections.Length > 0) { map.Add(device.Id, sections); }
            }
            return JsonSerializer.SerializeToElement(map, JsonSerializerOptions.Web);
        }
    }
}
