using FocusRgb.App.Plugins.Runtime;
using FocusRgb.App.Plugins.Packages;
using FocusRgb.App.Hosting;
using FocusRgb.App.Views.Pages;
using FocusRgb.App.ViewModels.Pages;
using FocusRgb.App.ViewModels.Items;
using FocusRgb.App.Views.Controls;
using FocusRgb.App.Views.Dialogs;
using System.Diagnostics;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using FocusRgb.App.Diagnostics;
using FocusRgb.App.Mcp;
using FocusRgb.App.ViewModels;
using FocusRgb.Core.Commands;
using FocusRgb.Platform.Windows;

namespace FocusRgb.App.Views
{
    /// <summary>Hosts persisted local state and minimizes to the tray while the runtime continues.</summary>
    public sealed partial class MainWindow : Window
    {
        internal string DataDirectory { get; }
        private bool _allowClose;
        private bool _exitRequested;
        private bool _pluginsLoaded;
        private bool? _driversIncludeBeta;
        private bool _pluginsIncludeBeta;
        private string? _mcpApprovalId;
        private bool _hideAfterMcpApproval;
        internal IStartupRegistration? StartupRegistration { get; }
        public MainWindow()
            : this(MainWindowViewModel.CreatePreview(), null)
        {
        }

        public MainWindow(MainWindowViewModel viewModel)
            : this(viewModel, null)
        {
        }

        public MainWindow(MainWindowViewModel viewModel, string? dataDirectory, IStartupRegistration? startupRegistration = null)
        {
            InitializeComponent();
            FocusView.Shell = this;
            ProfilesView.Shell = this;
            LayoutsView.Shell = this;
            ApplicationGroupsView.Shell = this;
            GamesView.Shell = this;
            PluginsView.Shell = this;
            DevicesView.Shell = this;
            SettingsView.Shell = this;
            FocusView.Attach(this);
            StartupRegistration = startupRegistration;
            DataContext = viewModel;
            viewModel.Game.PropertyChanged += GamesView.GameStatus_OnPropertyChanged;
            DataDirectory = dataDirectory ?? FocusRgb.LocalMcp.ApplicationDataDirectory.Resolve([]);
            Closing += MainWindow_OnClosing;
            Opened += (_, _) =>
            {
                SettingsView.UpdateMcpControls();
                SettingsView.UpdateStartupControls();
            };
        }

        public event EventHandler? ExitRequested;
        public event EventHandler? HiddenToTray;
        public event EventHandler<McpApprovalDecisionEventArgs>? McpApprovalDecided;

        internal IPluginPackageActions? PackageActions { get; init; } = (Application.Current as App)?.Manager;
        internal IPluginActions? PluginActions { get; init; } = (Application.Current as App)?.Manager;
        internal IMcpActions? McpActions { get; init; } = (Application.Current as App)?.Mcp;
        internal Action<string> ApplyTheme { get; init; } = theme => (Application.Current as App)?.ApplyTheme(theme);
        internal Func<Window, bool, Task<string?>> PickZip { get; init; } = PackagePage.PickZipAsync;

        internal MainWindowViewModel ViewModel => (MainWindowViewModel)DataContext!;

        public void ShowFromTray()
        {
            ShowInTaskbar = true;
            Show();
            WindowState = WindowState.Normal;
            Activate();
        }

        public void ShowMcpApproval(McpApprovalRequest request, bool openedFromTray)
        {
            _mcpApprovalId = request.Id;
            _hideAfterMcpApproval = openedFromTray;
            McpApprovalDetailsText.Text = $"Reported client: {request.ClientName}. Requests {request.Method}. Expires {request.ExpiresAt.LocalDateTime:t}.";
            McpApprovalSummaryText.Text = request.Summary;
            McpApprovalPanel.IsVisible = true;
        }

        public void ClearMcpApproval()
        {
            _mcpApprovalId = null;
            McpApprovalPanel.IsVisible = false;
            var hide = _hideAfterMcpApproval && IsVisible;
            _hideAfterMcpApproval = false;
            if (!hide) return;
            ShowInTaskbar = false;
            Hide();
            ViewModel.NotifyWindowHidden();
            HiddenToTray?.Invoke(this, EventArgs.Empty);
        }

        public void NotifyStartedMinimized() => ViewModel.NotifyWindowHidden();

        public void CreateHiddenPlatformWindow()
        {
            Opacity = 0;
            ShowInTaskbar = false;
            ShowActivated = false;
            Show();
            Hide();
            Opacity = 1;
            ShowInTaskbar = true;
            ShowActivated = true;
        }

        public void ReportQuitFailure() =>
            ViewModel.ReportUnexpectedError("Could not save before quitting. Choose Quit again to exit without saving.");

        public void ReportUnexpectedError(string message) => ViewModel.ReportUnexpectedError(message);

        public async Task<bool> PrepareQuitAsync(CancellationToken cancellationToken = default) =>
            await ViewModel.SaveRuntimeStateAsync(cancellationToken);

        public void AllowClose() => _allowClose = true;

        public void CancelExitRequest() => _exitRequested = false;

        private async void MainWindow_OnClosing(object? sender, WindowClosingEventArgs e)
        {
            if (_allowClose) return;
            e.Cancel = true;
            if (!await ConfirmUnsavedChangesAsync()) return;
            DeclineMcpApproval();
            ProfilesView.CancelPreview();
            if (ViewModel.ShouldMinimizeOnClose)
            {
                ShowInTaskbar = false;
                Hide();
                ViewModel.NotifyWindowHidden();
                HiddenToTray?.Invoke(this, EventArgs.Empty);
            }
            else if (!_exitRequested)
            {
                _exitRequested = true;
                ExitRequested?.Invoke(this, EventArgs.Empty);
            }
        }

        private void ApproveMcpApproval_OnClick(object? sender, RoutedEventArgs e) => DecideMcpApproval(true);

        private void DeclineMcpApproval_OnClick(object? sender, RoutedEventArgs e) => DecideMcpApproval(false);

        private void DeclineMcpApproval()
        {
            if (_mcpApprovalId is not null) DecideMcpApproval(false);
        }

        private void DecideMcpApproval(bool approved)
        {
            if (_mcpApprovalId is not { } id) return;
            McpApprovalDecided?.Invoke(this, new McpApprovalDecisionEventArgs(id, approved));
        }

        private async void MainTabs_OnSelectionChanged(object? sender, SelectionChangedEventArgs e)
        {
            if (!ReferenceEquals(e.Source, sender) || _restoringTab || DataContext is not MainWindowViewModel
                || sender is not TabControl tabs) return;
            var target = tabs.SelectedIndex;
            if (target != _activeTabIndex)
            {
                var editors = DraftsForTab(tabs.Items[_activeTabIndex]);
                if (ViewModel.HasUnsavedChanges(editors) || _unsavedPromptPending)
                {
                    _restoringTab = true;
                    tabs.SelectedIndex = _activeTabIndex;
                    _restoringTab = false;
                    if (!await ConfirmUnsavedChangesAsync(editors)) return;
                    _restoringTab = true;
                    tabs.SelectedIndex = target;
                    _restoringTab = false;
                }
                _activeTabIndex = target;
            }
            if (ReferenceEquals(e.Source, sender) && sender is TabControl { SelectedItem: TabItem { Header: "Settings" } })
            {
                SettingsView.UpdateStartupControls();
            }
            if (ReferenceEquals(e.Source, sender) && sender is TabControl { SelectedItem: TabItem { Header: "Devices" } }
                && _driversIncludeBeta != ViewModel.Preferences.SavedIncludeBetaPlugins)
            {
                await LoadDriversAsync(false);
            }
            if (!ReferenceEquals(e.Source, sender)
                || sender is not TabControl { SelectedItem: TabItem { Header: "Plugins" } }
                || (_pluginsLoaded && _pluginsIncludeBeta == ViewModel.Preferences.SavedIncludeBetaPlugins)) return;
            _pluginsLoaded = true;
            _pluginsIncludeBeta = ViewModel.Preferences.SavedIncludeBetaPlugins;
            await PluginsView.LoadPluginsAsync(refresh: false);
        }

        internal async Task LoadDriversAsync(bool refresh)
        {
            if (PluginActions is not { } app) { return; }
            if (_driversIncludeBeta != ViewModel.Preferences.SavedIncludeBetaPlugins)
            {
                _driversIncludeBeta = ViewModel.Preferences.SavedIncludeBetaPlugins;
                ViewModel.Device.SetOfficialDrivers(OfficialPluginCatalogResult.Unavailable("Loading official drivers…"));
            }
            else
            {
                ViewModel.Device.DriverCatalogStatus = "Refreshing official drivers…";
            }
            try
            {
                await app.LoadDriversAsync(refresh);
            }
            catch (Exception exception)
            {
                ViewModel.Device.DriverCatalogStatus = $"Could not load drivers: {exception.Message}";
            }
        }

        public sealed class McpApprovalDecisionEventArgs(string approvalId, bool approved) : EventArgs
        {
            public string ApprovalId { get; } = approvalId;
            public bool Approved { get; } = approved;
        }

        private void ReloadSettings_OnClick(object? sender, RoutedEventArgs e) =>
            ViewModel.ReloadSettingsAfterConflict();

        protected override void OnClosed(EventArgs e)
        {
            FocusView.Stop();
            GamesView.Stop();
            ViewModel.Game.PropertyChanged -= GamesView.GameStatus_OnPropertyChanged;
            base.OnClosed(e);
        }

    }
}
