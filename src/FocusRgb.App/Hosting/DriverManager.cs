using FocusRgb.App.Plugins.Packages;
using FocusRgb.App.Views;
using FocusRgb.App.Hosting;
using FocusRgb.App.Views.Dialogs;
using System.Collections.Concurrent;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Threading;
using FocusRgb.App.Diagnostics;
using FocusRgb.App.Mcp;
using FocusRgb.App.ViewModels;
using FocusRgb.Core.Commands;
using FocusRgb.Core.Coordination;
using FocusRgb.Core.Persistence;
using FocusRgb.Core.Protocol;
using FocusRgb.LocalMcp;
using FocusRgb.Platform.Windows;

namespace FocusRgb.App.Hosting
{
    internal sealed class DriverManager
    {
        internal OfficialPluginDiscovery? Discovery { get; set; }
        public async Task LoadDriversAsync(MainWindowViewModel? viewModel, bool refresh)
        {
            if (Discovery is null || viewModel is null) { return; }
            var beta = viewModel.Preferences.SavedIncludeBetaPlugins;
            var catalog = await Discovery.DiscoverAsync(refresh, beta);
            if (beta == viewModel.Preferences.SavedIncludeBetaPlugins)
            {
                viewModel.Device.SetOfficialDrivers(catalog);
            }
        }

        internal static async Task<string?> RemoveAsync(MainWindowViewModel model, string pluginId,
            IReadOnlyList<DriverDevice> devices, PluginConfigurationStore configuration)
        {
            var physicalIds = devices.Select(device => device.PhysicalId).ToHashSet(StringComparer.Ordinal);
            physicalIds.ExceptWith(model.Device.Drivers.Where(item => item.Id != pluginId)
                .SelectMany(item => item.Devices).Select(device => device.PhysicalId));
            var error = await model.LayoutEditor.RemoveDriverAsync(pluginId, physicalIds);
            if (error is not null) { return error; }
            configuration.RemoveDriverData(pluginId);
            return null;
        }
    }
}
