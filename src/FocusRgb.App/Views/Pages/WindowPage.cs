using Avalonia.Controls;
using Avalonia.Interactivity;
using FocusRgb.App.ViewModels;
using FocusRgb.App.ViewModels.Items;

namespace FocusRgb.App.Views.Pages
{
    public abstract class WindowPage : UserControl
    {
        internal MainWindow Shell { get; set; } = null!;
        protected MainWindowViewModel ViewModel => Shell.ViewModel;

        protected async void AcceptRecoveryOnClick(object? sender, RoutedEventArgs e) =>
            await RunUiActionAsync(() => ViewModel.RespondToRecoveryAsync(accept: true,
                pluginId: ((sender as Button)?.CommandParameter as InstalledPluginItemViewModel)?.Id));

        protected async void DeclineRecoveryOnClick(object? sender, RoutedEventArgs e) =>
            await RunUiActionAsync(() => ViewModel.RespondToRecoveryAsync(accept: false,
                pluginId: ((sender as Button)?.CommandParameter as InstalledPluginItemViewModel)?.Id));

        protected async Task RunUiActionAsync(Func<Task> action)
        {
            try
            {
                await action();
            }
            catch (Exception exception)
            {
                ViewModel.ReportUnexpectedError($"The action failed: {exception.Message}");
            }
        }

        protected async Task<T?> RunUiActionAsync<T>(Func<Task<T>> action)
        {
            try
            {
                return await action();
            }
            catch (Exception exception)
            {
                ViewModel.ReportUnexpectedError($"The action failed: {exception.Message}");
                return default;
            }
        }
    }
}
