using System.Globalization;
using System.Text.Json;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using FocusRgb.Core.Protocol;
using static FocusRgb.App.Plugins.Packages.PluginConfigurationStore;
using static FocusRgb.App.Views.Dialogs.PluginSettings.SettingsForm;

namespace FocusRgb.App.Views.Dialogs.PluginSettings
{
    internal sealed class LedSectionsEditor : StackPanel
    {
        private readonly ComboBox _selector = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
        private readonly TextBlock _hint = new() { Text = "No devices found. Add a device ID to configure sections.", TextWrapping = TextWrapping.Wrap };
        private readonly StackPanel _rows = new() { Spacing = 4 };
        private readonly TextBlock _error = new() { TextWrapping = TextWrapping.Wrap };
        private readonly Button _add = new() { Content = "Add section" };
        private readonly Button _reset = new() { Content = "Reset device" };
        private Device? Selected => _selector.SelectedItem as Device;

        private sealed class Device(string id, string label)
        {
            public string Id => id;
            public List<Row> Rows { get; } = [];
            public override string ToString() => label;

            public string? Read(out LedSection[] sections)
            {
                sections = Rows.Select(row => row.Value).ToArray();
                return sections.Length == 0 ? null : ValidateSections(sections);
            }
        }

        private sealed class Row : Grid
        {
            private readonly TextBox _id;
            private readonly TextBox _start;
            private readonly TextBox _count;
            public LedSection Value => new(_id.Text ?? "", Number(_start), Number(_count));

            private static int Number(TextBox box) =>
                int.TryParse(box.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : -1;

            public Row(LedSection section, Action changed, Action<Row> remove)
            {
                ColumnDefinitions = new ColumnDefinitions("*,*,*,Auto");
                ColumnSpacing = 6;
                TextBox Input(string label, string text)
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
                _id = Input("Section ID", section.Id);
                _start = Input("Start LED", section.Start.ToString(CultureInfo.InvariantCulture));
                _count = Input("LED count", section.Count.ToString(CultureInfo.InvariantCulture));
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
            var manual = new TextBox { PlaceholderText = "Device ID" };
            AutomationProperties.SetName(manual, "Device ID");
            var addDevice = new Button { Content = "Add device ID" };
            var input = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
            Grid.SetColumn(addDevice, 1);
            input.Children.Add(manual);
            input.Children.Add(addDevice);
            var deviceError = new TextBlock { TextWrapping = TextWrapping.Wrap, IsVisible = false };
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
            Children.Add(_hint);
            Children.Add(_selector);
            Children.Add(input);
            Children.Add(deviceError);
            Children.Add(new TextBlock { Text = "The first LED is 0." });
            Children.Add(_rows);
            Children.Add(_error);
            Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { _add, _reset } });

            foreach (var device in devices.Where(device => ValidDeviceId(device.DeviceId)))
            {
                GetDevice(device.DeviceId, $"{SafeDisplayText(device.DisplayName)} ({device.DeviceId})");
            }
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
            _selector.SelectionChanged += (_, _) => ShowDevice();
            if (_selector.Items.Count > 0) { _selector.SelectedIndex = 0; }
            else { ShowDevice(); }
        }

        private Device GetDevice(string id, string? label = null)
        {
            var existing = _selector.Items.OfType<Device>().FirstOrDefault(device => device.Id == id);
            if (existing is not null) { return existing; }
            var device = new Device(id, label ?? $"{id} (offline)");
            _selector.Items.Add(device);
            return device;
        }

        private void ShowDevice()
        {
            _hint.IsVisible = Selected is null;
            _selector.IsVisible = Selected is not null;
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

        private void AddRow(Device device, LedSection section)
        {
            device.Rows.Add(new Row(section, Refresh, row =>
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
            var start = sections.Where(section => ValidateSections([section]) is null)
                .Select(section => section.Start + section.Count).DefaultIfEmpty().Max();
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
