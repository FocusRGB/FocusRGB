using System.Collections.ObjectModel;
using FocusRgb.App.Plugins.Packages;
using FocusRgb.App.Plugins.Runtime;
using FocusRgb.App.ViewModels.Items;
using FocusRgb.Core.Configuration;
using FocusRgb.Core.Protocol;
using FocusRgb.Core.Rendering;

namespace FocusRgb.App.ViewModels.Pages
{
    public sealed class DevicePageViewModel : PageViewModel
    {
        private readonly MainWindowViewModel _shell;

        internal DevicePageViewModel(MainWindowViewModel shell) => _shell = shell;

        public bool TestDevicesEnabled => _shell.Settings.Application!.TestDevicesEnabled;

        internal void RefreshSettings()
        {
            _shell.LayoutEditor.SetTestDevicesEnabled(TestDevicesEnabled);
            RaiseChanged(nameof(TestDevicesEnabled));
            RefreshBrightness();
        }

        // Sliders report every step. Save once they rest, and keep showing the draft until then.
        private static readonly TimeSpan BrightnessSaveDelay = TimeSpan.FromMilliseconds(250);
        private BrightnessSettings? _brightnessDraft;

        internal BrightnessSettings Brightness => _brightnessDraft ?? _shell.Settings.Application!.Brightness!;
        internal Task BrightnessSave { get; private set; } = Task.CompletedTask;

        public int GlobalBrightness
        {
            get => Brightness.Global;
            set
            {
                if (value != GlobalBrightness) { EditBrightness(Brightness.WithGlobal(value)); }
            }
        }

        internal void EditBrightness(BrightnessSettings draft)
        {
            _brightnessDraft = draft;
            RefreshBrightness();
            if (BrightnessSave.IsCompleted) { BrightnessSave = SaveBrightnessAsync(); }
        }

        private void RefreshBrightness()
        {
            RaiseChanged(nameof(GlobalBrightness));
            foreach (var device in Drivers.SelectMany(driver => driver.DeviceLevels)) { device.Refresh(); }
        }

        private async Task SaveBrightnessAsync()
        {
            try
            {
                while (_brightnessDraft is { } draft)
                {
                    await Task.Delay(BrightnessSaveDelay);
                    if (draft != _brightnessDraft || _shell.IsSettingsSavePending) { continue; }
                    var saved = _shell.Settings.Application!.Brightness!;
                    if (draft.Global == saved.Global
                        && draft.Devices!.All(pair => saved.ForDevice(pair.Key) == pair.Value)
                        && saved.Devices!.All(pair => draft.ForDevice(pair.Key) == pair.Value))
                    {
                        return;
                    }
                    if (!_shell.BeginSettingsSave())
                    {
                        DeviceActionStatus = "Brightness was not saved. Settings changed elsewhere; reload them first.";
                        return;
                    }
                    try
                    {
                        var application = _shell.Settings.Application!.WithBrightness(draft);
                        var error = await _shell.SaveCandidateAsync(_shell.Preferences.WithApplication(application), default);
                        DeviceActionStatus = error ?? _shell.SavedStatus("");
                        if (error is not null) { return; }
                    }
                    finally
                    {
                        _shell.EndSettingsSave();
                    }
                    if (draft == _brightnessDraft) { _brightnessDraft = null; }
                }
            }
            catch (Exception exception)
            {
                DeviceActionStatus = $"Brightness was not saved: {exception.Message}";
            }
            finally
            {
                _brightnessDraft = null;
                RefreshBrightness();
            }
        }

        public async Task ToggleTestDevicesAsync(CancellationToken cancellationToken = default)
        {
            if (!_shell.BeginSettingsSave())
            {
                RaiseChanged(nameof(TestDevicesEnabled));
                return;
            }
            try
            {
                var application = _shell.Settings.Application!.WithTestDevices(!TestDevicesEnabled);
                var error = await _shell.SaveCandidateAsync(_shell.Preferences.WithApplication(application), cancellationToken);
                DeviceActionStatus = error ?? _shell.SavedStatus("");
            }
            finally
            {
                RefreshSettings();
                _shell.EndSettingsSave();
            }
        }

        private string _nativeSetupStatus = "";
        private string _deviceActionStatus = "";
        internal bool HasListing(string id) => _driverCatalog.Any(item => item.Id == id);

        private IReadOnlyList<OfficialPluginListing> _driverCatalog = [];
        private string _driverSearch = "";
        private string _driverType = "All types";
        private string _driverCatalogStatus = "";
        public ObservableCollection<InstalledPluginItemViewModel> Drivers { get; } = [];
        public bool HasNoDrivers => Drivers.Count == 0;
        public string DeviceActionStatus
        {
            get => _deviceActionStatus;
            internal set => Set(ref _deviceActionStatus, value);
        }

        public string NativeSetupStatus
        {
            get => _nativeSetupStatus;
            internal set => Set(ref _nativeSetupStatus, value);
        }

        public async Task ApplyNativeSetupAsync(CancellationToken cancellationToken = default)
        {
            if (_shell.ApplicationState is null || !_shell.IsBuiltIn || !_shell.BeginSettingsSave()) { return; }
            try
            {
                if (_shell.IsApplicationSettingsDirty || _shell.IsProfileDirty || _shell.LayoutEditor.IsDirty || !_shell.LayoutEditor.CanEdit)
                {
                    NativeSetupStatus = "Save or cancel edits before applying native setup.";
                    return;
                }
                var id = _shell.RuntimeStatus?.Desired.ProfileId ?? _shell.SelectedProfile.Id;
                var choice = _shell.Settings.Profiles!.Single(profile => profile.Id == id).BuiltIn ?? BuiltInSelection.Default;
                var layout = _shell.Layouts.Layouts.FirstOrDefault(item => item.Id == choice.LayoutId);
                var effect = OfflineRenderer.Effects.FirstOrDefault(item => item.Id == choice.EffectId);
                if (layout is null || effect is null)
                {
                    NativeSetupStatus = "Choose an available built-in effect and layout in Profiles.";
                    return;
                }

                var bindings = new List<BindingSettings>();
                foreach (var driver in Drivers)
                {
                    var prefix = driver.Id + "/";
                    var ids = layout.Strips.Where(strip => !strip.Excluded && strip.Placement is not null)
                        .Select(strip => strip.DeviceId).Distinct(StringComparer.Ordinal)
                        .Where(key => key.StartsWith(prefix, StringComparison.Ordinal)
                            || driver.Devices.Any(device => device.PhysicalId == key))
                        .Select(key => key.StartsWith(prefix, StringComparison.Ordinal) ? key[prefix.Length..] : key)
                        .ToList();
                    if (ids.Count == 0) { continue; }
                    bindings.Add(new BindingSettings
                    {
                        Id = driver.Id, Plugin = driver.Id, RenderingAuthority = "application",
                        DeviceScope = new() { Kind = "devices", DeviceIds = ids },
                        Effect = new() { ResourceId = effect.Id, DisplayName = effect.Name },
                        Layout = new() { ResourceId = layout.Id, DisplayName = layout.Name }
                    });
                }
                if (bindings.Count == 0)
                {
                    NativeSetupStatus = "Place and enable a driver device in the active profile's layout first.";
                    return;
                }
                var result = await _shell.ApplicationState.ApplyNativeSetupAsync(new NativeSetupDocument
                {
                    SchemaVersion = 1, Origin = "user-applied", AppliedAt = DateTimeOffset.UtcNow, Bindings = bindings
                }, id, _shell.SettingsRevision, cancellationToken);
                NativeSetupStatus = result.Error?.Message ?? result.Warning?.Message
                    ?? $"Saved {effect.Name} with {layout.Name} for native fallback.";
            }
            finally
            {
                _shell.EndSettingsSave();
            }
        }

        public string DriverCatalogStatus
        {
            get => _driverCatalogStatus;
            set => Set(ref _driverCatalogStatus, value);
        }

        public string[] DriverTypes { get; private set; } = ["All types", "Other"];
        public string DriverType
        {
            get => _driverType;
            set
            {
                if (value is not null && Set(ref _driverType, value)) { RefreshAvailableDrivers(); }
            }
        }

        public string DriverSearch
        {
            get => _driverSearch;
            set
            {
                if (Set(ref _driverSearch, value ?? "")) { RefreshAvailableDrivers(); }
            }
        }

        public ObservableCollection<OfficialPluginItemViewModel> AvailableDrivers { get; } = [];

        public void SetOfficialDrivers(OfficialPluginCatalogResult catalog)
        {
            _driverCatalog = catalog.Items.Where(item => item.IsDriver).ToArray();
            DriverCatalogStatus = catalog.Status;
            DriverTypes = ["All types", .. _driverCatalog.Select(item => item.DeviceType).Append("Other")
                .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase)];
            RaiseChanged(nameof(DriverTypes));
            if (!DriverTypes.Contains(DriverType)) { DriverType = "All types"; }
            RaiseChanged(nameof(DriverType));
            RefreshDrivers();
        }

        private void RefreshAvailableDrivers()
        {
            AvailableDrivers.Clear();
            var query = DriverSearch.Trim();
            foreach (var item in _driverCatalog)
            {
                if ((DriverType == "All types" || DriverType.Equals(item.DeviceType, StringComparison.OrdinalIgnoreCase))
                    && !_shell.InstalledPluginInventory.Any(plugin => plugin.Id == item.Id && !plugin.IsDriver)
                    && (item.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                        || item.Id.Contains(query, StringComparison.OrdinalIgnoreCase)
                        || item.Description?.Contains(query, StringComparison.OrdinalIgnoreCase) == true))
                {
                    AvailableDrivers.Add(new(item, installed: _shell.InstalledPluginInventory.FirstOrDefault(plugin => plugin.Id == item.Id)));
                }
            }
        }

        internal event Action? InventoryChanged;

        internal DriverDevice[] GetDevices(string id) =>
            (_shell.PluginGateway as PluginRuntimeGateway)?.GetDevices(id) ?? [];

        internal void RefreshDrivers()
        {
            RefreshAvailableDrivers();
            Drivers.Clear();
            foreach (var plugin in _shell.InstalledPluginInventory.Where(item => item.IsDriver))
            {
                var devices = GetDevices(plugin.Id);
                Drivers.Add(new InstalledPluginItemViewModel(plugin, _driverCatalog.FirstOrDefault(item => item.Id == plugin.Id))
                {
                    Devices = devices,
                    DeviceLevels = devices.Select(device => new DeviceBrightnessViewModel(this, device)).ToArray(),
                    NeedsRecovery = _shell.RuntimeStatus?.Notifications.Any(item => item.PluginId == plugin.Id) == true
                });
            }
            RaiseChanged(nameof(HasNoDrivers));
            _shell.LayoutEditor.SetDrivers(Drivers);
            InventoryChanged?.Invoke();
        }
    }
}
