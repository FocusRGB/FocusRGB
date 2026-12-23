using FocusRgb.App.Plugins.Runtime;
using FocusRgb.App.Plugins.Packages;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using FocusRgb.App.Hosting;
using FocusRgb.App.ViewModels;
using FocusRgb.App.Views;
using FocusRgb.App.Views.Dialogs;

namespace FocusRgb.App.HeadlessTests
{
    public sealed class HostActionsTests
    {
        private static void SelectTab(MainWindow window, string name)
        {
            window.GetLogicalDescendants().OfType<TabItem>().Single(tab => Equals(tab.Header, name)).IsSelected = true;
            window.UpdateLayout();
        }

        [AvaloniaTheory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task PackageActions_UseSelectedCatalogAndOwner_WhenManagingPackages(bool driver)
        {
            var model = MainWindowViewModel.CreatePreview();
            var host = new Host();
            var window = new MainWindow(model)
            {
                PluginActions = host,
                PickZip = (owner, isDriver) => Task.FromResult<string?>(
                    isDriver == driver && (owner is AddDeviceWindow) == driver ? "local.zip" : null)
            };
            void Seed(bool enabled) => model.SetInstalledPlugins([new InstalledPluginInfo
            {
                Id = "tools", DisplayName = "Tools", Version = "1.0.0", IsEnabled = enabled, HasConfiguration = true,
                Manifest = new() { Id = "tools", Roles = [driver ? "driver" : "output"] }
            }]);
            window.Show();
            try
            {
                SelectTab(window, "Games");
                window.ClickButton("Refresh games");
                Assert.Equal(["games"], host.Calls);
                Seed(false);
                SelectTab(window, driver ? "Devices" : "Plugins");
                Assert.Equal($"load:{driver}:False", host.Calls.Last());
                window.ClickButton("Enable");
                Assert.Equal("tools:True", host.Calls.Last());
                Seed(true);
                window.ClickButton("Disable");
                Assert.Equal("tools:False", host.Calls.Last());
                window.ClickButton("Configure");
                for (var i = 0; i < 200 && !window.OwnedWindows.Any(); i++)
                {
                    await Task.Delay(10, TestContext.Current.CancellationToken);
                }
                var settings = Assert.IsType<PluginSettingsWindow>(Assert.Single(window.OwnedWindows));
                settings.ClickButton("Save");
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                Assert.Equal("save:tools", host.Calls.Last());
                Window owner = window;
                if (driver)
                {
                    window.ClickButton("Add device");
                    owner = Assert.IsType<AddDeviceWindow>(Assert.Single(window.OwnedWindows));
                }
                owner.ClickButton("Refresh");
                Assert.Equal($"load:{driver}:True", host.Calls.Last());
                owner.ClickButton(driver ? "Install custom ZIP" : "Choose a plugin ZIP\u2026");
                Assert.Equal($"inspect:local.zip:{driver}", host.Calls.Last());
                Assert.Single(owner.OwnedWindows).ClickButton("Install");
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                Assert.Equal($"install:local.zip:custom:hash:True:{driver}", host.Calls.Last());
            }
            finally
            {
                window.AllowClose();
                window.Close();
            }
        }

        [AvaloniaFact]
        public void Preview_CancelsOnStopAndDiscard_WhenLeavingProfiles()
        {
            var model = MainWindowViewModel.CreatePreview();
            var host = new Host();
            var window = new MainWindow(model) { McpActions = host, UnsavedChangesPrompt = () => Task.FromResult(UnsavedChangesChoice.Discard) };
            window.Show();
            try
            {
                SelectTab(window, "Profiles");
                window.ClickButton("Preview saved output (10s)");
                window.ClickButton("Stop output preview");
                model.Profile.ProfileName = "Edited";
                SelectTab(window, "Games");
                Assert.Equal(["preview:default", "cancel", "cancel"], host.Calls);
                Assert.False(model.IsProfileDirty);
            }
            finally
            {
                window.AllowClose();
                window.Close();
            }
        }

        [AvaloniaFact]
        public void Settings_RestoresRuntimeStateAndTheme_WhenSwitchFailsOrDraftIsDiscarded()
        {
            var model = MainWindowViewModel.CreatePreview();
            var host = new Host();
            var themes = new List<string>();
            var window = new MainWindow(model)
            {
                McpActions = host, ApplyTheme = themes.Add,
                UnsavedChangesPrompt = () => Task.FromResult(UnsavedChangesChoice.Discard)
            };
            window.Show();
            try
            {
                SelectTab(window, "Settings");
                var toggle = window.SettingsView.FindControl<CheckBox>("McpEnabledCheckBox")!;
                toggle.IsChecked = true;
                toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal(["mcp:True"], host.Calls);
                Assert.False(toggle.IsChecked);
                Assert.True(toggle.IsEnabled);
                var theme = window.SettingsView.GetLogicalDescendants().OfType<ComboBox>()
                    .Single(box => box.ItemsSource == model.Preferences.ApplicationThemes);
                theme.SelectedItem = "Dark";
                Assert.Equal("Dark", themes.Last());
                window.ClickButton("Cancel");
                Assert.Equal(model.SavedApplicationTheme, themes.Last());
                theme.SelectedItem = "Light";
                themes.Clear();
                window.ClickButton("Save");
                Assert.Equal("Light", themes.Last());
                Assert.False(model.IsApplicationSettingsDirty);
                theme.SelectedItem = "Dark";
                SelectTab(window, "Games");
                Assert.Equal("Light", themes.Last());
                SelectTab(window, "Settings");
                theme.SelectedItem = "Dark";
                themes.Clear();
                window.UnsavedChangesPrompt = () => Task.FromResult(UnsavedChangesChoice.Save);
                window.Close();
                Assert.Equal("Dark", themes.Last());
                Assert.False(model.IsApplicationSettingsDirty);
            }
            finally
            {
                window.AllowClose();
                window.Close();
            }
        }

        private sealed class Host : IPluginActions, IMcpActions
        {
            internal List<string> Calls { get; } = [];

            private Task Record(string call)
            {
                Calls.Add(call);
                return Task.CompletedTask;
            }

            public Task LoadPluginPageAsync(bool refresh, CancellationToken cancellationToken) => Record($"load:False:{refresh}");
            public Task LoadDriversAsync(bool refresh) => Record($"load:True:{refresh}");
            public Task RefreshGameCatalogsAsync(CancellationToken cancellationToken) => Record("games");
            public Task<PluginArchiveResult> InspectCustomPluginAsync(string path, bool driver, CancellationToken cancellationToken)
            {
                Calls.Add($"inspect:{path}:{driver}");
                return Task.FromResult(PluginArchiveResult.Ok(new()
                {
                    Id = "custom", Version = "1.0.0", Roles = [driver ? "driver" : "output"], Resources = []
                }, "hash", "manifest"));
            }

            public Task<PluginManagementResult> InstallCustomPluginAsync(string path, string id, string hash, bool enable,
                bool driver, string[]? selectedDeviceIds, CancellationToken cancellationToken)
            {
                Calls.Add($"install:{path}:{id}:{hash}:{enable}:{driver}");
                return Task.FromResult(PluginManagementResult.Ok("Installed"));
            }

            public Task<PluginManagementResult> SetPluginEnabledAsync(string id, bool enabled, CancellationToken cancellationToken)
            {
                Calls.Add($"{id}:{enabled}");
                return Task.FromResult(PluginManagementResult.Ok("Changed"));
            }

            public PluginConfigurationLoadResult LoadPluginConfiguration(string id) =>
                id == "tools" ? PluginConfigurationLoadResult.Ok(new(), new Dictionary<string, JsonElement>())
                    : PluginConfigurationLoadResult.Fail("Unknown");

            public Task<PluginManagementResult> SavePluginConfigurationAsync(string id, PluginConfigurationSchema schema,
                IReadOnlyDictionary<string, JsonElement> values, CancellationToken cancellationToken)
            {
                Calls.Add($"save:{id}");
                return Task.FromResult(PluginManagementResult.Ok("Saved"));
            }

            public McpUiState McpState => new(true, false, "Off");

            public Task RequestProfilePreviewAsync(string id, CancellationToken cancellationToken) => Record($"preview:{id}");
            public Task CancelProfilePreviewAsync() => Record("cancel");
            public Task<McpUiState> SetMcpEnabledAsync(bool enabled, CancellationToken cancellationToken)
            {
                Calls.Add($"mcp:{enabled}");
                throw new IOException("Unavailable");
            }
        }
    }
}
