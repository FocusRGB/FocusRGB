using Avalonia.Interactivity;
using FocusRgb.App.Views.Dialogs;

namespace FocusRgb.App.Views.Pages
{
    public sealed partial class DevicesPage : PackagePage
    {
        public DevicesPage()
        {
            InitializeComponent();
        }

        private async void AddDevice_OnClick(object? sender, RoutedEventArgs e)
        {
            ViewModel.Device.DriverSearch = "";
            ViewModel.Device.DriverType = "All types";
            await new AddDeviceWindow { DataContext = ViewModel }.ShowDialog(Shell);
        }

        private async void TestDevices_OnClick(object? sender, RoutedEventArgs e) =>
            await RunUiActionAsync(() => ViewModel.Device.ToggleTestDevicesAsync());

        private async void ApplyNativeSetup_OnClick(object? sender, RoutedEventArgs e) =>
            await RunUiActionAsync(() => ViewModel.Device.ApplyNativeSetupAsync());
    }
}
