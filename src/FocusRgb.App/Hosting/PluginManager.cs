using System.Collections.Concurrent;
using Avalonia.Threading;
using FocusRgb.App.Diagnostics;
using FocusRgb.App.Mcp;
using FocusRgb.App.Plugins.Packages;
using FocusRgb.App.Plugins.Runtime;
using FocusRgb.App.ViewModels;
using FocusRgb.Core.Coordination;
using FocusRgb.Core.Protocol;

namespace FocusRgb.App.Hosting
{
    internal sealed class PluginManager(App app) : IPluginPackageActions, IPluginActions, IDisposable
    {
        internal PluginRuntime? Runtime { get; private set; }
        private PluginRuntimeGateway? _pluginGateway;
        private string? _packagesDirectory;
        private OfficialPluginDiscovery? _pluginDiscovery;
        private PluginPackageInstaller? _pluginInstaller;
        private PluginPackageDownloader? _pluginDownloader;
        private PluginPackageCache? _pluginPackageCache;
        private PluginInventory? _pluginInventory;
        private PluginConfigurationStore? _pluginConfigurationStore;
        private readonly HttpClient _pluginDiscoveryHttpClient = new();
        private readonly HttpClient _pluginDownloadHttpClient = new() { Timeout = Timeout.InfiniteTimeSpan };
        internal OutputCoordinator? Output { get; set; }
        private CancellationTokenSource? _pluginStartupCancellation;
        internal Task? StartupTask { get; set; }
        private readonly ConcurrentDictionary<string, byte> _pluginRestartsPending = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, int> _pluginRestartAttempts = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, byte> _pluginRestartLimits = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, byte> _pluginPackageChanges = new(StringComparer.Ordinal);

        private MainWindowViewModel? _viewModel => app.ViewModel;
        private McpReadQueryService? Queries => app.Mcp.Queries;
        internal DriverManager Drivers { get; } = new();

        public Task LoadDriversAsync(bool refresh) => Drivers.LoadDriversAsync(_viewModel, refresh);

        internal PluginInventory Inventory => _pluginInventory!;
        internal bool IsChanging(string pluginId) => _pluginPackageChanges.ContainsKey(pluginId);

        internal void Initialize(string directory, string packagesDirectory, PluginRuntimeGateway pluginGateway)
        {
            _pluginGateway = pluginGateway;
            _packagesDirectory = packagesDirectory;
            foreach (var warning in PluginTemporaryDirectory.CleanupContents(
                Path.Combine(directory, "plugin-downloads"), Path.Combine(packagesDirectory, ".staging")))
            {
                AppLog.Write($"Plugin temporary-file cleanup failed: {warning}");
            }
            _pluginDiscovery = new OfficialPluginDiscovery(
                _pluginDiscoveryHttpClient, Path.Combine(directory, "cache", "official-plugins.json"));
            Drivers.Discovery = new OfficialPluginDiscovery(
                _pluginDiscoveryHttpClient, Path.Combine(directory, "cache", "official-drivers.json"), drivers: true);
            _pluginInstaller = new PluginPackageInstaller(packagesDirectory);
            _pluginDownloader = new PluginPackageDownloader(
                _pluginDownloadHttpClient, Path.Combine(directory, "plugin-downloads"));
            _pluginPackageCache = new PluginPackageCache(Path.Combine(directory, "cache", "plugin-packages"));
            try
            {
                _pluginPackageCache.Prune();
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                AppLog.Write($"Plugin cache cleanup warning: {exception.Message}");
            }
            _pluginInventory = new PluginInventory(packagesDirectory);
            _pluginConfigurationStore = new PluginConfigurationStore(
                packagesDirectory, Path.Combine(directory, "plugin-data"));
        }

        public void Dispose()
        {
            _pluginDiscovery?.Dispose();
            Drivers.Discovery?.Dispose();
            _pluginInventory?.Dispose();
            _pluginConfigurationStore?.Dispose();
            _pluginDiscoveryHttpClient.Dispose();
            _pluginDownloadHttpClient.Dispose();
        }

        public async Task StopAsync()
        {
            _pluginStartupCancellation?.Cancel();
            var startup = StartupTask;
            if (startup is not null)
            {
                try
                {
                    await startup;
                }
                catch (OperationCanceledException)
                {
                }
            }
            if (Runtime is not null)
            {
                await Runtime.DisposeAsync();
                Runtime = null;
            }
            Output?.Dispose();
            Output = null;
        }

        internal async Task StartPluginsAsync(string packagesDirectory, IEnumerable<string> enabledPluginIds)
        {
            using var cancellation = new CancellationTokenSource();
            _pluginStartupCancellation = cancellation;
            var startup = PluginRuntime.StartAsync(packagesDirectory, enabledPluginIds, cancellation.Token);
            try
            {
                var runtime = await startup;
                if (cancellation.IsCancellationRequested)
                {
                    await runtime.DisposeAsync();
                    return;
                }
                Runtime = runtime;
                ConfigurePluginLogging(runtime.Entries);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
            }
            catch (Exception exception)
            {
                AppLog.Write($"Plugin startup failed: {exception.Message}");
            }
            finally
            {
                if (ReferenceEquals(_pluginStartupCancellation, cancellation))
                {
                    _pluginStartupCancellation = null;
                }
            }
        }

        internal async Task RestartPluginAsync(
            string packagesDirectory,
            string pluginId,
            PluginRuntimeGateway gateway,
            MainWindowViewModel viewModel,
            OutputCoordinator coordinator)
        {
            if (app.ShutdownApproved
                || Runtime is not { } runtime
                || runtime.Entries.FirstOrDefault(entry => entry.PluginId == pluginId) is not { IsRunning: false } previous
                || _pluginPackageChanges.ContainsKey(pluginId)
                || !_pluginRestartsPending.TryAdd(pluginId, 0)) return;
            var retry = false;
            var attempt = 0;
            try
            {
                attempt = _pluginRestartAttempts.AddOrUpdate(pluginId, 1, static (_, current) => current + 1);
                if (attempt > 3)
                {
                    await ShowRestartLimitAsync(viewModel, pluginId);
                    return;
                }
                await Task.Delay(attempt switch { 1 => 1000, 2 => 5000, _ => 30000 });
                if (app.ShutdownApproved || !ReferenceEquals(Runtime, runtime)
                    || _pluginPackageChanges.ContainsKey(pluginId)
                    || !runtime.Entries.Contains(previous)) { return; }
                var entry = await runtime.RestartAsync(packagesDirectory, pluginId);
                if (app.ShutdownApproved || !ReferenceEquals(Runtime, runtime)
                    || _pluginPackageChanges.ContainsKey(pluginId) || !runtime.Entries.Contains(entry)) { return; }
                _pluginRestartLimits.TryRemove(pluginId, out _);
                ConfigurePluginLogging([entry]);
                gateway.Attach([entry]);
                await Dispatcher.UIThread.InvokeAsync(UpdatePluginViews);
                if (entry.IsRunning)
                    await coordinator.ReportAvailabilityAsync(entry.PluginId, true);
                await RefreshManagedGameCatalogAsync(
                    viewModel,
                    pluginId,
                    cancellationToken => gateway.ListGameCatalogAsync(pluginId, cancellationToken),
                    CancellationToken.None);
                retry = !entry.IsRunning;
                if (retry && attempt < 3)
                    AppLog.Write($"Plugin {pluginId} failed to restart; another attempt will be made.");
                else if (!retry)
                    _ = ResetRestartAttemptsAfterStableRunAsync(runtime, entry);
                await await Dispatcher.UIThread.InvokeAsync<Task>(
                    () => viewModel.RefreshProfileResourcesAsync());
            }
            catch (ObjectDisposedException) when (app.ShutdownApproved)
            {
            }
            catch (Exception exception)
            {
                AppLog.Write($"Plugin {pluginId} restart failed: {exception.Message}");
                retry = true;
            }
            finally
            {
                _pluginRestartsPending.TryRemove(pluginId, out _);
            }
            if (retry && !app.ShutdownApproved)
            {
                if (attempt < 3)
                    _ = RestartPluginAsync(packagesDirectory, pluginId, gateway, viewModel, coordinator);
                else
                    await ShowRestartLimitAsync(viewModel, pluginId);
            }
        }

        private async Task ShowRestartLimitAsync(MainWindowViewModel viewModel, string pluginId)
        {
            _pluginRestartLimits.TryAdd(pluginId, 0);
            AppLog.Write($"Plugin {pluginId} restart limit reached; restart FocusRGB to try again.");
            await Dispatcher.UIThread.InvokeAsync(UpdatePluginViews);
        }

        private async Task ResetRestartAttemptsAfterStableRunAsync(
            PluginRuntime runtime,
            PluginRuntimeEntry entry)
        {
            await Task.Delay(TimeSpan.FromMinutes(1));
            if (ReferenceEquals(Runtime, runtime)
                && runtime.Entries.Any(current => ReferenceEquals(current, entry) && current.IsRunning))
                _pluginRestartAttempts.TryRemove(entry.PluginId, out _);
        }

        private void UpdateIntegrationStatuses(MainWindowViewModel viewModel)
        {
            var entries = Runtime?.Entries ?? [];
            viewModel.SetIntegrationStatuses(entries.Select(entry => entry.IsRunning
                ? $"{entry.PluginId}: running"
                    + (entry.Handshake?.Sdk is { } sdk
                        ? $" — SDK {sdk.Name} {sdk.Version} ({sdk.Language})"
                        : string.Empty)
                : $"{entry.PluginId}: {entry.ErrorCode ?? entry.Client?.Health ?? "unavailable"} — "
                    + (entry.ErrorMessage ?? "The plugin is not available.")
                    + (_pluginRestartLimits.ContainsKey(entry.PluginId) ? " Automatic restart stopped." : string.Empty)));
        }

        private void ConfigurePluginLogging(IEnumerable<PluginRuntimeEntry> entries)
        {
            foreach (var plugin in entries)
            {
                if (plugin.Client is { } client)
                {
                    Queries?.Diagnostics?.RecordPluginStart(plugin);
                    client.LogReceived += (_, message) => AppLog.Write($"Plugin {plugin.PluginId}: {message}",
                        source: plugin.PluginId, retainMessage: false);
                    if (plugin.Handshake?.Sdk is { } sdk)
                        AppLog.Write($"Plugin {plugin.PluginId} SDK: {sdk.Name} {sdk.Version} ({sdk.Language}).", source: plugin.PluginId);
                }
                else
                {
                    Queries?.Diagnostics?.RecordPluginError(plugin.PluginId, plugin.ErrorCode);
                    AppLog.Write($"Plugin {plugin.PluginId} did not start: {plugin.ErrorCode}: {plugin.ErrorMessage}", "error", plugin.PluginId);
                }
            }
        }

        public async Task LoadPluginPageAsync(bool refresh, CancellationToken cancellationToken = default)
        {
            if (_pluginDiscovery is null || _viewModel is null) return;
            var catalog = await _pluginDiscovery.DiscoverAsync(refresh,
                includePrereleases: _viewModel.Preferences.SavedIncludeBetaPlugins, cancellationToken: cancellationToken);
            Queries?.Diagnostics?.RecordCatalog(catalog);
            _viewModel.Plugin.SetOfficialPlugins(catalog, listing => _pluginPackageCache?.Contains(listing) == true);
            UpdateInstalledPlugins(_viewModel);
        }

        public async Task RefreshGameCatalogsAsync(CancellationToken cancellationToken = default)
        {
            if (_viewModel is null || _pluginGateway is null
                || await GetPluginRuntimeAsync() is not { } runtime) return;
            foreach (var entry in runtime.Entries.Where(entry => entry.IsRunning))
            {
                var catalog = await _pluginGateway.ListGameCatalogAsync(entry.PluginId, cancellationToken);
                await _viewModel.Game.RefreshGameCatalogAsync(entry.PluginId, catalog, cancellationToken);
            }
        }

        public Task<PluginArchiveResult> InspectCustomPluginAsync(
            string archivePath, bool driver,
            CancellationToken cancellationToken = default) =>
            _pluginInstaller?.InspectAsync(archivePath, driver: driver, cancellationToken: cancellationToken)
            ?? Task.FromResult(PluginArchiveResult.Fail("runtime-unavailable", "Plugin management is not ready."));

        public async Task<PluginManagementResult> InstallOfficialPluginAsync(
            OfficialPluginListing listing,
            bool enable,
            PluginArchiveResult approval,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(approval);
            if (!approval.IsSuccess || approval.Manifest!.Id != listing.Id || approval.Manifest.Version != listing.Version)
                return PluginManagementResult.Fail("The approved package does not match this release.");
            if (_pluginPackageCache is null || _pluginInstaller is null)
                return PluginManagementResult.Fail("Plugin management is not ready.");
            var staged = await _pluginPackageCache.StageAsync(listing, _pluginInstaller, approval, cancellationToken);
            if (!staged.IsSuccess)
            {
                _viewModel?.Plugin.RefreshPluginLists();
                return PluginManagementResult.Fail(staged.ErrorMessage ?? "The official package could not be staged.");
            }
            try
            {
                return await CommitPluginAsync(
                    staged.StagedPackage!, enable, isOfficial: true, cancellationToken);
            }
            finally
            {
                _pluginInstaller.Discard(staged.StagedPackage!);
            }
        }

        public async Task<PluginManagementResult> DownloadOfficialPluginAsync(
            OfficialPluginListing listing,
            CancellationToken cancellationToken = default)
        {
            if (_pluginPackageCache is null || _pluginDownloader is null || _pluginInstaller is null)
                return PluginManagementResult.Fail("Plugin management is not ready.");
            await _pluginPackageCache.DownloadAsync(listing, _pluginDownloader, _pluginInstaller, cancellationToken);
            _viewModel?.Plugin.RefreshPluginLists();
            return PluginManagementResult.Ok($"Downloaded and verified {listing.Id} {listing.Version}.");
        }

        public Task<PluginArchiveResult> InspectOfficialPluginAsync(
            OfficialPluginListing listing,
            CancellationToken cancellationToken = default) =>
            _pluginPackageCache is not null && _pluginDownloader is not null && _pluginInstaller is not null
                ? _pluginPackageCache.InspectOfficialAsync(listing, _pluginDownloader, cancellationToken)
                : Task.FromResult(PluginArchiveResult.Fail("runtime-unavailable", "Plugin management is not ready."));

        public async Task<PluginManagementResult> InstallCustomPluginAsync(
            string archivePath,
            string pluginId,
            string sha256,
            bool enable, bool driver, string[]? selectedDeviceIds = null,
            CancellationToken cancellationToken = default)
        {
            if (_pluginInstaller is null)
                return PluginManagementResult.Fail("Plugin management is not ready.");
            var staged = await _pluginInstaller.StageAsync(
                archivePath, pluginId, sha256, driver, selectedDeviceIds, cancellationToken);
            if (!staged.IsSuccess)
                return PluginManagementResult.Fail(staged.ErrorMessage ?? "The custom package could not be staged.");
            try
            {
                return await CommitPluginAsync(
                    staged.StagedPackage!, enable, isOfficial: false, cancellationToken);
            }
            finally
            {
                _pluginInstaller.Discard(staged.StagedPackage!);
            }
        }

        public async Task<PluginManagementResult> SetPluginEnabledAsync(
            string pluginId,
            bool enabled,
            CancellationToken cancellationToken = default)
        {
            if (_viewModel is null || await GetPluginRuntimeAsync() is not { } runtime)
                return PluginManagementResult.Fail("Plugin runtime is not ready.");
            if (!_pluginPackageChanges.TryAdd(pluginId, 0))
                return PluginManagementResult.Fail($"Plugin '{pluginId}' already has an action in progress.");
            try
            {
                if (enabled)
                {
                    var error = await _viewModel.Plugin.SetPluginEnabledAsync(pluginId, true, cancellationToken);
                    if (error is not null) return PluginManagementResult.Fail(error);
                    var started = await StartManagedPluginAsync(runtime, pluginId, cancellationToken, intentional: true);
                    return started.IsRunning
                        ? PluginManagementResult.Ok($"Enabled and started {pluginId}.")
                        : PluginManagementResult.Fail(started.ErrorMessage ?? $"Enabled {pluginId}, but it did not start.");
                }

                var hadEntry = runtime.Entries.Any(entry => entry.PluginId == pluginId);
                await StopManagedPluginAsync(runtime, pluginId, cancellationToken);
                var saveError = await _viewModel.Plugin.SetPluginEnabledAsync(pluginId, false, cancellationToken);
                if (saveError is null) return PluginManagementResult.Ok($"Disabled {pluginId}.");
                if (hadEntry) await StartManagedPluginAsync(runtime, pluginId, cancellationToken);
                return PluginManagementResult.Fail(saveError);
            }
            finally
            {
                _pluginPackageChanges.TryRemove(pluginId, out _);
                UpdatePluginViews();
            }
        }

        public PluginConfigurationLoadResult LoadPluginConfiguration(string pluginId) =>
            _pluginConfigurationStore?.Load(pluginId)
            ?? PluginConfigurationLoadResult.Fail("Plugin configuration is not ready.");

        public async Task<PluginManagementResult> SavePluginConfigurationAsync(
            string pluginId,
            PluginConfigurationSchema schema,
            IReadOnlyDictionary<string, System.Text.Json.JsonElement> values,
            CancellationToken cancellationToken = default)
        {
            if (_pluginConfigurationStore is null || await GetPluginRuntimeAsync() is not { } runtime)
                return PluginManagementResult.Fail("Plugin configuration is not ready.");
            if (!_pluginPackageChanges.TryAdd(pluginId, 0))
                return PluginManagementResult.Fail($"Plugin '{pluginId}' already has an action in progress.");
            var wasEnabled = _viewModel?.EnabledPluginIds.Contains(pluginId) == true;
            var stopped = false;
            try
            {
                if (wasEnabled)
                {
                    await StopManagedPluginAsync(runtime, pluginId, cancellationToken);
                    stopped = true;
                }
                var error = await _pluginConfigurationStore.SaveAsync(
                    pluginId, schema, values, cancellationToken);
                if (error is not null)
                {
                    if (wasEnabled) await StartManagedPluginAsync(runtime, pluginId, cancellationToken);
                    return PluginManagementResult.Fail(error);
                }
                if (!wasEnabled) return PluginManagementResult.Ok($"Saved settings for {pluginId}.");
                var restarted = await StartManagedPluginAsync(runtime, pluginId, cancellationToken, intentional: true);
                return restarted.IsRunning
                    ? PluginManagementResult.Ok($"Saved settings and restarted {pluginId}.")
                    : PluginManagementResult.Fail(
                        $"Saved settings, but {pluginId} did not restart: {restarted.ErrorMessage}");
            }
            catch (OperationCanceledException) when (stopped && !runtime.Entries.Any(entry => entry.PluginId == pluginId))
            {
                await StartManagedPluginAsync(runtime, pluginId, CancellationToken.None);
                throw;
            }
            finally
            {
                _pluginPackageChanges.TryRemove(pluginId, out _);
                UpdatePluginViews();
            }
        }

        public async Task<PluginManagementResult> UninstallPluginAsync(
            string pluginId,
            CancellationToken cancellationToken = default)
        {
            if (_viewModel is null || _pluginInstaller is null || _pluginInventory is null
                || await GetPluginRuntimeAsync() is not { } runtime)
                return PluginManagementResult.Fail("Plugin management is not ready.");
            if (!_pluginPackageChanges.TryAdd(pluginId, 0))
                return PluginManagementResult.Fail($"Plugin '{pluginId}' already has an action in progress.");
            var driver = _viewModel.Device.Drivers.FirstOrDefault(item => item.Id == pluginId);
            var wasEnabled = _viewModel.EnabledPluginIds.Contains(pluginId, StringComparer.Ordinal);
            var hadEntry = runtime.Entries.Any(entry => entry.PluginId == pluginId);
            try
            {
                await StopManagedPluginAsync(runtime, pluginId, cancellationToken);
                var saveError = await _viewModel.Plugin.SetPluginEnabledAsync(pluginId, false, cancellationToken);
                if (saveError is not null)
                {
                    if (hadEntry) await StartManagedPluginAsync(runtime, pluginId, cancellationToken);
                    return PluginManagementResult.Fail(saveError);
                }
                // Keep the disabled package available for a retry if persistent cleanup fails.
                if (driver is not null)
                {
                    var error = await DriverManager.RemoveAsync(_viewModel, pluginId, driver.Devices, _pluginConfigurationStore!);
                    if (error is not null) { return PluginManagementResult.Fail(error); }
                }
                var removed = _pluginInstaller.Uninstall(pluginId);
                if (!removed.IsSuccess)
                {
                    if (driver is not null) { return PluginManagementResult.Fail($"Driver disabled and data cleared. Retry uninstall: {removed.ErrorMessage}"); }
                    if (wasEnabled) await _viewModel.Plugin.SetPluginEnabledAsync(pluginId, true, cancellationToken);
                    if (hadEntry) await StartManagedPluginAsync(runtime, pluginId, cancellationToken);
                    return PluginManagementResult.Fail(removed.ErrorMessage ?? $"Could not uninstall {pluginId}.");
                }
                var warning = await _pluginInventory.SetOfficialAsync(pluginId, false, cancellationToken);
                return PluginManagementResult.Ok($"Uninstalled {pluginId}."
                    + (warning is null ? "" : $" Origin metadata warning: {warning}"));
            }
            finally
            {
                _pluginPackageChanges.TryRemove(pluginId, out _);
                UpdatePluginViews();
            }
        }

        private async Task<PluginManagementResult> CommitPluginAsync(
            StagedPluginPackage staged,
            bool enable,
            bool isOfficial,
            CancellationToken cancellationToken)
        {
            if (_viewModel is null || _pluginInstaller is null || _pluginInventory is null
                || await GetPluginRuntimeAsync() is not { } runtime)
                return PluginManagementResult.Fail("Plugin management is not ready.");
            var pluginId = staged.Manifest.Id!;
            if (_pluginInstaller.ConflictsWithInstalledRole(staged.Manifest))
            {
                return PluginManagementResult.Fail("This ID is already installed with a different role.");
            }
            if (!_pluginPackageChanges.TryAdd(pluginId, 0))
                return PluginManagementResult.Fail($"Plugin '{pluginId}' already has an action in progress.");
            var hadEntry = runtime.Entries.Any(entry => entry.PluginId == pluginId);
            try
            {
                await StopManagedPluginAsync(runtime, pluginId, cancellationToken);
                var committed = _pluginInstaller.Commit(staged);
                if (!committed.IsSuccess)
                {
                    if (hadEntry) await StartManagedPluginAsync(runtime, pluginId, cancellationToken);
                    return PluginManagementResult.Fail(committed.ErrorMessage ?? $"Could not install {pluginId}.");
                }

                var originWarning = await _pluginInventory.SetOfficialAsync(
                    pluginId, isOfficial, cancellationToken);
                var saveError = await _viewModel.Plugin.SetPluginEnabledAsync(pluginId, enable, cancellationToken);
                var shouldRun = _viewModel.EnabledPluginIds.Contains(pluginId, StringComparer.Ordinal);
                PluginRuntimeEntry? started = null;
                if (shouldRun)
                {
                    started = await StartManagedPluginAsync(runtime, pluginId, cancellationToken, intentional: saveError is null);
                }
                if (saveError is not null)
                    return PluginManagementResult.Fail($"Installed {pluginId}, but settings could not be saved: {saveError}");
                if (started is not null && !started.IsRunning)
                    return PluginManagementResult.Fail($"Installed and enabled {pluginId}, but it did not start: {started.ErrorMessage}");
                var warning = committed.Warning ?? originWarning;
                return PluginManagementResult.Ok($"Installed {pluginId} {staged.Manifest.Version}."
                    + (warning is null ? "" : $" Warning: {warning}"));
            }
            finally
            {
                _pluginPackageChanges.TryRemove(pluginId, out _);
                UpdatePluginViews();
            }
        }

        private async Task<PluginRuntime?> GetPluginRuntimeAsync()
        {
            if (StartupTask is { } startup) await startup;
            return Runtime;
        }

        private async Task StopManagedPluginAsync(
            PluginRuntime runtime,
            string pluginId,
            CancellationToken cancellationToken)
        {
            if (!runtime.Entries.Any(entry => entry.PluginId == pluginId)) return;
            if (Output is not null)
                await Output.ReportAvailabilityAsync(
                    pluginId, false, "plugin-package-change", "The plugin is being changed.", cancellationToken);
            if (_viewModel is not null)
                await RefreshManagedGameCatalogAsync(
                    _viewModel, pluginId, null, cancellationToken);
            if (_pluginGateway is not null) { await _pluginGateway.DetachAsync(pluginId); }
            await runtime.StopAsync(pluginId, cancellationToken);
        }

        private async Task<PluginRuntimeEntry> StartManagedPluginAsync(
            PluginRuntime runtime,
            string pluginId,
            CancellationToken cancellationToken,
            bool intentional = false)
        {
            var entry = await runtime.StartPluginAsync(_packagesDirectory!, pluginId, cancellationToken);
            ConfigurePluginLogging([entry]);
            // Once the start commits, finish both output transitions even if the caller stops waiting.
            intentional = intentional && entry.IsRunning && !cancellationToken.IsCancellationRequested;
            if (intentional)
            {
                _pluginRestartAttempts.TryRemove(pluginId, out _);
                _pluginRestartLimits.TryRemove(pluginId, out _);
            }
            _pluginGateway?.Attach([entry], intentional);
            if (entry.IsRunning && Output is not null)
            {
                if (intentional) { await Output.ReportIntentionalStartAsync(pluginId, CancellationToken.None); }
                else { await Output.ReportAvailabilityAsync(pluginId, true, CancellationToken.None); }
            }
            if (_viewModel is not null && _pluginGateway is not null)
                await RefreshManagedGameCatalogAsync(
                    _viewModel,
                    pluginId,
                    token => _pluginGateway.ListGameCatalogAsync(pluginId, token),
                    CancellationToken.None);
            if (!intentional) { cancellationToken.ThrowIfCancellationRequested(); }
            return entry;
        }

        internal static async Task RefreshManagedGameCatalogAsync(
            MainWindowViewModel viewModel,
            string pluginId,
            Func<CancellationToken, Task<PluginGatewayResult<PluginCatalogResult>>>? load,
            CancellationToken cancellationToken)
        {
            var result = load is null
                ? new PluginGatewayResult<PluginCatalogResult>(
                    "plugin-stopped", "The discovery plugin is not running.")
                : await load(cancellationToken);
            await viewModel.Game.RefreshGameCatalogAsync(pluginId, result, cancellationToken);
        }

        internal void UpdatePluginViews()
        {
            if (_viewModel is null) return;
            UpdateIntegrationStatuses(_viewModel);
            UpdateInstalledPlugins(_viewModel);
        }

        private void UpdateInstalledPlugins(MainWindowViewModel viewModel)
        {
            if (_pluginInventory is null) return;
            var installed = _pluginInventory.List(viewModel.EnabledPluginIds, Runtime?.Entries ?? []);
            _pluginGateway?.UpdateInstalledPlugins(installed);
            viewModel.SetInstalledPlugins(installed);
        }
    }
}
