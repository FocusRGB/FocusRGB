using FocusRgb.App.Plugins.Packages;
using FocusRgb.App.Plugins.Runtime;
using FocusRgb.Core.Protocol;

namespace FocusRgb.App.ViewModels.Items
{
    /// <summary>Presents one official catalog entry without losing its verified release metadata.</summary>
    public sealed class OfficialPluginItemViewModel
    {
        public OfficialPluginItemViewModel(OfficialPluginListing listing, bool isCached = false, InstalledPluginInfo? installed = null)
        {
            Listing = listing;
            IsCached = isCached;
            Installed = installed is null ? null : new InstalledPluginItemViewModel(installed, listing);
        }

        public OfficialPluginListing Listing { get; }
        public string Id => Listing.Id;
        public string Name => Listing.Name;
        public string Version => Listing.Version;
        public string Description => Listing.Description ?? "No description provided.";
        public string Source => Listing.RepositoryUrl;
        public string Contract => $"Contract {Listing.ContractVersion}";
        public string Resources => Listing.Resources.Count == 0
            ? "Resources: none declared"
            : $"Resources: {string.Join(", ", Listing.Resources)}";
        public string Compatibility => Listing.IsCompatible
            ? "Compatible with this system"
            : "Incompatible with this operating system or architecture";
        public InstalledPluginItemViewModel? Installed { get; }
        public string ActionText => Installed is null ? "Install" : Installed.HasUpdate ? Installed.UpdateText
            : CanReinstall ? "Reinstall" : "Installed";
        private bool CanReinstall => Listing.IsDriver && Installed?.Plugin.Version == Version;
        public bool CanInstall => Listing.IsCompatible && (Installed is null || Installed.HasUpdate || CanReinstall);
        public bool IsCached { get; }
    }

    /// <summary>Presents one local plugin folder and its recorded install origin.</summary>
    public sealed class InstalledPluginItemViewModel
    {
        public InstalledPluginItemViewModel(InstalledPluginInfo plugin, OfficialPluginListing? available = null)
        {
            Plugin = plugin;
            AvailableRelease = plugin.IsOfficial && available?.IsCompatible == true
                && System.Version.TryParse(plugin.Version, out var installedVersion)
                && System.Version.TryParse(available.Version, out var availableVersion)
                && availableVersion > installedVersion ? available : null;
        }

        public IReadOnlyList<DriverDevice> Devices { get; init; } = [];
        public IReadOnlyList<DeviceBrightnessViewModel> DeviceLevels { get; init; } = [];
        public bool HasNoDevices => Devices.Count == 0;
        public bool NeedsRecovery { get; init; }
        public string DeviceSummary => Devices.Count == 0
            ? Plugin.IsRunning ? "No devices reported." : "Driver offline."
            : string.Join(Environment.NewLine, Devices.Select(Describe));

        internal static string Describe(DriverDevice device) =>
            $"{device.DisplayName} ({(device.Online ? "Online" : "Offline")})  " +
            string.Join(", ", device.Zones.Select(zone => $"{zone.ZoneId} ({zone.LedCount} {(zone.LedCount == 1 ? "LED" : "LEDs")})"));

        public InstalledPluginInfo Plugin { get; }
        public string Id => Plugin.Id;
        public string Name => Plugin.DisplayName;
        public string Version => Plugin.Version ?? "unknown version";
        public string Origin => Plugin.IsOfficial ? "Official" : "Custom, unverified";
        public string Status => Plugin.Error is not null
            ? Plugin.Error
            : Plugin.IsRunning ? "Running" : Plugin.IsEnabled ? Plugin.RuntimeError ?? "Enabled, not running" : "Disabled";
        public bool CanEnable => !Plugin.IsEnabled && Plugin.Error is null;
        public bool CanDisable => Plugin.IsEnabled;
        public OfficialPluginListing? AvailableRelease { get; }
        public bool HasUpdate => AvailableRelease is not null;
        public string? AvailableVersion => AvailableRelease?.Version;
        public string UpdateText => $"Update to v{AvailableVersion}";
        public bool CanConfigure => Plugin.HasConfiguration && Plugin.Error is null;
    }
}
