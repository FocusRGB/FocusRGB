using FocusRgb.App.Plugins.Runtime;
using FocusRgb.App.ViewModels;
using FocusRgb.Core.Commands;
using FocusRgb.Core.Configuration;
using FocusRgb.Core.Coordination;
using FocusRgb.Core.Persistence;
using FocusRgb.Core.Protocol;
using FocusRgb.Core.Rendering;
using FocusRgb.TestSupport;

namespace FocusRgb.App.Tests
{
    public sealed class ProfilePersistenceViewModelTests : IDisposable
    {
        [Fact]
        public async Task ApplyNativeSetupAsync_PointsToProfiles_WhenSavedLayoutIsMissing()
        {
            var token = TestContext.Current.CancellationToken;
            var store = Store();
            var startup = await store.InitializeAsync(Start, token);
            var snapshot = startup.Snapshot!;
            snapshot.NativeLayouts.Layouts[0] = new("other", "Other", []);
            var model = MainWindowViewModel.CreatePersistent(snapshot, store);
            model.Preferences.LightingSource = "FocusRGB Built-in";
            Assert.True(await model.Preferences.SaveApplicationSettingsAsync(token));

            await model.Device.ApplyNativeSetupAsync(token);

            Assert.Equal("Choose an available built-in effect and layout in Profiles.", model.Device.NativeSetupStatus);
        }

        [Fact]
        public async Task SaveProfileAsync_PreservesMonitor_WhenSwitchingEffectsAndReopeningOffline()
        {
            var token = TestContext.Current.CancellationToken;
            var store = Store();
            var startup = await store.InitializeAsync(Start, token);
            var monitors = new MonitorList();
            var model = MainWindowViewModel.CreatePersistent(startup.Snapshot!, store, capture: monitors);
            model.Preferences.LightingSource = "FocusRGB Built-in";
            Assert.True(await model.Preferences.SaveApplicationSettingsAsync(token));
            Assert.False(model.Profile.IsScreenAmbience);
            var screen = model.Profile.ProfileEffectOptions.Single(item => item.ResourceId == "screen-ambience");
            model.Profile.SelectedProfileEffect = screen;
            Assert.True(model.Profile.IsScreenAmbience);
            Assert.Equal("Primary", model.Profile.SelectedMonitor!.DisplayLabel);
            model.Profile.SelectedMonitor = model.Profile.MonitorOptions.Single(item => item.ResourceId == "second");
            monitors.Connected = false;
            model.Profile.RefreshMonitors();
            Assert.False(model.Profile.SelectedMonitor!.IsAvailable);
            Assert.Equal("second", model.Profile.SelectedMonitor.ResourceId);
            monitors.Connected = true;
            model.Profile.RefreshMonitors();
            Assert.True(model.Profile.SelectedMonitor!.IsAvailable);
            Assert.Equal("second", model.Profile.SelectedMonitor.ResourceId);
            model.Profile.SelectedProfileEffect = model.Profile.ProfileEffectOptions[0];
            Assert.False(model.Profile.IsScreenAmbience);
            Assert.True(model.IsProfileDirty);
            await model.Profile.SaveProfileAsync(token);
            model.Profile.EditingProfile = model.Profiles.Single(item => item.Id == "movie");
            Assert.Equal("Primary", model.Profile.SelectedMonitor!.DisplayLabel);
            model.Profile.EditingProfile = model.Profiles.Single(item => item.Id == "default");
            Assert.Equal("second", model.Profile.SelectedMonitor!.ResourceId);
            model.Profile.SelectedProfileEffect = model.Profile.ProfileEffectOptions.Single(item => item.ResourceId == "screen-ambience");
            await model.Profile.SaveProfileAsync(token);

            monitors.Id = "SECOND";
            model.Profile.RefreshMonitors();
            Assert.True(model.Profile.SelectedMonitor!.IsAvailable);
            Assert.Equal("SECOND", model.Profile.SelectedMonitor.ResourceId);
            Assert.False(model.IsProfileDirty);

            model.Preferences.LightingSource = model.Preferences.LightingSources[0];
            Assert.True(await model.Preferences.SaveApplicationSettingsAsync(token));
            Assert.Null(model.Profile.SelectedProfileEffect);
            Assert.Contains("unconfigured", model.Profile.ProfileResourceStatus);
            await model.Profile.SaveProfileAsync(token);
            model.Preferences.LightingSource = model.Preferences.LightingSources[1];
            Assert.True(await model.Preferences.SaveApplicationSettingsAsync(token));
            var reopened = await CreateAsync();
            Assert.True(reopened.Profile.IsScreenAmbience);
            Assert.Equal("second", reopened.Profile.SelectedMonitor!.ResourceId);
            Assert.Contains("unavailable", reopened.Profile.SelectedMonitor.DisplayLabel);
            Assert.False(reopened.IsProfileDirty);
            reopened.Profile.SelectedMonitor = reopened.Profile.MonitorOptions[0];
            Assert.True(reopened.IsProfileDirty);
            await reopened.Profile.SaveProfileAsync(token);
            Assert.Equal("Primary", (await CreateAsync()).Profile.SelectedMonitor!.DisplayLabel);
        }

        private sealed class MonitorList : IScreenCapture
        {
            public string Id { get; set; } = "second";
            public bool Connected { get; set; } = true;
            public IReadOnlyList<ScreenMonitor> GetMonitors() => Connected ? [new(Id, "Second monitor")] : [];
            public IScreenSession Open(string? monitorId) => throw new InvalidOperationException();
        }

        private static readonly DateTimeOffset Start = new(2026, 10, 14, 12, 0, 0, TimeSpan.Zero);
        private readonly TempDirectory _tempDirectory = new(nameof(ProfilePersistenceViewModelTests));
        private string _directory => _tempDirectory.Path;

        [Fact]
        public async Task SaveProfileAsync_RestoresEditedProfileAfterRestart()
        {
            await ExternalSettings.SeedAsync(Store(), TestContext.Current.CancellationToken);
            var viewModel = await CreateAsync();
            viewModel.Profile.EditingProfile = viewModel.Profiles.Single(profile => profile.Id == "movie");
            viewModel.Profile.ProfileName = "Cinema";
            viewModel.Profile.ProfileEffect = "Cinema effect";
            viewModel.Profile.ProfileLayout = "Monitor layout";

            await viewModel.Profile.SaveProfileAsync(TestContext.Current.CancellationToken);

            var restarted = await Store().InitializeAsync(Start.AddMinutes(1), TestContext.Current.CancellationToken);
            var saved = restarted.Snapshot!.Settings.Profiles!.Single(profile => profile.Id == "movie");
            Assert.Equal("Cinema", saved.DisplayName);
            Assert.Equal("Cinema effect", saved.Bindings![0].Effect!.DisplayName);
            Assert.Equal("Monitor layout", saved.Bindings[0].Layout!.DisplayName);
        }

        [Fact]
        public async Task CreatePersistent_ReportsRecoveredFile_WhenStateWasCorrupt()
        {
            var firstRun = await Store().InitializeAsync(Start, TestContext.Current.CancellationToken);
            Assert.True(firstRun.IsSuccess);
            await File.WriteAllTextAsync(
                Path.Combine(_directory, LocalStateStore.StateFileName), "{", TestContext.Current.CancellationToken);

            var store = Store();
            var restarted = await store.InitializeAsync(Start.AddMinutes(1), TestContext.Current.CancellationToken);
            var viewModel = MainWindowViewModel.CreatePersistent(restarted.Snapshot!, store);

            Assert.Contains($"Recovered {LocalStateStore.StateFileName}", viewModel.StartupStatusMessage, StringComparison.Ordinal);
            Assert.Contains(".corrupt-", viewModel.StartupStatusMessage, StringComparison.Ordinal);
        }

        [Fact]
        public async Task SaveProfileAsAsync_CreatesPersistentProfileWithStableUniqueId()
        {
            var viewModel = await CreateAsync();
            viewModel.Profile.EditingProfile = viewModel.Profiles.Single(profile => profile.Id == "movie");
            viewModel.Profile.ProfileName = "Movie";

            await viewModel.Profile.SaveProfileAsAsync(TestContext.Current.CancellationToken);

            var restarted = await Store().InitializeAsync(Start.AddMinutes(1), TestContext.Current.CancellationToken);
            Assert.Contains(restarted.Snapshot!.Settings.Profiles!, profile => profile.Id == "movie-2");
        }

        [Fact]
        public async Task SaveProfileAsAsync_IgnoresOverlappingSave()
        {
            await ExternalSettings.SeedAsync(Store(), TestContext.Current.CancellationToken);
            var viewModel = await CreateAsync();
            viewModel.Profile.EditingProfile = viewModel.Profiles.Single(profile => profile.Id == "movie");
            viewModel.Profile.ProfileName = "Cinema Copy";

            await Task.WhenAll(
                viewModel.Profile.SaveProfileAsAsync(TestContext.Current.CancellationToken),
                viewModel.Profile.SaveProfileAsAsync(TestContext.Current.CancellationToken));

            Assert.Single(viewModel.Profiles, profile => profile.DisplayName == "Cinema Copy");
            Assert.False(viewModel.IsSettingsSavePending);
        }

        [Fact]
        public async Task CancelProfile_RestoresDraftWithoutSavingOrPreviewingWhenDisabled()
        {
            await ExternalSettings.SeedAsync(Store(), TestContext.Current.CancellationToken);
            var viewModel = await CreateAsync();
            viewModel.Profile.EditingProfile = viewModel.Profiles.Single(profile => profile.Id == "music");
            var original = viewModel.Profile.ProfileEffect;

            viewModel.Profile.ProfileEffect = "Unsaved effect";
            Assert.True(viewModel.IsProfileDirty);
            Assert.Equal(0, viewModel.Profile.ProfilePreviewRevision);

            viewModel.Profile.CancelProfile();

            Assert.Equal(original, viewModel.Profile.ProfileEffect);
            Assert.False(viewModel.IsProfileDirty);
        }

        [Fact]
        public async Task LivePreview_UpdatesOnlyPreviewRevisionUntilSave()
        {
            await ExternalSettings.SeedAsync(Store(), TestContext.Current.CancellationToken);
            var viewModel = await CreateAsync();
            viewModel.Profile.EditingProfile = viewModel.Profiles.Single(profile => profile.Id == "music");
            viewModel.Profile.ProfileLivePreview = true;

            viewModel.Profile.ProfileEffect = "Preview effect";

            Assert.True(viewModel.IsProfileDirty);
            Assert.Equal(1, viewModel.Profile.ProfilePreviewRevision);
            var restarted = await Store().InitializeAsync(Start.AddMinutes(1), TestContext.Current.CancellationToken);
            Assert.Equal("Logarithmic Visualizer",
                restarted.Snapshot!.Settings.Profiles!.Single(profile => profile.Id == "music")
                    .Bindings![0].Effect!.DisplayName);
        }

        [Fact]
        public async Task RefreshProfileResourcesAsync_SavesExactCatalogIdAndKeepsUnsupportedLayout()
        {
            await ExternalSettings.SeedAsync(Store(), TestContext.Current.CancellationToken);
            var store = Store();
            var startup = await store.InitializeAsync(Start, TestContext.Current.CancellationToken);
            Assert.True(startup.IsSuccess, startup.Error?.Message);
            var gateway = new CatalogGateway();
            using var coordinator = new OutputCoordinator(gateway, startup.Snapshot!.NativeSetup);
            var viewModel = MainWindowViewModel.CreatePersistent(
                startup.Snapshot,
                store,
                outputCoordinator: coordinator,
                pluginGateway: gateway);

            await viewModel.RefreshProfileResourcesAsync(TestContext.Current.CancellationToken);

            Assert.Equal("signalrgb-aurora", viewModel.Profile.SelectedProfileEffect!.ResourceId);
            Assert.Equal("Current provider layout", viewModel.Profile.SelectedProfileLayout!.DisplayName);
            Assert.Contains("No supported SignalRGB layout interface", viewModel.Profile.ProfileResourceStatus, StringComparison.Ordinal);
            Assert.Contains("save to pin the provider ID", viewModel.Profile.ProfileResourceStatus, StringComparison.Ordinal);
            Assert.False(viewModel.IsProfileDirty);
            await viewModel.Profile.SaveProfileAsync(TestContext.Current.CancellationToken);

            var restarted = await store.InitializeAsync(Start.AddMinutes(1), TestContext.Current.CancellationToken);
            var binding = restarted.Snapshot!.Settings.Profiles!.Single(profile => profile.Id == "default").Bindings![0];
            Assert.Equal("signalrgb-aurora", binding.Effect!.ResourceId);
            Assert.Null(binding.Layout);
        }

        [Fact]
        public async Task RefreshProfileResourcesAsync_DoesNotOverwriteSelectionMadeDuringRefresh()
        {
            await ExternalSettings.SeedAsync(Store(), TestContext.Current.CancellationToken);
            var store = Store();
            var startup = await store.InitializeAsync(Start, TestContext.Current.CancellationToken);
            Assert.True(startup.IsSuccess, startup.Error?.Message);
            var gateway = new CatalogGateway();
            var viewModel = MainWindowViewModel.CreatePersistent(
                startup.Snapshot!, store, pluginGateway: gateway);
            await viewModel.RefreshProfileResourcesAsync(TestContext.Current.CancellationToken);
            gateway.PauseCatalog = true;

            var refresh = viewModel.RefreshProfileResourcesAsync(TestContext.Current.CancellationToken);
            await gateway.CatalogStarted.Task.WaitAsync(TestContext.Current.CancellationToken);
            viewModel.Profile.SelectedProfileEffect = viewModel.Profile.ProfileEffectOptions.Single(item => item.ResourceId == "signalrgb-rainbow");
            gateway.ContinueCatalog.SetResult();
            await refresh;

            Assert.Equal("signalrgb-rainbow", viewModel.Profile.SelectedProfileEffect!.ResourceId);
            Assert.True(viewModel.IsProfileDirty);
        }

        [Fact]
        public async Task RefreshProfileResourcesAsync_ReportsCatalogFailureWithoutThrowing()
        {
            await ExternalSettings.SeedAsync(Store(), TestContext.Current.CancellationToken);
            var store = Store();
            var startup = await store.InitializeAsync(Start, TestContext.Current.CancellationToken);
            Assert.True(startup.IsSuccess, startup.Error?.Message);
            var viewModel = MainWindowViewModel.CreatePersistent(
                startup.Snapshot!, store, pluginGateway: new CatalogGateway { CatalogException = new IOException("locked") });

            await viewModel.RefreshProfileResourcesAsync(TestContext.Current.CancellationToken);

            Assert.Contains("could not be refreshed", viewModel.Profile.ProfileResourceStatus, StringComparison.Ordinal);
        }

        [Fact]
        public async Task CreatePersistent_ShowsSavedResourcesAsUnavailableWhenPluginIsAbsent()
        {
            await ExternalSettings.SeedAsync(Store(), TestContext.Current.CancellationToken);
            var store = Store();
            var startup = await store.InitializeAsync(Start, TestContext.Current.CancellationToken);
            Assert.True(startup.IsSuccess, startup.Error?.Message);

            var viewModel = MainWindowViewModel.CreatePersistent(
                startup.Snapshot!, store, pluginGateway: new CatalogGateway { IsRunning = false });

            Assert.False(viewModel.Profile.SelectedProfileEffect!.IsAvailable);
            Assert.Contains("unavailable", viewModel.Profile.ProfileResourceStatus, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public async Task SaveProfileAsync_RejectsFallbackCycleWithConfigurationPath()
        {
            await ExternalSettings.SeedAsync(Store(), TestContext.Current.CancellationToken);
            var viewModel = await CreateAsync();
            viewModel.Profile.EditingProfile = viewModel.Profiles.Single(profile => profile.Id == "programming");
            viewModel.Profile.ProfileFallbackKind = "profile";
            viewModel.Profile.ProfileFallbackProfile = viewModel.Profiles.Single(profile => profile.Id == "movie");
            await viewModel.Profile.SaveProfileAsync(TestContext.Current.CancellationToken);

            viewModel.Profile.EditingProfile = viewModel.Profiles.Single(profile => profile.Id == "movie");
            viewModel.Profile.ProfileFallbackKind = "profile";
            viewModel.Profile.ProfileFallbackProfile = viewModel.Profiles.Single(profile => profile.Id == "programming");
            await viewModel.Profile.SaveProfileAsync(TestContext.Current.CancellationToken);

            Assert.Contains("profiles[", viewModel.Profile.ProfileEditorStatus, StringComparison.Ordinal);
            Assert.Contains("fallback", viewModel.Profile.ProfileEditorStatus, StringComparison.Ordinal);
        }

        [Fact]
        public async Task RemoveProfileAsync_RejectsMappedAndFallbackReferencedProfiles()
        {
            await ExternalSettings.SeedAsync(Store(), TestContext.Current.CancellationToken);
            var viewModel = await CreateAsync();
            viewModel.Profile.EditingProfile = viewModel.Profiles.Single(profile => profile.Id == "programming");
            await viewModel.Profile.RemoveProfileAsync(TestContext.Current.CancellationToken);
            Assert.StartsWith("rules:", viewModel.Profile.ProfileEditorStatus, StringComparison.Ordinal);

            viewModel.Profile.EditingProfile = viewModel.Profiles.Single(profile => profile.Id == "default");
            await viewModel.Profile.RemoveProfileAsync(TestContext.Current.CancellationToken);
            Assert.Contains("protected", viewModel.Profile.ProfileEditorStatus, StringComparison.OrdinalIgnoreCase);

            viewModel.Profile.EditingProfile = viewModel.Profiles.Single(profile => profile.Id == "movie");
            viewModel.Profile.ProfileName = "Fallback only";
            await viewModel.Profile.SaveProfileAsAsync(TestContext.Current.CancellationToken);
            var fallbackOnly = viewModel.Profile.EditingProfile!;

            viewModel.Profile.EditingProfile = viewModel.Profiles.Single(profile => profile.Id == "default");
            viewModel.Profile.ProfileFallbackKind = "profile";
            viewModel.Profile.ProfileFallbackProfile = fallbackOnly;
            await viewModel.Profile.SaveProfileAsync(TestContext.Current.CancellationToken);

            viewModel.Profile.EditingProfile = fallbackOnly;
            await viewModel.Profile.RemoveProfileAsync(TestContext.Current.CancellationToken);
            Assert.Contains("fallback", viewModel.Profile.ProfileEditorStatus, StringComparison.Ordinal);
        }

        [Fact]
        public async Task RemoveProfileAsync_RejectsReferenceRemovedOnlyFromMappingDraft()
        {
            var viewModel = await CreateAsync();
            var programming = viewModel.Profiles.Single(profile => profile.Id == "programming");
            var mapping = viewModel.MappingEditor.Mappings.Single(item => item.SelectedProfile.Id == programming.Id);
            viewModel.MappingEditor.Remove(mapping);
            viewModel.Profile.EditingProfile = programming;

            await viewModel.Profile.RemoveProfileAsync(TestContext.Current.CancellationToken);
            viewModel.MappingEditor.Cancel();

            Assert.Contains(programming, viewModel.Profiles);
            Assert.Contains("rules", viewModel.Profile.ProfileEditorStatus, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(viewModel.MappingEditor.Mappings, item => item.SelectedProfile.Id == programming.Id);
        }

        [Fact]
        public async Task RemoveProfileAsync_ReassignsPersistedSelectionToDefault()
        {
            var viewModel = await CreateAsync();
            viewModel.Profile.EditingProfile = viewModel.Profiles.Single(profile => profile.Id == "movie");
            viewModel.Profile.ProfileName = "Temporary";
            await viewModel.Profile.SaveProfileAsAsync(TestContext.Current.CancellationToken);
            var temporaryId = viewModel.Profile.EditingProfile!.Id;

            var store = Store();
            var snapshot = await store.InitializeAsync(Start.AddMinutes(1), TestContext.Current.CancellationToken);
            var stateSave = await store.SaveStateAsync(new SelectionStateDocument
            {
                SchemaVersion = 1,
                Mode = "manual",
                ManualProfile = temporaryId,
                LastSelectedProfile = temporaryId,
                UpdatedAt = Start.AddMinutes(1)
            }, snapshot.Snapshot!.Settings, TestContext.Current.CancellationToken);
            Assert.True(stateSave.IsSuccess, stateSave.Error?.Message);

            var restored = await store.InitializeAsync(Start.AddMinutes(2), TestContext.Current.CancellationToken);
            viewModel = MainWindowViewModel.CreatePersistent(restored.Snapshot!, store);
            viewModel.Profile.EditingProfile = viewModel.Profiles.Single(profile => profile.Id == temporaryId);
            await viewModel.Profile.RemoveProfileAsync(TestContext.Current.CancellationToken);

            var restarted = await store.InitializeAsync(Start.AddMinutes(3), TestContext.Current.CancellationToken);
            Assert.DoesNotContain(restarted.Snapshot!.Settings.Profiles!, profile => profile.Id == temporaryId);
            Assert.Equal("default", restarted.Snapshot.State.ManualProfile);
            Assert.Equal("default", restarted.Snapshot.State.LastSelectedProfile);
        }

        [Fact]
        public async Task RemoveProfileAsync_LeavesValidFiles_WhenSettingsWriteFailsAfterStateWrite()
        {
            var viewModel = await CreateAsync();
            viewModel.Profile.EditingProfile = viewModel.Profiles.Single(profile => profile.Id == "movie");
            viewModel.Profile.ProfileName = "Temporary";
            await viewModel.Profile.SaveProfileAsAsync(TestContext.Current.CancellationToken);
            var temporaryId = viewModel.Profile.EditingProfile!.Id;
            var store = Store();
            var snapshot = await store.InitializeAsync(Start.AddMinutes(1), TestContext.Current.CancellationToken);
            Assert.True((await store.SaveStateAsync(new SelectionStateDocument
            {
                SchemaVersion = 1,
                Mode = "manual",
                ManualProfile = temporaryId,
                LastSelectedProfile = temporaryId,
                UpdatedAt = Start.AddMinutes(1)
            }, snapshot.Snapshot!.Settings, TestContext.Current.CancellationToken)).IsSuccess);
            var restored = await store.InitializeAsync(Start.AddMinutes(2), TestContext.Current.CancellationToken);
            viewModel = MainWindowViewModel.CreatePersistent(restored.Snapshot!, store);
            viewModel.Profile.EditingProfile = viewModel.Profiles.Single(profile => profile.Id == temporaryId);

            await using (var locked = new FileStream(
                Path.Combine(_directory, LocalStateStore.SettingsFileName),
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read))
                await viewModel.Profile.RemoveProfileAsync(TestContext.Current.CancellationToken);

            var restarted = await store.InitializeAsync(Start.AddMinutes(3), TestContext.Current.CancellationToken);
            Assert.True(restarted.IsSuccess, restarted.Error?.Message);
            Assert.Contains(restarted.Snapshot!.Settings.Profiles!, profile => profile.Id == temporaryId);
            Assert.Equal(temporaryId, restarted.Snapshot.State.ManualProfile);
            Assert.Contains(LocalStateStore.SettingsFileName, viewModel.Profile.ProfileEditorStatus, StringComparison.Ordinal);
        }

        [Fact]
        public async Task SelectProfileAsync_RestoresLastManualProfileAfterRestart()
        {
            var viewModel = await CreateAsync();
            var movie = viewModel.Profiles.Single(profile => profile.Id == "movie");

            await viewModel.SelectProfileAsync(movie, TestContext.Current.CancellationToken);

            var restarted = await Store().InitializeAsync(Start.AddMinutes(1), TestContext.Current.CancellationToken);
            var restored = MainWindowViewModel.CreatePersistent(restarted.Snapshot!, Store());
            Assert.True(restored.IsManual);
            Assert.Equal("movie", restored.SelectedProfile.Id);
            Assert.Contains("restored", restored.SelectionReason, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("not applied", restored.AppliedProfileName, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public async Task SelectProfileAsync_ReportsStorageFailureAndRemainsResponsive()
        {
            var viewModel = await CreateAsync();
            var statePath = Path.Combine(_directory, LocalStateStore.StateFileName);
            await using var lockedState = new FileStream(
                statePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.None,
                bufferSize: 1,
                useAsync: true);

            await viewModel.SelectProfileAsync(
                viewModel.Profiles.Single(profile => profile.Id == "movie"),
                TestContext.Current.CancellationToken);

            Assert.Equal("default", viewModel.SelectedProfile.Id);
            Assert.False(viewModel.IsRuntimeCommandPending);
            Assert.Contains(LocalStateStore.StateFileName, viewModel.RuntimeStatusMessage, StringComparison.Ordinal);
        }

        [Fact]
        public async Task SelectProfileAsync_DoesNotOverwriteNewerPushedStatus()
        {
            var store = Store();
            var startup = await store.InitializeAsync(Start, TestContext.Current.CancellationToken);
            Assert.True(startup.IsSuccess, startup.Error?.Message);
            using var coordinator = new OutputCoordinator(
                new PluginRuntimeGateway([]), startup.Snapshot!.NativeSetup);
            var viewModel = MainWindowViewModel.CreatePersistent(startup.Snapshot, store, outputCoordinator: coordinator);
            var pushedNewerStatus = false;
            coordinator.StatusChanged += (_, status) =>
            {
                if (pushedNewerStatus) return;
                pushedNewerStatus = true;
                coordinator.ApplyAsync(
                    startup.Snapshot.Settings,
                    startup.Snapshot.State,
                    startup.Snapshot.Desired.Reason,
                    TestContext.Current.CancellationToken).GetAwaiter().GetResult();
            };

            await viewModel.SelectProfileAsync(
                viewModel.Profiles.Single(profile => profile.Id == "movie"),
                TestContext.Current.CancellationToken);

            Assert.Equal("default", viewModel.SelectedProfile.Id);
        }

        [Fact]
        public async Task SaveRuntimeStateAsync_ReportsFailureAndCanRetry()
        {
            var viewModel = await CreateAsync();
            var statePath = Path.Combine(_directory, LocalStateStore.StateFileName);
            bool failed;
            await using (var lockedState = new FileStream(
                statePath, FileMode.Open, FileAccess.Read, FileShare.None, bufferSize: 1, useAsync: true))
            {
                failed = await viewModel.SaveRuntimeStateAsync(TestContext.Current.CancellationToken);
            }

            var retried = await viewModel.SaveRuntimeStateAsync(TestContext.Current.CancellationToken);

            Assert.False(failed);
            Assert.True(retried);
            Assert.Contains("quit safely", viewModel.RuntimeStatusMessage, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public async Task SaveRuntimeStateAsync_DelayedSnapshotDoesNotOverwriteSafeQuitMessage()
        {
            var store = Store();
            var startup = await store.InitializeAsync(Start, TestContext.Current.CancellationToken);
            var service = new ApplicationStateService(
                startup.Snapshot!.Settings,
                startup.Snapshot.State,
                startup.Snapshot.Desired.Reason,
                store);
            var notifications = new List<Action>();
            var viewModel = MainWindowViewModel.CreatePersistent(
                startup.Snapshot,
                store,
                applicationState: service,
                dispatch: notifications.Add);

            Assert.True(await viewModel.SaveRuntimeStateAsync(TestContext.Current.CancellationToken));
            Assert.Single(notifications)();

            Assert.Contains("quit safely", viewModel.RuntimeStatusMessage, StringComparison.OrdinalIgnoreCase);
        }

        private async Task<MainWindowViewModel> CreateAsync()
        {
            var store = Store();
            var startup = await store.InitializeAsync(Start, TestContext.Current.CancellationToken);
            Assert.True(startup.IsSuccess, startup.Error?.Message);
            return MainWindowViewModel.CreatePersistent(startup.Snapshot!, store);
        }

        private LocalStateStore Store() => new(_directory);

        public void Dispose()
        {
            _tempDirectory.Dispose();
        }

        private sealed class CatalogGateway : IPluginOutputGateway
        {
            public bool IsRunning { get; init; } = true;
            public Exception? CatalogException { get; init; }
            public bool PauseCatalog { get; set; }
            public TaskCompletionSource CatalogStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public TaskCompletionSource ContinueCatalog { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public IReadOnlyList<PluginCapability>? GetCapabilities(string pluginId) =>
                IsRunning ?
            [
                new PluginCapability { Id = "provider.effect.catalog", Support = "supported" },
                new PluginCapability { Id = "provider.effect.select", Support = "unverified" },
                new PluginCapability
                {
                    Id = "provider.layout.catalog",
                    Support = "unsupported",
                    Reason = new PluginReason
                    {
                        Code = "capability-unsupported",
                        Message = "No supported SignalRGB layout interface is available."
                    }
                },
                new PluginCapability
                {
                    Id = "provider.layout.select",
                    Support = "unsupported",
                    Reason = new PluginReason
                    {
                        Code = "capability-unsupported",
                        Message = "No supported SignalRGB layout interface is available."
                    }
                }
            ] : null;

            public async Task<PluginGatewayResult<PluginCatalogResult>> ListCatalogAsync(
                string pluginId,
                string kind,
                CancellationToken cancellationToken = default)
            {
                if (CatalogException is not null) throw CatalogException;
                if (PauseCatalog)
                {
                    CatalogStarted.TrySetResult();
                    await ContinueCatalog.Task.WaitAsync(cancellationToken);
                }
                return new PluginGatewayResult<PluginCatalogResult>(new PluginCatalogResult
                    {
                        Support = "supported",
                        Items =
                        [
                            new PluginCatalogItem
                            {
                                ResourceId = "signalrgb-aurora",
                                DisplayName = "Aurora",
                                Available = true
                            },
                            new PluginCatalogItem
                            {
                                ResourceId = "signalrgb-rainbow",
                                DisplayName = "Rainbow",
                                Available = true
                            }
                        ]
                    });
            }

            public Task<PluginGatewayResult<BindingApplyResult>> ApplyBindingAsync(
                string pluginId,
                BindingApplyParameters parameters,
                CancellationToken cancellationToken = default) => Task.FromResult(
                    new PluginGatewayResult<BindingApplyResult>(new BindingApplyResult
                    {
                        Outcome = "unverified",
                        Actual = new PluginSelection { Effect = parameters.Effect, Layout = parameters.Layout }
                    }));

            public Task<PluginGatewayResult<BindingReleaseResult>> ReleaseBindingAsync(
                string pluginId,
                BindingReleaseParameters parameters,
                CancellationToken cancellationToken = default) => Task.FromResult(
                    new PluginGatewayResult<BindingReleaseResult>(new BindingReleaseResult
                    {
                        Outcome = "nothing-to-release"
                    }));
        }
    }
}
