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

        private async void ApplyNativeSetup_OnClick(object? sender, RoutedEventArgs e) =>
            await RunUiActionAsync(() => ViewModel.Device.ApplyNativeSetupAsync());
    }
}
