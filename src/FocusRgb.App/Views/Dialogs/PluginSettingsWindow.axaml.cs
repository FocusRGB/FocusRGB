using FocusRgb.App.Plugins.Runtime;
using FocusRgb.App.Plugins.Packages;
using FocusRgb.App.Views.Dialogs.PluginSettings;
using static FocusRgb.App.Views.Dialogs.PluginSettings.SettingsForm;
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

namespace FocusRgb.App.Views.Dialogs
{
    public sealed partial class PluginSettingsWindow : Window
    {
        private readonly SettingsForm? _form;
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
            _defaults = defaults ?? PluginConfigurationStore.Defaults(schema);
            _form = new(this, schema, _defaults, plugin.SelectedDeviceIds ?? [], devices ?? []);
            Closed += (_, _) => _form.ClearPreviews();
            Title = $"{SafeDisplayText(plugin.DisplayName)} settings";
            this.FindControl<TextBlock>("PluginNameText")!.Text = SafeDisplayText(plugin.DisplayName);
            this.FindControl<TextBlock>("PluginDetailsText")!.Text =
                $"{plugin.Id} · {plugin.Version ?? "unknown version"}"
                + (string.IsNullOrWhiteSpace(schema.Description) ? string.Empty : $"\n{SafeDisplayText(schema.Description)}");
            _form.Populate(values);
            this.FindControl<TextBlock>("StatusText")!.Text = string.Join(Environment.NewLine, notices ?? []);
        }

        internal IReadOnlyDictionary<string, JsonElement>? CollectValues() => _form?.CollectValues();

        private async Task<IReadOnlyList<string>> PickLocalFoldersAsync(bool multiple)
        {
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "Choose plugin folders", AllowMultiple = multiple
            });
            return folders.Select(folder => folder.TryGetLocalPath()).OfType<string>().ToArray();
        }

        private void Reset_OnClick(object? sender, RoutedEventArgs e)
        {
            _form!.Populate(_defaults!);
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
