using System.ComponentModel;
using FocusRgb.App.ViewModels.Pages;
using FocusRgb.Core.Protocol;

namespace FocusRgb.App.ViewModels.Items
{
    /// <summary>Presents one reported device and its share of the global brightness.</summary>
    public sealed class DeviceBrightnessViewModel(DevicePageViewModel page, DriverDevice device) : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;

        public string Summary { get; } = InstalledPluginItemViewModel.Describe(device);
        public string AccessibleName { get; } = $"{device.DisplayName} brightness";

        public int Brightness
        {
            get => page.Brightness.ForDevice(device.PhysicalId);
            set
            {
                if (value != Brightness) { page.EditBrightness(page.Brightness.WithDevice(device.PhysicalId, value)); }
            }
        }

        internal void Refresh() => PropertyChanged?.Invoke(this, new(nameof(Brightness)));
    }
}
