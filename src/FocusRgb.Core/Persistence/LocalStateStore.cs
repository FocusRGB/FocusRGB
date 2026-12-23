using System.Collections.Concurrent;
using System.Security;
using System.Text;
using System.Text.Json;
using FocusRgb.Core.Configuration;
using FocusRgb.Core.Selection;
using static FocusRgb.Core.Persistence.StateFiles;

namespace FocusRgb.Core.Persistence
{
    /// <summary>
    /// Stores the app-owned local documents atomically in a caller-selected cross-platform directory.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Design",
        "CA1001:Types that own disposable fields should be disposable",
        Justification = "The process-lifetime semaphore has no unmanaged resource.")]
    public sealed class LocalStateStore : IApplicationStateStore
    {
        public const string SettingsFileName = "settings.json";
        public const string SettingsRecoveryFileName = "settings.last-known-good.json";
        public const string StateFileName = "state.json";
        public const string PreviewJournalFileName = "preview.json";
        public const string LayoutsFileName = "native-layouts.json";
        public const string LayoutsRecoveryFileName = "native-layouts.last-known-good.json";
        public const string NativeSetupFileName = "native-setup.json";
        public const string GameCatalogFileName = "games.json";
        public const string GameCatalogRecoveryFileName = "games.last-known-good.json";

        private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates =
            new(StringComparer.OrdinalIgnoreCase);
        private readonly string _directory;
        private readonly StateFiles _files;
        private readonly SemaphoreSlim _gate;

        public LocalStateStore(string directory)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(directory);
            _directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
            _files = new(_directory);
            _gate = Gates.GetOrAdd(_directory, static _ => new SemaphoreSlim(1, 1));
        }

        /// <summary>Loads all startup documents, seeding missing files and explicitly archiving invalid ones.</summary>
        public async Task<StartupResult> InitializeAsync(
            DateTimeOffset now,
            CancellationToken cancellationToken = default)
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            var currentFile = SettingsFileName;
            try
            {
                Directory.CreateDirectory(_directory);
                _files.CleanupTemporaryFiles();
                var recoveries = new List<RecoveryNotice>();
                if (File.Exists(_files.PathFor(PreviewJournalFileName)))
                {
                    recoveries.Add(_files.ArchiveInvalid(PreviewJournalFileName, "interrupted", now,
                        [new ConfigurationError { Path = "preview", Message = "An interrupted output preview was discarded. Only saved selection intent is restored." }]));
                }

                var settingsResult = await LoadSettingsAsync(now, recoveries, cancellationToken).ConfigureAwait(false);
                if (!settingsResult.IsSuccess)
                {
                    return StartupResult.Fail(settingsResult.Error!);
                }

                var settings = settingsResult.Settings!;
                currentFile = StateFileName;
                var stateResult = await LoadStateAsync(settings, now, recoveries, cancellationToken).ConfigureAwait(false);
                if (!stateResult.IsSuccess)
                {
                    return StartupResult.Fail(stateResult.Error!);
                }

                currentFile = NativeSetupFileName;
                var nativeResult = await LoadNativeSetupAsync(now, recoveries, cancellationToken).ConfigureAwait(false);
                if (!nativeResult.IsSuccess)
                {
                    return StartupResult.Fail(nativeResult.Error!);
                }

                currentFile = LayoutsFileName;
                var (layouts, error) = await LoadLayoutsAsync(now, recoveries, cancellationToken).ConfigureAwait(false);
                if (error is not null)
                {
                    return StartupResult.Fail(error);
                }

                currentFile = GameCatalogFileName;
                var gameResult = await LoadGameCatalogAsync(now, recoveries, cancellationToken).ConfigureAwait(false);
                if (!gameResult.IsSuccess)
                {
                    return StartupResult.Fail(gameResult.Error!);
                }

                var state = stateResult.State!;
                return StartupResult.Ok(new StartupSnapshot
                {
                    Settings = settings,
                    State = state,
                    NativeLayouts = layouts!,
                    NativeSetup = nativeResult.NativeSetup!,
                    GameCatalog = gameResult.Catalog!,
                    SettingsSource = settingsResult.Source!,
                    Desired = new SelectionDecision
                    {
                        ProfileId = state.Mode == "manual" ? state.ManualProfile! : state.LastSelectedProfile!,
                        Reason = stateResult.Reason!
                    },
                    Recoveries = recoveries
                });
            }
            catch (Exception exception) when (IsPersistenceException(exception))
            {
                return StartupResult.Fail(Error(currentFile, exception));
            }
            finally
            {
                _gate.Release();
            }
        }

        /// <summary>Journals a temporary override without replacing saved selection intent.</summary>
        public async Task<SaveResult> SavePreviewJournalAsync(string? profileId, CancellationToken cancellationToken = default)
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (profileId is not null)
                    return await _files.SerializeAndWriteAsync(PreviewJournalFileName,
                        () => JsonSerializer.Serialize(new { profileId, restore = "saved-selection-only" }), cancellationToken)
                        .ConfigureAwait(false);
                File.Delete(_files.PathFor(PreviewJournalFileName));
                return SaveResult.Ok();
            }
            catch (Exception exception) when (IsPersistenceException(exception))
            {
                return SaveResult.Fail(Error(PreviewJournalFileName, exception));
            }
            finally
            {
                _gate.Release();
            }
        }

        /// <summary>Saves the cached and manually entered game catalog.</summary>
        public async Task<SaveResult> SaveGameCatalogAsync(
            GameCatalogDocument catalog,
            CancellationToken cancellationToken = default)
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                return await SaveGameCatalogCoreAsync(catalog, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }

        private async Task<SaveResult> SaveGameCatalogCoreAsync(
            GameCatalogDocument catalog,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(catalog);
            var errors = GameCatalogJson.Validate(catalog);
            if (errors.Count > 0) return Invalid(GameCatalogFileName, errors);
            var saved = await _files.SerializeAndWriteAsync(
                GameCatalogFileName,
                () => GameCatalogJson.Serialize(catalog),
                cancellationToken).ConfigureAwait(false);
            if (!saved.IsSuccess) return saved;
            var recovery = await _files.SerializeAndWriteAsync(GameCatalogRecoveryFileName,
                () => GameCatalogJson.Serialize(catalog), cancellationToken).ConfigureAwait(false);
            return recovery.IsSuccess ? SaveResult.Ok() : SaveResult.Ok(recovery.Error);
        }

        /// <summary>Saves validated user settings without changing selection or native fallback files.</summary>
        public async Task<SaveResult> SaveSettingsAsync(
            SettingsDocument settings,
            CancellationToken cancellationToken = default)
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                return await SaveSettingsCoreAsync(settings, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }

        private async Task<SaveResult> SaveSettingsCoreAsync(
            SettingsDocument settings,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(settings);
            var errors = SettingsValidator.Validate(settings);
            if (errors.Count > 0)
            {
                return Invalid(SettingsFileName, errors);
            }

            var current = await _files.SerializeAndWriteAsync(
                SettingsFileName,
                () => SettingsJson.Serialize(settings),
                cancellationToken).ConfigureAwait(false);
            if (!current.IsSuccess) return current;
            var recovery = await _files.SerializeAndWriteAsync(
                SettingsRecoveryFileName,
                () => SettingsJson.Serialize(settings),
                cancellationToken).ConfigureAwait(false);
            return recovery.IsSuccess ? SaveResult.Ok() : SaveResult.Ok(recovery.Error);
        }

        /// <summary>Saves validated desired intent even when no integration can apply output.</summary>
        public async Task<SaveResult> SaveStateAsync(
            SelectionStateDocument state,
            SettingsDocument settings,
            CancellationToken cancellationToken = default)
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                return await SaveStateCoreAsync(state, settings, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }

        private async Task<SaveResult> SaveStateCoreAsync(
            SelectionStateDocument state,
            SettingsDocument settings,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(state);
            ArgumentNullException.ThrowIfNull(settings);
            var errors = StateJson.Validate(state)
                .Concat(StateJson.ValidateProfileReferences(state, settings))
                .ToList();
            if (errors.Count > 0)
            {
                return Invalid(StateFileName, errors);
            }

            return await _files.SerializeAndWriteAsync(
                StateFileName,
                () => StateJson.Serialize(state),
                cancellationToken).ConfigureAwait(false);
        }

        /// <summary>Saves native fallback only through an explicit native-setup operation.</summary>
        public async Task<SaveResult> SaveNativeSetupAsync(
            NativeSetupDocument nativeSetup,
            CancellationToken cancellationToken = default)
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                return await SaveNativeSetupCoreAsync(nativeSetup, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }

        private async Task<SaveResult> SaveNativeSetupCoreAsync(
            NativeSetupDocument nativeSetup,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(nativeSetup);
            var errors = NativeSetupJson.Validate(nativeSetup);
            if (errors.Count > 0)
            {
                return Invalid(NativeSetupFileName, errors);
            }

            return await _files.SerializeAndWriteAsync(
                NativeSetupFileName,
                () => NativeSetupJson.Serialize(nativeSetup),
                cancellationToken).ConfigureAwait(false);
        }

        private async Task<SettingsStartupResult> LoadSettingsAsync(
            DateTimeOffset now,
            List<RecoveryNotice> recoveries,
            CancellationToken cancellationToken)
        {
            var path = _files.PathFor(SettingsFileName);
            if (!File.Exists(path))
            {
                var missingFileRecovery = await LoadRecoverySettingsAsync(now, recoveries, cancellationToken).ConfigureAwait(false);
                if (missingFileRecovery is not null) return missingFileRecovery;
                var defaults = SettingsJson.LoadDefaults().Settings!;
                var save = await SaveSettingsCoreAsync(defaults, cancellationToken).ConfigureAwait(false);
                return save.IsSuccess
                    ? SettingsStartupResult.Ok(defaults, "defaults")
                    : SettingsStartupResult.Fail(save.Error!);
            }

            var json = await _files.ReadAllTextAsync(SettingsFileName, cancellationToken).ConfigureAwait(false);
            var loaded = SettingsJson.Load(json);
            if (loaded.IsSuccess)
            {
                var loadedVersion = ReadSchemaVersion(json);
                if (loadedVersion < SettingsJson.CurrentSchemaVersion)
                {
                    _files.BackupFile(SettingsFileName, $"schema-{loadedVersion}", now);
                    var save = await SaveSettingsCoreAsync(loaded.Settings!, cancellationToken).ConfigureAwait(false);
                    if (!save.IsSuccess) return SettingsStartupResult.Fail(save.Error!);
                }
                else
                {
                    var recoverySave = await _files.SerializeAndWriteAsync(
                        SettingsRecoveryFileName,
                        () => SettingsJson.Serialize(loaded.Settings!),
                        cancellationToken).ConfigureAwait(false);
                    if (!recoverySave.IsSuccess)
                    {
                        recoveries.Add(new RecoveryNotice
                        {
                            FileName = recoverySave.Error!.FileName,
                            Message = $"Could not refresh the last-known-good copy: {recoverySave.Error.Message}"
                        });
                    }
                }
                return SettingsStartupResult.Ok(loaded.Settings!, "current");
            }
            if (HasUnsupportedVersion(json, SettingsJson.CurrentSchemaVersion))
            {
                return SettingsStartupResult.Fail(InvalidDocument(SettingsFileName, loaded.Errors));
            }

            var recovery = _files.ArchiveInvalid(SettingsFileName, "corrupt", now, loaded.Errors);
            recoveries.Add(recovery);
            var recovered = await LoadRecoverySettingsAsync(now, recoveries, cancellationToken).ConfigureAwait(false);
            if (recovered is not null) return recovered;
            var replacement = SettingsJson.LoadDefaults().Settings!;
            var result = await SaveSettingsCoreAsync(replacement, cancellationToken).ConfigureAwait(false);
            return result.IsSuccess
                ? SettingsStartupResult.Ok(replacement, "defaults")
                : SettingsStartupResult.Fail(result.Error!);
        }

        private async Task<StateStartupResult> LoadStateAsync(
            SettingsDocument settings,
            DateTimeOffset now,
            List<RecoveryNotice> recoveries,
            CancellationToken cancellationToken)
        {
            var path = _files.PathFor(StateFileName);
            if (!File.Exists(path))
            {
                return await SaveFirstRunStateAsync(settings, now, SelectionReason.FirstRun(), cancellationToken).ConfigureAwait(false);
            }

            var json = await _files.ReadAllTextAsync(StateFileName, cancellationToken).ConfigureAwait(false);
            var loaded = StateJson.Load(json);
            if (!loaded.IsSuccess)
            {
                if (HasUnsupportedVersion(json, 1))
                {
                    return StateStartupResult.Fail(InvalidDocument(StateFileName, loaded.Errors));
                }

                recoveries.Add(_files.ArchiveInvalid(StateFileName, "corrupt", now, loaded.Errors));
                return await SaveFirstRunStateAsync(settings, now, SelectionReason.InvalidStateReset(), cancellationToken).ConfigureAwait(false);
            }

            var referenceErrors = StateJson.ValidateProfileReferences(loaded.State!, settings);
            if (referenceErrors.Count > 0)
            {
                recoveries.Add(_files.ArchiveInvalid(StateFileName, "invalid", now, referenceErrors));
                return await SaveFirstRunStateAsync(
                    settings,
                    now,
                    SelectionReason.InvalidStateReset(),
                    cancellationToken).ConfigureAwait(false);
            }

            return StateStartupResult.Ok(loaded.State!, SelectionReason.Restored());
        }

        private async Task<StateStartupResult> SaveFirstRunStateAsync(
            SettingsDocument settings,
            DateTimeOffset now,
            SelectionReason reason,
            CancellationToken cancellationToken)
        {
            var state = StateJson.CreateFirstRun(settings.Selection!.DefaultProfile!, now.ToUniversalTime());
            var save = await SaveStateCoreAsync(state, settings, cancellationToken).ConfigureAwait(false);
            return save.IsSuccess
                ? StateStartupResult.Ok(state, reason)
                : StateStartupResult.Fail(save.Error!);
        }

        private async Task<NativeStartupResult> LoadNativeSetupAsync(
            DateTimeOffset now,
            List<RecoveryNotice> recoveries,
            CancellationToken cancellationToken)
        {
            var path = _files.PathFor(NativeSetupFileName);
            if (!File.Exists(path))
            {
                var initial = NativeSetupJson.CreateDefault();
                var save = await SaveNativeSetupCoreAsync(initial, cancellationToken).ConfigureAwait(false);
                return save.IsSuccess
                    ? NativeStartupResult.Ok(initial)
                    : NativeStartupResult.Fail(save.Error!);
            }

            var json = await _files.ReadAllTextAsync(NativeSetupFileName, cancellationToken).ConfigureAwait(false);
            var loaded = NativeSetupJson.Load(json);
            if (loaded.IsSuccess)
            {
                return NativeStartupResult.Ok(loaded.NativeSetup!);
            }
            if (HasUnsupportedVersion(json, 1))
            {
                return NativeStartupResult.Fail(InvalidDocument(NativeSetupFileName, loaded.Errors));
            }

            recoveries.Add(_files.ArchiveInvalid(NativeSetupFileName, "corrupt", now, loaded.Errors));
            var replacement = NativeSetupJson.CreateDefault();
            var result = await SaveNativeSetupCoreAsync(replacement, cancellationToken).ConfigureAwait(false);
            return result.IsSuccess
                ? NativeStartupResult.Ok(replacement)
                : NativeStartupResult.Fail(result.Error!);
        }

        private async Task<(NativeLayoutsDocument?, PersistenceError?)> LoadLayoutsAsync(
            DateTimeOffset now, List<RecoveryNotice> recoveries, CancellationToken cancellationToken)
        {
            NativeLayoutsDocument? layouts = null;
            foreach (var file in new[] { LayoutsFileName, LayoutsRecoveryFileName })
            {
                if (!File.Exists(_files.PathFor(file)))
                {
                    continue;
                }
                var json = await _files.ReadAllTextAsync(file, cancellationToken).ConfigureAwait(false);
                if (HasUnsupportedVersion(json, 1))
                {
                    return (null, new PersistenceError { FileName = file, Message = "Unsupported native layout version." });
                }
                if (layouts is not null)
                {
                    break;
                }
                layouts = NativeLayoutsJson.Load(json, out var errors);
                if (layouts is null)
                {
                    recoveries.Add(_files.ArchiveInvalid(file, "corrupt", now, errors));
                }
                else if (file == LayoutsRecoveryFileName)
                {
                    recoveries.Add(new() { FileName = LayoutsFileName, Message = "Restored native layouts from the last-known-good copy." });
                }
            }

            layouts ??= NativeLayoutsDocument.CreateDefault();
            var result = await WriteLayoutsAsync(layouts, !File.Exists(_files.PathFor(LayoutsFileName)), cancellationToken)
                .ConfigureAwait(false);
            if (result.Warning is { } warning)
            {
                recoveries.Add(new() { FileName = warning.FileName, Message = warning.Message });
            }
            return (layouts, result.Error);
        }

        public async Task<SaveResult> SaveLayoutsAsync(NativeLayoutsDocument layouts, CancellationToken cancellationToken = default)
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                foreach (var file in new[] { LayoutsFileName, LayoutsRecoveryFileName })
                {
                    if (File.Exists(_files.PathFor(file))
                        && HasUnsupportedVersion(await _files.ReadAllTextAsync(file, cancellationToken).ConfigureAwait(false), 1))
                    {
                        return SaveResult.Fail(new() { FileName = file, Message = "Unsupported native layout version." });
                    }
                }
                return await WriteLayoutsAsync(layouts, true, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (IsPersistenceException(exception))
            {
                return SaveResult.Fail(Error(LayoutsFileName, exception));
            }
            finally
            {
                _gate.Release();
            }
        }

        private async Task<SaveResult> WriteLayoutsAsync(NativeLayoutsDocument layouts, bool writePrimary,
            CancellationToken cancellationToken)
        {
            var errors = NativeLayoutsJson.Validate(layouts);
            if (errors.Count > 0)
            {
                return Invalid(LayoutsFileName, errors);
            }
            var json = NativeLayoutsJson.Serialize(layouts);
            if (writePrimary)
            {
                var saved = await _files.SerializeAndWriteAsync(LayoutsFileName, () => json, cancellationToken).ConfigureAwait(false);
                if (!saved.IsSuccess)
                {
                    return saved;
                }
            }
            var backup = await _files.SerializeAndWriteAsync(LayoutsRecoveryFileName, () => json, cancellationToken).ConfigureAwait(false);
            return SaveResult.Ok(backup.Error);
        }

        private async Task<GameCatalogStartupResult> LoadGameCatalogAsync(
            DateTimeOffset now,
            List<RecoveryNotice> recoveries,
            CancellationToken cancellationToken)
        {
            var path = _files.PathFor(GameCatalogFileName);
            if (!File.Exists(path))
            {
                var recovered = await RecoverGameCatalogAsync(now, recoveries, cancellationToken).ConfigureAwait(false);
                if (recovered is not null) return recovered;
                var initial = GameCatalogJson.CreateDefault();
                var save = await SaveGameCatalogCoreAsync(initial, cancellationToken).ConfigureAwait(false);
                return save.IsSuccess
                    ? GameCatalogStartupResult.Ok(initial)
                    : GameCatalogStartupResult.Fail(save.Error!);
            }

            var json = await _files.ReadAllTextAsync(GameCatalogFileName, cancellationToken).ConfigureAwait(false);
            var loaded = GameCatalogJson.Load(json);
            if (loaded.IsSuccess)
            {
                var refreshed = await _files.SerializeAndWriteAsync(GameCatalogRecoveryFileName,
                    () => GameCatalogJson.Serialize(loaded.Catalog!), cancellationToken).ConfigureAwait(false);
                if (!refreshed.IsSuccess)
                {
                    recoveries.Add(new RecoveryNotice
                    {
                        FileName = GameCatalogRecoveryFileName,
                        Message = $"Could not refresh the game catalog recovery copy: {refreshed.Error!.Message}"
                    });
                }
                return GameCatalogStartupResult.Ok(loaded.Catalog!);
            }
            if (HasUnsupportedVersion(json, GameCatalogJson.CurrentSchemaVersion))
                return GameCatalogStartupResult.Fail(InvalidDocument(GameCatalogFileName, loaded.Errors));

            recoveries.Add(_files.ArchiveInvalid(GameCatalogFileName, "corrupt", now, loaded.Errors));
            var recovery = await RecoverGameCatalogAsync(now, recoveries, cancellationToken).ConfigureAwait(false);
            if (recovery is not null) return recovery;
            var replacement = GameCatalogJson.CreateDefault();
            var result = await SaveGameCatalogCoreAsync(replacement, cancellationToken).ConfigureAwait(false);
            return result.IsSuccess
                ? GameCatalogStartupResult.Ok(replacement)
                : GameCatalogStartupResult.Fail(result.Error!);
        }

        private async Task<GameCatalogStartupResult?> RecoverGameCatalogAsync(
            DateTimeOffset now,
            List<RecoveryNotice> recoveries,
            CancellationToken cancellationToken)
        {
            if (!File.Exists(_files.PathFor(GameCatalogRecoveryFileName))) return null;
            var json = await _files.ReadAllTextAsync(GameCatalogRecoveryFileName, cancellationToken).ConfigureAwait(false);
            var loaded = GameCatalogJson.Load(json);
            if (!loaded.IsSuccess)
            {
                recoveries.Add(_files.ArchiveInvalid(GameCatalogRecoveryFileName, "corrupt", now, loaded.Errors));
                return null;
            }
            var restored = await _files.SerializeAndWriteAsync(GameCatalogFileName,
                () => GameCatalogJson.Serialize(loaded.Catalog!), cancellationToken).ConfigureAwait(false);
            if (!restored.IsSuccess) return GameCatalogStartupResult.Fail(restored.Error!);
            recoveries.Add(new RecoveryNotice
            {
                FileName = GameCatalogFileName,
                Message = "Restored game catalog from its last-known-good copy."
            });
            return GameCatalogStartupResult.Ok(loaded.Catalog!);
        }

        private async Task<SettingsStartupResult?> LoadRecoverySettingsAsync(
            DateTimeOffset now,
            List<RecoveryNotice> recoveries,
            CancellationToken cancellationToken)
        {
            var path = _files.PathFor(SettingsRecoveryFileName);
            if (!File.Exists(path)) return null;
            var json = await _files.ReadAllTextAsync(SettingsRecoveryFileName, cancellationToken).ConfigureAwait(false);
            var loaded = SettingsJson.Load(json);
            if (loaded.IsSuccess)
            {
                var save = await SaveSettingsCoreAsync(loaded.Settings!, cancellationToken).ConfigureAwait(false);
                return save.IsSuccess
                    ? SettingsStartupResult.Ok(loaded.Settings!, "last-known-good")
                    : SettingsStartupResult.Fail(save.Error!);
            }

            if (HasUnsupportedVersion(json, SettingsJson.CurrentSchemaVersion))
                return SettingsStartupResult.Fail(InvalidDocument(SettingsRecoveryFileName, loaded.Errors));

            recoveries.Add(_files.ArchiveInvalid(SettingsRecoveryFileName, "corrupt", now, loaded.Errors));
            return null;
        }

        private static int? ReadSchemaVersion(string json)
        {
            try
            {
                using var document = JsonDocument.Parse(json, new JsonDocumentOptions
                {
                    AllowTrailingCommas = true,
                    CommentHandling = JsonCommentHandling.Skip
                });
                return document.RootElement.ValueKind == JsonValueKind.Object
                    && document.RootElement.TryGetProperty("schemaVersion", out var version)
                    && version.ValueKind == JsonValueKind.Number
                    && version.TryGetInt32(out var value)
                    ? value
                    : null;
            }
            catch (JsonException)
            {
                return null;
            }
        }

        private static bool HasUnsupportedVersion(string json, int supportedVersion) =>
            ReadSchemaVersion(json) > supportedVersion;

        private static SaveResult Invalid(string fileName, IReadOnlyList<ConfigurationError> errors) =>
            SaveResult.Fail(InvalidDocument(fileName, errors));

        private static PersistenceError InvalidDocument(
            string fileName,
            IReadOnlyList<ConfigurationError> errors) => new()
            {
                FileName = fileName,
                Message = FormatErrors(errors)
            };

        internal static string FormatErrors(IReadOnlyList<ConfigurationError> errors) =>
            string.Join("; ", errors.Select(error => $"{error.Path}: {error.Message}"));

        private sealed class SettingsStartupResult
        {
            public bool IsSuccess => Settings is not null;
            public SettingsDocument? Settings { get; private init; }
            public string? Source { get; private init; }
            public PersistenceError? Error { get; private init; }
            public static SettingsStartupResult Ok(SettingsDocument settings, string source) => new()
            {
                Settings = settings,
                Source = source
            };
            public static SettingsStartupResult Fail(PersistenceError error) => new() { Error = error };
        }

        private sealed class StateStartupResult
        {
            public bool IsSuccess => State is not null;
            public SelectionStateDocument? State { get; private init; }
            public SelectionReason? Reason { get; private init; }
            public PersistenceError? Error { get; private init; }
            public static StateStartupResult Ok(SelectionStateDocument state, SelectionReason reason) => new()
            {
                State = state,
                Reason = reason
            };
            public static StateStartupResult Fail(PersistenceError error) => new() { Error = error };
        }

        private sealed class NativeStartupResult
        {
            public bool IsSuccess => NativeSetup is not null;
            public NativeSetupDocument? NativeSetup { get; private init; }
            public PersistenceError? Error { get; private init; }
            public static NativeStartupResult Ok(NativeSetupDocument nativeSetup) => new()
            {
                NativeSetup = nativeSetup
            };
            public static NativeStartupResult Fail(PersistenceError error) => new() { Error = error };
        }

        private sealed class GameCatalogStartupResult
        {
            public bool IsSuccess => Catalog is not null;
            public GameCatalogDocument? Catalog { get; private init; }
            public PersistenceError? Error { get; private init; }
            public static GameCatalogStartupResult Ok(GameCatalogDocument catalog) => new() { Catalog = catalog };
            public static GameCatalogStartupResult Fail(PersistenceError error) => new() { Error = error };
        }
    }
}
