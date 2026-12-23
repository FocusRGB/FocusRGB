using FocusRgb.App.ViewModels.Pages;
using FocusRgb.App.ViewModels.Items;
using FocusRgb.App.Views.Controls;
using FocusRgb.App.Views.Dialogs;
using System.Diagnostics;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using FocusRgb.App.Diagnostics;
using FocusRgb.App.Mcp;
using FocusRgb.App.Plugins;
using FocusRgb.App.ViewModels;
using FocusRgb.Core.Commands;
using FocusRgb.Platform.Windows;
namespace FocusRgb.App.Views.Pages
{
    public sealed partial class SettingsPage : WindowPage
    {
        public SettingsPage()
        {
            InitializeComponent();
        }

        private bool _updatingStartupControls;
        private async void About_OnClick(object? sender, RoutedEventArgs e) =>
            await RunUiActionAsync(async () =>
            {
                var close = new Button { Content = "Close", HorizontalAlignment = HorizontalAlignment.Right };
                var dialog = new Window
                {
                    Name = "About", Title = "About FocusRGB", Width = 360, Height = 180, CanResize = false,
                    WindowStartupLocation = WindowStartupLocation.CenterOwner,
                    Content = new StackPanel
                    {
                        Margin = new Thickness(20), Spacing = 16,
                        Children = { new TextBlock { Text = ApplicationVersion.DisplayName }, close }
                    }
                };
                close.Click += (_, _) => dialog.Close();
                await dialog.ShowDialog(Shell);
            });

        private async void SaveApplicationSettings_OnClick(object? sender, RoutedEventArgs e)
        {
            if (await RunUiActionAsync(() => ViewModel.Preferences.SaveApplicationSettingsAsync()))
            {
                Shell.ApplySavedApplicationPreferences();
            }
        }

        private void ApplicationTheme_OnSelectionChanged(object? sender, SelectionChangedEventArgs e)
        {
            if (sender is ComboBox { SelectedItem: string theme })
                (Application.Current as App)?.ApplyTheme(theme);
        }

        private async void McpEnabled_OnClick(object? sender, RoutedEventArgs e)
        {
            if (Application.Current is not App app) return;
            McpEnabledCheckBox.IsEnabled = false;
            try
            {
                var state = await app.SetMcpEnabledAsync(McpEnabledCheckBox.IsChecked == true);
                UpdateMcpControls(state);
            }
            catch (Exception exception)
            {
                McpStatusText.Text = $"Could not change local MCP: {exception.Message}";
                UpdateMcpControls(app.McpState);
            }
        }

        internal void UpdateMcpControls() =>
            UpdateMcpControls((Application.Current as App)?.McpState ?? McpUiState.Unavailable);

        internal void UpdateMcpControls(McpUiState state)
        {
            McpEnabledCheckBox.IsVisible = state.IsAvailable;
            McpEnabledCheckBox.IsEnabled = state.IsAvailable;
            McpEnabledCheckBox.IsChecked = state.IsEnabled;
            McpStatusText.Text = state.Message;
        }

        private void CancelApplicationSettings_OnClick(object? sender, RoutedEventArgs e)
        {
            ViewModel.Preferences.CancelApplicationSettings();
            (Application.Current as App)?.ApplyTheme(ViewModel.SavedApplicationTheme);
        }

        private void OpenSettingsFolder_OnClick(object? sender, RoutedEventArgs e) =>
            OpenFolder(Shell.DataDirectory, "Opened the settings folder.");

        private void OpenLogsFolder_OnClick(object? sender, RoutedEventArgs e) =>
            OpenFolder(Path.Combine(Shell.DataDirectory, "logs"), "Opened the logs folder.");

        private void StartWithWindows_OnCheckedChanged(object? sender, RoutedEventArgs e)
        {
            if (_updatingStartupControls || Shell.StartupRegistration is null)
            {
                return;
            }
            UpdateStartupControls(Shell.StartupRegistration.SetEnabled(StartWithWindowsCheckBox.IsChecked == true));
        }

        internal void UpdateStartupControls(StartupRegistrationStatus? status = null)
        {
            if (StartWithWindowsCheckBox is null)
            {
                return;
            }
            _updatingStartupControls = true;
            try
            {
                status ??= Shell.StartupRegistration?.Refresh()
                    ?? new StartupRegistrationStatus(false, false, "Start with Windows is unavailable in this session.");
                StartWithWindowsCheckBox.IsEnabled = status.Available;
                StartWithWindowsCheckBox.IsChecked = status.Enabled;
                StartupStatusText.Text = status.Message;
            }
            finally
            {
                _updatingStartupControls = false;
            }
        }

        private async void ExportDiagnostics_OnClick(object? sender, RoutedEventArgs e)
        {
            try
            {
                var file = await Shell.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
                {
                    Title = "Export FocusRGB diagnostics",
                    SuggestedFileName = $"FocusRGB-diagnostics-{DateTime.Now:yyyyMMdd-HHmmss}.zip",
                    FileTypeChoices = [new FilePickerFileType("ZIP archive") { Patterns = ["*.zip"] }]
                });
                if (file is null) return;
                await using var output = await file.OpenWriteAsync();
                output.SetLength(0);
                await DiagnosticExport.WriteZipAsync(ViewModel, DateTimeOffset.UtcNow, output);
                ViewModel.Preferences.ReportSettingsAction("Exported diagnostic metadata. Raw logs are omitted because they may contain secrets.");
            }
            catch (Exception exception)
            {
                ViewModel.Preferences.ReportSettingsAction($"Could not export diagnostics: {exception.Message}");
            }
        }

        private void OpenFolder(string path, string successMessage)
        {
            try
            {
                Directory.CreateDirectory(path);
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
                ViewModel.Preferences.ReportSettingsAction(successMessage);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                ViewModel.Preferences.ReportSettingsAction($"Could not open the folder: {exception.Message}");
            }
        }
    }
}
