using Avalonia.Controls;
using FocusRgb.App.Mcp;

namespace FocusRgb.App.Views
{
    public sealed partial class MainWindow
    {
        internal DiagnosticUiState GetDiagnosticUiState(bool profileToastVisible)
        {
            var dialogs = OwnedWindows.Where(window => window.IsVisible).Take(9)
                .Select(window => window.Name ?? window.GetType().Name).ToList();
            if (_mcpApprovalId is not null)
            {
                dialogs.Add("McpApproval");
            }

            return new DiagnosticUiState((MainTabs.SelectedItem as TabItem)?.Header as string ?? "none",
                ViewModel.IsApplicationSettingsDirty, ViewModel.MappingEditor.IsDirty, ViewModel.IsProfileDirty, IsVisible,
                dialogs, profileToastVisible ? ["FocusChange"] : [],
                [new("Settings", ViewModel.Preferences.ApplicationSettingsStatus),
                    new("FocusLibrary", ViewModel.MappingEditor.PreviewStatus), new("Profiles", ViewModel.Profile.ProfileEditorStatus),
                    new("Plugins", ViewModel.Plugin.PluginsStatus), new("Runtime", ViewModel.RuntimeStatusMessage),
                    new("Games", ViewModel.Game.GameEditorStatus), new("ApplicationGroups", ViewModel.Groups.ApplicationGroupEditorStatus)]);
        }
    }
}
