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
            if (Application.Current is not App app || !ViewModel.BeginPluginAction()) return;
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
