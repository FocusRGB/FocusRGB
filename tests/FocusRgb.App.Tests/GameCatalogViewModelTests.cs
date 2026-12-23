using FocusRgb.App.Hosting;
using FocusRgb.App.ViewModels;
using FocusRgb.Core.Commands;
using FocusRgb.Core.Configuration;
using FocusRgb.Core.Coordination;
using FocusRgb.Core.Persistence;
using FocusRgb.Core.Protocol;
using FocusRgb.Core.Selection;
using FocusRgb.TestSupport;

namespace FocusRgb.App.Tests
{
    public sealed class GameCatalogViewModelTests : IDisposable
    {
        private static readonly DateTimeOffset Start =
            new(2026, 10, 24, 12, 0, 0, TimeSpan.Zero);
        private readonly TempDirectory _tempDirectory = new(nameof(GameCatalogViewModelTests));

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ExecutableSource_SavesEitherModeWithoutLosingPreviouslyAddedNames(bool running)
        {
            var store = new LocalStateStore(_tempDirectory.Path);
            var loaded = await store.InitializeAsync(Start, TestContext.Current.CancellationToken);
            var model = MainWindowViewModel.CreatePersistent(loaded.Snapshot!, store);
            model.Game.StartNewManualGame();
            model.Game.GameName = "Test game";
            model.Game.GameExecutableFromRunningApplications = running;
            if (running)
            {
                model.SelectedDetectedExecutable = "Running.exe";
                model.Game.AddDetectedGameExecutable();
            }
            else model.Game.AddDraftGameExecutable("Picked.exe");
            await model.Game.SaveManualGameAsync(TestContext.Current.CancellationToken);
            var restarted = await store.InitializeAsync(Start, TestContext.Current.CancellationToken);
            Assert.Equal(new[] { running ? "Running.exe" : "Picked.exe" }, Assert.Single(restarted.Snapshot!.GameCatalog.Games!).Executables);
        }

        [Fact]
        public async Task Discovery_SelectsFirstGameOnRefreshAndRestart()
        {
            var (viewModel, service) = await CreateAsync();
            Assert.True(viewModel.IsBuiltIn);
            Assert.All(service.Current.Settings.Profiles!, profile => Assert.Empty(profile.Bindings!));
            Assert.Null(viewModel.Game.EditingGame);
            await viewModel.Game.RefreshGameCatalogAsync("steam", SupportedCatalog(), TestContext.Current.CancellationToken);
            Assert.Same(viewModel.Game.Games[0], viewModel.Game.EditingGame);
            var restarted = MainWindowViewModel.CreatePreview(service.Current.Settings, service.Current.GameCatalog);
            Assert.Same(restarted.Game.Games[0], restarted.Game.EditingGame);
            Assert.Equal("Choose a game", restarted.Game.GamePickerPlaceholder);
        }

        [Fact]
        public async Task ManualGame_SavePersistsAndBecomesAMappingTarget()
        {
            var store = new LocalStateStore(_tempDirectory.Path);
            var startup = await store.InitializeAsync(Start, TestContext.Current.CancellationToken);
            var viewModel = MainWindowViewModel.CreatePersistent(startup.Snapshot!, store);
            viewModel.Game.StartNewManualGame();
            viewModel.Game.GameName = "Local game";
            viewModel.Game.ManualGameExecutable = "Local.exe";
            viewModel.Game.AddManualGameExecutable();

            await viewModel.Game.SaveManualGameAsync(TestContext.Current.CancellationToken);
            var restarted = await new LocalStateStore(_tempDirectory.Path).InitializeAsync(
                Start.AddMinutes(1), TestContext.Current.CancellationToken);

            var saved = Assert.Single(restarted.Snapshot!.GameCatalog.Games!);
            Assert.Equal("manual", saved.Launcher);
            Assert.Equal(["Local.exe"], saved.Executables);
            Assert.Contains(viewModel.MappingEditor.Targets, target =>
                target.GameLauncher == "manual" && target.GameId == saved.Id);
        }

        [Fact]
        public async Task DiscoveryFailure_KeepsCachedExecutablesAndShowsUnavailableStatus()
        {
            var store = new LocalStateStore(_tempDirectory.Path);
            var startup = await store.InitializeAsync(Start, TestContext.Current.CancellationToken);
            var viewModel = MainWindowViewModel.CreatePersistent(startup.Snapshot!, store);
            var catalog = new PluginCatalogResult
            {
                Support = "supported",
                RefreshedAt = Start,
                Items =
                [
                    new PluginCatalogItem
                    {
                        ResourceId = "sample-game",
                        DisplayName = "Sample Game",
                        Available = true,
                        Game = new PluginGameCatalogMetadata { Executables = ["Sample.exe"] }
                    }
                ]
            };
            await viewModel.Game.RefreshGameCatalogAsync(
                "steam", new PluginGatewayResult<PluginCatalogResult>(catalog),
                TestContext.Current.CancellationToken);

            await viewModel.Game.RefreshGameCatalogAsync(
                "steam", new PluginGatewayResult<PluginCatalogResult>("plugin-absent", "Steam discovery is offline."),
                TestContext.Current.CancellationToken);

            var cached = Assert.Single(viewModel.Game.Games);
            Assert.False(cached.Available);
            Assert.Equal(["Sample.exe"], cached.Executables);
            Assert.Contains("offline", cached.Status, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public async Task UnsupportedPluginWithoutCachedGames_DoesNotAdvanceRevision()
        {
            var (viewModel, service) = await CreateAsync();
            var revision = service.Current.SettingsRevision;

            await viewModel.Game.RefreshGameCatalogAsync(
                "signalrgb",
                new PluginGatewayResult<PluginCatalogResult>(
                    "capability-unsupported", "SignalRGB does not discover games."),
                TestContext.Current.CancellationToken);

            Assert.Equal(revision, service.Current.SettingsRevision);
            Assert.Empty(service.Current.GameCatalog.Games!);
        }

        [Fact]
        public async Task CatalogRefresh_PreservesDirtyEditorsAndUpdatesGameTargetsInPlace()
        {
            var (viewModel, _) = await CreateAsync();
            var editor = viewModel.MappingEditor;
            viewModel.Profile.ProfileName = "Unsaved profile name";
            viewModel.Game.StartNewManualGame();
            viewModel.Game.GameName = "Unsaved manual game";
            viewModel.Game.ManualGameExecutable = "Draft.exe";
            viewModel.Game.AddManualGameExecutable();

            await viewModel.Game.RefreshGameCatalogAsync(
                "steam", SupportedCatalog(), TestContext.Current.CancellationToken);

            Assert.False(viewModel.HasSettingsConflict);
            Assert.Same(editor, viewModel.MappingEditor);
            Assert.Equal("Unsaved profile name", viewModel.Profile.ProfileName);
            Assert.Equal("Unsaved manual game", viewModel.Game.GameName);
            Assert.Equal(["Draft.exe"], viewModel.Game.DraftGameExecutables);
            Assert.Contains(editor.Targets, target =>
                target.GameLauncher == "steam" && target.GameId == "sample-game");
        }

        [Fact]
        public async Task ManagedLifecycleRefresh_LoadsThenMarksCachedGamesUnavailable()
        {
            var (viewModel, _) = await CreateAsync();
            var loadCalls = 0;

            await PluginManager.RefreshManagedGameCatalogAsync(
                viewModel,
                "steam",
                _ =>
                {
                    loadCalls++;
                    return Task.FromResult(SupportedCatalog());
                },
                TestContext.Current.CancellationToken);
            await PluginManager.RefreshManagedGameCatalogAsync(
                viewModel, "steam", null, TestContext.Current.CancellationToken);

            Assert.Equal(1, loadCalls);
            var cached = Assert.Single(viewModel.Game.Games);
            Assert.False(cached.Available);
            Assert.Contains("not running", cached.UnavailableReason, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public async Task ManualGame_AddsSelectedDetectedExecutable()
        {
            var viewModel = MainWindowViewModel.CreatePreview();
            viewModel.Game.StartNewManualGame();
            await viewModel.ObserveApplicationsAsync(new ApplicationObservation
            {
                RunningExecutables = ["Game.exe", "Other.exe"]
            }, TestContext.Current.CancellationToken);
            viewModel.SelectedDetectedExecutable = "Game.exe";

            viewModel.Game.AddDetectedGameExecutable();

            Assert.Equal(["Game.exe"], viewModel.Game.DraftGameExecutables);
        }

        [Fact]
        public void DiscoveredGame_ExposesCachedExecutablesButRejectsDraftChanges()
        {
            var viewModel = MainWindowViewModel.CreatePreview(
                SettingsJson.LoadDefaults().Settings!,
                new GameCatalogDocument
                {
                    SchemaVersion = GameCatalogJson.CurrentSchemaVersion,
                    Games =
                    [
                        new GameCatalogEntry
                        {
                            Launcher = "example",
                            Id = "sample-game",
                            DisplayName = "Sample Game",
                            Executables = ["Sample.exe"],
                            Available = true,
                            LastRefreshedAt = Start
                        }
                    ]
                });
            viewModel.Game.EditingGame = Assert.Single(viewModel.Game.Games);

            Assert.False(viewModel.Game.CanEditGame);
            Assert.Equal(["Sample.exe"], viewModel.Game.DraftGameExecutables);
            Assert.False(viewModel.Game.AddDraftGameExecutable("Other.exe"));
            Assert.Equal(["Sample.exe"], viewModel.Game.DraftGameExecutables);
        }

        [Fact]
        public async Task CatalogRefresh_SkipsInvalidItemAndKeepsValidItems()
        {
            var (viewModel, service) = await CreateAsync();
            var valid = Assert.Single(SupportedCatalog().Value!.Items);
            var catalog = new PluginCatalogResult
            {
                Support = "supported", RefreshedAt = Start,
                Items = [valid, new PluginCatalogItem
                {
                    ResourceId = "invalid", DisplayName = "Invalid", Available = true,
                    Game = new PluginGameCatalogMetadata { Executables = ["no-extension"] }
                }]
            };

            await viewModel.Game.RefreshGameCatalogAsync("example", new PluginGatewayResult<PluginCatalogResult>(catalog),
                TestContext.Current.CancellationToken);

            Assert.Equal(valid.ResourceId, Assert.Single(service.Current.GameCatalog.Games!).Id);
            Assert.Contains("Skipped 1", viewModel.Game.GameEditorStatus, StringComparison.Ordinal);
        }

        [Fact]
        public async Task CatalogRefresh_IgnoresTimestampOnlyChanges()
        {
            var (viewModel, service) = await CreateAsync();
            await viewModel.Game.RefreshGameCatalogAsync("example", SupportedCatalog(), TestContext.Current.CancellationToken);
            var revision = service.Current.SettingsRevision;
            var updated = new PluginCatalogResult
            {
                Support = "supported", RefreshedAt = Start.AddMinutes(1),
                Items = SupportedCatalog().Value!.Items
            };

            await viewModel.Game.RefreshGameCatalogAsync("example", new PluginGatewayResult<PluginCatalogResult>(updated),
                TestContext.Current.CancellationToken);

            Assert.Equal(revision, service.Current.SettingsRevision);
        }

        [Theory]
        [InlineData(true, false)]
        [InlineData(true, true)]
        [InlineData(false, false)]
        public async Task CatalogRefresh_MergesIncompleteResultsAndRetainsUnvisitedGames(bool explicitReason, bool hasTimestamp)
        {
            var (viewModel, service) = await CreateAsync();
            var original = Assert.Single(SupportedCatalog().Value!.Items);
            var unvisited = new PluginCatalogItem
            {
                ResourceId = "unvisited", DisplayName = "Unvisited", Available = true,
                Game = new PluginGameCatalogMetadata { Executables = ["Unvisited.exe"] }
            };
            await viewModel.Game.RefreshGameCatalogAsync("example", new PluginGatewayResult<PluginCatalogResult>(new()
            {
                Support = "supported", RefreshedAt = Start, Items = [original, unvisited]
            }), TestContext.Current.CancellationToken);
            await viewModel.Game.RefreshGameCatalogAsync("other", SupportedCatalog(), TestContext.Current.CancellationToken);
            var changed = new PluginCatalogItem
            {
                ResourceId = original.ResourceId, DisplayName = "Updated", Available = true,
                Game = new PluginGameCatalogMetadata { Executables = ["Updated.exe"] }
            };
            var added = new PluginCatalogItem
            {
                ResourceId = "new", DisplayName = "New", Available = true,
                Game = new PluginGameCatalogMetadata { Executables = ["New.exe"] }
            };

            await viewModel.Game.RefreshGameCatalogAsync("example", new PluginGatewayResult<PluginCatalogResult>(new()
            {
                Support = "supported", RefreshedAt = hasTimestamp ? Start : null, Items = [changed, added],
                Reason = explicitReason ? new PluginReason { Code = "catalog-scan-incomplete", Message = "Scanning more games." } : null
            }), TestContext.Current.CancellationToken);

            var cached = service.Current.GameCatalog.Games!.Where(game => game.Launcher == "example").ToArray();
            Assert.Equal(3, cached.Length);
            Assert.Equal(["Updated.exe"], cached.Single(game => game.Id == original.ResourceId).Executables);
            Assert.Equal(["Unvisited.exe"], cached.Single(game => game.Id == "unvisited").Executables);
            Assert.True(cached.Single(game => game.Id == "unvisited").Available);
            Assert.Contains(service.Current.GameCatalog.Games!, game => game.Launcher == "other");
            Assert.Contains(explicitReason ? "Scanning more games." : "incomplete", viewModel.Game.GameEditorStatus, StringComparison.Ordinal);
            var persisted = GameCatalogJson.Load(await File.ReadAllTextAsync(
                Path.Combine(_tempDirectory.Path, "games.json"), TestContext.Current.CancellationToken));
            Assert.Equal(3, persisted.Catalog!.Games!.Count(game => game.Launcher == "example"));

            await viewModel.Game.RefreshGameCatalogAsync("example", SupportedCatalog(), TestContext.Current.CancellationToken);

            Assert.Single(service.Current.GameCatalog.Games!, game => game.Launcher == "example");
            Assert.DoesNotContain("Scanning", viewModel.Game.GameEditorStatus, StringComparison.Ordinal);
        }

        [Fact]
        public async Task CatalogRefresh_ShowsProgressForEmptyUnchangedPartialResult()
        {
            var (viewModel, service) = await CreateAsync();
            await viewModel.Game.RefreshGameCatalogAsync("example", SupportedCatalog(), TestContext.Current.CancellationToken);
            var revision = service.Current.SettingsRevision;

            await viewModel.Game.RefreshGameCatalogAsync("example", new PluginGatewayResult<PluginCatalogResult>(new()
            {
                Support = "supported", Items = [],
                Reason = new PluginReason { Code = "catalog-scan-incomplete", Message = "Scan is running." }
            }), TestContext.Current.CancellationToken);

            Assert.Equal(revision, service.Current.SettingsRevision);
            Assert.Single(service.Current.GameCatalog.Games!);
            Assert.Equal("Scan is running.", viewModel.Game.GameEditorStatus);
        }

        [Fact]
        public async Task ExecutableSelection_PersistsAcrossRefreshOfflineAndRestartWithoutLosingOtherDrafts()
        {
            var (viewModel, service) = await CreateAsync();
            await viewModel.Game.RefreshGameCatalogAsync("steam", ExecutableCatalog(), TestContext.Current.CancellationToken);
            viewModel.Game.EditingGame = Assert.Single(viewModel.Game.Games);
            viewModel.Game.GameExecutableOptions.Single(option => option.Name == "Tool.exe").IsSelected = false;
            var editor = viewModel.MappingEditor;
            editor.SelectedMapping!.Eligibility = "while-running";
            viewModel.Profile.ProfileName = "Unsaved profile";
            await viewModel.Game.SaveDiscoveredGameExecutablesAsync(TestContext.Current.CancellationToken);
            Assert.Equal(["Main.exe"], Assert.Single(service.Current.GameCatalog.Games!).SelectedExecutables);
            Assert.Same(editor, viewModel.MappingEditor);
            Assert.True(editor.IsDirty);
            Assert.Equal("Unsaved profile", viewModel.Profile.ProfileName);
            Assert.Contains(editor.Targets, target => target.GameLauncher == "steam" && target.GameId == "570");

            await viewModel.Game.RefreshGameCatalogAsync("steam", ExecutableCatalog(updated: true), TestContext.Current.CancellationToken);
            await viewModel.Game.RefreshGameCatalogAsync("steam", new PluginGatewayResult<PluginCatalogResult>("plugin-absent", "Offline"), TestContext.Current.CancellationToken);
            var restarted = await new LocalStateStore(_tempDirectory.Path).InitializeAsync(Start, TestContext.Current.CancellationToken);
            var saved = Assert.Single(restarted.Snapshot!.GameCatalog.Games!);
            Assert.Equal("570", saved.Id);
            Assert.Equal("steam", saved.Launcher);
            Assert.Equal(["Main.exe"], saved.SelectedExecutables);
            Assert.Equal(["Updated.exe", "Tool.exe"], saved.Executables);
            Assert.False(saved.Available);
            Assert.Contains(viewModel.Game.GameExecutableOptions, option => option.Name == "Main.exe" && option.IsSelected);

            await viewModel.Game.RefreshGameCatalogAsync("steam", new PluginGatewayResult<PluginCatalogResult>(new()
            {
                Support = "supported", RefreshedAt = Start, Items = []
            }), TestContext.Current.CancellationToken);
            Assert.Equal(["Main.exe"], Assert.Single(service.Current.GameCatalog.Games!).SelectedExecutables);
        }

        [Fact]
        public async Task ExecutableSelection_PreservesUnsavedChoicesOnRefreshAndRejectsEmptySelection()
        {
            var (viewModel, service) = await CreateAsync();
            await viewModel.Game.RefreshGameCatalogAsync("steam", ExecutableCatalog(), TestContext.Current.CancellationToken);
            viewModel.Game.EditingGame = Assert.Single(viewModel.Game.Games);
            viewModel.Game.GameExecutableOptions.Single(option => option.Name == "Tool.exe").IsSelected = false;
            await viewModel.Game.RefreshGameCatalogAsync("steam", ExecutableCatalog(updated: true), TestContext.Current.CancellationToken);
            Assert.Equal(["Main.exe"], viewModel.Game.GameExecutableOptions.Where(option => option.IsSelected).Select(option => option.Name));
            foreach (var option in viewModel.Game.GameExecutableOptions) option.IsSelected = false;
            var revision = service.Current.SettingsRevision;
            await viewModel.Game.SaveDiscoveredGameExecutablesAsync(TestContext.Current.CancellationToken);
            Assert.Contains("at least one", viewModel.Game.GameEditorStatus, StringComparison.Ordinal);
            Assert.Equal(revision, service.Current.SettingsRevision);
            Assert.Null(Assert.Single(service.Current.GameCatalog.Games!).SelectedExecutables);
        }

        private static PluginGatewayResult<PluginCatalogResult> ExecutableCatalog(bool updated = false) => new(new()
        {
            Support = "supported", RefreshedAt = Start,
            Items = [new PluginCatalogItem
            {
                ResourceId = "570", DisplayName = "Example game", Available = true,
                Game = new PluginGameCatalogMetadata { Executables = [updated ? "Updated.exe" : "Main.exe", "Tool.exe"] }
            }]
        });

        private async Task<(MainWindowViewModel ViewModel, ApplicationStateService Service)> CreateAsync()
        {
            var store = new LocalStateStore(_tempDirectory.Path);
            var startup = await store.InitializeAsync(Start, TestContext.Current.CancellationToken);
            var service = new ApplicationStateService(
                startup.Snapshot!.Settings,
                startup.Snapshot.State,
                startup.Snapshot.Desired.Reason,
                store,
                gameCatalog: startup.Snapshot.GameCatalog);
            return (MainWindowViewModel.CreatePersistent(
                startup.Snapshot, store, applicationState: service), service);
        }

        private static PluginGatewayResult<PluginCatalogResult> SupportedCatalog() => new(
            new PluginCatalogResult
            {
                Support = "supported",
                RefreshedAt = Start,
                Items =
                [
                    new PluginCatalogItem
                    {
                        ResourceId = "sample-game",
                        DisplayName = "Sample Game",
                        Available = true,
                        Game = new PluginGameCatalogMetadata { Executables = ["Sample.exe"] }
                    }
                ]
            });

        public void Dispose() => _tempDirectory.Dispose();
    }
}
