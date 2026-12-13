using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using FocusRgb.App.ViewModels;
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
        public async Task Settings_DeactivatesAndRaisesStillRunningNotice_WhenBuiltInSourceIsSaved()
        {
            using var temp = new TempDirectory(nameof(LightingSourceTests));
            var token = TestContext.Current.CancellationToken;
            var store = new LocalStateStore(temp.Path);
            var startup = (await store.InitializeAsync(DateTimeOffset.UtcNow, token)).Snapshot!;
            var gateway = new Gateway();
            var sink = new InMemoryFrameSink();
            using var coordinator = new OutputCoordinator(gateway, startup.NativeSetup, startup.NativeLayouts, sink);
            var initial = await coordinator.ApplyAsync(startup.Settings, startup.State, startup.Desired.Reason, token);
            string? notice = null;
            coordinator.ExternalApplicationStillRunning += (_, item) => notice = item.PluginId;
            var model = MainWindowViewModel.CreatePersistent(startup, store, outputCoordinator: coordinator,
                runtimeStatus: initial, pluginGateway: gateway);
            model.LightingSource = "FocusRGB Built-in";
            Assert.Single(gateway.Calls);
            Assert.True(await model.SaveApplicationSettingsAsync(token));
            Assert.Equal(["apply", "release", "deactivate"], gateway.Calls);
            Assert.Equal("signalrgb", notice);
            Assert.Contains("Rendered offline", model.RuntimeStatusMessage);
            Assert.NotNull(sink.Latest);
            model.LightingSource = "External provider";
            Assert.True(await model.SaveApplicationSettingsAsync(token));
            Assert.Equal(["apply", "release", "deactivate", "apply"], gateway.Calls);
            Assert.Null(sink.Latest);
        }

        private sealed class Gateway : IPluginOutputGateway
        {
            public List<string> Calls { get; } = [];

            public IReadOnlyList<PluginCapability> GetCapabilities(string pluginId) =>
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
            var startup = (await store.InitializeAsync(DateTimeOffset.UtcNow, token)).Snapshot!;
            var original = JsonSerializer.Serialize(startup.Settings.Profiles!.Select(profile => profile.Bindings));
            var model = MainWindowViewModel.CreatePersistent(startup, store);
            var window = new MainWindow(model);
            window.Show();
            try
            {
                var source = window.FindControl<ComboBox>("LightingSourcePicker")!;
                Assert.Equal("External provider", source.SelectedItem);
                source.SelectedIndex = 1;
                Assert.False(model.IsBuiltIn);
                model.CancelApplicationSettings();
                Assert.Equal(0, source.SelectedIndex);
                source.SelectedItem = "FocusRGB Built-in";
                Assert.True(await model.SaveApplicationSettingsAsync(token));
                Assert.True(model.IsBuiltIn);
                Assert.Contains("does not control real lights", model.ProfileResourceStatus);
                var effect = window.FindControl<ComboBox>("ProfileEffectPicker")!;
                Assert.Equal(5, effect.ItemCount);
                Assert.Equal("Solid Warm White", model.ProfileEffect);
                Assert.Equal(1, window.FindControl<ComboBox>("ProfileLayoutPicker")!.ItemCount);
                effect.SelectedIndex = 3;
                Assert.Equal("Sunset Gradient", model.ProfileEffect);
                await model.SaveProfileAsync(token);
                var restart = (await store.InitializeAsync(DateTimeOffset.UtcNow, token)).Snapshot!;
                Assert.Equal("Sunset Gradient", MainWindowViewModel.CreatePersistent(restart, store).ProfileEffect);
                model.ProfileName = "Duplicate";
                await model.SaveProfileAsAsync(token);
                source.SelectedIndex = 0;
                Assert.True(await model.SaveApplicationSettingsAsync(token));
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
