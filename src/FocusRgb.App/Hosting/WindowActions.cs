using FocusRgb.App.Plugins.Runtime;
using FocusRgb.App.Plugins.Packages;
using FocusRgb.App.Mcp;
using FocusRgb.App.ViewModels;
using FocusRgb.Core.Commands;
using FocusRgb.Core.Coordination;
using FocusRgb.Core.Persistence;
using FocusRgb.Core.Protocol;
using FocusRgb.LocalMcp;

namespace FocusRgb.App.Hosting
{
    internal interface IPluginActions
    {
        Task LoadPluginPageAsync(bool refresh, CancellationToken cancellationToken = default);
        Task LoadDriversAsync(bool refresh);
        Task RefreshGameCatalogsAsync(CancellationToken cancellationToken = default);
        Task<PluginArchiveResult> InspectCustomPluginAsync(
            string archivePath, bool driver,
            CancellationToken cancellationToken = default);
        Task<PluginManagementResult> InstallCustomPluginAsync(
            string archivePath,
            string pluginId,
            string sha256,
            bool enable, bool driver, string[]? selectedDeviceIds = null,
            CancellationToken cancellationToken = default);
        Task<PluginManagementResult> SetPluginEnabledAsync(
            string pluginId,
            bool enabled,
            CancellationToken cancellationToken = default);
        PluginConfigurationLoadResult LoadPluginConfiguration(string pluginId);
        Task<PluginManagementResult> SavePluginConfigurationAsync(
            string pluginId,
            PluginConfigurationSchema schema,
            IReadOnlyDictionary<string, System.Text.Json.JsonElement> values,
            CancellationToken cancellationToken = default);
    }

    internal interface IMcpActions
    {
        McpUiState McpState { get; }
        Task RequestProfilePreviewAsync(string profileId, CancellationToken cancellationToken);
        Task CancelProfilePreviewAsync();
        Task<McpUiState> SetMcpEnabledAsync(
            bool enabled,
            CancellationToken cancellationToken = default);
    }
}
