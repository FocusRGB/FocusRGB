using FocusRgb.App.Views;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;
using FocusRgb.App.ViewModels;

namespace FocusRgb.App.HeadlessTests
{
    public sealed class McpUiStateHeadlessTests
    {
        [AvaloniaFact]
        public void Settings_ShowsThemeAndCancelButHidesMcp_WhenRuntimeIsUnavailable()
        {
            var model = MainWindowViewModel.CreatePreview();
            var window = new MainWindow(model);
            window.GetLogicalDescendants().OfType<TabItem>().Single(tab => Equals(tab.Header, "Settings")).IsSelected = true;
            window.Show();
            try
            {
                var theme = window.GetVisualDescendants().OfType<ComboBox>()
                    .Single(box => ReferenceEquals(box.ItemsSource, model.Preferences.ApplicationThemes));
                Assert.True(theme.IsEffectivelyVisible);
                Assert.True(theme.IsEffectivelyEnabled);
                Assert.Equal(model.Preferences.ApplicationTheme, theme.SelectedItem);
                Assert.True(window.VisibleButton("Cancel").IsEffectivelyEnabled);
                var mcp = window.SettingsView.FindControl<CheckBox>("McpEnabledCheckBox")!;
                Assert.False(mcp.IsEffectivelyVisible);
                Assert.False(mcp.IsEffectivelyEnabled);
            }
            finally
            {
                window.AllowClose();
                window.Close();
            }
        }

        [AvaloniaFact]
        public async Task SettingsSave_WritesOnlyInsideTheDisposableProcessDataFolder()
        {
            var window = new MainWindow(MainWindowViewModel.CreatePreview());
            var model = (MainWindowViewModel)window.DataContext!;
            window.Show();
            try
            {
                Assert.Equal(HeadlessTestApplication.DataDirectory, FocusRgb.LocalMcp.ApplicationDataDirectory.Resolve([]));
                Assert.NotEqual(FocusRgb.LocalMcp.ApplicationDataDirectory.Default, HeadlessTestApplication.DataDirectory);
                model.Preferences.DebuggingMode = true;
                model.Preferences.VerboseLogging = true;
                window.UnsavedChangesPrompt = () => Task.FromResult(UnsavedChangesChoice.Save);
                Assert.True(await window.ConfirmUnsavedChangesAsync());
                Assert.True(File.Exists(Path.Combine(HeadlessTestApplication.DataDirectory, "logs", "focusrgb.log")));
            }
            finally
            {
                window.AllowClose();
                window.Close();
            }
        }

        [AvaloniaFact]
        public async Task DiagnosticUiState_ReportsEditorFlagsAndDialogNamesWithoutTitles()
        {
            var model = MainWindowViewModel.CreatePreview();
            var window = new MainWindow(model);
            window.Show();
            var dialog = new Window { Name = "About", Title = "never-record-this-title" };
            try
            {
                var tabs = window.FindControl<TabControl>("MainTabs")!;
                tabs.SelectedItem = tabs.Items.OfType<TabItem>().Single(tab => Equals(tab.Header, "Settings"));
                model.Preferences.DebuggingMode = true;
                model.Preferences.VerboseLogging = !model.Preferences.VerboseLogging;
                model.MappingEditor.BeginCreate();
                model.Profile.SelectedProfileEffect = model.Profile.ProfileEffectOptions[0];
                var closed = dialog.ShowDialog(window);
                var state = window.GetDiagnosticUiState(profileToastVisible: true);
                Assert.Equal("Settings", state.SelectedTab);
                Assert.True(state.SettingsDirty);
                Assert.True(state.FocusLibraryDirty);
                Assert.True(state.ProfilesDirty);
                Assert.Contains("About", state.Dialogs);
                Assert.Contains("FocusChange", state.Toasts);
                Assert.DoesNotContain("never-record-this-title", System.Text.Json.JsonSerializer.Serialize(state), StringComparison.Ordinal);
                dialog.Close();
                await closed;
            }
            finally
            {
                dialog.Close();
                window.AllowClose();
                window.Close();
            }
        }
    }
}
