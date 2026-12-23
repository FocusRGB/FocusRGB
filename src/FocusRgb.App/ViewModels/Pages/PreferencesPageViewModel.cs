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
    public sealed class PreferencesPageViewModel : PageViewModel
    {
        private readonly MainWindowViewModel _shell;

        internal PreferencesPageViewModel(MainWindowViewModel shell) => _shell = shell;

        private string _closeButtonBehavior = "Minimize to system tray";
        private bool _startMinimized;
        private string _applicationTheme = "System";
        private bool _verboseLogging;
        private bool _debuggingMode;
        private bool _showProfileChangePopup = true;
        private string _notificationSize = "Medium";
        private string _notificationBackground = "Dark";
        private int _notificationDurationSeconds = 3;
        private bool _includeBetaPlugins;
        private bool _builtInDraft;
        private int _lightingFrameRate = 30;
        private string _switchingSpeed = "Normal (750 ms)";
        private bool _isApplicationSettingsDirty;
        private bool _loadingApplicationSettings;
        private string _applicationSettingsStatus = "Application preferences match the saved values.";
        public IReadOnlyList<string> CloseButtonBehaviors => _shell.CanMinimizeToTray
            ? ["Minimize to system tray", "Exit application"]
            : ["Exit application"];
        public IReadOnlyList<string> ApplicationThemes { get; } = ["System", "Light", "Dark"];
        public string CloseButtonBehavior
        {
            get => _closeButtonBehavior;
            set => SetApplicationSettingsDraft(ref _closeButtonBehavior, value);
        }
        public bool StartMinimized
        {
            get => _startMinimized;
            set => SetApplicationSettingsDraft(ref _startMinimized, value);
        }
        public string ApplicationTheme
        {
            get => _applicationTheme;
            set => SetApplicationSettingsDraft(ref _applicationTheme, value);
        }
        public bool VerboseLogging
        {
            get => _verboseLogging;
            set
            {
                if (SetApplicationSettingsDraft(ref _verboseLogging, value)) RaiseDiagnosticLoggingChanged();
            }
        }
        public bool DebuggingMode
        {
            get => _debuggingMode;
            set
            {
                if (SetApplicationSettingsDraft(ref _debuggingMode, value)) RaiseDiagnosticLoggingChanged();
            }
        }
        // The logging choice is kept while Debugging mode is off; it only shows and applies while the mode is on.
        public bool DiagnosticLogging
        {
            get => DebuggingMode && VerboseLogging;
            set => VerboseLogging = value;
        }
        private void RaiseDiagnosticLoggingChanged() =>
            RaiseChanged(nameof(DiagnosticLogging));
        public bool ShowProfileChangePopup
        {
            get => _showProfileChangePopup;
            set => SetApplicationSettingsDraft(ref _showProfileChangePopup, value);
        }
        public IReadOnlyList<string> NotificationSizes { get; } = ["Small", "Medium", "Large"];
        public IReadOnlyList<string> NotificationBackgrounds { get; } = ["Dark", "Light", "Blue"];
        public IReadOnlyList<int> NotificationDurations { get; } = [2, 3, 5];
        public string NotificationSize { get => _notificationSize; set => SetApplicationSettingsDraft(ref _notificationSize, value); }
        public string NotificationBackground { get => _notificationBackground; set => SetApplicationSettingsDraft(ref _notificationBackground, value); }
        public int NotificationDurationSeconds { get => _notificationDurationSeconds; set => SetApplicationSettingsDraft(ref _notificationDurationSeconds, value); }
        public bool IncludeBetaPlugins
        {
            get => _includeBetaPlugins;
            set => SetApplicationSettingsDraft(ref _includeBetaPlugins, value);
        }
        public bool SavedIncludeBetaPlugins =>
            (_shell._applicationState?.Current.Settings ?? _shell._settings).Application?.IncludeBetaPlugins ?? ApplicationVersion.IsPrerelease;
        public ObservableCollection<string> LightingSources { get; } = ["External provider", "FocusRGB Built-in"];
        public string LightingSource
        {
            get => LightingSources[_builtInDraft ? 1 : 0];
            set
            {
                if (value is not null)
                {
                    SetApplicationSettingsDraft(ref _builtInDraft, value == LightingSources[1]);
                }
            }
        }

        internal void RefreshLightingSources()
        {
            var pluginId = _shell.TemplateFor(_shell.SelectedProfile.Id).Bindings?.FirstOrDefault()?.Plugin;
            var label = string.IsNullOrWhiteSpace(pluginId) ? "External provider" : _shell.PluginLabel(pluginId);
            if (LightingSources[0] == label)
            {
                return;
            }

            LightingSources[0] = label;
            RaiseChanged(nameof(LightingSource));
        }

        public IReadOnlyList<int> LightingFrameRates { get; } = [15, 30, 60];
        public int LightingFrameRate
        {
            get => _lightingFrameRate;
            set => SetApplicationSettingsDraft(ref _lightingFrameRate, value);
        }

        public IReadOnlyList<string> SwitchingSpeeds { get; } = ["Fast (300 ms)", "Normal (750 ms)", "Smooth (2000 ms)"];
        public string SwitchingSpeed
        {
            get => _switchingSpeed;
            set => SetApplicationSettingsDraft(ref _switchingSpeed, value);
        }
        public bool IsApplicationSettingsDirty
        {
            get => _isApplicationSettingsDirty;
            internal set => Set(ref _isApplicationSettingsDirty, value);
        }
        public string ApplicationSettingsStatus
        {
            get => _applicationSettingsStatus;
            internal set => Set(ref _applicationSettingsStatus, value);
        }
        public async Task<bool> SaveApplicationSettingsAsync(CancellationToken cancellationToken = default)
        {
            if (!_shell.BeginSettingsSave()) return false;
            try
            {
                var sourceChanged = _shell.IsBuiltIn != _builtInDraft;
                if (sourceChanged && _shell.IsProfileDirty)
                {
                    ApplicationSettingsStatus = "Save or cancel the profile draft before changing lighting source.";
                    return false;
                }
                var application = new ApplicationSettings
                {
                    CloseButtonBehavior = CloseButtonBehavior == "Exit application" ? "exit" : "minimize-to-tray",
                    StartMinimized = StartMinimized,
                    Theme = ApplicationTheme.ToLowerInvariant(),
                    VerboseLogging = VerboseLogging,
                    DebuggingMode = DebuggingMode,
                    ShowProfileChangePopup = ShowProfileChangePopup,
                    Notification = new NotificationSettings
                    {
                        Size = NotificationSize.ToLowerInvariant(), Background = NotificationBackground.ToLowerInvariant(),
                        DurationSeconds = NotificationDurationSeconds,
                        AdditionalProperties = _shell._settings.Application!.Notification?.AdditionalProperties
                    },
                    IncludeBetaPlugins = IncludeBetaPlugins,
                    LightingFrameRate = LightingFrameRate,
                    LightingSource = _builtInDraft ? "built-in" : "external",
                    SwitchingSpeed = SwitchingSpeed.Split(' ')[0].ToLowerInvariant(),
                    AdditionalProperties = _shell._settings.Application!.AdditionalProperties
                };
                var candidate = WithApplication(application);
                var error = await _shell.SaveCandidateAsync(candidate, cancellationToken);
                if (error is not null)
                {
                    ApplicationSettingsStatus = error;
                    return false;
                }

                if (sourceChanged)
                {
                    _shell.RaiseChanged(nameof(_shell.IsBuiltIn));
                    _shell.ReloadProfileDraft(sourceChanged: true);
                    if (!_shell.IsBuiltIn)
                    {
                        await _shell.RefreshProfileResourcesAsync(cancellationToken);
                    }
                }
                IsApplicationSettingsDirty = false;
                _shell.RaiseChanged(nameof(_shell.ShouldMinimizeOnClose));
                ApplicationSettingsStatus = _shell.SavedStatus("Application preferences saved.");
                return true;
            }
            finally
            {
                _shell.EndSettingsSave();
            }
        }

        public void CancelApplicationSettings()
        {
            LoadApplicationSettings();
            ApplicationSettingsStatus = "Application preferences restored to the saved values.";
        }

        public void ReportSettingsAction(string message) => ApplicationSettingsStatus = message;
        private SettingsDocument WithApplication(ApplicationSettings application) => new()
        {
            SchemaVersion = _shell._settings.SchemaVersion,
            Application = application,
            Plugins = _shell._settings.Plugins,
            Selection = _shell._settings.Selection,
            Profiles = _shell._settings.Profiles,
            ApplicationGroups = _shell._settings.ApplicationGroups,
            Rules = _shell._settings.Rules,
            AdditionalProperties = _shell._settings.AdditionalProperties
        };

        internal void LoadApplicationSettings()
        {
            _loadingApplicationSettings = true;
            var application = _shell._settings.Application!;
            LightingFrameRate = application.LightingFrameRate;
            LightingSource = LightingSources[_shell.IsBuiltIn ? 1 : 0];
            _shell.RaiseChanged(nameof(_shell.IsBuiltIn));
            CloseButtonBehavior = _shell.CanMinimizeToTray
                && application.CloseButtonBehavior == "minimize-to-tray"
                ? "Minimize to system tray"
                : "Exit application";
            StartMinimized = application.StartMinimized!.Value;
            ApplicationTheme = char.ToUpperInvariant(application.Theme![0]) + application.Theme[1..];
            DebuggingMode = application.DebuggingMode == true;
            VerboseLogging = application.VerboseLogging!.Value;
            ShowProfileChangePopup = application.ShowProfileChangePopup ?? true;
            NotificationSize = application.Notification!.Size switch { "small" => "Small", "large" => "Large", _ => "Medium" };
            NotificationBackground = application.Notification.Background switch { "light" => "Light", "blue" => "Blue", _ => "Dark" };
            NotificationDurationSeconds = application.Notification.DurationSeconds!.Value;
            IncludeBetaPlugins = SavedIncludeBetaPlugins;
            SwitchingSpeed = application.SwitchingSpeed switch
            {
                "fast" => SwitchingSpeeds[0],
                "smooth" => SwitchingSpeeds[2],
                _ => SwitchingSpeeds[1]
            };
            _loadingApplicationSettings = false;
            IsApplicationSettingsDirty = false;
        }

        private bool SetApplicationSettingsDraft<T>(
            ref T field,
            T value,
            [CallerMemberName] string? propertyName = null)
        {
            if (!Set(ref field, value, propertyName)) return false;
            if (_loadingApplicationSettings) return true;
            IsApplicationSettingsDirty = true;
            ApplicationSettingsStatus = "Application preference changes are waiting for Save.";
            return true;
        }
    }
}
