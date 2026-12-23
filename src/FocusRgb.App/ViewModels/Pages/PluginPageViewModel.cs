using System.Collections.ObjectModel;
using FocusRgb.App.Plugins.Packages;
using FocusRgb.App.ViewModels.Items;
using FocusRgb.Core.Configuration;

namespace FocusRgb.App.ViewModels.Pages
{
    public sealed class PluginPageViewModel : PageViewModel
    {
        private readonly MainWindowViewModel _shell;

        internal PluginPageViewModel(MainWindowViewModel shell) => _shell = shell;

        private Func<OfficialPluginListing, bool> _isPluginCached = _ => false;
        private string _pluginsStatus = "Open this page to load official plugins.";
        internal bool HasListing(string id) => _officialPluginCatalog.Any(item => item.Id == id);

        private IReadOnlyList<OfficialPluginListing> _officialPluginCatalog = [];
        public ObservableCollection<OfficialPluginItemViewModel> OfficialPlugins { get; } = [];
        public bool HasNoOfficialPlugins => OfficialPlugins.Count == 0;
        public string OfficialPluginsEmptyMessage => _officialPluginCatalog.Count > 0 && HasNoOfficialPlugins
            ? "All official plugins are installed." : PluginsStatus;
        public ObservableCollection<InstalledPluginItemViewModel> InstalledPlugins { get; } = [];
        public string PluginsStatus
        {
            get => _pluginsStatus;
            internal set
            {
                Set(ref _pluginsStatus, value);
                RaiseChanged(nameof(OfficialPluginsEmptyMessage));
            }
        }
        public void SetOfficialPlugins(
            OfficialPluginCatalogResult catalog,
            Func<OfficialPluginListing, bool>? isCached = null)
        {
            _officialPluginCatalog = catalog.Items;
            _isPluginCached = isCached ?? (_ => false);
            RefreshPluginLists();
            PluginsStatus = catalog.Status;
        }

        public void RefreshPluginLists()
        {
            OfficialPlugins.Clear();
            foreach (var item in _officialPluginCatalog)
            {
                if (!item.IsDriver && !_shell.InstalledPluginInventory.Any(plugin => plugin.Id == item.Id))
                {
                    OfficialPlugins.Add(new OfficialPluginItemViewModel(item, _isPluginCached(item)));
                }
            }
            RaiseChanged(nameof(HasNoOfficialPlugins));
            RaiseChanged(nameof(OfficialPluginsEmptyMessage));
            InstalledPlugins.Clear();
            foreach (var plugin in _shell.InstalledPluginInventory.Where(item => !item.IsDriver))
            {
                InstalledPlugins.Add(new InstalledPluginItemViewModel(plugin,
                    _officialPluginCatalog.FirstOrDefault(item => item.Id == plugin.Id && !item.IsDriver)));
            }
            _shell.RefreshDrivers();
        }

        public async Task<string?> SetPluginEnabledAsync(
            string pluginId,
            bool enabled,
            CancellationToken cancellationToken = default)
        {
            if (!_shell.BeginSettingsSave())
                return _shell.HasSettingsConflict ? MainWindowViewModel.SettingsConflictMessage : "Another settings save is already in progress.";
            try
            {
                var enabledIds = _shell.Settings.Plugins!.Enabled!.ToHashSet(StringComparer.Ordinal);
                if (enabled) enabledIds.Add(pluginId); else enabledIds.Remove(pluginId);
                var candidate = WithPlugins(new PluginSettings
                {
                    Enabled = enabledIds.Order(StringComparer.Ordinal).ToList(),
                    AdditionalProperties = _shell.Settings.Plugins.AdditionalProperties
                });
                var error = await _shell.SaveCandidateAsync(candidate, cancellationToken);
                return error;
            }
            finally
            {
                _shell.EndSettingsSave();
            }
        }

        private SettingsDocument WithPlugins(PluginSettings plugins) => new()
        {
            SchemaVersion = _shell.Settings.SchemaVersion,
            Application = _shell.Settings.Application,
            Plugins = plugins,
            Selection = _shell.Settings.Selection,
            Profiles = _shell.Settings.Profiles,
            ApplicationGroups = _shell.Settings.ApplicationGroups,
            Rules = _shell.Settings.Rules,
            AdditionalProperties = _shell.Settings.AdditionalProperties
        };
    }
}
