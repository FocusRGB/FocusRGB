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
using FocusRgb.App.Plugins;
using FocusRgb.App.ViewModels;
using FocusRgb.Core.Commands;
using FocusRgb.Core.Coordination;
using FocusRgb.Core.Persistence;
using FocusRgb.Core.Protocol;
using FocusRgb.LocalMcp;
using FocusRgb.Platform.Windows;

namespace FocusRgb.App.Hosting
{
    internal sealed class McpHost(App app) : IMcpActions, IAsyncDisposable
    {
        internal McpConfigurationStore? Configuration { get; set; }
        private LocalMcpPipeServer? _mcpServer;
        internal McpReadQueryService? Queries { get; set; }
        internal McpCommandService? Commands { get; set; }
        internal ApplicationStateService? State { get; set; }
        private McpUiState _mcpState = McpUiState.Unavailable;
        public McpUiState McpState => _mcpState;

        public async Task RequestProfilePreviewAsync(string profileId, CancellationToken cancellationToken)
        {
            if (Commands is null) return;
            var result = await Commands.DispatchAsync(new LocalMcpRequest
            {
                Method = "previewProfile",
                ClientName = "FocusRGB app",
                Parameters = System.Text.Json.JsonSerializer.SerializeToElement(new { profile = profileId, durationSeconds = 10 })
            }, cancellationToken);
            if (result.TryGetProperty("error", out var error))
                app.ViewModel?.ReportUnexpectedError(error.GetProperty("message").GetString()!);
        }

        public Task CancelProfilePreviewAsync() => State?.CancelPreviewAsync() ?? Task.CompletedTask;

        public async Task<McpUiState> SetMcpEnabledAsync(
            bool enabled,
            CancellationToken cancellationToken = default)
        {
            if (!OperatingSystem.IsWindows() || Configuration is null || Queries is null)
                return _mcpState = McpUiState.Unavailable;
            if (!enabled)
            {
                Commands?.DeclinePending();
                await StopMcpAsync();
                var disabled = await Configuration.SetEnabledAsync(
                    false, cancellationToken: cancellationToken);
                return _mcpState = disabled.IsSuccess
                    ? new McpUiState(true, false, "Local MCP is off; no pipe is listening.")
                    : new McpUiState(true, false, disabled.ErrorMessage!);
            }

            var saved = await Configuration.SetEnabledAsync(
                true, Environment.ProcessPath, cancellationToken);
            if (!saved.IsSuccess)
                return _mcpState = new McpUiState(true, false, saved.ErrorMessage!);
            try
            {
                StartMcp(saved.Configuration!);
                return _mcpState = new McpUiState(true, true, "Local MCP is on for reads and approval-gated commands.");
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return _mcpState = new McpUiState(true, false, $"Could not start local MCP: {exception.Message}");
            }
        }

        internal async Task InitializeMcpAsync()
        {
            if (!OperatingSystem.IsWindows())
            {
                _mcpState = McpUiState.Unavailable;
                return;
            }
            var loaded = await Configuration!.LoadAsync();
            if (!loaded.IsSuccess)
            {
                _mcpState = new McpUiState(true, false, $"Local MCP is off: {loaded.ErrorMessage}");
                AppLog.Write(_mcpState.Message);
                return;
            }
            if (!loaded.Configuration!.Enabled)
            {
                _mcpState = new McpUiState(true, false, "Local MCP is off; no pipe is listening.");
                return;
            }
            var configuration = loaded.Configuration;
            if (!string.Equals(
                configuration.ApplicationPath,
                Environment.ProcessPath,
                StringComparison.OrdinalIgnoreCase))
            {
                var updated = await Configuration.SetEnabledAsync(true, Environment.ProcessPath);
                if (!updated.IsSuccess)
                {
                    _mcpState = new McpUiState(true, false, $"Local MCP is off: {updated.ErrorMessage}");
                    AppLog.Write(_mcpState.Message);
                    return;
                }
                configuration = updated.Configuration!;
            }
            try
            {
                StartMcp(configuration);
                _mcpState = new McpUiState(true, true, "Local MCP is on for reads and approval-gated commands.");
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                _mcpState = new McpUiState(
                    true, false, $"Local MCP is off because its pipe could not start: {exception.Message}");
                AppLog.Write(_mcpState.Message);
            }
        }

        private void StartMcp(McpConfiguration configuration)
        {
            if (_mcpServer is not null) return;
            _mcpServer = new LocalMcpPipeServer(configuration.Credential!, Commands!.DispatchAsync,
                Configuration!.DataDirectory);
            _ = _mcpServer.RunAsync().ContinueWith(
                task => AppLog.Write($"Local MCP listener stopped unexpectedly: {task.Exception?.GetBaseException().Message}"),
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted,
                TaskScheduler.Default);
        }

        public ValueTask DisposeAsync() => new(StopMcpAsync());

        private async Task StopMcpAsync()
        {
            Commands?.DeclinePending();
            if (_mcpServer is null) return;
            await _mcpServer.DisposeAsync();
            _mcpServer = null;
        }

        internal void McpCommands_OnApprovalRequested(object? sender, McpApprovalRequest request) =>
            Dispatcher.UIThread.Post(() =>
            {
                if (app.Tray.ReviewItem is not null) app.Tray.ReviewItem.IsEnabled = true;
                if (app.Tray.Icon is not null) app.Tray.Icon.ToolTipText = $"{ApplicationVersion.DisplayName}: command approval requested.";
                app.MainWindow?.ShowMcpApproval(request, openedFromTray: false);
            });

        internal void McpCommands_OnApprovalCleared(object? sender, EventArgs e) =>
            Dispatcher.UIThread.Post(() =>
            {
                if (app.Tray.ReviewItem is not null) app.Tray.ReviewItem.IsEnabled = false;
                app.MainWindow?.ClearMcpApproval();
                if (app.Tray.Icon is not null)
                    app.Tray.Icon.ToolTipText = app.MainWindow?.IsVisible == true
                        ? ApplicationVersion.DisplayName
                        : $"{ApplicationVersion.DisplayName} is running in the system tray.";
            });

        internal void ReviewMcpApprovalFromTray()
        {
            if (app.MainWindow is null || Commands?.Pending is not { } pending) return;
            app.MainWindow.ShowFromTray();
            app.MainWindow.ShowMcpApproval(pending, openedFromTray: true);
        }
    }

    public sealed record McpUiState(bool IsAvailable, bool IsEnabled, string Message)
    {
        public static McpUiState Unavailable { get; } = new(
            false, false, "Local MCP is available on Windows only.");
    }
}
