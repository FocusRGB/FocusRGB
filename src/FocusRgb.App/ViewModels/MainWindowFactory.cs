using System.Collections.ObjectModel;
using FocusRgb.App.Plugins.Runtime;
using FocusRgb.App.ViewModels.Items;
using FocusRgb.App.ViewModels.Pages;
using FocusRgb.Core.Commands;
using FocusRgb.Core.Configuration;
using FocusRgb.Core.Coordination;
using FocusRgb.Core.Persistence;
using FocusRgb.Core.Rendering;
using FocusRgb.Core.Selection;

namespace FocusRgb.App.ViewModels
{
    internal static class MainWindowFactory
    {
        internal static MainWindowViewModel CreatePersistent(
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
            viewModel.RaiseChanged(nameof(MainWindowViewModel.HasStartupStatus));
            return viewModel;
        }

        internal static MainWindowViewModel Create(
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

        internal static IEnumerable<ProfileOptionViewModel> CreateProfileOptions(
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

    }
}
