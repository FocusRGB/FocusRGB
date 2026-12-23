using Avalonia.Controls;
using Avalonia.Interactivity;
using FocusRgb.App.ViewModels.Items;

namespace FocusRgb.App.Views.Pages
{
    public sealed partial class PluginsPage : PackagePage
    {
        public PluginsPage()
        {
            InitializeComponent();
        }

        private async void RefreshPlugins_OnClick(object? sender, RoutedEventArgs e) =>
            await LoadPluginsAsync(refresh: true);

        internal async Task LoadPluginsAsync(bool refresh)
        {
            if (Shell.PluginActions is not { } app || !ViewModel.BeginPluginAction()) return;
            try
            {
                ViewModel.ReportPluginAction(refresh ? "Refreshing official plugins…" : "Loading plugins…");
                await app.LoadPluginPageAsync(refresh);
            }
            catch (Exception exception)
            {
                ViewModel.ReportPluginAction($"Could not load plugins: {exception.Message}");
            }
            finally
            {
                ViewModel.EndPluginAction();
            }
        }

        private async void InstallOfficialPlugin_OnClick(object? sender, RoutedEventArgs e)
        {
            if (sender is Button { CommandParameter: OfficialPluginItemViewModel item } && !item.Listing.IsDriver)
            {
                await InstallOfficialAsync(Shell, item);
            }
        }

        private async void InstallCustomZip_OnClick(object? sender, RoutedEventArgs e) =>
            await ChooseCustomZipAsync(Shell);
    }
}
