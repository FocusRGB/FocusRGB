using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FocusRgb.App.Plugins.Packages;
using FocusRgb.App.Plugins.Runtime;
using FocusRgb.App.ViewModels;
using FocusRgb.App.Views;
using FocusRgb.Core.Configuration;
using FocusRgb.Core.Coordination;
using FocusRgb.Core.Persistence;
using FocusRgb.Core.Protocol;
using FocusRgb.TestSupport;

namespace FocusRgb.App.HeadlessTests
{
    public sealed class DevicesTests
    {
        [AvaloniaFact]
        public async Task TestDevices_PersistImmediatelyAndRollBack_WhenSettingsAreLocked()
        {
            using var temp = new TempDirectory(nameof(DevicesTests));
            var token = TestContext.Current.CancellationToken;
            var store = new LocalStateStore(temp.Path);
            var startup = (await store.InitializeAsync(DateTimeOffset.UtcNow, token)).Snapshot!;
            var model = MainWindowViewModel.CreatePersistent(startup, store, dispatch: action => Dispatcher.UIThread.Post(action));
            var window = new MainWindow(model);
            window.FindControl<TabItem>("DevicesTab")!.IsSelected = true;
            window.Show();
            try
            {
                var toggle = window.DevicesView.FindControl<ToggleSwitch>("TestDevicesSwitch")!;
                var entries = window.DevicesView.FindControl<StackPanel>("TestDeviceEntries")!;
                Assert.True(toggle.IsChecked);
                Assert.True(entries.IsEffectivelyVisible);
                Assert.Equal(["Keyboard", "Mouse", "Desk Strip"], entries.Children.Cast<TextBlock>().Select(t => t.Text));
                await ClickAsync();
                Assert.False(toggle.IsChecked);
                Assert.False(entries.IsEffectivelyVisible);
                Assert.Empty(model.LayoutEditor.UnplacedDevices);
                model.Preferences.LightingFrameRate = 60;
                Assert.True(await model.Preferences.SaveApplicationSettingsAsync(token));
                var reload = (await store.InitializeAsync(DateTimeOffset.UtcNow, token)).Snapshot!;
                Assert.False(reload.Settings.Application!.TestDevicesEnabled);
                Assert.Empty(MainWindowViewModel.CreatePersistent(reload, store).LayoutEditor.UnplacedDevices);
                await using (var locked = File.Open(Path.Combine(temp.Path, LocalStateStore.SettingsFileName),
                    FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    await ClickAsync();
                    Assert.Contains(LocalStateStore.SettingsFileName, model.Device.DeviceActionStatus);
                    Assert.False(toggle.IsChecked);
                    Assert.False(entries.IsEffectivelyVisible);
                }
                await ClickAsync();
                Assert.True(toggle.IsChecked);
                Assert.True(entries.IsEffectivelyVisible);
                Assert.Equal(3, model.LayoutEditor.UnplacedDevices.Length);
                Assert.True((await store.InitializeAsync(DateTimeOffset.UtcNow, token)).Snapshot!.Settings.Application!.TestDevicesEnabled);

                async Task ClickAsync()
                {
                    window.UpdateLayout();
                    var point = toggle.TranslatePoint(new Point(12, 12), window)!.Value;
                    window.MouseDown(point, MouseButton.Left);
                    window.MouseUp(point, MouseButton.Left);
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                    timeout.CancelAfter(TimeSpan.FromSeconds(5));
                    while (model.IsSettingsSavePending) { await Task.Delay(10, timeout.Token); }
                    window.UpdateLayout();
                }
            }
            finally
            {
                window.AllowClose();
                window.Close();
            }
        }

        private static InstalledPluginInfo Driver => new()
        {
            Id = "driver-test", DisplayName = "Test lights", IsRunning = true, IsEnabled = true,
            HasConfiguration = true, Manifest = new PluginManifest { Id = "driver-test", Roles = ["driver"], ContractVersion = "1.5" }
        };

        [AvaloniaFact]
        public void Devices_ShowsOnlyDriversWithConfiguration_WhenPluginsAreMixed()
        {
            var model = MainWindowViewModel.CreatePreview();
            model.SetInstalledPlugins([Driver, new() { Id = "regular", DisplayName = "Regular" }]);
            Assert.Equal("regular", Assert.Single(model.Plugin.InstalledPlugins).Id);
            var driver = Assert.Single(model.Device.Drivers);
            Assert.True(driver.CanDisable);
            var window = new MainWindow(model);
            var tab = window.FindControl<TabItem>("DevicesTab")!;
            Assert.True(tab.IsEnabled);
            tab.IsSelected = true;
            window.Show();
            try
            {
                var buttons = window.GetLogicalDescendants().OfType<Button>()
                    .Where(button => button.CommandParameter == driver).ToList();
                Assert.Contains(buttons, button => Equals(button.Content, "Configure") && button.IsEnabled);
                Assert.Contains(buttons, button => Equals(button.Content, "Disable") && button.IsVisible);
                Assert.Contains(buttons, button => Equals(button.Content, "Uninstall"));
            }
            finally
            {
                window.AllowClose();
                window.Close();
            }
        }

        [AvaloniaFact]
        public async Task RemoveDriverAsync_PreservesOtherDevicesAndGroups_WhenClearingSavedLayouts()
        {
            using var temp = new TempDirectory(nameof(DevicesTests));
            var token = TestContext.Current.CancellationToken;
            var store = new LocalStateStore(temp.Path);
            var layout = LegacyLayouts.Create().Layouts[0];
            var strips = layout.Strips.Select((strip, i) => strip with
            {
                DeviceId = i == 0 ? "driver-test/desk" : $"driver-test-two/{i}"
            }).ToArray();
            var grouped = layout with
            {
                Strips = strips,
                Groups = [new("mixed", strips.Select(Core.Rendering.LayoutMember.From).ToArray())]
            };
            Assert.True((await store.SaveLayoutsAsync(new(1, [grouped, grouped with { Id = "copy" }]), token)).IsSuccess);
            var startup = (await store.InitializeAsync(DateTimeOffset.UtcNow, token)).Snapshot!;
            using var coordinator = new OutputCoordinator(new PluginRuntimeGateway([]), startup.NativeSetup, startup.NativeLayouts);
            var model = MainWindowViewModel.CreatePersistent(startup, store, outputCoordinator: coordinator);
            Assert.Null(await model.LayoutEditor.RemoveDriverAsync(Driver.Id, new HashSet<string>()));
            Assert.Equal(2, model.LayoutEditor.PlacedDevices.Length);
            var reload = (await store.InitializeAsync(DateTimeOffset.UtcNow, token)).Snapshot!;
            Assert.All(reload.NativeLayouts.Layouts, saved =>
            {
                Assert.Equal(["driver-test-two/1", "driver-test-two/2"], saved.Strips.Select(strip => strip.DeviceId));
                Assert.Equal(2, Assert.Single(saved.Groups).Members.Length);
            });
        }

        [AvaloniaFact]
        public async Task RespondToRecovery_LeavesOtherRequestsPending_WhenDriverIsSecond()
        {
            using var temp = new TempDirectory(nameof(DevicesTests));
            var token = TestContext.Current.CancellationToken;
            var store = new LocalStateStore(temp.Path);
            var startup = (await store.InitializeAsync(DateTimeOffset.UtcNow, token)).Snapshot!;
            var gateway = new PluginRuntimeGateway([]);
            using var coordinator = new OutputCoordinator(gateway, startup.NativeSetup, startup.NativeLayouts);
            var initial = await coordinator.ApplyAsync(startup.Settings, startup.State, startup.Desired.Reason, token);
            var model = MainWindowViewModel.CreatePersistent(startup, store, outputCoordinator: coordinator,
                runtimeStatus: initial, pluginGateway: gateway);
            model.SetInstalledPlugins([Driver]);
            foreach (var id in new[] { "other", Driver.Id })
            {
                await coordinator.ReportAvailabilityAsync(id, false, token);
                await coordinator.ReportAvailabilityAsync(id, true, token);
            }
            Assert.True(Assert.Single(model.Device.Drivers).NeedsRecovery);
            await model.RespondToRecoveryAsync(false, Driver.Id, token);
            Assert.False(Assert.Single(model.Device.Drivers).NeedsRecovery);
            Assert.Equal("other", Assert.Single(coordinator.CurrentStatus!.Notifications).PluginId);
        }

        [AvaloniaFact]
        public async Task LightingFrameRate_SavesAndCancels_WhenEditingSettings()
        {
            var model = MainWindowViewModel.CreatePreview();
            var window = new MainWindow(model);
            window.Show();
            try
            {
                var picker = window.SettingsView.FindControl<ComboBox>("LightingFrameRatePicker")!;
                Assert.Equal(30, picker.SelectedItem);
                Assert.Equal([15, 30, 60], model.Preferences.LightingFrameRates);
                picker.SelectedIndex = 2;
                Assert.Equal(60, model.Preferences.LightingFrameRate);
                Assert.True(await model.Preferences.SaveApplicationSettingsAsync(TestContext.Current.CancellationToken));
                picker.SelectedIndex = 0;
                Assert.Equal(15, model.Preferences.LightingFrameRate);
                model.Preferences.CancelApplicationSettings();
                Assert.Equal(60, picker.SelectedItem);
            }
            finally
            {
                window.AllowClose();
                window.Close();
            }
        }

        private static async Task CheckBrightnessAsync(MainWindow window, MainWindowViewModel model, LocalStateStore store,
            string path, CancellationToken token)
        {
            window.UpdateLayout();
            var global = window.DevicesView.FindControl<Slider>("GlobalBrightnessSlider")!;
            var sliders = window.GetVisualDescendants().OfType<Slider>().Where(slider => slider != global).ToArray();
            Assert.Equal(["Desk brightness", "Second brightness"], sliders.Select(AutomationProperties.GetName));
            Assert.All(sliders.Append(global), slider => Assert.Equal(100, slider.Value));
            var status = model.RuntimeStatus!.Sequence;
            global.Value = 90;
            global.Value = 75;
            sliders[0].Value = 50;
            model.RefreshDrivers();
            window.UpdateLayout();
            Assert.Equal(50, model.Device.Drivers[0].DeviceLevels[0].Brightness);
            await model.Device.BrightnessSave.WaitAsync(TimeSpan.FromSeconds(5), token);
            Assert.Equal(status, model.RuntimeStatus.Sequence);
            var saved = (await store.InitializeAsync(DateTimeOffset.UtcNow, token)).Snapshot!.Settings.Application!.Brightness!;
            Assert.Equal(75, saved.Global);
            Assert.Equal(50, Assert.Single(saved.Devices!).Value);

            model.Preferences.LightingFrameRate = 30;
            Assert.True(await model.Preferences.SaveApplicationSettingsAsync(token));
            Assert.Equal(75, model.Settings.Application!.Brightness!.Global);
            model.Preferences.LightingFrameRate = 60;
            Assert.True(await model.Preferences.SaveApplicationSettingsAsync(token));

            await using (var locked = File.Open(Path.Combine(path, LocalStateStore.SettingsFileName),
                FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var revision = model.SettingsRevision;
                var sequence = model.RuntimeStatus.Sequence;
                var actionStatus = model.Device.DeviceActionStatus;
                global.Value = 10;
                global.Value = 75;
                await model.Device.BrightnessSave.WaitAsync(TimeSpan.FromSeconds(5), token);
                Assert.Equal(actionStatus, model.Device.DeviceActionStatus);
                Assert.Equal(revision, model.SettingsRevision);
                Assert.Equal(sequence, model.RuntimeStatus.Sequence);

                global.Value = 10;
                await model.Device.BrightnessSave.WaitAsync(TimeSpan.FromSeconds(5), token);
                Assert.Contains(LocalStateStore.SettingsFileName, model.Device.DeviceActionStatus);
                Assert.Equal(75, global.Value);
            }
        }

        [AvaloniaFact]
        public async Task ApplyNativeSetup_WritesOnlyOnClick_WhenDriverZoneIsPlaced()
        {
            using var temp = new TempDirectory(nameof(DevicesTests));
            var token = TestContext.Current.CancellationToken;
            var store = new LocalStateStore(temp.Path);
            var startup = (await store.InitializeAsync(DateTimeOffset.UtcNow, token)).Snapshot!;
            var path = Path.Combine(temp.Path, LocalStateStore.NativeSetupFileName);
            var original = await File.ReadAllTextAsync(path, token);
            var gateway = new PluginRuntimeGateway([]);
            using var coordinator = new OutputCoordinator(gateway, startup.NativeSetup, startup.NativeLayouts);
            var initial = await coordinator.ApplyAsync(startup.Settings, startup.State, startup.Desired.Reason, token);
            var model = MainWindowViewModel.CreatePersistent(startup, store, outputCoordinator: coordinator,
                runtimeStatus: initial, pluginGateway: gateway, dispatch: action => Dispatcher.UIThread.Post(action));
            model.SetInstalledPlugins([Driver]);
            var started = await PluginProcessClient.StartAsync(new PluginLaunchSpec
            {
                FileName = "dotnet", Arguments = [RepositoryPaths.FakePlugin, "--driver", Driver.Id, "--notify-driver"]
            }, Driver.Manifest!, token);
            Assert.True(started.IsSuccess, started.ErrorMessage);
            await using var client = started.Client!;
            var frame = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            client.LogReceived += (_, message) =>
            {
                if (message.StartsWith("frame ", StringComparison.Ordinal)) { frame.TrySetResult(); }
            };
            gateway.Attach([PluginRuntimeEntry.Ok(Driver.Id, client, started.Handshake!)]);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            while (model.Device.Drivers[0].Devices.Count == 0) { await Task.Delay(10, timeout.Token); }
            var summary = model.Device.Drivers[0].DeviceSummary;
            Assert.Contains("Desk (Online)", summary);
            Assert.Contains("Second (Offline)", summary);
            Assert.Contains("main (1 LED)", summary);
            model.Preferences.LightingSource = "FocusRGB Built-in";
            model.Preferences.LightingFrameRate = 60;
            Assert.True(await model.Preferences.SaveApplicationSettingsAsync(token));
            var editor = model.LayoutEditor;
            Assert.Empty(editor.PlacedDevices);
            Assert.Equal(5, editor.UnplacedDevices.Length);
            editor.AddOrEnable(editor.UnplacedDevices.Single(item => item.Label == "Desk / main"));
            Assert.Single(editor.PlacedDevices);
            Assert.Equal(Core.Rendering.CanvasGrid.Center(32), editor.Current!.Placement!.Y);
            Assert.True(editor.IsDirty);
            await model.Device.ApplyNativeSetupAsync(token);
            Assert.Equal(original, await File.ReadAllTextAsync(path, token));
            await editor.SaveAsync();
            Assert.False(editor.IsDirty);
            await frame.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            Assert.Equal(original, await File.ReadAllTextAsync(path, token));
            var window = new MainWindow(model);
            window.FindControl<TabItem>("DevicesTab")!.IsSelected = true;
            window.Show();
            try
            {
                var button = window.DevicesView.FindControl<Button>("ApplyNativeSetupButton")!;
                Assert.True(button.IsEffectivelyVisible);
                await CheckBrightnessAsync(window, model, store, temp.Path, token);
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                while (model.IsSettingsSavePending) { await Task.Delay(10, timeout.Token); }
                Assert.StartsWith("Saved", model.Device.NativeSetupStatus);
                var saved = NativeSetupJson.Load(await File.ReadAllTextAsync(path, token)).NativeSetup!;
                Assert.Equal("user-applied", saved.Origin);
                Assert.NotNull(saved.AppliedAt);
                var binding = Assert.Single(saved.Bindings!);
                Assert.Equal(Driver.Id, binding.Plugin);
                Assert.Equal("application", binding.RenderingAuthority);
                Assert.Equal(["strip"], binding.DeviceScope!.DeviceIds);
                Assert.Equal("starter", binding.Layout!.ResourceId);
                Assert.Equal("aurora", binding.Effect!.ResourceId);
                model.Preferences.LightingSource = model.Preferences.LightingSources[0];
                Assert.True(await model.Preferences.SaveApplicationSettingsAsync(token));
                Assert.Equal("fallback", coordinator.CurrentStatus!.Effective.Source);
                Assert.Empty(coordinator.CurrentStatus.Pending);
                await gateway.DetachAsync(Driver.Id);
                while (model.Device.Drivers[0].Devices.Count != 0) { await Task.Delay(10, timeout.Token); }
                Assert.False(editor.IsDirty);
                Assert.Contains(editor.PlacedDevices, item => item.Label.Contains("offline", StringComparison.Ordinal));
                model.SetInstalledPlugins([]);
                Assert.False(editor.IsDirty);
                Assert.Contains(editor.PlacedDevices, item => item.Label.Contains("offline", StringComparison.Ordinal));
                var reload = (await store.InitializeAsync(DateTimeOffset.UtcNow, token)).Snapshot!;
                Assert.Equal(60, reload.Settings.Application!.LightingFrameRate);
                Assert.Contains(reload.NativeLayouts.Layouts[0].Strips,
                    strip => strip.DeviceId == "driver-test/strip" && strip.Placement is not null);
                Assert.Null(await editor.RemoveDriverAsync(Driver.Id, new HashSet<string>()));
                var removed = (await store.InitializeAsync(DateTimeOffset.UtcNow, token)).Snapshot!;
                Assert.Empty(removed.NativeSetup.Bindings!);
                Assert.DoesNotContain(removed.NativeLayouts.Layouts[0].Strips, strip => strip.DeviceId == "driver-test/strip");
            }
            finally
            {
                window.AllowClose();
                window.Close();
            }
        }
    }
}
