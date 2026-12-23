using FocusRgb.App.Plugins.Packages;
using FocusRgb.App.ViewModels.Items;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using FocusRgb.App.Diagnostics;
using FocusRgb.Core.Commands;
using FocusRgb.Core.Configuration;
using FocusRgb.Core.Coordination;
using FocusRgb.Core.Persistence;
using FocusRgb.Core.Protocol;
using FocusRgb.Core.Rendering;
using FocusRgb.Core.Selection;

namespace FocusRgb.App.ViewModels.Pages
{
    public sealed class PluginPageViewModel : PageViewModel
    {
        private readonly MainWindowViewModel _shell;

        internal PluginPageViewModel(MainWindowViewModel shell) => _shell = shell;

        private string _pluginsStatus = "Open this page to load official plugins.";
        internal IReadOnlyList<OfficialPluginListing> _officialPluginCatalog = [];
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
            _shell._isPluginCached = isCached ?? (_ => false);
            RefreshPluginLists();
            PluginsStatus = catalog.Status;
        }

        public void RefreshPluginLists()
        {
            OfficialPlugins.Clear();
            foreach (var item in _officialPluginCatalog)
            {
                if (!item.IsDriver && !_shell._installedPluginInventory.Any(plugin => plugin.Id == item.Id))
                {
                    OfficialPlugins.Add(new OfficialPluginItemViewModel(item, _shell._isPluginCached(item)));
                }
            }
            RaiseChanged(nameof(HasNoOfficialPlugins));
            RaiseChanged(nameof(OfficialPluginsEmptyMessage));
            InstalledPlugins.Clear();
            foreach (var plugin in _shell._installedPluginInventory.Where(item => !item.IsDriver))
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
                var enabledIds = _shell._settings.Plugins!.Enabled!.ToHashSet(StringComparer.Ordinal);
                if (enabled) enabledIds.Add(pluginId); else enabledIds.Remove(pluginId);
                var candidate = WithPlugins(new PluginSettings
                {
                    Enabled = enabledIds.Order(StringComparer.Ordinal).ToList(),
                    AdditionalProperties = _shell._settings.Plugins.AdditionalProperties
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
            SchemaVersion = _shell._settings.SchemaVersion,
            Application = _shell._settings.Application,
            Plugins = plugins,
            Selection = _shell._settings.Selection,
            Profiles = _shell._settings.Profiles,
            ApplicationGroups = _shell._settings.ApplicationGroups,
            Rules = _shell._settings.Rules,
            AdditionalProperties = _shell._settings.AdditionalProperties
        };
    }
}
