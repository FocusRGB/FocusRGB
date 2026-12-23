using FocusRgb.App.Plugins.Runtime;
using FocusRgb.App.Plugins.Packages;
using FocusRgb.App.ViewModels.Pages;
using FocusRgb.App.ViewModels.Items;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using FocusRgb.App.Diagnostics;
using FocusRgb.Core.Commands;
using FocusRgb.Core.Configuration;
using FocusRgb.Core.Coordination;
using FocusRgb.Core.Persistence;
using FocusRgb.Core.Protocol;
using FocusRgb.Core.Rendering;
using FocusRgb.Core.Selection;

namespace FocusRgb.App.ViewModels
{
    /// <summary>Connects the desktop shell to persisted local selection and profile state.</summary>
    public sealed class MainWindowViewModel : INotifyPropertyChanged
    {
        public ProfilePageViewModel Profile { get; }
        public GroupsPageViewModel Groups { get; }
        public GamePageViewModel Game { get; }
        public PreferencesPageViewModel Preferences { get; }
        public DevicePageViewModel Device { get; }
        public PluginPageViewModel Plugin { get; }

        internal bool IsProfileDirty => Profile.IsProfileDirty;
        internal bool IsApplicationSettingsDirty => Preferences.IsApplicationSettingsDirty;
        internal void RefreshDrivers() => Device.RefreshDrivers();
        internal void ReloadProfileDraft(bool sourceChanged) => Profile.ReloadProfileDraft(sourceChanged);
        internal Task RefreshProfileResourcesAsync(CancellationToken cancellationToken = default) =>
            Profile.RefreshProfileResourcesAsync(cancellationToken);

        internal void RaiseChanged(string property) => PropertyChanged?.Invoke(this, new(property));

        internal const string SettingsConflictMessage =
            "Settings changed elsewhere. Reload the saved settings before saving this draft.";
        private bool _isManual = true;
        internal readonly ApplicationStateService? _applicationState;
        internal readonly IPluginOutputGateway? _pluginGateway;
        internal SettingsDocument _settings;
        internal GameCatalogDocument _gameCatalog;
        private SelectionStateDocument? _selectionState;
        private SelectionReason _selectionReason = FocusRgb.Core.Selection.SelectionReason.Manual();
        internal SelectionRuntimeStatus? _runtimeStatus;
        internal long _settingsRevision;
        private bool _hasSettingsConflict;
        private string _runtimeStatusMessage = "Preview state; runtime persistence is not connected.";
        private bool _isRuntimeCommandPending;
        private ProfileOptionViewModel _selectedProfile;
        private string? _selectedDetectedExecutable;
        private string _startupStatusMessage = "";
        internal NativeLayoutsDocument _layouts;
        public LayoutEditorViewModel LayoutEditor { get; }

        private void LayoutsSaved(NativeLayoutsDocument layouts)
        {
            _layouts = layouts;
            if (IsBuiltIn && Profile.SelectedProfileLayout?.ResourceId is { } id)
            {
                Profile.ProfileLayoutOptions.Clear();
                Profile.SelectedProfileLayout = ProfilePageViewModel.LoadNativeOptions(Profile.ProfileLayoutOptions,
                    layouts.Layouts.Select(item => (item.Id, item.Name)), id);
            }
        }
        private int _settingsSavePending;
        private string? _settingsSaveWarning;
        private DateTimeOffset _observationRetryAfter;
        private int _pluginActionPending;
        internal IReadOnlyList<InstalledPluginInfo> _installedPluginInventory = [];
        internal Func<OfficialPluginListing, bool> _isPluginCached = _ => false;

        private MainWindowViewModel(
            ObservableCollection<ProfileOptionViewModel> profiles,
            ProfileOptionViewModel selectedProfile,
            MappingEditorViewModel mappingEditor,
            SettingsDocument settings,
            GameCatalogDocument gameCatalog,
            SelectionStateDocument? selectionState,
            ApplicationStateService? applicationState,
            IPluginOutputGateway? pluginGateway,
            SelectionReason? selectionReason,
            SelectionRuntimeStatus? runtimeStatus,
            bool canMinimizeToTray,
            NativeLayoutsDocument layouts, IScreenCapture? capture)
        {
            Profile = new(this);
            Groups = new(this);
            Game = new(this);
            Preferences = new(this);
            Device = new(this);
            Plugin = new(this);
            _capture = capture;
            _layouts = layouts;
            Profiles = profiles;
            _selectedProfile = selectedProfile;
            var activeId = runtimeStatus?.Desired.ProfileId ?? selectedProfile.Id;
            var choice = settings.Profiles!.FirstOrDefault(p => p.Id == activeId)?.BuiltIn;
            LayoutEditor = new(layouts, choice ?? BuiltInSelection.Default, applicationState, LayoutsSaved);
            MappingEditor = mappingEditor;
            _settings = settings;
            Preferences.RefreshLightingSources();
            _gameCatalog = gameCatalog;
            _selectionState = selectionState;
            _applicationState = applicationState;
            _pluginGateway = pluginGateway;
            _runtimeStatus = runtimeStatus;
            _settingsRevision = applicationState?.Current.SettingsRevision ?? 0;
            CanMinimizeToTray = canMinimizeToTray;
            if (selectionReason is not null) _selectionReason = selectionReason;
            if (applicationState is not null)
                _runtimeStatusMessage = runtimeStatus?.AppliedDetail ?? "Local runtime is ready; no output integration is connected.";
            Profile.EditingProfile = profiles.Count > 0 ? profiles[0] : null;
            Groups.EditingApplicationGroup = ApplicationGroups.Count > 0 ? ApplicationGroups[0] : null;
            Game.ReloadGameProjection();
            Preferences.LoadApplicationSettings();
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        public ObservableCollection<ProfileOptionViewModel> Profiles { get; }
        public MappingEditorViewModel MappingEditor { get; internal set; }
        public ObservableCollection<ApplicationGroupViewModel> ApplicationGroups => MappingEditor.ApplicationGroups;
        public ObservableCollection<string> DetectedExecutables { get; } = [];
        public ObservableCollection<string> IntegrationStatuses { get; } = ["No plugins configured."];
        public bool ConflictsWithOfficial(string id) => Plugin._officialPluginCatalog.Any(item => item.Id == id)
            || Device._driverCatalog.Any(item => item.Id == id)
            || _installedPluginInventory.Any(item => item.Id == id && item.IsOfficial);

        public bool CanMinimizeToTray { get; }

        internal readonly IScreenCapture? _capture;
        public string? SelectedDetectedExecutable { get => _selectedDetectedExecutable; set => Set(ref _selectedDetectedExecutable, value); }
        public string RuntimeStatusMessage { get => _runtimeStatusMessage; private set => Set(ref _runtimeStatusMessage, value); }
        public string StartupStatusMessage { get => _startupStatusMessage; private set => Set(ref _startupStatusMessage, value); }
        public bool HasStartupStatus => !string.IsNullOrWhiteSpace(StartupStatusMessage);
        public bool IsRuntimeCommandPending { get => _isRuntimeCommandPending; private set => Set(ref _isRuntimeCommandPending, value); }
        public bool IsSettingsSavePending => Volatile.Read(ref _settingsSavePending) != 0;
        public bool HasSettingsConflict
        {
            get => _hasSettingsConflict;
            private set => Set(ref _hasSettingsConflict, value);
        }
        internal string PluginLabel(string id) =>
            _installedPluginInventory.FirstOrDefault(plugin => plugin.Id == id)?.DisplayName ?? PluginInventory.DisplayNameFor(id);

        public bool IsBuiltIn => _settings.Application!.LightingSource == "built-in";

        public bool IsPluginActionPending => Volatile.Read(ref _pluginActionPending) != 0;
        public IReadOnlyList<string> EnabledPluginIds => _settings.Plugins!.Enabled!.ToArray();
        public bool ShouldMinimizeOnClose => CanMinimizeToTray
            && _settings.Application!.CloseButtonBehavior == "minimize-to-tray";
        public string SavedApplicationTheme => _settings.Application!.Theme!;
        public string SavedCloseButtonBehavior => _settings.Application!.CloseButtonBehavior!;
        public bool SavedStartMinimized => _settings.Application!.StartMinimized!.Value;
        public bool SavedVerboseLogging => _settings.Application!.VerboseLogging!.Value;
        public bool SavedDebuggingMode => _settings.Application!.DebuggingMode == true;
        public TimeSpan ApplicationObservationInterval => IsAutomatic
            ? TimeSpan.FromMilliseconds(100)
            : TimeSpan.FromSeconds(5);

        public bool IsManual
        {
            get => _isManual;
            set
            {
                if (_isManual == value)
                {
                    return;
                }

                _isManual = value;
                NotifyStateChanged();
            }
        }

        public bool IsAutomatic
        {
            get => !IsManual;
            set
            {
                if (value)
                {
                    IsManual = false;
                }
            }
        }

        public ProfileOptionViewModel SelectedProfile
        {
            get => _selectedProfile;
            set
            {
                ArgumentNullException.ThrowIfNull(value);
                if (ReferenceEquals(_selectedProfile, value))
                {
                    return;
                }

                _selectedProfile = value;
                NotifyStateChanged();
            }
        }

        public string DesiredProfileName => SelectedProfile.DisplayName;
        public string AppliedProfileName
        {
            get
            {
                if (_applicationState is null) return $"{SelectedProfile.DisplayName} (preview)";
                if (_runtimeStatus?.Applied is { } applied
                    && applied.Bindings.Any(binding => binding.Outcome is "applied" or "unverified"))
                {
                    var name = Profiles.FirstOrDefault(profile => profile.Id == applied.ProfileId)?.DisplayName
                        ?? applied.ProfileId;
                    return applied.Bindings.Any(binding => binding.Outcome == "unverified")
                        ? $"{name} (unverified)"
                        : name;
                }
                return _runtimeStatus?.Pending.Count > 0 && _runtimeStatus.Pending[0] is { } pending
                    ? $"Not applied ({pending.ReasonCode})"
                    : "Not applied";
            }
        }
        public bool HasReleaseWarning => _runtimeStatus?.Pending.Any(item => item.ReasonCode == "release-unconfirmed") == true;
        public bool HasRecoveryNotification => _runtimeStatus?.Notifications.Count > 0;
        public string RecoveryNotificationMessage => HasRecoveryNotification
            ? $"Plugin '{_runtimeStatus!.Notifications[0].PluginId}' recovered. Resume current lighting intent?"
            : string.Empty;
        public string SelectionReason => _applicationState is null
            ? IsManual
                ? "Manual preview selection; no command was sent."
                : "Automatic preview mode; waiting for a stable application observation."
            : DescribeReason(_selectionReason);

        public async Task SelectProfileAsync(
            ProfileOptionViewModel profile,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(profile);
            if (_applicationState is null || _selectionState is null)
            {
                SelectedProfile = profile;
                return;
            }

            await RunRuntimeCommandAsync(
                () => _applicationState.SelectProfileAsync(
                    profile.Id,
                    DateTimeOffset.UtcNow,
                    cancellationToken: cancellationToken),
                $"Selected {profile.DisplayName} in manual mode.");
        }

        public async Task SetModeAsync(bool manual, CancellationToken cancellationToken = default)
        {
            if (_applicationState is null || _selectionState is null)
            {
                IsManual = manual;
                return;
            }

            await RunRuntimeCommandAsync(
                () => _applicationState.SetModeAsync(
                    manual ? "manual" : "automatic",
                    DateTimeOffset.UtcNow,
                    cancellationToken: cancellationToken),
                manual
                    ? "Manual mode saved."
                    : "Automatic mode saved; waiting for an application match.");
        }

        public async Task<bool> SaveRuntimeStateAsync(CancellationToken cancellationToken = default)
        {
            if (_applicationState is null || _selectionState is null) return true;
            var result = await _applicationState.SaveCurrentAsync(
                DateTimeOffset.UtcNow,
                source: "shutdown",
                cancellationToken: cancellationToken);
            if (!result.IsSuccess)
            {
                RuntimeStatusMessage = $"Could not save before quitting: {result.ErrorMessage}";
                return false;
            }

            ApplyApplicationSnapshot(result.Snapshot);
            RuntimeStatusMessage = "Selection state saved. FocusRGB can quit safely.";
            return true;
        }

        public async Task RespondToRecoveryAsync(
            bool accept,
            string? pluginId = null,
            CancellationToken cancellationToken = default)
        {
            var status = _runtimeStatus;
            if (_applicationState is null || _selectionState is null
                || status is null || status.Notifications.Count == 0)
            {
                return;
            }
            var notification = status.Notifications.FirstOrDefault(item => pluginId is null || item.PluginId == pluginId);
            if (notification is null) { return; }

            await RunRuntimeCommandAsync(
                () => _applicationState.RespondToNotificationAsync(
                    notification.Id,
                    accept ? "accept" : "decline",
                    cancellationToken: cancellationToken),
                accept ? "Recovered plugin accepted for current intent." : "Recovered plugin remains inactive.");
        }

        public void NotifyWindowHidden() =>
            RuntimeStatusMessage = "FocusRGB is still running in the system tray.";

        internal bool HasUnsavedChanges(EditorDrafts editors) =>
            editors.HasFlag(EditorDrafts.Settings) && Preferences.IsApplicationSettingsDirty
            || editors.HasFlag(EditorDrafts.FocusLibrary) && MappingEditor.IsDirty
            || editors.HasFlag(EditorDrafts.Layouts) && (LayoutEditor.IsDirty || !LayoutEditor.CanEdit)
            || editors.HasFlag(EditorDrafts.Profiles) && Profile.IsProfileDirty;

        internal async Task<bool> SaveUnsavedChangesAsync(EditorDrafts editors)
        {
            if (IsSettingsSavePending || HasSettingsConflict) return false;
            if (editors.HasFlag(EditorDrafts.Settings) && Preferences.IsApplicationSettingsDirty
                && !await Preferences.SaveApplicationSettingsAsync()) return false;
            if (editors.HasFlag(EditorDrafts.Layouts) && LayoutEditor.IsDirty)
            {
                await LayoutEditor.SaveAsync();
                if (LayoutEditor.IsDirty)
                {
                    return false;
                }
            }
            if (editors.HasFlag(EditorDrafts.Profiles) && Profile.IsProfileDirty)
            {
                await Profile.SaveProfileAsync();
                if (Profile.IsProfileDirty) return false;
            }
            if (editors.HasFlag(EditorDrafts.FocusLibrary) && MappingEditor.IsDirty)
            {
                if (MappingEditor.HasEditor) await SaveEditingFocusAsync(false);
                else await SaveMappingsAsync();
            }
            return !HasUnsavedChanges(editors);
        }

        internal void DiscardUnsavedChanges(EditorDrafts editors)
        {
            if (editors.HasFlag(EditorDrafts.Settings)) Preferences.CancelApplicationSettings();
            if (editors.HasFlag(EditorDrafts.FocusLibrary)) MappingEditor.Cancel();
            if (editors.HasFlag(EditorDrafts.Layouts))
            {
                LayoutEditor.Cancel();
            }
            if (editors.HasFlag(EditorDrafts.Profiles)) Profile.CancelProfile();
        }


        public void ReportUnexpectedError(string message) => RuntimeStatusMessage = message;

        public void SetIntegrationStatuses(IEnumerable<string> statuses)
        {
            IntegrationStatuses.Clear();
            foreach (var status in statuses) IntegrationStatuses.Add(status);
            if (IntegrationStatuses.Count == 0) IntegrationStatuses.Add("No plugins configured.");
        }

        public void SetInstalledPlugins(IEnumerable<InstalledPluginInfo> plugins)
        {
            _installedPluginInventory = plugins.ToArray();
            Preferences.RefreshLightingSources();
            Plugin.RefreshPluginLists();
        }

        public void ReportPluginAction(string message, bool driver = false)
        {
            if (driver) { Device.DeviceActionStatus = message; }
            else { Plugin.PluginsStatus = message; }
        }

        public bool BeginPluginAction()
        {
            if (Interlocked.CompareExchange(ref _pluginActionPending, 1, 0) != 0) return false;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsPluginActionPending)));
            return true;
        }

        public void EndPluginAction()
        {
            Interlocked.Exchange(ref _pluginActionPending, 0);
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsPluginActionPending)));
        }

        public async Task ObserveApplicationsAsync(
            ApplicationObservation observation,
            CancellationToken cancellationToken = default)
        {
            var detected = observation.RunningExecutables
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Order(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            foreach (var executable in DetectedExecutables.Where(existing =>
                !detected.Contains(existing, StringComparer.OrdinalIgnoreCase)).ToArray())
                DetectedExecutables.Remove(executable);
            foreach (var executable in detected.Where(candidate =>
                !DetectedExecutables.Contains(candidate, StringComparer.OrdinalIgnoreCase)))
                DetectedExecutables.Add(executable);
            for (var index = 0; index < detected.Length; index++)
            {
                var currentIndex = DetectedExecutables.IndexOf(detected[index]);
                if (currentIndex >= 0 && currentIndex != index) DetectedExecutables.Move(currentIndex, index);
            }
            if (SelectedDetectedExecutable is not null
                && !DetectedExecutables.Contains(SelectedDetectedExecutable, StringComparer.OrdinalIgnoreCase))
                SelectedDetectedExecutable = null;

            if (_applicationState is null || _selectionState is null || _selectionState.Mode != "automatic") return;
            var now = DateTimeOffset.UtcNow;
            if (now < _observationRetryAfter) return;
            var previousState = _selectionState;
            var previousReason = _selectionReason;
            var result = await _applicationState.ObserveAsync(observation, now, cancellationToken);
            if (!result.IsSuccess)
            {
                RuntimeStatusMessage = result.ErrorMessage!;
                _observationRetryAfter = now.AddSeconds(10);
                return;
            }
            var changed = previousState.UpdatedAt != result.Snapshot.SelectionState.UpdatedAt
                || previousReason.Kind != result.Snapshot.SelectionReason.Kind
                || previousReason.RuleId != result.Snapshot.SelectionReason.RuleId;
            if (!changed) return;
            _observationRetryAfter = default;
            ApplyApplicationSnapshot(result.Snapshot);
            RuntimeStatusMessage = result.Snapshot.RuntimeStatus!.AppliedDetail;
        }

        public Task SaveMappingsAsync(CancellationToken cancellationToken = default) =>
            SaveMappingsCoreAsync(false, false, cancellationToken);

        public async Task SaveMappingOrderAsync(CancellationToken cancellationToken = default)
        {
            if (!BeginSettingsSave()) return;
            try
            {
                var saved = _settings.Rules!.ToDictionary(rule => rule.Id!, StringComparer.Ordinal);
                if (MappingEditor.Mappings.Any(item => !saved.ContainsKey(item.Id)))
                {
                    MappingEditor.ReportSaveFailure("Save or cancel the new Focus before reordering.");
                    return;
                }
                // Save only list membership/order; keep the separate Focus editor draft untouched.
                var rules = MappingEditor.Mappings.Select(item => saved[item.Id]).ToList();
                var error = await SaveCandidateAsync(WithMappings(_settings.ApplicationGroups!, rules), cancellationToken);
                if (error is not null)
                {
                    MappingEditor.RestoreSavedOrder();
                    MappingEditor.ReportSaveFailure(error);
                    return;
                }
                MappingEditor.AcceptSavedOrder();
            }
            catch (OperationCanceledException)
            {
                MappingEditor.RestoreSavedOrder();
                throw;
            }
            finally { EndSettingsSave(); }
        }

        public Task SaveEditingFocusAsync(bool saveAs, CancellationToken cancellationToken = default) =>
            SaveMappingsCoreAsync(true, saveAs, cancellationToken);

        private async Task SaveMappingsCoreAsync(bool saveEditor, bool saveAs, CancellationToken cancellationToken)
        {
            if (!BeginSettingsSave()) return;
            try
            {
                if (saveEditor && !MappingEditor.CommitEditing(saveAs)) return;
                var candidate = WithMappings(CreateApplicationGroupSettings(), MappingEditor.CreateRuleSettings());
                var error = await SaveCandidateAsync(candidate, cancellationToken);
                if (error is not null)
                {
                    MappingEditor.ReportSaveFailure(error);
                    return;
                }

                MappingEditor.Apply();
            }
            finally
            {
                EndSettingsSave();
            }
        }

        public static MainWindowViewModel CreatePreview(NativeLayoutsDocument? layouts = null)
        {
            var result = SettingsJson.LoadDefaults();
            if (!result.IsSuccess || result.Settings is null)
            {
                throw new InvalidOperationException("Validated default profiles are unavailable.");
            }

            return Create(
                result.Settings,
                GameCatalogJson.CreateDefault(),
                null, null, null, null, null,
                canMinimizeToTray: true, layouts: layouts);
        }

        public static MainWindowViewModel CreatePreview(SettingsDocument settings)
            => Create(
                settings,
                GameCatalogJson.CreateDefault(),
                null, null, null, null, null,
                canMinimizeToTray: true);

        public static MainWindowViewModel CreatePreview(
            SettingsDocument settings,
            GameCatalogDocument gameCatalog)
            => Create(settings, gameCatalog, null, null, null, null, null, canMinimizeToTray: true);

        public static MainWindowViewModel CreatePersistent(
            StartupSnapshot snapshot,
            LocalStateStore settingsStore,
            bool canMinimizeToTray = true,
            OutputCoordinator? outputCoordinator = null,
            SelectionRuntimeStatus? runtimeStatus = null,
            IPluginOutputGateway? pluginGateway = null,
            ApplicationStateService? applicationState = null,
            Action<Action>? dispatch = null, IScreenCapture? capture = null)
        {
            ArgumentNullException.ThrowIfNull(snapshot);
            ArgumentNullException.ThrowIfNull(settingsStore);
            var stateService = applicationState ?? new ApplicationStateService(
                snapshot.Settings,
                snapshot.State,
                snapshot.Desired.Reason,
                settingsStore,
                outputCoordinator,
                runtimeStatus,
                snapshot.GameCatalog);
            var current = stateService.Current;
            var viewModel = Create(
                current.Settings,
                current.GameCatalog,
                current.SelectionState,
                stateService,
                pluginGateway,
                current.SelectionReason,
                current.RuntimeStatus,
                canMinimizeToTray,
                snapshot.NativeLayouts, capture);
            var notify = dispatch ?? (action => action());
            if (pluginGateway is PluginRuntimeGateway runtime)
            {
                runtime.InventoryChanged += (_, _) => notify(viewModel.RefreshDrivers);
            }
            stateService.SnapshotChanged += (_, changed) => notify(() => viewModel.ApplyApplicationSnapshot(changed));
            viewModel.IsManual = current.SelectionState.Mode == "manual";
            var selectedId = viewModel.IsManual
                ? current.SelectionState.ManualProfile
                : current.SelectionState.LastSelectedProfile;
            viewModel.SelectedProfile = viewModel.Profiles.Single(profile => profile.Id == selectedId);
            viewModel.StartupStatusMessage = $"Settings loaded from {snapshot.SettingsSource}.";
            foreach (var recovery in snapshot.Recoveries)
            {
                viewModel.StartupStatusMessage += recovery.ArchivedPath is null
                    ? $" {recovery.FileName}: {recovery.Message}"
                    : $" Recovered {recovery.FileName}; the invalid file was kept as {Path.GetFileName(recovery.ArchivedPath)}.";
            }
            viewModel.PropertyChanged?.Invoke(viewModel, new PropertyChangedEventArgs(nameof(HasStartupStatus)));
            return viewModel;
        }

        private static MainWindowViewModel Create(
            SettingsDocument settings,
            GameCatalogDocument gameCatalog,
            SelectionStateDocument? selectionState,
            ApplicationStateService? applicationState,
            IPluginOutputGateway? pluginGateway,
            SelectionReason? selectionReason,
            SelectionRuntimeStatus? runtimeStatus,
            bool canMinimizeToTray,
            NativeLayoutsDocument? layouts = null, IScreenCapture? capture = null)
        {
            ArgumentNullException.ThrowIfNull(settings);
            ArgumentNullException.ThrowIfNull(gameCatalog);
            if (SettingsValidator.Validate(settings).Count > 0
                || GameCatalogJson.Validate(gameCatalog).Count > 0
                || settings.Profiles is not { Count: > 0 } settingsProfiles)
            {
                throw new ArgumentException("Preview requires validated settings.", nameof(settings));
            }

            var profiles = new ObservableCollection<ProfileOptionViewModel>(CreateProfileOptions(settingsProfiles));
            var defaultId = settings.Selection!.DefaultProfile;
            var selectedProfile = profiles.Single(profile => profile.Id == defaultId);
            var mappingEditor = MappingEditorViewModel.Create(settings, profiles, gameCatalog);
            return new MainWindowViewModel(
                profiles,
                selectedProfile,
                mappingEditor,
                settings,
                gameCatalog,
                selectionState,
                applicationState,
                pluginGateway,
                selectionReason,
                runtimeStatus,
                canMinimizeToTray,
                layouts ?? NativeLayoutsDocument.CreateDefault(), capture);
        }

        private async Task RunRuntimeCommandAsync(
            Func<Task<ApplicationCommandResult>> command,
            string successMessage)
        {
            if (IsRuntimeCommandPending) return;
            IsRuntimeCommandPending = true;
            try
            {
                var result = await command();
                if (!result.IsSuccess)
                {
                    RuntimeStatusMessage = result.ErrorMessage!;
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsManual)));
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsAutomatic)));
                    NotifyStateChanged(nameof(SelectedProfile));
                    return;
                }

                ApplyApplicationSnapshot(result.Snapshot);
                RuntimeStatusMessage = result.Snapshot.RuntimeStatus!.AppliedDetail;
            }
            finally
            {
                IsRuntimeCommandPending = false;
            }
        }

        public void ApplyApplicationSnapshot(ApplicationStateSnapshot snapshot)
        {
            ArgumentNullException.ThrowIfNull(snapshot);
            var settingsChanged = snapshot.SettingsRevision > _settingsRevision;
            if (settingsChanged)
            {
                if (snapshot.Source == "catalog")
                {
                    _gameCatalog = snapshot.GameCatalog;
                    if (!HasSettingsConflict) _settingsRevision = snapshot.SettingsRevision;
                    MappingEditor.SynchronizeGameTargets(_gameCatalog);
                    Game.ReloadGameProjection(preserveManualDraft: true);
                }
                else
                {
                    var hasDirtyEditor = HasDirtyEditor();
                    if (snapshot.Source != "ui" && (HasSettingsConflict || hasDirtyEditor))
                    {
                        HasSettingsConflict = true;
                        ReportSettingsConflict();
                    }
                    else
                    {
                        _settings = snapshot.Settings;
                        _gameCatalog = snapshot.GameCatalog;
                        _settingsRevision = snapshot.SettingsRevision;
                        if (snapshot.Source != "ui") ReloadSettingsProjection();
                    }
                }
            }

            _selectionState = snapshot.SelectionState;
            if (snapshot.RuntimeStatus is null
                || _runtimeStatus is not null && snapshot.RuntimeStatus.Sequence < _runtimeStatus.Sequence)
            {
                return;
            }
            _selectionReason = snapshot.SelectionReason;
            _runtimeStatus = snapshot.RuntimeStatus;
            if (Device.Drivers.Any(driver => driver.NeedsRecovery != _runtimeStatus.Notifications.Any(item => item.PluginId == driver.Id)))
            {
                Device.RefreshDrivers();
            }
            _isManual = snapshot.RuntimeStatus.Mode == "manual";
            var selected = Profiles.FirstOrDefault(profile => profile.Id == snapshot.RuntimeStatus.Desired.ProfileId);
            if (selected is not null) _selectedProfile = selected;
            if (snapshot.Source != "shutdown")
                RuntimeStatusMessage = snapshot.Preview is { } preview
                    ? $"Previewing {preview.ProfileId} until {preview.ExpiresAt.LocalDateTime:T}; saved selection remains {snapshot.RuntimeStatus.Desired.ProfileId}. {snapshot.RuntimeStatus.AppliedDetail}"
                    : snapshot.RuntimeStatus.AppliedDetail;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsManual)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsAutomatic)));
            NotifyStateChanged(nameof(SelectedProfile));
        }

        private static string DescribeReason(SelectionReason reason) => reason.Kind switch
        {
            "first-run" => "First run starts with the protected Default profile.",
            "restored" => "Restored from the last saved selection.",
            "manual" => "Selected manually and saved locally.",
            "observation-pending" => "Waiting for a stable application observation.",
            "rule" => $"Matched Focus '{reason.RuleId}'.",
            "unmatched-default" => "No Focus matched; using Default.",
            "invalid-state-reset" => "Invalid saved selection was reset to Default.",
            _ => reason.Kind
        };

        internal void NotifyStateChanged([CallerMemberName] string? propertyName = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
            Preferences.RefreshLightingSources();
            if (propertyName is nameof(IsManual))
            {
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsAutomatic)));
            }

            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DesiredProfileName)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(AppliedProfileName)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SelectionReason)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasReleaseWarning)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasRecoveryNotification)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(RecoveryNotificationMessage)));
        }

        public void ReloadSettingsAfterConflict()
        {
            if (!HasSettingsConflict || _applicationState is null) return;
            var current = _applicationState.Current;
            _settings = current.Settings;
            _gameCatalog = current.GameCatalog;
            _settingsRevision = current.SettingsRevision;
            _selectionState = current.SelectionState;
            ReloadSettingsProjection();
            HasSettingsConflict = false;
            ApplyApplicationSnapshot(current);
            Profile.ProfileEditorStatus = "Reloaded the current saved settings; the conflicting draft was discarded.";
            Groups.ApplicationGroupEditorStatus = "Reloaded the current saved settings.";
            Game.GameEditorStatus = "Reloaded the current saved game catalog.";
            Preferences.ApplicationSettingsStatus = "Reloaded the current saved application preferences.";
            MappingEditor.ReportSaveFailure("Reloaded the current saved Focuses.");
        }

        private bool HasDirtyEditor()
        {
            var groupDirty = Groups.EditingApplicationGroup is null
                ? !string.IsNullOrWhiteSpace(Groups.ApplicationGroupName) || Groups.DraftExecutables.Count > 0
                : !_settings.ApplicationGroups!.Any(group => group.Id == Groups.EditingApplicationGroup.Id)
                  || Groups.ApplicationGroupName != Groups.EditingApplicationGroup.DisplayName
                  || !Groups.DraftExecutables.SequenceEqual(Groups.EditingApplicationGroup.Executables);
            var gameDirty = Game.CanEditGame && (Game.EditingGame is null
                ? !string.IsNullOrWhiteSpace(Game.GameName) || Game.DraftGameExecutables.Count > 0
                : Game.GameName != Game.EditingGame.DisplayName
                  || !Game.DraftGameExecutables.SequenceEqual(Game.EditingGame.Executables));
            return Profile.IsProfileDirty || MappingEditor.IsDirty || Preferences.IsApplicationSettingsDirty || groupDirty || gameDirty || Game.HasDirtyGameExecutableSelection();
        }

        private void ReportSettingsConflict()
        {
            Profile.ProfileEditorStatus = SettingsConflictMessage;
            Groups.ApplicationGroupEditorStatus = SettingsConflictMessage;
            Preferences.ApplicationSettingsStatus = SettingsConflictMessage;
            Game.GameEditorStatus = SettingsConflictMessage;
            MappingEditor.ReportSaveFailure(SettingsConflictMessage);
        }

        private void ReloadSettingsProjection()
        {
            var editingProfileId = Profile.EditingProfile?.Id;
            var editingGroupId = Groups.EditingApplicationGroup?.Id;
            var profiles = CreateProfileOptions(_settings.Profiles!);
            Profiles.Clear();
            foreach (var profile in profiles) Profiles.Add(profile);
            MappingEditor = MappingEditorViewModel.Create(_settings, Profiles, _gameCatalog);
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(MappingEditor)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ApplicationGroups)));
            Game.ReloadGameProjection();

            var selectedId = _selectionState?.Mode == "manual"
                ? _selectionState.ManualProfile
                : _selectionState?.LastSelectedProfile;
            _selectedProfile = Profiles.FirstOrDefault(profile => profile.Id == selectedId)
                ?? Profiles.Single(profile => profile.Id == _settings.Selection!.DefaultProfile);
            Profile._editingProfile = null;
            Groups._editingApplicationGroup = null;
            Profile.IsProfileDirty = false;
            Preferences.IsApplicationSettingsDirty = false;
            Profile.EditingProfile = Profiles.FirstOrDefault(profile => profile.Id == editingProfileId) ?? Profiles[0];
            Groups.EditingApplicationGroup = ApplicationGroups.FirstOrDefault(group => group.Id == editingGroupId)
                ?? ApplicationGroups.FirstOrDefault();
            Preferences.LoadApplicationSettings();
            NotifyStateChanged(nameof(SelectedProfile));
        }

        private static IEnumerable<ProfileOptionViewModel> CreateProfileOptions(
            IEnumerable<ProfileSettings> profiles) => profiles.Select(CreateProfileOption);

        internal static ProfileOptionViewModel CreateProfileOption(ProfileSettings profile)
        {
            var binding = profile.Bindings!.FirstOrDefault();
            return new ProfileOptionViewModel
            {
                Id = profile.Id!,
                DisplayName = profile.DisplayName!,
                EffectName = binding?.Effect?.DisplayName ?? "",
                LayoutName = binding?.Layout?.DisplayName ?? "Current provider layout"
            };
        }

        internal ProfileSettings TemplateFor(string id) =>
            _settings.Profiles!.FirstOrDefault(profile => profile.Id == id)
            ?? _settings.Profiles!.Single(profile => profile.Id == "default");

        internal SettingsDocument WithMappings(
            List<ApplicationGroupSettings> applicationGroups,
            List<RuleSettings> rules) => new()
            {
                SchemaVersion = _settings.SchemaVersion,
                Application = _settings.Application,
                Plugins = _settings.Plugins,
                Selection = _settings.Selection,
                Profiles = _settings.Profiles,
                ApplicationGroups = applicationGroups,
                Rules = rules,
                AdditionalProperties = _settings.AdditionalProperties
            };

        private List<ApplicationGroupSettings> CreateApplicationGroupSettings() =>
            ApplicationGroups.Select(group => CreateApplicationGroupSettings(
                group.Id,
                group.DisplayName,
                group.Executables,
                _settings.ApplicationGroups!.FirstOrDefault(saved => saved.Id == group.Id)?.AdditionalProperties)).ToList();

        internal static ApplicationGroupSettings CreateApplicationGroupSettings(
            string id,
            string displayName,
            IEnumerable<string> executables,
            Dictionary<string, System.Text.Json.JsonElement>? additionalProperties = null) => new()
            {
                Id = id,
                DisplayName = displayName,
                Executables = executables.ToList(),
                AdditionalProperties = additionalProperties
            };

        internal async Task<string?> SaveCandidateAsync(
            SettingsDocument candidate,
            CancellationToken cancellationToken)
        {
            _settingsSaveWarning = null;
            if (_applicationState is null)
            {
                var validationError = ValidateCandidate(candidate);
                if (validationError is not null) return validationError;
                _settings = candidate;
                return null;
            }

            var result = await _applicationState.ApplySettingsAsync(
                candidate, _settingsRevision, "ui", cancellationToken);
            if (result.Warning is not null)
                _settingsSaveWarning = $"{result.Warning.FileName}: {result.Warning.Message}";
            if (!result.IsSuccess) return result.ErrorMessage;
            ApplyApplicationSnapshot(result.Snapshot);
            return null;
        }

        internal async Task<string?> SaveGameCatalogCandidateAsync(
            GameCatalogDocument candidate,
            CancellationToken cancellationToken,
            string source = "ui")
        {
            if (_applicationState is null)
            {
                var errors = GameCatalogJson.Validate(candidate);
                if (errors.Count > 0)
                    return string.Join("; ", errors.Select(error => $"{error.Path}: {error.Message}"));
                _gameCatalog = candidate;
                return null;
            }

            var result = await _applicationState.ApplyGameCatalogAsync(
                candidate, _settingsRevision, source, cancellationToken);
            if (!result.IsSuccess)
            {
                if (result.ErrorCode == "conflict")
                {
                    HasSettingsConflict = true;
                    ReportSettingsConflict();
                }
                return result.ErrorMessage;
            }
            ApplyApplicationSnapshot(result.Snapshot);
            return null;
        }

        internal string SavedStatus(string message) => _settingsSaveWarning is null
            ? message
            : $"{message} Warning: {_settingsSaveWarning}";

        public async Task ReapplyOutputAsync(CancellationToken cancellationToken = default)
        {
            if (_applicationState is null || _selectionState is null) return;
            var result = await _applicationState.ReapplyAsync(cancellationToken: cancellationToken);
            if (result.IsSuccess) ApplyApplicationSnapshot(result.Snapshot);
            else RuntimeStatusMessage = result.ErrorMessage!;
        }

        private static string? ValidateCandidate(SettingsDocument candidate)
        {
            var errors = SettingsValidator.Validate(candidate);
            return errors.Count == 0
                ? null
                : string.Join("; ", errors.Select(error => $"{error.Path}: {error.Message}"));
        }

        internal bool BeginSettingsSave()
        {
            if (HasSettingsConflict)
            {
                ReportSettingsConflict();
                return false;
            }
            if (Interlocked.CompareExchange(ref _settingsSavePending, 1, 0) != 0) return false;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSettingsSavePending)));
            return true;
        }

        internal void EndSettingsSave()
        {
            Interlocked.Exchange(ref _settingsSavePending, 0);
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSettingsSavePending)));
        }

        internal static string RequiredName(string value, string fallback) =>
            string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();

        internal static string UniqueId(string name, IEnumerable<string> existingIds)
        {
            var stem = new string(name.ToLowerInvariant().Select(character =>
                char.IsAsciiLetterOrDigit(character) ? character : '-').ToArray()).Trim('-');
            if (string.IsNullOrEmpty(stem)) stem = "item";
            stem = stem.Length > 56 ? stem[..56].TrimEnd('-') : stem;
            var existing = existingIds.ToHashSet(StringComparer.Ordinal);
            var id = stem;
            var suffix = 2;
            while (existing.Contains(id)) id = $"{stem}-{suffix++}";
            return id;
        }

        private bool Set<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
        {
            if (EqualityComparer<T>.Default.Equals(field, value)) return false;
            field = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
            return true;
        }
    }
}
