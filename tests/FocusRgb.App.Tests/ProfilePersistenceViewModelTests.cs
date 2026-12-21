using FocusRgb.App.Plugins;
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
        public async Task SaveProfileAsync_PreservesMonitor_WhenSwitchingEffectsAndReopeningOffline()
        {
            var token = TestContext.Current.CancellationToken;
            var store = Store();
            var startup = await store.InitializeAsync(Start, token);
            var monitors = new MonitorList();
            var model = MainWindowViewModel.CreatePersistent(startup.Snapshot!, store, capture: monitors);
            model.LightingSource = "FocusRGB Built-in";
            Assert.True(await model.SaveApplicationSettingsAsync(token));
            Assert.False(model.IsScreenAmbience);
            var screen = model.ProfileEffectOptions.Single(item => item.ResourceId == "screen-ambience");
            model.SelectedProfileEffect = screen;
            Assert.True(model.IsScreenAmbience);
            Assert.Equal("Primary", model.SelectedMonitor!.DisplayLabel);
            model.SelectedMonitor = model.MonitorOptions.Single(item => item.ResourceId == "second");
            monitors.Connected = false;
            model.RefreshMonitors();
            Assert.False(model.SelectedMonitor!.IsAvailable);
            Assert.Equal("second", model.SelectedMonitor.ResourceId);
            monitors.Connected = true;
            model.RefreshMonitors();
            Assert.True(model.SelectedMonitor!.IsAvailable);
            Assert.Equal("second", model.SelectedMonitor.ResourceId);
            model.SelectedProfileEffect = model.ProfileEffectOptions[0];
            Assert.False(model.IsScreenAmbience);
            Assert.True(model.IsProfileDirty);
            await model.SaveProfileAsync(token);
            model.EditingProfile = model.Profiles.Single(item => item.Id == "movie");
            Assert.Equal("Primary", model.SelectedMonitor!.DisplayLabel);
            model.EditingProfile = model.Profiles.Single(item => item.Id == "default");
            Assert.Equal("second", model.SelectedMonitor!.ResourceId);
            model.SelectedProfileEffect = model.ProfileEffectOptions.Single(item => item.ResourceId == "screen-ambience");
            await model.SaveProfileAsync(token);

            monitors.Id = "SECOND";
            model.RefreshMonitors();
            Assert.True(model.SelectedMonitor!.IsAvailable);
            Assert.Equal("SECOND", model.SelectedMonitor.ResourceId);
            Assert.False(model.IsProfileDirty);

            model.LightingSource = model.LightingSources[0];
            Assert.True(await model.SaveApplicationSettingsAsync(token));
            Assert.Null(model.SelectedProfileEffect);
            Assert.Contains("unconfigured", model.ProfileResourceStatus);
            await model.SaveProfileAsync(token);
            model.LightingSource = model.LightingSources[1];
            Assert.True(await model.SaveApplicationSettingsAsync(token));
            var reopened = await CreateAsync();
            Assert.True(reopened.IsScreenAmbience);
            Assert.Equal("second", reopened.SelectedMonitor!.ResourceId);
            Assert.Contains("unavailable", reopened.SelectedMonitor.DisplayLabel);
            Assert.False(reopened.IsProfileDirty);
            reopened.SelectedMonitor = reopened.MonitorOptions[0];
            Assert.True(reopened.IsProfileDirty);
            await reopened.SaveProfileAsync(token);
            Assert.Equal("Primary", (await CreateAsync()).SelectedMonitor!.DisplayLabel);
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
            viewModel.EditingProfile = viewModel.Profiles.Single(profile => profile.Id == "movie");
            viewModel.ProfileName = "Cinema";
            viewModel.ProfileEffect = "Cinema effect";
            viewModel.ProfileLayout = "Monitor layout";

            await viewModel.SaveProfileAsync(TestContext.Current.CancellationToken);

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
            viewModel.EditingProfile = viewModel.Profiles.Single(profile => profile.Id == "movie");
            viewModel.ProfileName = "Movie";

            await viewModel.SaveProfileAsAsync(TestContext.Current.CancellationToken);

            var restarted = await Store().InitializeAsync(Start.AddMinutes(1), TestContext.Current.CancellationToken);
            Assert.Contains(restarted.Snapshot!.Settings.Profiles!, profile => profile.Id == "movie-2");
        }

        [Fact]
        public async Task SaveProfileAsAsync_IgnoresOverlappingSave()
        {
            await ExternalSettings.SeedAsync(Store(), TestContext.Current.CancellationToken);
            var viewModel = await CreateAsync();
            viewModel.EditingProfile = viewModel.Profiles.Single(profile => profile.Id == "movie");
            viewModel.ProfileName = "Cinema Copy";

            await Task.WhenAll(
                viewModel.SaveProfileAsAsync(TestContext.Current.CancellationToken),
                viewModel.SaveProfileAsAsync(TestContext.Current.CancellationToken));

            Assert.Single(viewModel.Profiles, profile => profile.DisplayName == "Cinema Copy");
            Assert.False(viewModel.IsSettingsSavePending);
        }

        [Fact]
        public async Task CancelProfile_RestoresDraftWithoutSavingOrPreviewingWhenDisabled()
        {
            await ExternalSettings.SeedAsync(Store(), TestContext.Current.CancellationToken);
            var viewModel = await CreateAsync();
            viewModel.EditingProfile = viewModel.Profiles.Single(profile => profile.Id == "music");
            var original = viewModel.ProfileEffect;

            viewModel.ProfileEffect = "Unsaved effect";
            Assert.True(viewModel.IsProfileDirty);
            Assert.Equal(0, viewModel.ProfilePreviewRevision);

            viewModel.CancelProfile();

            Assert.Equal(original, viewModel.ProfileEffect);
            Assert.False(viewModel.IsProfileDirty);
        }

        [Fact]
        public async Task LivePreview_UpdatesOnlyPreviewRevisionUntilSave()
        {
            await ExternalSettings.SeedAsync(Store(), TestContext.Current.CancellationToken);
            var viewModel = await CreateAsync();
            viewModel.EditingProfile = viewModel.Profiles.Single(profile => profile.Id == "music");
            viewModel.ProfileLivePreview = true;

            viewModel.ProfileEffect = "Preview effect";

            Assert.True(viewModel.IsProfileDirty);
            Assert.Equal(1, viewModel.ProfilePreviewRevision);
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

            Assert.Equal("signalrgb-aurora", viewModel.SelectedProfileEffect!.ResourceId);
            Assert.Equal("Current provider layout", viewModel.SelectedProfileLayout!.DisplayName);
            Assert.Contains("No supported SignalRGB layout interface", viewModel.ProfileResourceStatus, StringComparison.Ordinal);
            Assert.Contains("save to pin the provider ID", viewModel.ProfileResourceStatus, StringComparison.Ordinal);
            Assert.False(viewModel.IsProfileDirty);
            await viewModel.SaveProfileAsync(TestContext.Current.CancellationToken);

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
            viewModel.SelectedProfileEffect = viewModel.ProfileEffectOptions.Single(item => item.ResourceId == "signalrgb-rainbow");
            gateway.ContinueCatalog.SetResult();
            await refresh;

            Assert.Equal("signalrgb-rainbow", viewModel.SelectedProfileEffect!.ResourceId);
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

            Assert.Contains("could not be refreshed", viewModel.ProfileResourceStatus, StringComparison.Ordinal);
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

            Assert.False(viewModel.SelectedProfileEffect!.IsAvailable);
            Assert.Contains("unavailable", viewModel.ProfileResourceStatus, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public async Task SaveProfileAsync_RejectsFallbackCycleWithConfigurationPath()
        {
            await ExternalSettings.SeedAsync(Store(), TestContext.Current.CancellationToken);
            var viewModel = await CreateAsync();
            viewModel.EditingProfile = viewModel.Profiles.Single(profile => profile.Id == "programming");
            viewModel.ProfileFallbackKind = "profile";
            viewModel.ProfileFallbackProfile = viewModel.Profiles.Single(profile => profile.Id == "movie");
            await viewModel.SaveProfileAsync(TestContext.Current.CancellationToken);

            viewModel.EditingProfile = viewModel.Profiles.Single(profile => profile.Id == "movie");
            viewModel.ProfileFallbackKind = "profile";
            viewModel.ProfileFallbackProfile = viewModel.Profiles.Single(profile => profile.Id == "programming");
            await viewModel.SaveProfileAsync(TestContext.Current.CancellationToken);

            Assert.Contains("profiles[", viewModel.ProfileEditorStatus, StringComparison.Ordinal);
            Assert.Contains("fallback", viewModel.ProfileEditorStatus, StringComparison.Ordinal);
        }

        [Fact]
        public async Task RemoveProfileAsync_RejectsMappedAndFallbackReferencedProfiles()
        {
            await ExternalSettings.SeedAsync(Store(), TestContext.Current.CancellationToken);
            var viewModel = await CreateAsync();
            viewModel.EditingProfile = viewModel.Profiles.Single(profile => profile.Id == "programming");
            await viewModel.RemoveProfileAsync(TestContext.Current.CancellationToken);
            Assert.StartsWith("rules:", viewModel.ProfileEditorStatus, StringComparison.Ordinal);

            viewModel.EditingProfile = viewModel.Profiles.Single(profile => profile.Id == "default");
            await viewModel.RemoveProfileAsync(TestContext.Current.CancellationToken);
            Assert.Contains("protected", viewModel.ProfileEditorStatus, StringComparison.OrdinalIgnoreCase);

            viewModel.EditingProfile = viewModel.Profiles.Single(profile => profile.Id == "movie");
            viewModel.ProfileName = "Fallback only";
            await viewModel.SaveProfileAsAsync(TestContext.Current.CancellationToken);
            var fallbackOnly = viewModel.EditingProfile!;

            viewModel.EditingProfile = viewModel.Profiles.Single(profile => profile.Id == "default");
            viewModel.ProfileFallbackKind = "profile";
            viewModel.ProfileFallbackProfile = fallbackOnly;
            await viewModel.SaveProfileAsync(TestContext.Current.CancellationToken);

            viewModel.EditingProfile = fallbackOnly;
            await viewModel.RemoveProfileAsync(TestContext.Current.CancellationToken);
            Assert.Contains("fallback", viewModel.ProfileEditorStatus, StringComparison.Ordinal);
        }

        [Fact]
        public async Task RemoveProfileAsync_RejectsReferenceRemovedOnlyFromMappingDraft()
        {
            var viewModel = await CreateAsync();
            var programming = viewModel.Profiles.Single(profile => profile.Id == "programming");
            var mapping = viewModel.MappingEditor.Mappings.Single(item => item.SelectedProfile.Id == programming.Id);
            viewModel.MappingEditor.Remove(mapping);
            viewModel.EditingProfile = programming;

            await viewModel.RemoveProfileAsync(TestContext.Current.CancellationToken);
            viewModel.MappingEditor.Cancel();

            Assert.Contains(programming, viewModel.Profiles);
            Assert.Contains("rules", viewModel.ProfileEditorStatus, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(viewModel.MappingEditor.Mappings, item => item.SelectedProfile.Id == programming.Id);
        }

        [Fact]
        public async Task RemoveProfileAsync_ReassignsPersistedSelectionToDefault()
        {
            var viewModel = await CreateAsync();
            viewModel.EditingProfile = viewModel.Profiles.Single(profile => profile.Id == "movie");
            viewModel.ProfileName = "Temporary";
            await viewModel.SaveProfileAsAsync(TestContext.Current.CancellationToken);
            var temporaryId = viewModel.EditingProfile!.Id;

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
            viewModel.EditingProfile = viewModel.Profiles.Single(profile => profile.Id == temporaryId);
            await viewModel.RemoveProfileAsync(TestContext.Current.CancellationToken);

            var restarted = await store.InitializeAsync(Start.AddMinutes(3), TestContext.Current.CancellationToken);
            Assert.DoesNotContain(restarted.Snapshot!.Settings.Profiles!, profile => profile.Id == temporaryId);
            Assert.Equal("default", restarted.Snapshot.State.ManualProfile);
            Assert.Equal("default", restarted.Snapshot.State.LastSelectedProfile);
        }

        [Fact]
        public async Task RemoveProfileAsync_LeavesValidFiles_WhenSettingsWriteFailsAfterStateWrite()
        {
            var viewModel = await CreateAsync();
            viewModel.EditingProfile = viewModel.Profiles.Single(profile => profile.Id == "movie");
            viewModel.ProfileName = "Temporary";
            await viewModel.SaveProfileAsAsync(TestContext.Current.CancellationToken);
            var temporaryId = viewModel.EditingProfile!.Id;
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
            viewModel.EditingProfile = viewModel.Profiles.Single(profile => profile.Id == temporaryId);

            await using (var locked = new FileStream(
                Path.Combine(_directory, LocalStateStore.SettingsFileName),
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read))
                await viewModel.RemoveProfileAsync(TestContext.Current.CancellationToken);

            var restarted = await store.InitializeAsync(Start.AddMinutes(3), TestContext.Current.CancellationToken);
            Assert.True(restarted.IsSuccess, restarted.Error?.Message);
            Assert.Contains(restarted.Snapshot!.Settings.Profiles!, profile => profile.Id == temporaryId);
            Assert.Equal(temporaryId, restarted.Snapshot.State.ManualProfile);
            Assert.Contains(LocalStateStore.SettingsFileName, viewModel.ProfileEditorStatus, StringComparison.Ordinal);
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
