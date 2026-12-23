using FocusRgb.App.Plugins.Runtime;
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

namespace FocusRgb.App
{
    public sealed class App : Application, IDisposable
    {
        internal TrayIconController Tray { get; } = new();
        internal PluginManager Manager { get; }
        internal McpHost Mcp { get; }
        private readonly WindowsSessionEnd _session;

        public App()
        {
            Manager = new(this);
            Mcp = new(this);
            _session = new(this);
        }

        internal IClassicDesktopStyleApplicationLifetime? Desktop;
        internal MainWindow? MainWindow;
        private Window? _startupErrorWindow;
        private ProfileChangePopupWindow? _profileChangePopup;
        private ProfileChangePopupWindow? _deactivationPopup;
        private LocalStateStore? _store;
        internal MainWindowViewModel? ViewModel;
        private CancellationTokenSource? _observationCancellation;
        private Task? _observationTask;
        private bool _quitPending;
        private bool _quitWithoutSaving;
        internal bool ShutdownApproved;
        public override void Initialize() => AvaloniaXamlLoader.Load(this);

        public override void OnFrameworkInitializationCompleted()
        {
            if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            {
                Desktop = desktop;
                desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
                if (!OperatingSystem.IsWindows())
                    desktop.ShutdownRequested += _session.Desktop_OnShutdownRequested;
                desktop.Exit += (_, _) =>
                {
                    Tray.Icon?.Dispose();
                    Dispose();
                };
                InitializeDesktopAsync(desktop);
            }

            base.OnFrameworkInitializationCompleted();
        }

        private async void InitializeDesktopAsync(IClassicDesktopStyleApplicationLifetime desktop)
        {
            try
            {
                var directory = ApplicationDataDirectory.Resolve(desktop.Args ?? []);
                _store = new LocalStateStore(directory);
                var startup = await _store.InitializeAsync(DateTimeOffset.UtcNow);
                if (!startup.IsSuccess)
                {
                    ShowStartupError(desktop, $"Could not initialize {startup.Error!.FileName}: {startup.Error.Message}");
                    return;
                }

                var trayAvailable = OperatingSystem.IsWindows();
                AppLog.Configure(directory, startup.Snapshot!.Settings.Application!.VerboseLogging == true,
                    startup.Snapshot.Settings.Application.DebuggingMode == true);
                AppLog.Write($"Started; settings source={startup.Snapshot.SettingsSource}.");
                var pluginGateway = new PluginRuntimeGateway([]);
                var packagesDirectory = Path.Combine(directory, "plugins");
                Manager.Initialize(directory, packagesDirectory, pluginGateway);
                var enabledPluginIds = startup.Snapshot.Settings.Plugins!.Enabled!.ToArray();
                var capture = new WindowsScreenCapture();
                var outputCoordinator = new OutputCoordinator(pluginGateway, startup.Snapshot.NativeSetup,
                    startup.Snapshot.NativeLayouts, capture: capture);
                Manager.Output = outputCoordinator;
                var initialOutput = await outputCoordinator.ApplyAsync(
                    startup.Snapshot.Settings,
                    startup.Snapshot.State,
                    startup.Snapshot.Desired.Reason);
                var stateService = new ApplicationStateService(
                    startup.Snapshot.Settings,
                    startup.Snapshot.State,
                    startup.Snapshot.Desired.Reason,
                    _store,
                    outputCoordinator,
                    initialOutput,
                    startup.Snapshot.GameCatalog);
                Mcp.State = stateService;
                var loggingGate = new object();
                long loggingSettingsRevision = -1;
                stateService.SnapshotChanged += (_, snapshot) =>
                {
                    lock (loggingGate)
                    {
                        if (snapshot.SettingsRevision <= loggingSettingsRevision) return;
                        var current = stateService.Current;
                        loggingSettingsRevision = current.SettingsRevision;
                        var application = current.Settings.Application;
                        AppLog.Configure(directory, application?.VerboseLogging == true, application?.DebuggingMode == true);
                    }
                };
                outputCoordinator.ExternalApplicationStillRunning += (_, notice) =>
                {
                    var message = ProfileChangePopupWindow.DeactivationMessage(
                        ViewModel?.PluginLabel(notice.PluginId) ?? PluginInventory.DisplayNameFor(notice.PluginId), notice.Reason?.Message);
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (ShutdownApproved)
                        {
                            return;
                        }
                        _deactivationPopup ??= new ProfileChangePopupWindow();
                        _deactivationPopup.Configure(stateService.Current.Settings.Application?.Notification);
                        _deactivationPopup.Present(message, atTop: true);
                    });
                };
                var popupDecision = new FocusRgb.Core.Selection.ProfileChangePopupDecision();
                popupDecision.Update(stateService.Current);
                stateService.SnapshotChanged += (_, snapshot) => Dispatcher.UIThread.Post(() =>
                {
                    if (ShutdownApproved) return;
                    var announcement = popupDecision.Update(snapshot);
                    _profileChangePopup?.Configure(snapshot.Settings.Application?.Notification);
                    if (snapshot.Settings.Application?.ShowProfileChangePopup == false)
                        _profileChangePopup?.Dismiss();
                    if (announcement is not null)
                    {
                        _profileChangePopup ??= new ProfileChangePopupWindow();
                        _profileChangePopup.Configure(snapshot.Settings.Application?.Notification);
                        _profileChangePopup.Present(announcement);
                    }
                });
                ApplyTheme(startup.Snapshot.Settings.Application.Theme!);
                var viewModel = MainWindowViewModel.CreatePersistent(
                    startup.Snapshot,
                    _store,
                    trayAvailable,
                    outputCoordinator,
                    initialOutput,
                    pluginGateway,
                    applicationState: stateService,
                    capture: capture,
                    dispatch: action => Dispatcher.UIThread.Post(action));
                ViewModel = viewModel;
                Mcp.Configuration = new McpConfigurationStore(directory);
                IReadOnlyList<InstalledPluginInfo> InstalledPlugins() => Manager.Inventory.List(
                    stateService.Current.Settings.Plugins!.Enabled!, Manager.Runtime?.Entries ?? []);
                Mcp.Queries = new McpReadQueryService(
                    stateService,
                    InstalledPlugins,
                    () => new McpDiagnostics(stateService, InstalledPlugins, () => Manager.Runtime?.Entries ?? [], outputCoordinator,
                        async () => await Dispatcher.UIThread.InvokeAsync(() =>
                            MainWindow?.GetDiagnosticUiState(_profileChangePopup?.IsVisible == true)
                            ?? new DiagnosticUiState("initializing", false, false, false, false, [], [], []))));
                Mcp.Commands = new McpCommandService(stateService, Mcp.Queries);
                Mcp.Commands.ApprovalRequested += Mcp.McpCommands_OnApprovalRequested;
                Mcp.Commands.ApprovalCleared += Mcp.McpCommands_OnApprovalCleared;
                await Mcp.InitializeMcpAsync();
                pluginGateway.AvailabilityChanged += async (_, change) =>
                {
                    if (ShutdownApproved) return;
                    if (!change.IsAvailable)
                    {
                        Mcp.Queries?.Diagnostics?.RecordPluginError(change.PluginId, change.ReasonCode);
                    }
                    try
                    {
                        await outputCoordinator.ReportAvailabilityAsync(
                            change.PluginId,
                            change.IsAvailable,
                            change.ReasonCode,
                            change.Message);
                        await Dispatcher.UIThread.InvokeAsync(Manager.UpdatePluginViews);
                        var gameCatalog = await pluginGateway.ListGameCatalogAsync(change.PluginId);
                        await await Dispatcher.UIThread.InvokeAsync<Task>(
                            () => viewModel.Game.RefreshGameCatalogAsync(change.PluginId, gameCatalog));
                        if (change.ReasonCode is "plugin-exited" or "timeout"
                            && !Manager.IsChanging(change.PluginId))
                        {
                            AppLog.Write($"Plugin {change.PluginId} became unavailable: {change.Message}");
                            _ = Manager.RestartPluginAsync(packagesDirectory, change.PluginId, pluginGateway, viewModel, outputCoordinator);
                        }
                        await await Dispatcher.UIThread.InvokeAsync<Task>(
                            () => viewModel.RefreshProfileResourcesAsync());
                    }
                    catch (Exception exception)
                    {
                        AppLog.Write($"Plugin availability update failed: {exception.Message}");
                    }
                };
                var mainWindow = new MainWindow(viewModel, directory,
                    OperatingSystem.IsWindows() ? new WindowsStartupRegistration(Environment.ProcessPath) : null);
                mainWindow.Screens.Changed += (_, _) => Dispatcher.UIThread.Post(viewModel.Profile.RefreshMonitors);
                _session.AttachWindowsSessionEnd(mainWindow);
                MainWindow = mainWindow;
                var icon = CreateIcon();
                mainWindow.Icon = icon;
                desktop.MainWindow = mainWindow;
                if (trayAvailable)
                {
                    Tray.Icon = Tray.CreateTrayIcon(mainWindow, icon, Mcp.ReviewMcpApprovalFromTray, RequestQuit);
                    TrayIcon.SetIcons(this, new TrayIcons { Tray.Icon });
                }
                if (Mcp.Commands.Pending is { } pendingApproval)
                    Mcp.McpCommands_OnApprovalRequested(Mcp.Commands, pendingApproval);
                mainWindow.ExitRequested += (_, _) => RequestQuit();
                mainWindow.McpApprovalDecided += (_, decision) =>
                {
                    if (decision.Approved) Mcp.Commands?.Approve(decision.ApprovalId);
                    else Mcp.Commands?.Decline(decision.ApprovalId);
                };
                mainWindow.HiddenToTray += (_, _) =>
                {
                    if (Tray.Icon is not null)
                        Tray.Icon.ToolTipText = $"{ApplicationVersion.DisplayName} is running in the system tray.";
                };
                if (trayAvailable && ShouldStartMinimized(desktop.Args, startup.Snapshot.Settings.Application.StartMinimized == true))
                {
                    Tray.Icon!.ToolTipText = $"{ApplicationVersion.DisplayName} is running in the system tray.";
                    mainWindow.CreateHiddenPlatformWindow();
                    mainWindow.NotifyStartedMinimized();
                }
                else
                    mainWindow.Show();
                StartApplicationObservation(viewModel);
                var pluginStartup = Manager.StartPluginsAsync(packagesDirectory, enabledPluginIds);
                Manager.StartupTask = pluginStartup;
                try
                {
                    await pluginStartup;
                    if (Manager.Runtime is not null)
                    {
                        Manager.UpdatePluginViews();
                        pluginGateway.Attach(Manager.Runtime.Entries);
                        await viewModel.ReapplyOutputAsync();
                        await viewModel.RefreshProfileResourcesAsync();
                        foreach (var entry in Manager.Runtime.Entries.Where(entry => entry.IsRunning))
                        {
                            var gameCatalog = await pluginGateway.ListGameCatalogAsync(entry.PluginId);
                            await viewModel.Game.RefreshGameCatalogAsync(entry.PluginId, gameCatalog);
                        }
                        foreach (var entry in Manager.Runtime.Entries.Where(entry => !entry.IsRunning))
                        {
                            await outputCoordinator.ReportAvailabilityAsync(entry.PluginId, false, entry.ErrorCode, entry.ErrorMessage);
                            _ = Manager.RestartPluginAsync(packagesDirectory, entry.PluginId, pluginGateway, viewModel, outputCoordinator);
                        }
                    }
                }
                finally
                {
                    if (ReferenceEquals(Manager.StartupTask, pluginStartup)) Manager.StartupTask = null;
                }
            }
            catch (Exception exception)
            {
                ShowStartupError(desktop, $"FocusRGB could not start: {exception.Message}");
            }
        }

        private void ShowStartupError(IClassicDesktopStyleApplicationLifetime desktop, string message)
        {
            var errorWindow = new Window
            {
                Title = "FocusRGB startup error",
                Width = 520,
                Height = 180,
                Content = new TextBlock { Text = message, Margin = new Thickness(24), TextWrapping = Avalonia.Media.TextWrapping.Wrap }
            };
            _startupErrorWindow = errorWindow;
            _session.AttachWindowsSessionEnd(errorWindow);
            desktop.MainWindow = errorWindow;
            errorWindow.Closed += (_, _) =>
            {
                _startupErrorWindow = null;
                desktop.Shutdown(1);
            };
            errorWindow.Show();
        }

        public void ApplyTheme(string theme) => RequestedThemeVariant = theme switch
        {
            "Light" or "light" => ThemeVariant.Light,
            "Dark" or "dark" => ThemeVariant.Dark,
            _ => ThemeVariant.Default
        };

        public void Dispose()
        {
            _profileChangePopup?.Close();
            _deactivationPopup?.Close();
            Mcp.Queries?.Dispose();
            Manager.Dispose();
        }

        public void ShowMainWindow()
        {
            if (MainWindow is not null)
                MainWindow.ShowFromTray();
            else
            {
                if (_startupErrorWindow is null) return;
                _startupErrorWindow.WindowState = WindowState.Normal;
                _startupErrorWindow.Activate();
            }
        }

        internal static bool ShouldStartMinimized(string[]? args, bool savedPreference) =>
            savedPreference || args?.Contains("--minimized", StringComparer.OrdinalIgnoreCase) == true;

        private async Task QuitAsync()
        {
            if (_quitPending || MainWindow is null || Desktop is null) return;
            _quitPending = true;
            if (!await MainWindow.ConfirmUnsavedChangesAsync())
            {
                _quitPending = false;
                MainWindow.CancelExitRequest();
                return;
            }
            if (_quitWithoutSaving)
            {
                ShutdownApproved = true;
                await StopPluginsAsync();
                Shutdown();
                return;
            }
            if (!await MainWindow.PrepareQuitAsync())
            {
                _quitPending = false;
                _quitWithoutSaving = true;
                MainWindow.CancelExitRequest();
                MainWindow.ShowFromTray();
                MainWindow.ReportQuitFailure();
                return;
            }

            ShutdownApproved = true;
            await StopPluginsAsync();
            Shutdown();
        }

        internal async Task StopPluginsAsync()
        {
            await Mcp.CancelProfilePreviewAsync();
            await Mcp.DisposeAsync();
            _observationCancellation?.Cancel();
            if (_observationTask is { } observationTask)
            {
                try
                {
                    await observationTask;
                }
                catch (OperationCanceledException)
                {
                }
                _observationTask = null;
            }
            _observationCancellation?.Dispose();
            _observationCancellation = null;
            await Manager.StopAsync();
        }

        private void StartApplicationObservation(MainWindowViewModel viewModel)
        {
            var cancellation = new CancellationTokenSource();
            _observationCancellation = cancellation;
            _observationTask = Task.Run(async () =>
            {
                var observer = new WindowsApplicationObserver();
                long? lastProcessScan = null;
                while (true)
                {
                    cancellation.Token.ThrowIfCancellationRequested();
                    try
                    {
                        // Poll foreground cheaply; enumerate all processes at most once per second.
                        var refreshProcesses = lastProcessScan is null
                            || System.Diagnostics.Stopwatch.GetElapsedTime(lastProcessScan.Value) >= TimeSpan.FromSeconds(1);
                        var observation = observer.Observe(refreshProcesses);
                        if (refreshProcesses) lastProcessScan = System.Diagnostics.Stopwatch.GetTimestamp();
                        await await Dispatcher.UIThread.InvokeAsync<Task>(() =>
                            viewModel.ObserveApplicationsAsync(observation, cancellation.Token));
                    }
                    catch (Exception exception) when (exception is not OperationCanceledException)
                    {
                        AppLog.Write($"Application observation failed: {exception.Message}", "error", "selection");
                    }
                    var interval = await Dispatcher.UIThread.InvokeAsync(() =>
                        viewModel.ApplicationObservationInterval);
                    await Task.Delay(interval, cancellation.Token);
                }
            }, cancellation.Token);
        }

        private async void RequestQuit()
        {
            try
            {
                await QuitAsync();
            }
            catch (Exception exception)
            {
                _quitPending = false;
                MainWindow?.ReportUnexpectedError($"Could not quit: {exception.Message}");
            }
        }

        private void Shutdown()
        {
            AppLog.Write("Clean shutdown requested.");
            ShutdownApproved = true;
            MainWindow!.AllowClose();
            Desktop!.Shutdown();
        }

        private static WindowIcon CreateIcon()
        {
            using var stream = AssetLoader.Open(new Uri("avares://FocusRGB/Assets/focusrgb.ico"));
            return new WindowIcon(stream);
        }
    }

}
