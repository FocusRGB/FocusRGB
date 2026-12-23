using FocusRgb.App.Hosting;
using FocusRgb.App.ViewModels.Pages;
using FocusRgb.App.ViewModels.Items;
using FocusRgb.App.Views.Controls;
using FocusRgb.App.Views.Dialogs;
using System.Diagnostics;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using FocusRgb.App.Diagnostics;
using FocusRgb.App.Mcp;
using FocusRgb.App.Plugins;
using FocusRgb.App.ViewModels;
using FocusRgb.Core.Commands;
using FocusRgb.Platform.Windows;
namespace FocusRgb.App.Views.Pages
{
    public abstract class PackagePage : WindowPage
    {
        protected async void UpdatePluginOnClick(object? sender, RoutedEventArgs e)
        {
            if (sender is Button { CommandParameter: InstalledPluginItemViewModel item }
                && item.AvailableRelease is { } listing && listing.IsDriver == item.Plugin.IsDriver)
            {
                await InstallOfficialAsync(Shell, new(listing, installed: item.Plugin));
            }
        }

        internal async Task InstallOfficialAsync(Window owner, OfficialPluginItemViewModel item)
        {
            if (!item.CanInstall || Shell.PackageActions is not { } app || !ViewModel.BeginPluginAction()) { return; }
            var driver = item.Listing.IsDriver;
            try
            {
                var inspected = await app.InspectOfficialPluginAsync(item.Listing);
                if (!inspected.IsSuccess)
                {
                    ViewModel.ReportPluginAction(inspected.ErrorMessage ?? "The release metadata could not be verified.", driver);
                    return;
                }
                var choice = await ConfirmationDialog.ConfirmInstallAsync(Shell,
                    inspected, item.Source,
                    string.Join(", ", inspected.Manifest!.Resources!), inspected.Sha256, custom: false, collision: false,
                    enableInitially: item.Installed?.Plugin.IsEnabled ?? true, owner: owner);
                if (!choice.Confirmed) return;
                ViewModel.ReportPluginAction($"Downloading and verifying {item.Name}…", driver);
                var downloaded = await app.DownloadOfficialPluginAsync(item.Listing);
                if (!downloaded.IsSuccess)
                {
                    ViewModel.ReportPluginAction(downloaded.Message, driver);
                    return;
                }
                var result = await app.InstallOfficialPluginAsync(item.Listing, choice.Enable, inspected);
                ViewModel.ReportPluginAction(result.Message, driver);
            }
            catch (Exception exception)
            {
                ViewModel.ReportPluginAction($"Could not install the plugin: {exception.Message}", driver);
            }
            finally
            {
                ViewModel.EndPluginAction();
            }
        }

        internal static async Task<string?> PickZipAsync(Window owner, bool driver)
        {
            var files = await owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = driver ? "Choose a FocusRGB driver ZIP" : "Choose a FocusRGB plugin ZIP",
                AllowMultiple = false,
                FileTypeFilter = [new FilePickerFileType("ZIP archive") { Patterns = ["*.zip"] }]
            });
            return files?.SingleOrDefault()?.TryGetLocalPath();
        }

        internal async Task ChooseCustomZipAsync(Window owner)
        {
            var driver = owner is AddDeviceWindow;
            var path = await RunUiActionAsync(() => Shell.PickZip(owner, driver));
            if (path is null) { return; }
            if (!string.Equals(Path.GetExtension(path), ".zip", StringComparison.OrdinalIgnoreCase))
            {
                ViewModel.ReportPluginAction("Choose a ZIP package.", driver);
                return;
            }
            if (Shell.PluginActions is not { } app || !ViewModel.BeginPluginAction()) { return; }
            try
            {
                await InstallCustomArchiveCoreAsync(app, path, owner, driver);
            }
            catch (Exception exception)
            {
                ViewModel.ReportPluginAction($"Could not install the package: {exception.Message}", driver);
            }
            finally
            {
                ViewModel.EndPluginAction();
            }
        }

        private async Task InstallCustomArchiveCoreAsync(IPluginActions app, string path, Window owner, bool driver)
        {
            var inspected = await app.InspectCustomPluginAsync(path, driver);
            if (!inspected.IsSuccess)
            {
                ViewModel.ReportPluginAction(inspected.ErrorMessage ?? "The plugin package is invalid.", driver);
                return;
            }
            var manifest = inspected.Manifest!;
            var collision = ViewModel.ConflictsWithOfficial(manifest.Id!);
            var resources = manifest.Resources!.Count == 0
                ? "Resources: none declared"
                : $"Resources: {string.Join(", ", manifest.Resources)}";
            var choice = await ConfirmationDialog.ConfirmInstallAsync(Shell,
                inspected, "Local ZIP", resources, inspected.Sha256,
                custom: true, collision, owner: owner);
            if (!choice.Confirmed) return;
            ViewModel.ReportPluginAction($"Verifying and installing {manifest.Id}…", driver);
            var result = await app.InstallCustomPluginAsync(
                path, manifest.Id!, inspected.Sha256!, choice.Enable, driver, inspected.SelectedDeviceIds);
            ViewModel.ReportPluginAction(result.Message, driver);
        }

        protected async void EnablePluginOnClick(object? sender, RoutedEventArgs e) =>
            await SetPluginEnabledAsync(sender, enabled: true);

        protected async void DisablePluginOnClick(object? sender, RoutedEventArgs e) =>
            await SetPluginEnabledAsync(sender, enabled: false);

        protected async void ConfigurePluginOnClick(object? sender, RoutedEventArgs e)
        {
            if (sender is not Button { CommandParameter: InstalledPluginItemViewModel item }
                || !item.CanConfigure || Shell.PluginActions is not { } app
                || !ViewModel.BeginPluginAction()) return;
            try
            {
                var loaded = await Task.Run(() => app.LoadPluginConfiguration(item.Id));
                if (!loaded.IsSuccess)
                {
                    ViewModel.ReportPluginAction(loaded.Error ?? "The plugin settings could not be loaded.", item.Plugin.IsDriver);
                    return;
                }
                var window = new PluginSettingsWindow(
                    item.Plugin, loaded.Schema!, loaded.Values!, loaded.Notices, loaded.DefaultValues, item.Devices);
                var values = await window.ShowDialog<IReadOnlyDictionary<string, System.Text.Json.JsonElement>?>(Shell);
                if (values is null) return;
                var result = await app.SavePluginConfigurationAsync(item.Id, loaded.Schema!, values);
                ViewModel.ReportPluginAction(result.Message, item.Plugin.IsDriver);
            }
            catch (Exception exception)
            {
                ViewModel.ReportPluginAction($"Could not configure the plugin: {exception.Message}", item.Plugin.IsDriver);
            }
            finally
            {
                ViewModel.EndPluginAction();
            }
        }

        private async Task SetPluginEnabledAsync(object? sender, bool enabled)
        {
            if (sender is not Button { CommandParameter: InstalledPluginItemViewModel item }
                || Shell.PluginActions is not { } app || !ViewModel.BeginPluginAction()) return;
            try
            {
                var result = await app.SetPluginEnabledAsync(item.Id, enabled);
                ViewModel.ReportPluginAction(result.Message, item.Plugin.IsDriver);
            }
            catch (Exception exception)
            {
                ViewModel.ReportPluginAction($"Could not change the plugin: {exception.Message}", item.Plugin.IsDriver);
            }
            finally
            {
                ViewModel.EndPluginAction();
            }
        }

        protected async void UninstallPluginOnClick(object? sender, RoutedEventArgs e)
        {
            if (sender is not Button { CommandParameter: InstalledPluginItemViewModel item }
                || Shell.PackageActions is not { } app || !ViewModel.BeginPluginAction()) return;
            try
            {
                var driver = item.Plugin.IsDriver;
                if (driver && !ViewModel.LayoutEditor.CanSwitch)
                {
                    ViewModel.ReportPluginAction("Save or cancel layout edits before uninstalling.", true);
                    return;
                }
                if (!await ConfirmationDialog.ConfirmActionAsync(Shell, driver ? "Uninstall driver" : "Uninstall plugin", driver
                    ? $"Stop and uninstall '{item.Name}'? Its settings, layout placements and native setup bindings will be deleted."
                    : $"Stop and uninstall '{item.Name}'? Saved settings will be kept.")) { return; }
                var result = await app.UninstallPluginAsync(item.Id);
                ViewModel.ReportPluginAction(result.Message, driver);
            }
            catch (Exception exception)
            {
                ViewModel.ReportPluginAction($"Could not uninstall {item.Name}: {exception.Message}", item.Plugin.IsDriver);
            }
            finally
            {
                ViewModel.EndPluginAction();
            }
        }
    }
}
