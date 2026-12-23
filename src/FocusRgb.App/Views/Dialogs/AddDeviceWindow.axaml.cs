using FocusRgb.App.ViewModels.Items;
using FocusRgb.App.Views;
using Avalonia.Controls;
using Avalonia.Interactivity;
using FocusRgb.App.ViewModels;

namespace FocusRgb.App.Views.Dialogs
{
    public sealed partial class AddDeviceWindow : Window
    {
        public AddDeviceWindow() => InitializeComponent();

        private async void Refresh_OnClick(object? sender, RoutedEventArgs e)
        {
            if (Owner is MainWindow main) { await main.LoadDriversAsync(true); }
        }

        private async void Custom_OnClick(object? sender, RoutedEventArgs e)
        {
            if (Owner is MainWindow main) { await main.DevicesView.ChooseCustomZipAsync(this); }
        }

        private async void Install_OnClick(object? sender, RoutedEventArgs e)
        {
            if (Owner is MainWindow main && sender is Button { CommandParameter: OfficialPluginItemViewModel item }
                && item.Listing.IsDriver)
            {
                await main.DevicesView.InstallOfficialAsync(this, item);
            }
        }
    }
}
