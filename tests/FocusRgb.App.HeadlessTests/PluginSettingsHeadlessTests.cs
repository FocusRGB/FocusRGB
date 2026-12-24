using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Media;
using FocusRgb.App.Plugins.Packages;
using FocusRgb.App.Plugins.Runtime;
using FocusRgb.App.ViewModels;
using FocusRgb.App.ViewModels.Items;
using FocusRgb.App.Views;
using FocusRgb.App.Views.Dialogs;
using FocusRgb.App.Views.Dialogs.PluginSettings;
using FocusRgb.Core.Protocol;
using SkiaSharp;

namespace FocusRgb.App.HeadlessTests
{
    public sealed class PluginSettingsHeadlessTests
    {
        private static PluginSettingsWindow SectionsWindow(string json, bool readOnly = false, params DriverDevice[] devices)
        {
            var schema = new PluginConfigurationSchema
            {
                SchemaVersion = 1,
                Fields = [new PluginConfigurationField
                {
                    Id = "sections", DisplayName = "Sections", Type = "json", Format = "led-sections",
                    Default = JsonElement.Parse("{}"), ReadOnly = readOnly
                }]
            };
            return new PluginSettingsWindow(Plugin("example", true), schema,
                new Dictionary<string, JsonElement> { ["sections"] = JsonElement.Parse(json) }, devices: devices);
        }

        private static void Click(PluginSettingsWindow window, string name) =>
            window.GetLogicalDescendants().OfType<Button>().First(button => Equals(button.Content, name))
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

        [AvaloniaFact]
        public void Configure_PreservesDraft_WhenDiscoveryFinishesWhileEditing()
        {
            var window = SectionsWindow("""{"saved":[{"id":"desk","start":0,"count":20}]}""");
            window.Show();
            try
            {
                var selector = Assert.Single(window.GetLogicalDescendants().OfType<ComboBox>());
                var name = Assert.Single(window.GetLogicalDescendants().OfType<TextBox>(),
                    box => AutomationProperties.GetName(box) == "Section Name");
                name.Text = "draft";
                window.UpdateDevices([new DriverDevice("strip", "device", "Strip", true, [])]);
                Assert.Equal(["saved (offline)", "Strip (strip)", "Add manually"],
                    selector.Items.Select(item => item!.ToString()));
                window.UpdateDevices([new DriverDevice("saved", "device", "Desk", true, [])]);
                Assert.Equal("Desk (saved)", selector.SelectedItem!.ToString());
                Assert.Equal("draft", window.CollectValues()!["sections"].GetProperty("saved")[0].GetProperty("id").GetString());
            }
            finally { window.Close(); }
        }

        [AvaloniaFact]
        public void Configure_LeavesClearanceAroundFields_WhenSettingsOpen()
        {
            var window = SectionsWindow("{}");
            window.Show();
            try
            {
                Assert.Equal(new Thickness(24), Assert.IsType<Grid>(window.Content).Margin);
                var margin = window.FindControl<StackPanel>("FieldsPanel")!.Margin;
                Assert.True(margin.Left >= 8 && margin.Top >= 8 && margin.Bottom >= 8 && margin.Right >= 16);
            }
            finally { window.Close(); }
        }

        [AvaloniaFact]
        public void Configure_RestoresControllerSections_WhenInventoryContainsSplitDevices()
        {
            const string saved = """
                {"mac:001122aabbcc":[{"id":"desk","start":0,"count":20}],
                 "mac:112233445566":[{"id":"wall","start":1,"count":4}],
                 "mac:001122aabbcc:legacy":[{"id":"old","start":0,"count":1}]}
                """;
            var window = SectionsWindow(saved, false,
                new DriverDevice("mac:001122aabbcc:desk", "device", "Desk", true, []),
                new DriverDevice("wled:001122aabbcc-top", "device", "Top", true, []),
                new DriverDevice("wall", "wled:112233445566.wall", "Wall", true, []),
                new DriverDevice("wled:112233445566:bottom", "device", "Bottom", true, []),
                new DriverDevice("other", "mac:001122aabbcc", "Other", true, []),
                new DriverDevice("mac:001122aabbcc:", "device", "Empty", true, []),
                new DriverDevice("wled:001122aabbccd", "device", "Long", true, []),
                new DriverDevice("mac:001122aabbcg:desk", "device", "Invalid", true, []));
            window.Show();
            try
            {
                var selector = Assert.Single(window.GetLogicalDescendants().OfType<ComboBox>());
                Assert.Equal(["mac:001122aabbcc", "mac:112233445566", "Other (other)", "Empty (mac:001122aabbcc:)",
                    "Long (wled:001122aabbccd)", "Invalid (mac:001122aabbcg:desk)", "mac:001122aabbcc:legacy (offline)",
                    "Add manually"], selector.Items.Select(item => item!.ToString()));
                TextBox NameField() => Assert.Single(window.GetLogicalDescendants().OfType<TextBox>(),
                    box => AutomationProperties.GetName(box) == "Section Name");
                Assert.Equal("desk", NameField().Text);
                selector.SelectedIndex = 1;
                Assert.Equal("wall", NameField().Text);
                Assert.True(JsonElement.DeepEquals(JsonElement.Parse(saved), window.CollectValues()!["sections"]));
            }
            finally { window.Close(); }
        }

        [AvaloniaFact]
        public void Configure_ShiftsFollowingRanges_WhenInclusiveEndGrows()
        {
            var window = SectionsWindow("""{"desk":[{"id":"top","start":0,"count":20}]}""");
            window.Show();
            try
            {
                IEnumerable<T> Controls<T>() => window.GetLogicalDescendants().OfType<T>();
                TextBox[] Fields(string name) => Controls<TextBox>().Where(box => AutomationProperties.GetName(box) == name).ToArray();
                Assert.Contains(Controls<TextBlock>(), label => label.Text == "Section Name");
                Assert.Equal("top", Assert.Single(Fields("Section Name")).Text);
                Assert.Equal("19", Assert.Single(Fields("End LED")).Text);
                Click(window, "Add section");
                Assert.Equal("20", Fields("Start LED")[1].Text);
                Assert.Equal("20", Fields("End LED")[1].Text);
                Fields("End LED")[1].Text = "39";
                Assert.True(JsonElement.DeepEquals(JsonElement.Parse("""
                    {"desk":[{"id":"top","start":0,"count":20},{"id":"section-1","start":20,"count":20}]}
                    """), window.CollectValues()!["sections"]));
                Click(window, "Add section");
                var starts = Fields("Start LED");
                var ends = Fields("End LED");
                ends[0].Text = "20";
                Assert.Equal(["0", "21", "41"], starts.Select(box => box.Text));
                Assert.Equal(["20", "40", "41"], ends.Select(box => box.Text));
                ends[0].Text = "18";
                Assert.Equal("21", starts[1].Text);
                ends[1].Text = "20";
                var error = Assert.Single(Controls<TextBlock>(), label => label.Text?.Contains("End LED must", StringComparison.Ordinal) == true);
                Assert.Equal(Color.Parse("#EF4444"), Assert.IsAssignableFrom<ISolidColorBrush>(error.Foreground).Color);
                Assert.Null(window.CollectValues());
                ends[1].Text = "2147483648";
                Assert.Null(window.CollectValues());
                ends[1].Text = "40";
                Assert.NotNull(window.CollectValues());
                ends[0].Text = "2147483647";
                Assert.Null(window.CollectValues());
                ends[0].Text = "2147483646";
                Assert.Equal("2147483647", starts[1].Text);
                Assert.Equal("2147483666", ends[1].Text);
                Assert.Null(window.CollectValues());
            }
            finally { window.Close(); }
        }

        [AvaloniaFact]
        public void Configure_PreservesDraftsAndBlocksInvalidSave_WhenSwitchingLedDevices()
        {
            var window = SectionsWindow("""{"saved":[{"id":"a","start":0,"count":3}]}""", false,
                new DriverDevice("desk", "device", "D\u202eesk", true, [new DriverZone("main", 2)]));
            window.Show();
            try
            {
                IEnumerable<T> Controls<T>() => window.GetLogicalDescendants().OfType<T>();
                TextBox[] Inputs() => Controls<TextBox>().ToArray();
                var selector = Assert.Single(Controls<ComboBox>());
                Assert.Equal("Desk (desk)", selector.SelectedItem!.ToString());
                Assert.Equal("saved (offline)", selector.Items[1]!.ToString());
                Click(window, "Add section");
                Assert.Equal("0", Inputs()[2].Text);
                Inputs()[1].Text = "section-2";
                Inputs()[3].Text = "29";
                Click(window, "Add section");
                Assert.Equal("section-1", Inputs()[4].Text);
                Assert.Equal("30", Inputs()[5].Text);
                Inputs()[4].Text = "bad id";
                Assert.Contains(Controls<TextBlock>(), text => text.Text?.Contains("section name", StringComparison.Ordinal) == true);
                Inputs()[4].Text = "section-2";
                Assert.Contains(Controls<TextBlock>(), text => text.Text?.Contains("unique", StringComparison.Ordinal) == true);
                Inputs()[4].Text = "next";
                Inputs()[5].Text = "1.5";
                Assert.Null(window.CollectValues());
                Inputs()[5].Text = "29";
                Assert.Contains(Controls<TextBlock>(), text => text.Text?.Contains("overlap", StringComparison.Ordinal) == true);
                selector.SelectedIndex = 1;
                Assert.Equal("a", Inputs()[1].Text);
                Click(window, "Save");
                Assert.True(window.IsVisible);
                Assert.Contains("desk", window.FindControl<TextBlock>("StatusText")!.Text!, StringComparison.Ordinal);
                Click(window, "Reset device");
                Assert.False(Inputs()[0].IsEffectivelyVisible);
                selector.SelectedIndex = 2;
                Assert.True(Inputs()[0].IsEffectivelyVisible);
                Inputs()[0].Text = "desk";
                Click(window, "Add device ID");
                Assert.Equal(3, selector.Items.Count);
                Assert.False(Inputs()[0].IsEffectivelyVisible);
                Assert.Equal("29", Inputs()[5].Text);
                Inputs()[5].Text = "30";
                Assert.True(JsonElement.DeepEquals(JsonElement.Parse("""
                    {"desk":[{"id":"section-2","start":0,"count":30},{"id":"next","start":30,"count":1}]}
                    """), window.CollectValues()!["sections"]));
                Click(window, "Remove");
                Assert.Equal("next", Inputs()[1].Text);
                Click(window, "Remove");
                Assert.Empty(window.CollectValues()!["sections"].EnumerateObject());
                Click(window, "Add section");
                Click(window, "Reset to defaults");
                Assert.Empty(window.CollectValues()!["sections"].EnumerateObject());
                selector = Assert.Single(Controls<ComboBox>());
                Assert.Equal(["Desk (desk)", "Add manually"], selector.Items.Select(item => item!.ToString()));
                Assert.Equal(0, selector.SelectedIndex);
                Assert.False(Inputs()[0].IsEffectivelyVisible);
            }
            finally { window.Close(); }
        }

        [AvaloniaFact]
        public void Configure_AllowsManualDevice_WhenInventoryIsEmpty()
        {
            var window = SectionsWindow("{}");
            window.Show();
            try
            {
                var controls = window.GetLogicalDescendants();
                Assert.Contains(controls.OfType<TextBlock>(), label => label.Text?.Contains("No devices", StringComparison.Ordinal) == true);
                var input = Assert.Single(controls.OfType<TextBox>());
                var selector = Assert.Single(controls.OfType<ComboBox>());
                var add = Assert.Single(controls.OfType<Button>(), button => Equals(button.Content, "Add device ID"));
                Assert.Same(selector, Assert.Single(controls.OfType<LedSectionsEditor>()).Children[0]);
                Assert.True(selector.IsEffectivelyVisible);
                Assert.Null(selector.SelectedItem);
                Assert.Equal("Add manually", Assert.Single(selector.Items));
                Assert.False(input.IsEffectivelyVisible);
                Assert.False(add.IsEffectivelyVisible);
                selector.SelectedIndex = 0;
                Assert.True(input.IsEffectivelyVisible);
                Assert.True(add.IsEffectivelyVisible);
                input.Text = "bad\u202e";
                Click(window, "Add device ID");
                Assert.Single(selector.Items);
                var error = Assert.Single(controls.OfType<TextBlock>(), label => label.Text?.StartsWith("Enter a device ID", StringComparison.Ordinal) == true);
                Assert.Equal(Color.Parse("#EF4444"), Assert.IsAssignableFrom<ISolidColorBrush>(error.Foreground).Color);
                input.Text = "new";
                Click(window, "Add device ID");
                Assert.False(input.IsEffectivelyVisible);
                Assert.False(add.IsEffectivelyVisible);
                Assert.Equal("Add manually", selector.Items[1]);
                Assert.Equal("new (offline)", selector.SelectedItem!.ToString());
                window.UpdateDevices([new DriverDevice("strip", "device", "Strip", true, [])]);
                Assert.Equal("new (offline)", selector.SelectedItem!.ToString());
                Assert.Empty(window.CollectValues()!["sections"].EnumerateObject());
                Click(window, "Add section");
                Assert.Equal(1, window.CollectValues()!["sections"].GetProperty("new").GetArrayLength());
            }
            finally { window.Close(); }
        }

        [AvaloniaFact]
        public void Configure_ShowsDisabledRows_WhenLedSectionsAreReadOnly()
        {
            var window = SectionsWindow("""{"saved":[{"id":"strip","start":0,"count":4}]}""", true);
            window.Show();
            try
            {
                var editor = Assert.Single(window.GetLogicalDescendants().OfType<LedSectionsEditor>());
                Assert.False(editor.IsEnabled);
                Assert.False(Assert.Single(editor.GetLogicalDescendants().OfType<ComboBox>()).IsEffectivelyEnabled);
                Assert.False(editor.GetLogicalDescendants().OfType<TextBox>().First().IsEffectivelyVisible);
                Assert.Equal(["", "strip", "0", "3"], editor.GetLogicalDescendants().OfType<TextBox>().Select(box => box.Text ?? ""));
                Assert.Empty(window.CollectValues()!);
            }
            finally { window.Close(); }
        }

        [AvaloniaFact]
        public void Image_DecodesEachPackageFormat_WithSkiaBackend()
        {
            using var temp = new FocusRgb.TestSupport.TempDirectory(nameof(PluginSettingsHeadlessTests));
            using var bitmap = new SKBitmap(32, 16);
            foreach (var format in new[] { SKEncodedImageFormat.Webp, SKEncodedImageFormat.Jpeg, SKEncodedImageFormat.Png })
            {
                using var data = bitmap.Encode(format, 95);
                File.WriteAllBytes(Path.Combine(temp.Path, "asset"), data.ToArray());
                using var image = DeviceViewAssets.Image(temp.Path, "asset", 512);
                Assert.Equal(new PixelSize(32, 16), image.PixelSize);
                Assert.Throws<InvalidDataException>(() => DeviceViewAssets.Image(temp.Path, "asset", 511));
            }
        }

        [AvaloniaFact]
        public void Configure_SwitchesAndResetsInspection_WhenVariantChangesBeforeSave()
        {
            using var temp = new FocusRgb.TestSupport.TempDirectory(nameof(PluginSettingsHeadlessTests));
            var package = Directory.CreateDirectory(Path.Combine(temp.Path, "example"));
            using var bitmap = new SKBitmap(32, 32);
            using var data = bitmap.Encode(SKEncodedImageFormat.Webp, 95);
            File.WriteAllBytes(Path.Combine(package.FullName, "model.webp"), data.ToArray());
            File.WriteAllText(Path.Combine(package.FullName, "map.json"), """
                {"zones":[{"zoneId":"keys","leds":[{"id":"a","label":"A\u202eB","x":0.5,"y":0.5},
                  {"id":"b","label":"Second","x":1,"y":0.5}]}]}
                """);
            File.WriteAllText(Path.Combine(package.FullName, PluginConfigurationStore.SchemaFileName), """
                {"schemaVersion":1,"fields":[
                  {"id":"mode","displayName":"Mode","type":"integer","options":[{"value":1},{"value":2}],"default":1},
                  {"id":"hidden","displayName":"Hidden","type":"integer","default":7}],
                 "layout":[{"type":"field","id":"mode"},
                  {"type":"section","title":"Other","selectedDevice":"other","items":[
                    {"type":"field","id":"hidden"},{"type":"device-view","image":"missing"}]},
                  {"type":"device-view","selectedDevice":"other","ledsFile":"missing"},
                  {"type":"device-view","selectedDevice":"desk","visibleWhen":{"field":"mode","equals":1},
                   "image":"model.webp","inset":{"x":0,"y":0,"width":0.5,"height":1},"ledsFile":"map.json"},
                  {"type":"device-view","visibleWhen":{"field":"mode","equals":2},"ledsFile":"missing","image":"missing"}]}
                """);
            using var store = new PluginConfigurationStore(temp.Path, temp.Path);
            var loaded = store.Load("example");
            Assert.True(loaded.IsSuccess, loaded.Error);
            var plugin = new InstalledPluginInfo { Id = "example", DisplayName = "Example", SelectedDeviceIds = ["desk"] };
            var window = new PluginSettingsWindow(plugin, loaded.Schema!, loaded.Values!, devices: Inventory());
            LedSurface Surface() => Assert.Single(window.GetLogicalDescendants().OfType<LedSurface>());
            window.Show();
            try
            {
                window.UpdateLayout();
                var view = Surface();
                Point Key() => view.TranslatePoint(new Point(view.Bounds.Width / 2 - 55, 110), window)!.Value;
                window.MouseMove(Key());
                Assert.Contains("AB", view.Readout.Text);
                window.Width = 750;
                window.UpdateLayout();
                window.MouseMove(new Point(1, 1));
                Assert.Empty(view.Readout.Text!);
                var point = Key();
                window.MouseMove(point);
                Assert.Equal("AB  ID a  Zone keys  Index 0", view.Readout.Text);
                window.MouseDown(point, MouseButton.Left);
                window.MouseUp(point, MouseButton.Left);
                window.MouseMove(point + new Vector(55, 0));
                Assert.Contains("Second", view.Readout.Text);
                window.MouseMove(new Point(1, 1));
                Assert.Contains("AB", view.Readout.Text);
                var mode = Assert.Single(window.GetLogicalDescendants().OfType<ComboBox>());
                mode.SelectedIndex = 1;
                Assert.Contains("LED map unavailable", Surface().Readout.Text);
                Assert.Contains(window.GetLogicalDescendants().OfType<TextBlock>(), block => block.Text?.Contains("Device image unavailable") == true);
                var values = window.CollectValues()!;
                Assert.Equal(2, values["mode"].GetInt32());
                Assert.Equal(7, values["hidden"].GetInt32());
                mode.SelectedIndex = 0;
                Assert.Empty(Surface().Readout.Text!);
                mode.SelectedIndex = 1;
                window.FindControl<Button>("ResetButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Empty(Surface().Readout.Text!);
                Assert.Equal(1, window.CollectValues()!["mode"].GetInt32());
            }
            finally { window.Close(); }
        }

        [AvaloniaFact]
        public void LedSurface_PreviewsAnotherLedAndRestoresPin_WhenPointerMovesOrExits()
        {
            var view = new LedSurface(null, null, new TextBlock());
            view.ShowZones([new DriverZone("keys", 2, [new DriverLed("a", 0, 0), new DriverLed("b", 1, 0)])]);
            var window = new Window { Width = 400, Height = 300, Content = new StackPanel { Children = { view } } };
            window.Show();
            try
            {
                window.UpdateLayout();
                var first = new Point(8, view.Bounds.Height / 2);
                var second = new Point(view.Bounds.Width - 8, first.Y);
                var empty = new Point(view.Bounds.Width / 2, first.Y);
                window.MouseMove(first);
                window.MouseDown(first, MouseButton.Left);
                window.MouseUp(first, MouseButton.Left);
                Assert.Contains("ID a", view.Readout.Text);
                window.MouseMove(second);
                Assert.Contains("ID b", view.Readout.Text);
                window.MouseMove(empty);
                Assert.Contains("ID a", view.Readout.Text);
                window.MouseMove(second);
                window.MouseMove(new Point(1, 290));
                Assert.Contains("ID a", view.Readout.Text);
                window.MouseDown(empty, MouseButton.Left);
                window.MouseUp(empty, MouseButton.Left);
                Assert.Empty(view.Readout.Text!);
                Assert.Equal(96, view.Bounds.Height);
            }
            finally { window.Close(); }
        }

        [AvaloniaFact]
        public void LedSurface_FitsBothCornersInsidePadding_WhenMapHasNoImage()
        {
            var view = new LedSurface(null, null, new TextBlock());
            view.ShowZones([new DriverZone("keys", 2, [new DriverLed("a", 0, 0), new DriverLed("b", 1, 1)])]);
            var window = new Window { Width = 400, Height = 220, Content = view };
            window.Show();
            try
            {
                window.UpdateLayout();
                var offset = (view.Bounds.Width - view.Bounds.Height) / 2;
                window.MouseMove(new Point(offset + 8, 8));
                Assert.Contains("ID a", view.Readout.Text);
                window.MouseMove(new Point(view.Bounds.Width - offset - 8, view.Bounds.Height - 8));
                Assert.Contains("ID b", view.Readout.Text);
            }
            finally { window.Close(); }
        }

        private static DriverDevice[] Inventory() =>
        [
            new("one", "1", "First", true, [new DriverZone("zone", 1, [new DriverLed("key", 0.5, 0.5)])]),
            new("two", "2", "Second", true, [])
        ];

        [AvaloniaFact]
        public void Configure_UsesSnapshotOnlyWithoutFile_WhenDriverHasMultipleDevicesOrIsStopped()
        {
            foreach (var devices in new[] { Inventory(), Array.Empty<DriverDevice>() })
            {
                var schema = new PluginConfigurationSchema
                {
                    Layout = [new() { Type = "device-view" }, new() { Type = "device-view", SelectedDevice = "other" }]
                };
                var window = new PluginSettingsWindow(Plugin("example", true), schema, new Dictionary<string, JsonElement>(), devices: devices);
                window.Show();
                try
                {
                    var view = Assert.Single(window.GetLogicalDescendants().OfType<LedSurface>());
                    if (devices.Length > 0)
                    {
                        Assert.Empty(view.Readout.Text!);
                        Assert.Single(window.GetLogicalDescendants().OfType<ComboBox>()).SelectedIndex = 1;
                    }
                    Assert.Contains("No 2D LEDs", view.Readout.Text);
                }
                finally { window.Close(); }
            }
        }

        [Theory]
        [InlineData("")]
        [InlineData("http://127.0.0.1")]
        [InlineData("http://localhost:3000")]
        [InlineData("http://127.1:3000")]
        [InlineData("http://127.0.0.1:0")]
        [InlineData("http://127.0.0.1:65536")]
        [InlineData("http://127.0.0.1:+80")]
        [InlineData("https://127.0.0.1:80")]
        [InlineData("http://127.0.0.1:80@example.org")]
        [InlineData("http://user@127.0.0.1:80")]
        [InlineData("http://127.0.0.1:80\\evil")]
        [InlineData("http://127.0.0.1:80/ bad")]
        [InlineData("http://127.0.0.1:80/\n")]
        [InlineData("http://127.0.0.1:80/%xx")]
        public void LoopbackUrl_RejectsMalformedOrExternalAddresses(string text)
        {
            Assert.Null(SettingsForm.LoopbackUrl(text));
        }

        [AvaloniaFact]
        public async Task Configure_PreservesHiddenValuesAndResets_WhenLayoutIsNested()
        {
            using var temporary = new FocusRgb.TestSupport.TempDirectory(nameof(PluginSettingsHeadlessTests));
            var package = Directory.CreateDirectory(Path.Combine(temporary.Path, "example"));
            File.WriteAllText(Path.Combine(package.FullName, PluginConfigurationStore.SchemaFileName), """
                {"schemaVersion":1,"fields":[
                  {"id":"on","displayName":"On","type":"boolean","default":true},
                  {"id":"count","displayName":"Count","type":"integer","default":3},
                  {"id":"level","displayName":"Level","type":"number","format":"slider","minimum":0,"maximum":1,"step":0.1,"default":0.1234567890123456789},
                  {"id":"mode","displayName":"Mode","type":"integer","options":[{"value":1,"label":"A\u202eB"},{"value":2}],"default":1},
                  {"id":"rgb","displayName":"RGB","type":"string","format":"color","default":"#abcdef","visibleWhen":{"field":"mode","notEquals":2}},
                  {"id":"url","displayName":"Preview","type":"string","format":"loopback-url","readOnly":true,"default":"http://127.0.0.1:3000/view?q=1"},
                  {"id":"bad","displayName":"Offline","type":"string","format":"loopback-url","readOnly":true,"default":"http://localhost:80"},
                  {"id":"choice","displayName":"Choice","type":"string","readOnly":true,"options":[{"value":"a"}],"default":"a"},
                  {"id":"fixed","displayName":"Fixed","type":"integer","readOnly":true,"format":"slider","minimum":0,"maximum":10,"default":2},
                  {"id":"swatch","displayName":"Swatch","type":"string","readOnly":true,"format":"color","default":"#010203"}
                ],"layout":[{"type":"field","id":"on"},{"type":"info","text":"H\u0001int"},{"type":"divider"},
                  {"type":"section","title":"Group","visibleWhen":{"field":"on","equals":true},"items":[
                    {"type":"section","title":"Sub","items":[{"type":"section","title":"Deep","items":[
                      {"type":"field","id":"count"},{"type":"field","id":"mode"},{"type":"field","id":"rgb"},{"type":"field","id":"level"}]}]}]},
                  {"type":"field","id":"url"},{"type":"field","id":"bad"},{"type":"field","id":"choice"},
                  {"type":"field","id":"fixed"},{"type":"field","id":"swatch"}]}
                """);
            using var store = new PluginConfigurationStore(temporary.Path, temporary.Path);
            var loaded = store.Load("example");
            Assert.True(loaded.IsSuccess, loaded.Error);
            var window = new PluginSettingsWindow(Plugin("example", true), loaded.Schema!, loaded.Values!);
            var launches = new List<Uri>();
            window.LaunchBrowser = launches.Add;
            window.Show();
            try
            {
                T Editor<T>(string id) where T : Control => window.GetLogicalDescendants().OfType<T>()
                    .Single(item => item.Name == "PluginSetting_" + id);
                Assert.False(Editor<ComboBox>("choice").IsEnabled);
                Assert.False(Editor<ColorPicker>("swatch").IsEnabled);
                Assert.False(Editor<Slider>("fixed").IsEnabled);
                Assert.False(Editor<Button>("bad").IsEnabled);
                Assert.True(Editor<Button>("url").IsEnabled);
                Editor<Button>("bad").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Editor<Button>("url").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal("http://127.0.0.1:3000/view?q=1", Assert.Single(launches).AbsoluteUri);
                Assert.DoesNotContain(window.GetLogicalDescendants().OfType<TextBox>(), box => box.Text?.StartsWith("http", StringComparison.Ordinal) == true);
                Assert.Contains(window.GetLogicalDescendants().OfType<TextBlock>(), block => block.Text == "Hint");
                var picker = Editor<ColorPicker>("rgb");
                Assert.False(picker.IsAlphaEnabled);
                picker.Color = Avalonia.Media.Colors.Red;
                var mode = Editor<ComboBox>("mode");
                Assert.Equal("AB", mode.SelectedItem);
                mode.SelectedIndex = 1;
                Assert.False(picker.IsEffectivelyVisible);
                Editor<CheckBox>("on").IsChecked = false;
                Assert.False(mode.IsEffectivelyVisible);
                Editor<TextBox>("count").Text = "invalid";
                Assert.Null(window.CollectValues());
                Editor<TextBox>("count").Text = "4";
                var values = window.CollectValues()!;
                Assert.Equal("#FF0000", values["rgb"].GetString());
                Assert.Equal("0.1234567890123456789", values["level"].GetRawText());
                Assert.Null(await store.SaveAsync("example", loaded.Schema!, values, TestContext.Current.CancellationToken));
                Assert.Equal(2, store.Load("example").Values!["mode"].GetInt32());
                window.FindControl<Button>("ResetButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.True(Editor<ColorPicker>("rgb").IsEffectivelyVisible);
                Assert.Equal("#abcdef", window.CollectValues()!["rgb"].GetString());
                Editor<Slider>("level").Value = 0.5;
                Assert.Equal(0.5, window.CollectValues()!["level"].GetDouble());
            }
            finally { window.Close(); }
        }

        [AvaloniaFact]
        public void Configure_UsesInstalledPluginDisplayNameInHeaderAndTitle()
        {
            using var temporary = new FocusRgb.TestSupport.TempDirectory(nameof(PluginSettingsHeadlessTests));
            Directory.CreateDirectory(Path.Combine(temporary.Path, "steam"));
            using var inventory = new PluginInventory(temporary.Path);
            var plugin = Assert.Single(inventory.List([], []));
            var window = new PluginSettingsWindow(plugin, new PluginConfigurationSchema { SchemaVersion = 1, Fields = [] },
                new Dictionary<string, JsonElement>());
            window.Show();
            try
            {
                Assert.Equal("Steam settings", window.Title);
                Assert.Equal("Steam", window.FindControl<TextBlock>("PluginNameText")!.Text);
            }
            finally { window.Close(); }
        }

        [AvaloniaFact]
        public void UnknownFormat_UsesNormalEditorAndRejectsOversizedStoredPath()
        {
            using var temporary = new FocusRgb.TestSupport.TempDirectory(nameof(PluginSettingsHeadlessTests));
            var packages = Path.Combine(temporary.Path, "plugins");
            var data = Path.Combine(temporary.Path, "data");
            Directory.CreateDirectory(Path.Combine(packages, "example"));
            Directory.CreateDirectory(Path.Combine(data, "example"));
            File.WriteAllText(Path.Combine(packages, "example", PluginConfigurationStore.SchemaFileName),
                """{"schemaVersion":1,"fields":[{"id":"root","displayName":"Root","type":"string","format":"future-picker","default":"C:/Default"}]}""");
            File.WriteAllText(Path.Combine(data, "example", "settings.json"),
                JsonSerializer.Serialize(new { root = new string('x', 4097) }));
            using var store = new PluginConfigurationStore(packages, data);
            var loaded = store.Load("example");
            Assert.True(loaded.IsSuccess, loaded.Error);
            Assert.NotEmpty(loaded.Notices);
            Assert.Equal("C:/Default", loaded.Values!["root"].GetString());
            var window = new PluginSettingsWindow(Plugin("example", true), loaded.Schema!, loaded.Values!);
            window.Show();
            try
            {
                var editor = window.GetLogicalDescendants().OfType<TextBox>().Single();
                Assert.Equal("C:/Default", editor.Text);
                Assert.DoesNotContain(window.GetLogicalDescendants().OfType<Button>(), button => button.Name == "Browse_root");
                editor.Text = new string('x', 4097);
                Assert.Null(window.CollectValues());
                editor.Text = "D:/Valid";
                Assert.Equal("D:/Valid", window.CollectValues()!["root"].GetString());
            }
            finally
            {
                window.Close();
            }
        }

        [AvaloniaFact]
        public void Configure_ShowsDetectedValuesWithoutEditingActions_WhenFieldsAreReadOnly()
        {
            using var temporary = new FocusRgb.TestSupport.TempDirectory(nameof(PluginSettingsHeadlessTests));
            var package = Directory.CreateDirectory(Path.Combine(temporary.Path, "example"));
            File.WriteAllText(Path.Combine(package.FullName, PluginConfigurationStore.SchemaFileName), """
                {"schemaVersion":1,"fields":[
                  {"id":"url","displayName":"URL","type":"string","readOnly":true,"default":"offline"},
                  {"id":"count","displayName":"Count","type":"integer","readOnly":true,"default":1},
                  {"id":"rate","displayName":"Rate","type":"number","readOnly":true,"default":1.5},
                  {"id":"info","displayName":"Info","type":"json","readOnly":true,"default":{}},
                  {"id":"active","displayName":"Active","type":"boolean","readOnly":true,"default":true},
                  {"id":"root","displayName":"Root","type":"string","format":"directory","readOnly":true,"default":"C:/Root"},
                  {"id":"folders","displayName":"Folders","type":"json","format":"directory-list","readOnly":true,"default":["D:/Data"]},
                  {"id":"name","displayName":"Name","type":"string","readOnly":false,"default":"original"}
                ]}
                """);
            File.WriteAllText(Path.Combine(package.FullName, "defaults.json"), """{"url":"live"}""");
            using var store = new PluginConfigurationStore(temporary.Path, temporary.Path);
            var loaded = store.Load("example");
            Assert.True(loaded.IsSuccess, loaded.Error);
            var window = new PluginSettingsWindow(Plugin("example", true), loaded.Schema!, loaded.Values!,
                defaults: loaded.DefaultValues);
            window.Show();
            try
            {
                var panel = window.FindControl<StackPanel>("FieldsPanel")!;
                var boxes = panel.GetLogicalDescendants().OfType<TextBox>().ToDictionary(box => box.Name!);
                foreach (var id in new[] { "url", "count", "rate", "info", "root", "folders" })
                {
                    var box = boxes["PluginSetting_" + id];
                    Assert.True(box.IsReadOnly);
                    Assert.True(box.IsEnabled);
                }
                var url = boxes["PluginSetting_url"];
                url.SelectAll();
                Assert.Equal("live", url.SelectedText);
                Assert.False(Assert.Single(panel.GetLogicalDescendants().OfType<CheckBox>()).IsEnabled);
                Assert.DoesNotContain(panel.GetLogicalDescendants().OfType<Button>(), button => button is not CheckBox);
                var name = boxes["PluginSetting_name"];
                Assert.False(name.IsReadOnly);
                name.Text = "changed";
                Assert.Equal("changed", Assert.Single(window.CollectValues()!).Value.GetString());
                window.FindControl<Button>("ResetButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal("original", Assert.Single(window.CollectValues()!).Value.GetString());
                Assert.Equal("live", panel.GetLogicalDescendants().OfType<TextBox>()
                    .Single(box => box.Name == "PluginSetting_url").Text);
            }
            finally
            {
                window.Close();
            }
        }

        [AvaloniaFact]
        public void FolderEditors_BrowseAddRemoveRoundTripAndResetDetectedDefaults()
        {
            var schema = new PluginConfigurationSchema
            {
                SchemaVersion = 1,
                Fields = [new PluginConfigurationField
                {
                    Id = "root", DisplayName = "Root", Type = "string", Format = "directory",
                    Default = JsonSerializer.SerializeToElement("")
                }, new PluginConfigurationField
                {
                    Id = "folders", DisplayName = "Libraries", Type = "json", Format = "directory-list",
                    Default = JsonSerializer.SerializeToElement(Array.Empty<string>())
                }]
            };
            var defaults = new Dictionary<string, JsonElement>
            {
                ["root"] = JsonSerializer.SerializeToElement("C:/Detected"),
                ["folders"] = JsonSerializer.SerializeToElement<string[]>(["D:/Existing"])
            };
            var valuesWithEmptyRoot = defaults.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
            valuesWithEmptyRoot["root"] = JsonSerializer.SerializeToElement("");
            var window = new PluginSettingsWindow(Plugin("example", true), schema, valuesWithEmptyRoot, defaults: defaults)
            {
                FolderPicker = multiple => Task.FromResult<IReadOnlyList<string>>(
                    multiple ? ["E:/Added", "F:/Added"] : ["C:/Chosen"])
            };
            window.Show();
            try
            {
                var root = window.GetLogicalDescendants().OfType<TextBox>().Single(box => box.Name == "PluginSetting_root");
                Assert.Equal("C:/Detected", root.Text);
                window.GetLogicalDescendants().OfType<Button>().Single(button => button.Name == "Browse_root")
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal("C:/Chosen", root.Text);
                window.GetLogicalDescendants().OfType<Button>().Single(button => button.Name == "AddFolders_folders")
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                window.GetLogicalDescendants().OfType<Button>().First(button => Equals(button.Content, "Remove"))
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var values = window.CollectValues()!;
                Assert.Equal("C:/Chosen", values["root"].GetString());
                Assert.Equal(["E:/Added", "F:/Added"], values["folders"].EnumerateArray().Select(item => item.GetString()));
                Assert.Single(window.GetLogicalDescendants().OfType<TextBox>());
                window.FindControl<Button>("ResetButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var reset = window.CollectValues()!;
                Assert.Equal("C:/Detected", reset["root"].GetString());
                Assert.Equal(["D:/Existing"], reset["folders"].EnumerateArray().Select(item => item.GetString()));
            }
            finally
            {
                window.Close();
            }
        }

        [AvaloniaFact]
        public void PluginsTab_EnablesConfigureOnlyForDeclaredConfiguration()
        {
            var viewModel = MainWindowViewModel.CreatePreview();
            viewModel.SetInstalledPlugins([
                Plugin("configurable", hasConfiguration: true),
                Plugin("plain", hasConfiguration: false)
            ]);
            var window = new MainWindow(viewModel);
            window.GetLogicalDescendants().OfType<TabItem>()
                .Single(tab => Equals(tab.Header, "Plugins")).IsSelected = true;
            window.Show();
            try
            {
                var configure = window.GetLogicalDescendants().OfType<Button>()
                    .Where(button => Equals(button.Content, "Configure")
                        && button.CommandParameter is InstalledPluginItemViewModel)
                    .GroupBy(button => ((InstalledPluginItemViewModel)button.CommandParameter!).Id)
                    .ToDictionary(group => group.Key, group => group.ToArray());
                Assert.Equal(["configurable", "plain"], configure.Keys.Order());
                Assert.All(configure["configurable"], button => Assert.True(button.IsEnabled));
                Assert.All(configure["plain"], button => Assert.False(button.IsEnabled));
            }
            finally
            {
                window.AllowClose();
                window.Close();
            }
        }

        [AvaloniaFact]
        public void PluginSettingsWindow_RendersDeclaredFieldsAndMetadata()
        {
            var schema = new PluginConfigurationSchema
            {
                SchemaVersion = 1,
                Fields =
                [
                    new PluginConfigurationField
                    {
                        Id = "port",
                        DisplayName = "Port",
                        Description = "Loopback port",
                        Type = "integer",
                        Default = JsonSerializer.SerializeToElement(3000)
                    },
                    new PluginConfigurationField
                    {
                        Id = "enabled",
                        DisplayName = "Enabled",
                        Type = "boolean",
                        Default = JsonSerializer.SerializeToElement(true)
                    }
                ]
            };
            var window = new PluginSettingsWindow(
                Plugin("configurable", true), schema, PluginConfigurationStore.Defaults(schema));
            window.Show();
            try
            {
                Assert.Equal("configurable", window.FindControl<TextBlock>("PluginNameText")!.Text);
                Assert.Contains(window.GetLogicalDescendants().OfType<TextBox>(),
                    control => control.Name == "PluginSetting_port");
                Assert.Contains(window.GetLogicalDescendants().OfType<CheckBox>(),
                    control => control.Name == "PluginSetting_enabled");
                Assert.NotNull(window.FindControl<Button>("SaveButton"));
                Assert.NotNull(window.FindControl<Button>("ResetButton"));
            }
            finally
            {
                window.Close();
            }
        }

        [AvaloniaFact]
        public void Save_ShowsValidationErrorForNonFiniteNumbersAndIntegerOverflow()
        {
            foreach (var (type, input) in new[]
            {
                ("number", "NaN"), ("number", "Infinity"), ("number", "-Infinity"),
                ("number", "1e999"), ("integer", "9223372036854775808"),
                ("integer", "-9223372036854775809")
            })
            {
                var schema = new PluginConfigurationSchema
                {
                    SchemaVersion = 1,
                    Fields = [new PluginConfigurationField
                    {
                        Id = "value", DisplayName = "Value", Type = type,
                        Default = JsonSerializer.SerializeToElement(1)
                    }]
                };
                var window = new PluginSettingsWindow(Plugin("example", true), schema,
                    PluginConfigurationStore.Defaults(schema));
                window.Show();
                try
                {
                    window.GetLogicalDescendants().OfType<TextBox>()
                        .Single(box => box.Name == "PluginSetting_value").Text = input;

                    window.FindControl<Button>("SaveButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

                    Assert.True(window.IsVisible);
                    Assert.Contains("Value:", window.FindControl<TextBlock>("StatusText")!.Text, StringComparison.Ordinal);
                }
                finally
                {
                    window.Close();
                }
            }
        }

        [AvaloniaFact]
        public void SettingsWindow_SanitizesPluginDisplayTextAndShowsRepairNotice()
        {
            var schema = new PluginConfigurationSchema
            {
                SchemaVersion = 1, Description = "Description\n\u202e\u200b",
                Fields = [new PluginConfigurationField
                {
                    Id = "value", DisplayName = "Name\u202e\u200b\t", Description = "Help\u2066\u200b\r",
                    Type = "string", Default = JsonSerializer.SerializeToElement("")
                }]
            };
            var window = new PluginSettingsWindow(Plugin("example", true), schema,
                PluginConfigurationStore.Defaults(schema), ["Restored invalid saved settings."]);
            window.Show();
            try
            {
                Assert.EndsWith("Description", window.FindControl<TextBlock>("PluginDetailsText")!.Text, StringComparison.Ordinal);
                var texts = window.GetLogicalDescendants().OfType<TextBlock>().Select(block => block.Text).ToArray();
                Assert.Contains("Name", texts);
                Assert.Contains("Help", texts);
                Assert.Contains("Restored invalid saved settings.", texts);
            }
            finally
            {
                window.Close();
            }
        }

        [AvaloniaFact]
        public void RecoveredSettings_OpenWithNoticeAndReset_WhileCancelPreservesBrokenFile()
        {
            using var temporary = new FocusRgb.TestSupport.TempDirectory(nameof(PluginSettingsHeadlessTests));
            var packages = Path.Combine(temporary.Path, "plugins");
            var data = Path.Combine(temporary.Path, "plugin-data");
            Directory.CreateDirectory(Path.Combine(packages, "example"));
            Directory.CreateDirectory(Path.Combine(data, "example"));
            File.WriteAllText(Path.Combine(packages, "example", PluginConfigurationStore.SchemaFileName),
                """{"schemaVersion":1,"fields":[{"id":"port","displayName":"Port","type":"integer","default":3000}]}""");
            var path = Path.Combine(data, "example", "settings.json");
            File.WriteAllText(path, "{broken");
            using var store = new PluginConfigurationStore(packages, data);
            var loaded = store.Load("example");
            Assert.True(loaded.IsSuccess, loaded.Error);
            var window = new PluginSettingsWindow(Plugin("example", true), loaded.Schema!, loaded.Values!, loaded.Notices);
            window.Show();
            try
            {
                Assert.Contains("backup", window.FindControl<TextBlock>("StatusText")!.Text!, StringComparison.Ordinal);
                var port = window.GetLogicalDescendants().OfType<TextBox>().Single(box => box.Name == "PluginSetting_port");
                port.Text = "4567";
                window.FindControl<Button>("ResetButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal("3000", window.GetLogicalDescendants().OfType<TextBox>().Single(box => box.Name == "PluginSetting_port").Text);
                window.GetLogicalDescendants().OfType<Button>().Single(button => Equals(button.Content, "Cancel"))
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.False(window.IsVisible);
                Assert.Equal("{broken", File.ReadAllText(path));
            }
            finally
            {
                window.Close();
            }
        }

        private static InstalledPluginInfo Plugin(string id, bool hasConfiguration) => new()
        {
            Id = id,
            DisplayName = id,
            Version = "1.0.0",
            HasConfiguration = hasConfiguration
        };
    }
}
