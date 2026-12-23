using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using FocusRgb.App.Plugins.Runtime;
using FocusRgb.App.ViewModels.Items;
using FocusRgb.App.ViewModels.Pages;
using FocusRgb.Core.Commands;
using FocusRgb.Core.Configuration;
using FocusRgb.Core.Coordination;
using FocusRgb.Core.Persistence;
using FocusRgb.Core.Rendering;
using FocusRgb.Core.Selection;
using static FocusRgb.App.ViewModels.MainWindowFactory;

namespace FocusRgb.App.ViewModels
{
    /// <summary>Coordinates page drafts, shared saves and runtime selection for the desktop shell.</summary>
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
        internal ApplicationStateService? ApplicationState { get; }
        internal IPluginOutputGateway? PluginGateway { get; }
        internal SettingsDocument Settings { get; private set; }
        internal GameCatalogDocument GameCatalog { get; private set; }
        private SelectionStateDocument? _selectionState;
        private SelectionReason _selectionReason = FocusRgb.Core.Selection.SelectionReason.Manual();
        internal SelectionRuntimeStatus? RuntimeStatus { get; private set; }
        internal long SettingsRevision { get; private set; }
        private bool _hasSettingsConflict;
        private string _runtimeStatusMessage = "Preview state; runtime persistence is not connected.";
        private bool _isRuntimeCommandPending;
        private ProfileOptionViewModel _selectedProfile;
        private string? _selectedDetectedExecutable;
        private string _startupStatusMessage = "";
        internal NativeLayoutsDocument Layouts { get; private set; }
        public LayoutEditorViewModel LayoutEditor { get; }

        private void LayoutsSaved(NativeLayoutsDocument layouts)
        {
            Layouts = layouts;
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
        internal IReadOnlyList<InstalledPluginInfo> InstalledPluginInventory { get; private set; } = [];

        internal MainWindowViewModel(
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
            Capture = capture;
            Layouts = layouts;
            Profiles = profiles;
            _selectedProfile = selectedProfile;
            var activeId = runtimeStatus?.Desired.ProfileId ?? selectedProfile.Id;
            var choice = settings.Profiles!.FirstOrDefault(p => p.Id == activeId)?.BuiltIn;
            LayoutEditor = new(layouts, choice ?? BuiltInSelection.Default, applicationState, LayoutsSaved);
            MappingEditor = mappingEditor;
            Settings = settings;
            Device.RefreshTestDevices();
            Preferences.RefreshLightingSources();
            GameCatalog = gameCatalog;
            _selectionState = selectionState;
            ApplicationState = applicationState;
            PluginGateway = pluginGateway;
            RuntimeStatus = runtimeStatus;
            SettingsRevision = applicationState?.Current.SettingsRevision ?? 0;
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
        public bool ConflictsWithOfficial(string id) => Plugin.HasListing(id)
            || Device.HasListing(id)
            || InstalledPluginInventory.Any(item => item.Id == id && item.IsOfficial);

        public bool CanMinimizeToTray { get; }

        internal IScreenCapture? Capture { get; }
        public string? SelectedDetectedExecutable { get => _selectedDetectedExecutable; set => Set(ref _selectedDetectedExecutable, value); }
        public string RuntimeStatusMessage { get => _runtimeStatusMessage; private set => Set(ref _runtimeStatusMessage, value); }
        public string StartupStatusMessage { get => _startupStatusMessage; internal set => Set(ref _startupStatusMessage, value); }
        public bool HasStartupStatus => !string.IsNullOrWhiteSpace(StartupStatusMessage);
        public bool IsRuntimeCommandPending { get => _isRuntimeCommandPending; private set => Set(ref _isRuntimeCommandPending, value); }
        public bool IsSettingsSavePending => Volatile.Read(ref _settingsSavePending) != 0;
        public bool HasSettingsConflict
        {
            get => _hasSettingsConflict;
            private set => Set(ref _hasSettingsConflict, value);
        }
        internal string PluginLabel(string id) =>
            InstalledPluginInventory.FirstOrDefault(plugin => plugin.Id == id)?.DisplayName ?? PluginInventory.DisplayNameFor(id);

        public bool IsBuiltIn => Settings.Application!.LightingSource == "built-in";

        public bool IsPluginActionPending => Volatile.Read(ref _pluginActionPending) != 0;
        public IReadOnlyList<string> EnabledPluginIds => Settings.Plugins!.Enabled!.ToArray();
        public bool ShouldMinimizeOnClose => CanMinimizeToTray
            && Settings.Application!.CloseButtonBehavior == "minimize-to-tray";
        public string SavedApplicationTheme => Settings.Application!.Theme!;
        public string SavedCloseButtonBehavior => Settings.Application!.CloseButtonBehavior!;
        public bool SavedStartMinimized => Settings.Application!.StartMinimized!.Value;
        public bool SavedVerboseLogging => Settings.Application!.VerboseLogging!.Value;
        public bool SavedDebuggingMode => Settings.Application!.DebuggingMode == true;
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
                if (ApplicationState is null) return $"{SelectedProfile.DisplayName} (preview)";
                if (RuntimeStatus?.Applied is { } applied
                    && applied.Bindings.Any(binding => binding.Outcome is "applied" or "unverified"))
                {
                    var name = Profiles.FirstOrDefault(profile => profile.Id == applied.ProfileId)?.DisplayName
                        ?? applied.ProfileId;
                    return applied.Bindings.Any(binding => binding.Outcome == "unverified")
                        ? $"{name} (unverified)"
                        : name;
                }
                return RuntimeStatus?.Pending.Count > 0 && RuntimeStatus.Pending[0] is { } pending
                    ? $"Not applied ({pending.ReasonCode})"
                    : "Not applied";
            }
        }
        public bool HasReleaseWarning => RuntimeStatus?.Pending.Any(item => item.ReasonCode == "release-unconfirmed") == true;
        public bool HasRecoveryNotification => RuntimeStatus?.Notifications.Count > 0;
        public string RecoveryNotificationMessage => HasRecoveryNotification
            ? $"Plugin '{RuntimeStatus!.Notifications[0].PluginId}' recovered. Resume current lighting intent?"
            : string.Empty;
        public string SelectionReason => ApplicationState is null
            ? IsManual
                ? "Manual preview selection; no command was sent."
                : "Automatic preview mode; waiting for a stable application observation."
            : DescribeReason(_selectionReason);

        public async Task SelectProfileAsync(
            ProfileOptionViewModel profile,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(profile);
            if (ApplicationState is null || _selectionState is null)
            {
                SelectedProfile = profile;
                return;
            }

            await RunRuntimeCommandAsync(
                () => ApplicationState.SelectProfileAsync(
                    profile.Id,
                    DateTimeOffset.UtcNow,
                    cancellationToken: cancellationToken),
                $"Selected {profile.DisplayName} in manual mode.");
        }

        public async Task SetModeAsync(bool manual, CancellationToken cancellationToken = default)
        {
            if (ApplicationState is null || _selectionState is null)
            {
                IsManual = manual;
                return;
            }

            await RunRuntimeCommandAsync(
                () => ApplicationState.SetModeAsync(
                    manual ? "manual" : "automatic",
                    DateTimeOffset.UtcNow,
                    cancellationToken: cancellationToken),
                manual
                    ? "Manual mode saved."
                    : "Automatic mode saved; waiting for an application match.");
        }

        public async Task<bool> SaveRuntimeStateAsync(CancellationToken cancellationToken = default)
        {
            if (ApplicationState is null || _selectionState is null) return true;
            var result = await ApplicationState.SaveCurrentAsync(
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
            var status = RuntimeStatus;
            if (ApplicationState is null || _selectionState is null
                || status is null || status.Notifications.Count == 0)
            {
                return;
            }
            var notification = status.Notifications.FirstOrDefault(item => pluginId is null || item.PluginId == pluginId);
            if (notification is null) { return; }

            await RunRuntimeCommandAsync(
                () => ApplicationState.RespondToNotificationAsync(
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
            InstalledPluginInventory = plugins.ToArray();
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

            if (ApplicationState is null || _selectionState is null || _selectionState.Mode != "automatic") return;
            var now = DateTimeOffset.UtcNow;
            if (now < _observationRetryAfter) return;
            var previousState = _selectionState;
            var previousReason = _selectionReason;
            var result = await ApplicationState.ObserveAsync(observation, now, cancellationToken);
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
                var saved = Settings.Rules!.ToDictionary(rule => rule.Id!, StringComparer.Ordinal);
                if (MappingEditor.Mappings.Any(item => !saved.ContainsKey(item.Id)))
                {
                    MappingEditor.ReportSaveFailure("Save or cancel the new Focus before reordering.");
                    return;
                }
                // Save only list membership/order; keep the separate Focus editor draft untouched.
                var rules = MappingEditor.Mappings.Select(item => saved[item.Id]).ToList();
                var error = await SaveCandidateAsync(WithMappings(Settings.ApplicationGroups!, rules), cancellationToken);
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
            Action<Action>? dispatch = null, IScreenCapture? capture = null) =>
            MainWindowFactory.CreatePersistent(snapshot, settingsStore, canMinimizeToTray, outputCoordinator,
                runtimeStatus, pluginGateway, applicationState, dispatch, capture);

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
            var settingsChanged = snapshot.SettingsRevision > SettingsRevision;
            if (settingsChanged)
            {
                if (snapshot.Source == "catalog")
                {
                    GameCatalog = snapshot.GameCatalog;
                    if (!HasSettingsConflict) SettingsRevision = snapshot.SettingsRevision;
                    MappingEditor.SynchronizeGameTargets(GameCatalog);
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
                        Settings = snapshot.Settings;
                        GameCatalog = snapshot.GameCatalog;
                        SettingsRevision = snapshot.SettingsRevision;
                        if (snapshot.Source != "ui") ReloadSettingsProjection();
                        Device.RefreshTestDevices();
                    }
                }
            }

            _selectionState = snapshot.SelectionState;
            if (snapshot.RuntimeStatus is null
                || RuntimeStatus is not null && snapshot.RuntimeStatus.Sequence < RuntimeStatus.Sequence)
            {
                return;
            }
            _selectionReason = snapshot.SelectionReason;
            RuntimeStatus = snapshot.RuntimeStatus;
            if (Device.Drivers.Any(driver => driver.NeedsRecovery != RuntimeStatus.Notifications.Any(item => item.PluginId == driver.Id)))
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
            if (!HasSettingsConflict || ApplicationState is null) return;
            var current = ApplicationState.Current;
            Settings = current.Settings;
            Device.RefreshTestDevices();
            GameCatalog = current.GameCatalog;
            SettingsRevision = current.SettingsRevision;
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
                : !Settings.ApplicationGroups!.Any(group => group.Id == Groups.EditingApplicationGroup.Id)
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
            var profiles = CreateProfileOptions(Settings.Profiles!);
            Profiles.Clear();
            foreach (var profile in profiles) Profiles.Add(profile);
            MappingEditor = MappingEditorViewModel.Create(Settings, Profiles, GameCatalog);
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(MappingEditor)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ApplicationGroups)));
            Game.ReloadGameProjection();

            var selectedId = _selectionState?.Mode == "manual"
                ? _selectionState.ManualProfile
                : _selectionState?.LastSelectedProfile;
            _selectedProfile = Profiles.FirstOrDefault(profile => profile.Id == selectedId)
                ?? Profiles.Single(profile => profile.Id == Settings.Selection!.DefaultProfile);
            Profile.ResetSelection();
            Groups.ResetSelection();
            Profile.IsProfileDirty = false;
            Preferences.IsApplicationSettingsDirty = false;
            Profile.EditingProfile = Profiles.FirstOrDefault(profile => profile.Id == editingProfileId) ?? Profiles[0];
            Groups.EditingApplicationGroup = ApplicationGroups.FirstOrDefault(group => group.Id == editingGroupId)
                ?? ApplicationGroups.FirstOrDefault();
            Preferences.LoadApplicationSettings();
            NotifyStateChanged(nameof(SelectedProfile));
        }

        internal ProfileSettings TemplateFor(string id) =>
            Settings.Profiles!.FirstOrDefault(profile => profile.Id == id)
            ?? Settings.Profiles!.Single(profile => profile.Id == "default");

        internal SettingsDocument WithMappings(
            List<ApplicationGroupSettings> applicationGroups,
            List<RuleSettings> rules) => new()
            {
                SchemaVersion = Settings.SchemaVersion,
                Application = Settings.Application,
                Plugins = Settings.Plugins,
                Selection = Settings.Selection,
                Profiles = Settings.Profiles,
                ApplicationGroups = applicationGroups,
                Rules = rules,
                AdditionalProperties = Settings.AdditionalProperties
            };

        private List<ApplicationGroupSettings> CreateApplicationGroupSettings() =>
            ApplicationGroups.Select(group => CreateApplicationGroupSettings(
                group.Id,
                group.DisplayName,
                group.Executables,
                Settings.ApplicationGroups!.FirstOrDefault(saved => saved.Id == group.Id)?.AdditionalProperties)).ToList();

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
            if (ApplicationState is null)
            {
                var validationError = ValidateCandidate(candidate);
                if (validationError is not null) return validationError;
                Settings = candidate;
                return null;
            }

            var result = await ApplicationState.ApplySettingsAsync(
                candidate, SettingsRevision, "ui", cancellationToken);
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
            if (ApplicationState is null)
            {
                var errors = GameCatalogJson.Validate(candidate);
                if (errors.Count > 0)
                    return string.Join("; ", errors.Select(error => $"{error.Path}: {error.Message}"));
                GameCatalog = candidate;
                return null;
            }

            var result = await ApplicationState.ApplyGameCatalogAsync(
                candidate, SettingsRevision, source, cancellationToken);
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
            if (ApplicationState is null || _selectionState is null) return;
            var result = await ApplicationState.ReapplyAsync(cancellationToken: cancellationToken);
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

        private bool Set<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
        {
            if (EqualityComparer<T>.Default.Equals(field, value)) return false;
            field = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
            return true;
        }
    }
}
