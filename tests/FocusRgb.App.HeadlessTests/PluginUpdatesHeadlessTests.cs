using FocusRgb.App.Plugins.Runtime;
using FocusRgb.App.Plugins.Packages;
using FocusRgb.App.ViewModels.Items;
using FocusRgb.App.Views;
using FocusRgb.App.Views.Dialogs;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.LogicalTree;
using Avalonia.Interactivity;
using Avalonia.Threading;
using FocusRgb.App.ViewModels;

namespace FocusRgb.App.HeadlessTests
{
    public sealed class PluginUpdatesHeadlessTests
    {
        [AvaloniaTheory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task Plugins_BindsActionsAndConfirmsUninstall_WhenPluginIsInstalled(bool enabled)
        {
            var model = MainWindowViewModel.CreatePreview();
            model.SetInstalledPlugins([new InstalledPluginInfo
            {
                Id = "tools", DisplayName = "Tools", Version = "1.0.0", IsEnabled = enabled
            }]);
            var actions = new PackageActions(model);
            var window = new MainWindow(model) { PackageActions = actions };
            window.GetLogicalDescendants().OfType<TabItem>().Single(tab => Equals(tab.Header, "Plugins")).IsSelected = true;
            window.Show();
            try
            {
                var refresh = window.VisibleButton("Refresh");
                Assert.Same(model, refresh.DataContext);
                Assert.True(refresh.IsEffectivelyEnabled);
                var plugin = Assert.Single(model.Plugin.InstalledPlugins);
                var enable = window.VisibleButton("Enable");
                var disable = window.VisibleButton("Disable");
                Assert.Same(plugin, enable.CommandParameter);
                Assert.Same(plugin, disable.CommandParameter);
                Assert.Equal(!enabled, enable.IsEffectivelyEnabled);
                Assert.Equal(enabled, disable.IsEffectivelyEnabled);

                window.ClickButton("Uninstall");
                var dialog = Assert.Single(window.OwnedWindows);
                Assert.Equal("Uninstall plugin", dialog.Title);
                Assert.Null(actions.UninstalledId);
                Assert.Same(plugin, Assert.Single(model.Plugin.InstalledPlugins));
                dialog.ClickButton("Continue");
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                Assert.Equal("tools", actions.UninstalledId);
                Assert.Empty(model.Plugin.InstalledPlugins);
            }
            finally
            {
                window.AllowClose();
                window.Close();
            }
        }

        [AvaloniaFact]
        public void PluginsTab_RendersOneDownloadActionForCachedAndUncachedReleases()
        {
            var viewModel = MainWindowViewModel.CreatePreview();
            viewModel.SetInstalledPlugins([new InstalledPluginInfo
            {
                Id = "installed", DisplayName = "Installed", Version = "1.0.0", IsOfficial = true
            }]);
            viewModel.Plugin.SetOfficialPlugins(OfficialPluginCatalogResult.Fresh(DateTimeOffset.UtcNow,
                [Listing("installed", "2.0.0"), Listing("cached", "1.0.0"), Listing("uncached", "1.0.0")], "Ready"),
                listing => listing.Id == "cached");
            var window = new MainWindow(viewModel);
            window.GetLogicalDescendants().OfType<TabItem>()
                .Single(tab => Equals(tab.Header, "Plugins")).IsSelected = true;
            window.Show();
            try
            {
                var buttons = window.GetLogicalDescendants().OfType<Button>().ToArray();
                Assert.Contains(buttons, button => Equals(button.Content, "Install")
                    && button.CommandParameter is OfficialPluginItemViewModel { Id: "cached" });
                Assert.Contains(buttons, button => Equals(button.Content, "Install")
                    && button.CommandParameter is OfficialPluginItemViewModel { Id: "uncached" });
                Assert.Contains(buttons, button => Equals(button.Content, "Update to v2.0.0") && button.IsVisible);
                Assert.DoesNotContain(viewModel.Plugin.OfficialPlugins, item => item.Id == "installed");
                Assert.Contains(viewModel.Plugin.InstalledPlugins, item => item.Id == "installed"
                    && item.UpdateText == "Update to v2.0.0");
            }
            finally
            {
                window.AllowClose();
                window.Close();
            }
        }

        [AvaloniaFact]
        public async Task Devices_InstallsUpdatesAndUninstalls_WhenDriverSelectedInModal()
        {
            var model = MainWindowViewModel.CreatePreview();
            var driver = Listing("desk", "1.0.0", "Strip");
            model.Device.SetOfficialDrivers(OfficialPluginCatalogResult.Fresh(DateTimeOffset.UtcNow,
                [driver, Listing("lamp", "1.0.0", "Other"), Listing("plugin", "1.0.0")], "Ready"));
            var window = new MainWindow(model) { PackageActions = new PackageActions(model) };
            window.FindControl<TabItem>("DevicesTab")!.IsSelected = true;
            window.Show();
            static void Click(Window owner, string content)
            {
                owner.UpdateLayout();
                owner.GetLogicalDescendants().OfType<Button>().Distinct().Single(button => Equals(button.Content, content)
                    && button.IsEffectivelyVisible).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
            static async Task Confirm(Window owner, string action)
            {
                Click(Assert.Single(owner.OwnedWindows), action);
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            }
            try
            {
                window.DevicesView.FindControl<Button>("AddDeviceButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var modal = Assert.IsType<AddDeviceWindow>(Assert.Single(window.OwnedWindows));
                Assert.Equal(2, model.Device.AvailableDrivers.Count);
                modal.FindControl<ComboBox>("TypePicker")!.SelectedItem = "Strip";
                Assert.Equal("desk", Assert.Single(model.Device.AvailableDrivers).Id);
                var search = modal.FindControl<TextBox>("Search")!;
                search.Text = "lamp";
                Assert.Empty(model.Device.AvailableDrivers);
                search.Text = " AMBIENT ";
                Assert.Single(model.Device.AvailableDrivers);
                Click(modal, "Install");
                var picker = Assert.Single(modal.OwnedWindows);
                var install = picker.GetLogicalDescendants().OfType<Button>().Single(button => Equals(button.Content, "Install"));
                Assert.False(install.IsEnabled);
                Click(picker, "Select all");
                var filter = picker.GetLogicalDescendants().OfType<TextBox>().Single();
                filter.Text = "Keyboard";
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                Click(picker, "Clear");
                Assert.True(install.IsEnabled);
                await Confirm(modal, "Install");
                Assert.Equal(["desk"], Assert.Single(model.Device.Drivers).Plugin.SelectedDeviceIds!);
                Click(modal, "Reinstall");
                await Confirm(modal, "Install");
                Assert.Equal(["desk"], Assert.Single(model.Device.Drivers).Plugin.SelectedDeviceIds!);
                Assert.Equal("Reinstall", Assert.Single(model.Device.AvailableDrivers).ActionText);
                Assert.Empty(model.Plugin.InstalledPlugins);
                Assert.Equal("1.0.0", Assert.Single(model.Device.Drivers).Version);
                modal.Close();
                model.Device.SetOfficialDrivers(OfficialPluginCatalogResult.Fresh(DateTimeOffset.UtcNow,
                    [Listing("desk", "2.0.0", "Strip")], "Ready"));
                Click(window, "Update to v2.0.0");
                await Confirm(window, "Install");
                Assert.Equal("2.0.0", Assert.Single(model.Device.Drivers).Version);
                Assert.Empty(model.Plugin.InstalledPlugins);
                Click(window, "Uninstall");
                await Confirm(window, "Continue");
                Assert.Empty(model.Device.Drivers);
                Assert.Single(model.Device.AvailableDrivers);
                Assert.Empty(model.Plugin.OfficialPlugins);
            }
            finally
            {
                window.AllowClose();
                window.Close();
            }
        }

        [AvaloniaFact]
        public async Task ConfirmInstallAsync_SelectsOnlyModel_WhenInstallingLocalDriverZip()
        {
            var window = new MainWindow(MainWindowViewModel.CreatePreview());
            window.Show();
            try
            {
                var approval = PluginArchiveResult.Ok(new()
                {
                    Id = "desk", Version = "1.0.0", Roles = ["driver"],
                    Devices = [new() { Id = "strip", DisplayName = "Strip" }]
                }, "hash", "manifest");
                var choice = ConfirmationDialog.ConfirmInstallAsync(window, approval, "Local ZIP", "Resources: none declared",
                    approval.Sha256, custom: true, collision: false);
                var dialog = Assert.Single(window.OwnedWindows);
                var confirm = dialog.GetLogicalDescendants().OfType<Button>().Single(button => Equals(button.Content, "Install"));
                Assert.True(confirm.IsEnabled);
                confirm.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.True((await choice).Confirmed);
                Assert.Equal(["strip"], approval.SelectedDeviceIds!);
            }
            finally
            {
                window.AllowClose();
                window.Close();
            }
        }

        private sealed class PackageActions(MainWindowViewModel model) : IPluginPackageActions
        {
            public Task<PluginArchiveResult> InspectOfficialPluginAsync(OfficialPluginListing listing,
                CancellationToken cancellationToken) => Task.FromResult(PluginArchiveResult.Ok(new()
                {
                    Id = listing.Id, Version = listing.Version, Roles = ["driver"], Resources = ["network.lan"],
                    Devices = [new() { Id = "desk", DisplayName = "Desk" },
                        new() { Id = "keys", DisplayName = "Keys", Type = "Keyboard" }]
                }, "hash", "manifest"));

            public Task<PluginManagementResult> DownloadOfficialPluginAsync(OfficialPluginListing listing,
                CancellationToken cancellationToken) => Task.FromResult(PluginManagementResult.Ok("Downloaded"));

            public Task<PluginManagementResult> InstallOfficialPluginAsync(OfficialPluginListing listing, bool enable,
                PluginArchiveResult approval, CancellationToken cancellationToken)
            {
                model.SetInstalledPlugins([new()
                {
                    Id = listing.Id, DisplayName = listing.Name, Version = listing.Version, Manifest = approval.Manifest,
                    SelectedDeviceIds = approval.SelectedDeviceIds,
                    IsOfficial = true, IsEnabled = enable
                }]);
                return Task.FromResult(PluginManagementResult.Ok("Installed"));
            }

            public string? UninstalledId { get; private set; }

            public Task<PluginManagementResult> UninstallPluginAsync(string pluginId, CancellationToken cancellationToken)
            {
                UninstalledId = pluginId;
                model.SetInstalledPlugins([]);
                return Task.FromResult(PluginManagementResult.Ok("Removed"));
            }
        }

        private static OfficialPluginListing Listing(string id, string version, string? type = null) => new()
        {
            IsDriver = type is not null, DeviceType = type ?? "Other", Description = "Ambient lights",
            Id = id, Name = id, Version = version, RepositoryUrl = "https://github.com/FocusRGB/example",
            ReleaseUrl = "https://github.com/FocusRGB/example/releases", PackageUrl = "https://example.test/plugin.zip",
            PackageFileName = "plugin.zip", ManifestUrl = "https://example.test/focusrgb-plugin.json",
            ChecksumsUrl = "https://example.test/SHA256SUMS", ContractVersion = "1.2", IsCompatible = true
        };
    }
}
