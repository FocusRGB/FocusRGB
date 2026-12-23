using FocusRgb.App.ViewModels.Items;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using FocusRgb.App.Diagnostics;
using FocusRgb.App.Plugins;
using FocusRgb.Core.Commands;
using FocusRgb.Core.Configuration;
using FocusRgb.Core.Coordination;
using FocusRgb.Core.Persistence;
using FocusRgb.Core.Protocol;
using FocusRgb.Core.Rendering;
using FocusRgb.Core.Selection;

namespace FocusRgb.App.ViewModels.Pages
{
    public sealed class GamePageViewModel : PageViewModel
    {
        private readonly MainWindowViewModel _shell;

        internal GamePageViewModel(MainWindowViewModel shell) => _shell = shell;

        private GameCatalogItemViewModel? _editingGame;
        private string _gameName = "";
        private string _manualGameExecutable = "";
        private bool _gameExecutableFromRunningApplications;
        private string? _selectedGameExecutable;
        private string _gameEditorStatus = "Manual and discovered games are stored locally.";
        public ObservableCollection<GameCatalogItemViewModel> Games { get; } = [];
        public ObservableCollection<string> DraftGameExecutables { get; } = [];
        public ObservableCollection<GameExecutableOptionViewModel> GameExecutableOptions { get; } = [];
        public bool HasDiscoveredGame => EditingGame is { IsManual: false };
        public GameCatalogItemViewModel? EditingGame
        {
            get => _editingGame;
            set
            {
                if (!Set(ref _editingGame, value)) return;
                GameName = value?.DisplayName ?? "";
                DraftGameExecutables.Clear();
                if (value is not null)
                    foreach (var executable in value.Executables) DraftGameExecutables.Add(executable);
                SelectedGameExecutable = null;
                GameExecutableOptions.Clear();
                if (value is { IsManual: false })
                {
                    foreach (var name in value.Executables.Union(value.MatchingExecutables, StringComparer.OrdinalIgnoreCase))
                        GameExecutableOptions.Add(new GameExecutableOptionViewModel(name,
                            value.MatchingExecutables.Contains(name, StringComparer.OrdinalIgnoreCase)));
                }
                RaiseChanged(nameof(HasDiscoveredGame));
                RaiseChanged(nameof(CanEditGame));
                RaiseChanged(nameof(CanRemoveGame));
            }
        }

        public string GameName { get => _gameName; set => Set(ref _gameName, value); }
        public string ManualGameExecutable { get => _manualGameExecutable; set => Set(ref _manualGameExecutable, value); }
        public string? SelectedGameExecutable { get => _selectedGameExecutable; set => Set(ref _selectedGameExecutable, value); }
        public string GamePickerPlaceholder => Games.Count == 0 ? "No games have been added or discovered" : "Choose a game";
        public string GameEditorStatus
        {
            get => _gameEditorStatus;
            internal set
            {
                if (!Set(ref _gameEditorStatus, value))
                    RaiseChanged(nameof(GameEditorStatus));
            }
        }
        public bool CanEditGame => EditingGame is null || EditingGame.IsManual;
        public bool GameExecutableFromRunningApplications
        {
            get => _gameExecutableFromRunningApplications;
            set
            {
                if (!Set(ref _gameExecutableFromRunningApplications, value)) return;
                RaiseChanged(nameof(GameExecutableFromFilePath));
            }
        }
        public bool GameExecutableFromFilePath => !GameExecutableFromRunningApplications;
        public bool CanRemoveGame => EditingGame?.IsManual == true;
        public void StartNewManualGame()
        {
            EditingGame = null;
            GameEditorStatus = "Enter a name and at least one Windows executable, then save.";
        }

        public bool AddDraftGameExecutable(string path)
        {
            if (!CanEditGame) return false;
            var executable = Path.GetFileName(path);
            if (string.IsNullOrWhiteSpace(executable)
                || !executable.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                GameEditorStatus = "Enter a Windows executable name ending in .exe.";
                return false;
            }
            if (!DraftGameExecutables.Contains(executable, StringComparer.OrdinalIgnoreCase))
                DraftGameExecutables.Add(executable);
            return true;
        }

        public void AddManualGameExecutable()
        {
            if (AddDraftGameExecutable(ManualGameExecutable)) ManualGameExecutable = "";
        }

        public void AddDetectedGameExecutable()
        {
            if (_shell.SelectedDetectedExecutable is not null)
                AddDraftGameExecutable(_shell.SelectedDetectedExecutable);
        }

        public void RemoveDraftGameExecutable()
        {
            if (!CanEditGame || SelectedGameExecutable is null) return;
            DraftGameExecutables.Remove(SelectedGameExecutable);
            SelectedGameExecutable = null;
        }

        public async Task SaveManualGameAsync(CancellationToken cancellationToken = default)
        {
            if (!CanEditGame || !_shell.BeginSettingsSave()) return;
            try
            {
                var name = MainWindowViewModel.RequiredName(GameName, "Manual game");
                var id = EditingGame?.Id ?? MainWindowViewModel.UniqueId(
                    name,
                    _shell._gameCatalog.Games!
                        .Where(game => game.Launcher == GameCatalogJson.ManualLauncher)
                        .Select(game => game.Id!));
                var existing = _shell._gameCatalog.Games!.FirstOrDefault(game =>
                    game.Launcher == GameCatalogJson.ManualLauncher && game.Id == id);
                var saved = new GameCatalogEntry
                {
                    Launcher = GameCatalogJson.ManualLauncher,
                    Id = id,
                    DisplayName = name,
                    Executables = [.. DraftGameExecutables],
                    Available = true,
                    AdditionalProperties = existing?.AdditionalProperties
                };
                var candidate = new GameCatalogDocument
                {
                    SchemaVersion = _shell._gameCatalog.SchemaVersion,
                    Games = existing is null
                        ? [.. _shell._gameCatalog.Games!, saved]
                        : _shell._gameCatalog.Games!.Select(game =>
                            game.Launcher == GameCatalogJson.ManualLauncher && game.Id == id ? saved : game).ToList(),
                    AdditionalProperties = _shell._gameCatalog.AdditionalProperties
                };
                var error = await _shell.SaveGameCatalogCandidateAsync(candidate, cancellationToken);
                if (error is not null)
                {
                    GameEditorStatus = error;
                    return;
                }
                _shell.MappingEditor.UpsertGameTarget(saved);
                ReloadGameProjection();
                EditingGame = Games.Single(game => game.Launcher == GameCatalogJson.ManualLauncher && game.Id == id);
                GameEditorStatus = $"Saved {name}.";
            }
            finally
            {
                _shell.EndSettingsSave();
            }
        }

        public async Task SaveDiscoveredGameExecutablesAsync(CancellationToken cancellationToken = default)
        {
            if (EditingGame is not { IsManual: false } editing || !_shell.BeginSettingsSave()) return;
            try
            {
                var selected = GameExecutableOptions.Where(option => option.IsSelected).Select(option => option.Name).ToList();
                if (selected.Count == 0)
                {
                    GameEditorStatus = "Select at least one main executable to match.";
                    return;
                }
                var candidate = GameCatalogJson.Load(GameCatalogJson.Serialize(_shell._gameCatalog)).Catalog!;
                var games = candidate.Games!;
                var existing = games.FirstOrDefault(game => game.Launcher == editing.Launcher && game.Id == editing.Id);
                if (existing is null)
                {
                    GameEditorStatus = "This game is no longer in the catalog. Refresh games and try again.";
                    return;
                }
                var saved = new GameCatalogEntry
                {
                    Launcher = existing.Launcher, Id = existing.Id, DisplayName = existing.DisplayName,
                    Executables = existing.Executables, SelectedExecutables = selected,
                    Available = existing.Available, UnavailableReason = existing.UnavailableReason,
                    LastRefreshedAt = existing.LastRefreshedAt, AdditionalProperties = existing.AdditionalProperties
                };
                games[games.IndexOf(existing)] = saved;
                var error = await _shell.SaveGameCatalogCandidateAsync(candidate, cancellationToken, source: "catalog");
                if (error is not null)
                {
                    GameEditorStatus = error;
                    return;
                }
                _shell.MappingEditor.UpsertGameTarget(saved);
                ReloadGameProjection();
                GameEditorStatus = $"Saved executable selection for {editing.DisplayName}. Focuses now match the selected executables.";
            }
            finally
            {
                _shell.EndSettingsSave();
            }
        }

        public async Task RemoveManualGameAsync(CancellationToken cancellationToken = default)
        {
            if (EditingGame?.IsManual != true || !_shell.BeginSettingsSave()) return;
            try
            {
                var launcher = EditingGame.Launcher;
                var id = EditingGame.Id;
                if (_shell.MappingEditor.AppliedMappings.Any(mapping =>
                        mapping.GameLauncher == launcher && mapping.GameId == id)
                    || _shell.MappingEditor.Mappings.Any(mapping =>
                        mapping.SelectedTarget.GameLauncher == launcher && mapping.SelectedTarget.GameId == id))
                {
                    GameEditorStatus = "Remove Focuses that use this game first.";
                    return;
                }
                var removed = EditingGame.DisplayName;
                var candidate = new GameCatalogDocument
                {
                    SchemaVersion = _shell._gameCatalog.SchemaVersion,
                    Games = _shell._gameCatalog.Games!.Where(game =>
                        game.Launcher != launcher || game.Id != id).ToList(),
                    AdditionalProperties = _shell._gameCatalog.AdditionalProperties
                };
                var error = await _shell.SaveGameCatalogCandidateAsync(candidate, cancellationToken);
                if (error is not null)
                {
                    GameEditorStatus = error;
                    return;
                }
                _shell.MappingEditor.RemoveGameTarget(launcher, id);
                ReloadGameProjection();
                GameEditorStatus = $"Removed {removed}.";
            }
            finally
            {
                _shell.EndSettingsSave();
            }
        }

        public async Task RefreshGameCatalogAsync(
            string launcher,
            PluginGatewayResult<PluginCatalogResult> result,
            CancellationToken cancellationToken = default)
        {
            if (_shell._applicationState is null || launcher == GameCatalogJson.ManualLauncher) return;
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var current = _shell._applicationState.Current;
                var launcherGames = current.GameCatalog.Games!
                    .Where(game => game.Launcher == launcher)
                    .ToList();
                if ((!result.IsSuccess || result.Value!.Support is not ("supported" or "unverified"))
                    && launcherGames.Count == 0)
                {
                    return;
                }
                var retained = current.GameCatalog.Games!
                    .Where(game => game.Launcher != launcher)
                    .ToList();
                if (result.IsSuccess && result.Value!.Support is "supported" or "unverified")
                {
                    var incomplete = result.Value.RefreshedAt is null
                        || result.Value.Reason?.Code == "catalog-scan-incomplete";
                    if (incomplete) retained.AddRange(launcherGames);
                    GameEditorStatus = result.Value.Reason?.Message
                        ?? (incomplete ? "Game discovery is incomplete; retaining cached games." : string.Empty);
                    var refreshedAt = result.Value.RefreshedAt ?? DateTimeOffset.UtcNow;
                    var seen = new HashSet<GameIdentity>();
                    var rejected = 0;
                    foreach (var item in result.Value.Items)
                    {
                        if (item?.Game?.Executables is null)
                        {
                            rejected++;
                            continue;
                        }
                        var existing = launcherGames.FirstOrDefault(game => game.Id == item.ResourceId);
                        var game = new GameCatalogEntry
                        {
                            Launcher = launcher,
                            Id = item.ResourceId,
                            DisplayName = item.DisplayName,
                            Executables = [.. item.Game!.Executables],
                            SelectedExecutables = existing?.SelectedExecutables,
                            Available = item.Available,
                            UnavailableReason = item.Reason?.Message,
                            LastRefreshedAt = refreshedAt,
                            AdditionalProperties = existing?.AdditionalProperties
                        };
                        if (GameCatalogJson.Validate(new GameCatalogDocument
                            {
                                SchemaVersion = GameCatalogJson.CurrentSchemaVersion,
                                Games = [game]
                            }).Count > 0 || !seen.Add(new GameIdentity(launcher, item.ResourceId)))
                        {
                            rejected++;
                            continue;
                        }
                        if (incomplete)
                            retained.RemoveAll(existing => existing.Launcher == launcher && existing.Id == game.Id);
                        retained.Add(game);
                    }
                    if (!incomplete)
                        retained.AddRange(launcherGames.Where(game => game.SelectedExecutables is not null
                            && !seen.Contains(new GameIdentity(launcher, game.Id!)))
                            .Select(game => UnavailableGame(game, "Not reported by the latest discovery scan.")));
                    if (rejected > 0)
                    {
                        GameEditorStatus = string.Join(" ", new[]
                        {
                            GameEditorStatus,
                            $"Skipped {rejected} invalid or duplicate game catalog entries from {launcher}."
                        }.Where(message => !string.IsNullOrEmpty(message)));
                    }
                }
                else
                {
                    var reason = result.IsSuccess
                        ? result.Value!.Reason?.Message ?? "Game discovery is unavailable."
                        : result.ErrorMessage!;
                    retained.AddRange(launcherGames
                        .Select(game => UnavailableGame(game, reason)));
                }
                var candidate = new GameCatalogDocument
                {
                    SchemaVersion = GameCatalogJson.CurrentSchemaVersion,
                    Games = retained,
                    AdditionalProperties = current.GameCatalog.AdditionalProperties
                };
                if (GameCatalogJson.HasSameContent(candidate, current.GameCatalog)) return;
                var saved = await _shell._applicationState.ApplyGameCatalogAsync(
                    candidate, current.SettingsRevision, "catalog", cancellationToken);
                if (saved.IsSuccess) return;
                if (saved.ErrorCode != "conflict")
                {
                    GameEditorStatus = saved.ErrorMessage!;
                    return;
                }
            }
            GameEditorStatus = "Game catalog changed concurrently; discovery will retry later.";
        }

        private static GameCatalogEntry UnavailableGame(GameCatalogEntry game, string reason) => new()
        {
            Launcher = game.Launcher, Id = game.Id, DisplayName = game.DisplayName,
            Executables = game.Executables, SelectedExecutables = game.SelectedExecutables,
            Available = false, UnavailableReason = reason, LastRefreshedAt = game.LastRefreshedAt,
            AdditionalProperties = game.AdditionalProperties
        };

        internal bool HasDirtyGameExecutableSelection() => HasDiscoveredGame
            && !GameExecutableOptions.Where(option => option.IsSelected).Select(option => option.Name)
                .ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(EditingGame!.MatchingExecutables);

        internal void ReloadGameProjection(bool preserveManualDraft = false)
        {
            var preserveDraft = preserveManualDraft && (EditingGame?.IsManual == true
                || EditingGame is null && (GameName.Length > 0 || DraftGameExecutables.Count > 0));
            var draftName = GameName;
            var draftExecutables = DraftGameExecutables.ToList();
            var selectedExecutable = SelectedGameExecutable;
            var preserveExecutableSelection = preserveManualDraft && HasDirtyGameExecutableSelection();
            var executableChoices = GameExecutableOptions.Where(option => option.IsSelected).Select(option => option.Name).ToArray();
            GameIdentity? selected = EditingGame is null
                ? null
                : new GameIdentity(EditingGame.Launcher, EditingGame.Id);
            var ambiguous = _shell._gameCatalog.Games!.SelectMany(game => game.MatchingExecutables)
                .GroupBy(name => name, StringComparer.OrdinalIgnoreCase)
                .Where(group => group.Count() > 1).Select(group => group.Key)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            Games.Clear();
            foreach (var game in _shell._gameCatalog.Games!
                .OrderBy(game => game.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(game => game.Launcher, StringComparer.Ordinal)
                .ThenBy(game => game.Id, StringComparer.Ordinal))
                Games.Add(new GameCatalogItemViewModel(game, ambiguous));
            if (!(preserveDraft && selected is null))
                EditingGame = Games.FirstOrDefault(game => selected is not null
                    && game.Launcher == selected.Value.Launcher && game.Id == selected.Value.Id)
                    ?? Games.FirstOrDefault(game => game.IsManual) ?? Games.FirstOrDefault();
            RaiseChanged(nameof(GamePickerPlaceholder));
            if (preserveDraft)
            {
                GameName = draftName;
                DraftGameExecutables.Clear();
                foreach (var executable in draftExecutables) DraftGameExecutables.Add(executable);
                SelectedGameExecutable = selectedExecutable;
            }
            if (preserveExecutableSelection && EditingGame is not null && selected is not null
                && EditingGame.Launcher == selected.Value.Launcher && EditingGame.Id == selected.Value.Id)
            {
                foreach (var name in executableChoices)
                    if (!GameExecutableOptions.Any(option => string.Equals(option.Name, name, StringComparison.OrdinalIgnoreCase)))
                        GameExecutableOptions.Add(new GameExecutableOptionViewModel(name, true));
                foreach (var option in GameExecutableOptions)
                    option.IsSelected = executableChoices.Contains(option.Name, StringComparer.OrdinalIgnoreCase);
            }
        }
    }
}
