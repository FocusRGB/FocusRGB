using FocusRgb.App.Views;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using FocusRgb.App.ViewModels;
using FocusRgb.Core.Configuration;
using FocusRgb.Core.Coordination;
using FocusRgb.Core.Protocol;
using FocusRgb.Core.Rendering;
using FocusRgb.Core.Persistence;
using FocusRgb.TestSupport;

namespace FocusRgb.App.HeadlessTests
{
    public sealed class LightingSourceTests
    {
        [AvaloniaFact]
        public void LightingSource_TracksSelectedProviderWithoutChangingDraft_WhenProfileChanges()
        {
            var settings = TestSupport.ExternalSettings.Create();
            var profile = settings.Profiles![1];
            profile.Bindings![0] = new BindingSettings
            {
                Id = "main",
                Plugin = "other-output",
                RenderingAuthority = "provider",
                DeviceScope = profile.Bindings[0].DeviceScope,
                Effect = profile.Bindings[0].Effect
            };
            var model = MainWindowViewModel.CreatePreview(settings);
            var window = new MainWindow(model);
            window.Show();
            try
            {
                var source = window.SettingsView.FindControl<ComboBox>("LightingSourcePicker")!;
                model.SelectedProfile = model.Profiles[1];
                Assert.Equal("other-output", source.SelectedItem);
                Assert.False(model.IsApplicationSettingsDirty);
                source.SelectedIndex = 1;
                model.SelectedProfile = model.Profiles[0];
                Assert.Equal("FocusRGB Built-in", source.SelectedItem);
                Assert.True(model.IsApplicationSettingsDirty);
                model.Preferences.CancelApplicationSettings();
                Assert.Equal("SignalRGB", source.SelectedItem);
            }
            finally
            {
                window.AllowClose();
                window.Close();
            }
        }

        [AvaloniaFact]
        public async Task Settings_DeactivatesAndRaisesStillRunningNotice_WhenBuiltInSourceIsSaved()
        {
            using var temp = new TempDirectory(nameof(LightingSourceTests));
            var token = TestContext.Current.CancellationToken;
            var store = new LocalStateStore(temp.Path);
            await ExternalSettings.SeedAsync(store, token);
            var startup = (await store.InitializeAsync(DateTimeOffset.UtcNow, token)).Snapshot!;
            var gateway = new Gateway();
            var sink = new InMemoryFrameSink();
            using var coordinator = new OutputCoordinator(gateway, startup.NativeSetup, startup.NativeLayouts, sink);
            var initial = await coordinator.ApplyAsync(startup.Settings, startup.State, startup.Desired.Reason, token);
            string? notice = null;
            coordinator.ExternalApplicationStillRunning += (_, item) => notice = item.PluginId;
            var model = MainWindowViewModel.CreatePersistent(startup, store, outputCoordinator: coordinator,
                runtimeStatus: initial, pluginGateway: gateway);
            model.Preferences.LightingSource = "FocusRGB Built-in";
            Assert.Single(gateway.Calls);
            Assert.True(await model.Preferences.SaveApplicationSettingsAsync(token));
            Assert.Equal(["apply", "release", "deactivate"], gateway.Calls);
            Assert.Equal("signalrgb", notice);
            Assert.Contains("No frame rendered", model.RuntimeStatusMessage);
            Assert.Null(sink.Latest);
            model.Preferences.LightingSource = "SignalRGB";
            Assert.True(await model.Preferences.SaveApplicationSettingsAsync(token));
            Assert.Equal(["apply", "release", "deactivate", "apply"], gateway.Calls);
            Assert.Null(sink.Latest);
        }

        [AvaloniaFact]
        public async Task SaveLayouts_RefreshesOnlyBuiltInOutput_WhenEditingActiveLayout()
        {
            using var temp = new TempDirectory(nameof(LightingSourceTests));
            var token = TestContext.Current.CancellationToken;
            var store = new LocalStateStore(temp.Path);
            await ExternalSettings.SeedAsync(store, token);
            Assert.True((await store.SaveLayoutsAsync(LegacyLayouts.Create(), token)).IsSuccess);
            var startup = (await store.InitializeAsync(DateTimeOffset.UtcNow, token)).Snapshot!;
            var gateway = new Gateway();
            var sink = new InMemoryFrameSink();
            using var coordinator = new OutputCoordinator(gateway, startup.NativeSetup, startup.NativeLayouts, sink);
            var initial = await coordinator.ApplyAsync(startup.Settings, startup.State, startup.Desired.Reason, token);
            var model = MainWindowViewModel.CreatePersistent(startup, store, outputCoordinator: coordinator,
                runtimeStatus: initial, pluginGateway: gateway);
            var editor = model.LayoutEditor;
            editor.Index = 1;
            editor.ToggleEnabled();
            await editor.SaveAsync();
            Assert.Single(gateway.Calls);
            Assert.Null(sink.Latest);
            model.Preferences.LightingSource = "FocusRGB Built-in";
            Assert.True(await model.Preferences.SaveApplicationSettingsAsync(token));
            Assert.Equal(46, sink.Latest!.Samples.Length);
            editor.Index = 2;
            editor.ToggleEnabled();
            Assert.Equal(46, sink.Latest.Samples.Length);
            Assert.Equal(30, editor.Frame!.Samples.Length);
            await editor.SaveAsync();
            Assert.Equal(30, sink.Latest.Samples.Length);
            Assert.Equal(["apply", "release", "deactivate"], gateway.Calls);
        }

        [AvaloniaFact]
        public async Task LightingSource_RestoresSavedScenesImmediately_WhenExternalIsConfiguredAfterFirstRun()
        {
            using var temp = new TempDirectory(nameof(LightingSourceTests));
            var token = TestContext.Current.CancellationToken;
            var store = new LocalStateStore(temp.Path);
            var settings = SettingsJson.LoadDefaults().Settings!;
            settings.Plugins!.Enabled!.AddRange(["discovery", "test-output"]);
            Assert.True((await store.SaveSettingsAsync(settings, token)).IsSuccess);
            var layout = LegacyLayouts.Create().Layouts[0];
            Assert.True((await store.SaveLayoutsAsync(new(1, [layout,
                layout with { Id = "desk", Name = "Desk", Strips = [layout.Strips[2]] }]), token)).IsSuccess);
            var startup = (await store.InitializeAsync(DateTimeOffset.UtcNow, token)).Snapshot!;
            var gateway = new Gateway();
            var sink = new InMemoryFrameSink();
            using var coordinator = new OutputCoordinator(gateway, startup.NativeSetup, startup.NativeLayouts, sink);
            var model = MainWindowViewModel.CreatePersistent(startup, store, outputCoordinator: coordinator, pluginGateway: gateway);
            model.Profile.SelectedProfileLayout = model.Profile.ProfileLayoutOptions.Single(item => item.ResourceId == "desk");
            await model.Profile.SaveProfileAsync(token);
            model.Preferences.LightingSource = model.Preferences.LightingSources[0];
            Assert.True(await model.Preferences.SaveApplicationSettingsAsync(token));
            Assert.Null(model.Profile.SelectedProfileEffect);
            Assert.False(model.IsProfileDirty);
            Assert.Equal("fallback", coordinator.CurrentStatus!.Effective.Source);
            Assert.Equal("native-output-unavailable", Assert.Single(coordinator.CurrentStatus.Pending).ReasonCode);
            Assert.Empty(gateway.Calls);
            model.Profile.SelectedProfileEffect = Assert.Single(model.Profile.ProfileEffectOptions);
            model.Profile.CancelProfile();
            Assert.Null(model.Profile.SelectedProfileEffect);
            model.Profile.SelectedProfileEffect = Assert.Single(model.Profile.ProfileEffectOptions);
            Assert.Empty(gateway.Calls);
            await model.Profile.SaveProfileAsync(token);
            Assert.Contains("apply", gateway.Calls);
            model.Profile.EditingProfile = model.Profiles.Single(item => item.Id == "movie");
            Assert.Null(model.Profile.SelectedProfileEffect);
            model.Preferences.LightingSource = model.Preferences.LightingSources[1];
            Assert.True(await model.Preferences.SaveApplicationSettingsAsync(token));
            Assert.True(model.Profile.IsScreenAmbience);
            Assert.Equal(16, sink.Latest!.Samples.Length);
            var saved = (await store.InitializeAsync(DateTimeOffset.UtcNow, token)).Snapshot!.Settings;
            Assert.Equal(new BuiltInSelection("aurora", "desk"), saved.Profiles![0].BuiltIn);
            Assert.Equal("test-output", Assert.Single(saved.Profiles[0].Bindings!).Plugin);
            Assert.Empty(saved.Profiles[2].Bindings!);
            Assert.Equal("screen-ambience", saved.Profiles[2].BuiltIn!.EffectId);
        }

        private sealed class Gateway : IPluginOutputGateway
        {
            public List<string> Calls { get; } = [];

            public IReadOnlyList<PluginCapability> GetCapabilities(string pluginId) => pluginId == "discovery" ? [] :
            [
                new() { Id = "provider.effect.catalog", Support = "supported" },
                new() { Id = "provider.effect.select", Support = "supported" }
            ];

            public Task<PluginGatewayResult<PluginCatalogResult>> ListCatalogAsync(
                string pluginId, string kind, CancellationToken cancellationToken = default) =>
                Task.FromResult(new PluginGatewayResult<PluginCatalogResult>(new PluginCatalogResult
                {
                    Support = "supported",
                    Items = [new() { DisplayName = "Aurora", ResourceId = "aurora", Available = true }]
                }));

            public Task<PluginGatewayResult<BindingApplyResult>> ApplyBindingAsync(
                string pluginId, BindingApplyParameters parameters, CancellationToken cancellationToken = default)
            {
                Calls.Add("apply");
                return Task.FromResult(new PluginGatewayResult<BindingApplyResult>(new BindingApplyResult { Outcome = "applied" }));
            }

            public Task<PluginGatewayResult<BindingReleaseResult>> ReleaseBindingAsync(
                string pluginId, BindingReleaseParameters parameters, CancellationToken cancellationToken = default)
            {
                Calls.Add("release");
                return Task.FromResult(new PluginGatewayResult<BindingReleaseResult>(new BindingReleaseResult { Outcome = "released" }));
            }

            public Task<PluginDeactivateResult?> DeactivateAsync(string pluginId, CancellationToken cancellationToken = default)
            {
                Calls.Add("deactivate");
                return Task.FromResult<PluginDeactivateResult?>(new() { Outcome = "still-running" });
            }
        }

        [AvaloniaFact]
        public async Task Settings_RestoresProviderBindings_WhenBuiltInProfilesAreEditedWithoutPlugins()
        {
            using var temp = new TempDirectory(nameof(LightingSourceTests));
            var token = TestContext.Current.CancellationToken;
            var store = new LocalStateStore(temp.Path);
            await ExternalSettings.SeedAsync(store, token);
            var startup = (await store.InitializeAsync(DateTimeOffset.UtcNow, token)).Snapshot!;
            var original = JsonSerializer.Serialize(startup.Settings.Profiles!.Select(profile => profile.Bindings));
            var model = MainWindowViewModel.CreatePersistent(startup, store);
            var window = new MainWindow(model);
            window.Show();
            try
            {
                var source = window.SettingsView.FindControl<ComboBox>("LightingSourcePicker")!;
                Assert.Equal("SignalRGB", source.SelectedItem);
                source.SelectedIndex = 1;
                Assert.False(model.IsBuiltIn);
                model.Preferences.CancelApplicationSettings();
                Assert.Equal(0, source.SelectedIndex);
                source.SelectedItem = "FocusRGB Built-in";
                Assert.True(await model.Preferences.SaveApplicationSettingsAsync(token));
                Assert.True(model.IsBuiltIn);
                Assert.Contains("selected layout", model.Profile.ProfileResourceStatus);
                var effect = window.ProfilesView.FindControl<ComboBox>("ProfileEffectPicker")!;
                Assert.Equal(7, effect.ItemCount);
                Assert.Equal("Solid Warm White", model.Profile.ProfileEffect);
                Assert.Equal(1, window.ProfilesView.FindControl<ComboBox>("ProfileLayoutPicker")!.ItemCount);
                var monitorRow = window.ProfilesView.FindControl<Grid>("MonitorRow")!;
                Assert.False(monitorRow.IsVisible);
                effect.SelectedIndex = 6;
                Assert.Equal("Screen Ambience", model.Profile.ProfileEffect);
                Assert.True(monitorRow.IsVisible);
                effect.SelectedIndex = 3;
                Assert.False(monitorRow.IsVisible);
                Assert.Equal("Sunset Gradient", model.Profile.ProfileEffect);
                await model.Profile.SaveProfileAsync(token);
                var restart = (await store.InitializeAsync(DateTimeOffset.UtcNow, token)).Snapshot!;
                Assert.Equal("Sunset Gradient", MainWindowViewModel.CreatePersistent(restart, store).Profile.ProfileEffect);
                model.Profile.ProfileName = "Duplicate";
                await model.Profile.SaveProfileAsAsync(token);
                source.SelectedIndex = 0;
                Assert.True(await model.Preferences.SaveApplicationSettingsAsync(token));
                var saved = (await store.InitializeAsync(DateTimeOffset.UtcNow, token)).Snapshot!.Settings;
                Assert.Equal(8, saved.SchemaVersion);
                Assert.Equal("external", saved.Application!.LightingSource);
                var profiles = saved.Profiles!;
                Assert.Equal(original, JsonSerializer.Serialize(profiles.SkipLast(1).Select(profile => profile.Bindings)));
                Assert.Equal(JsonSerializer.Serialize(profiles[0].Bindings), JsonSerializer.Serialize(profiles[^1].Bindings));
                Assert.Equal("sunset", profiles[^1].BuiltIn!.EffectId);
            }
            finally
            {
                window.AllowClose();
                window.Close();
            }
        }
    }
}
