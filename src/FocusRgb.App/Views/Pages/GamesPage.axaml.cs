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
using FocusRgb.App.Plugins;
using FocusRgb.App.ViewModels;
using FocusRgb.Core.Commands;
using FocusRgb.Platform.Windows;
namespace FocusRgb.App.Views.Pages
{
    public sealed partial class GamesPage : WindowPage
    {
        public GamesPage()
        {
            InitializeComponent();
        }

        private IDisposable? _gameStatusTimer;
        private async void RefreshGames_OnClick(object? sender, RoutedEventArgs e)
        {
            if (Shell.PluginActions is not { } app || !ViewModel.BeginPluginAction()) return;
            try
            {
                await app.RefreshGameCatalogsAsync();
            }
            catch (Exception exception)
            {
                ViewModel.ReportUnexpectedError($"Could not refresh games: {exception.Message}");
            }
            finally
            {
                ViewModel.EndPluginAction();
            }
        }

        private void NewManualGame_OnClick(object? sender, RoutedEventArgs e) =>
            ViewModel.Game.StartNewManualGame();
        private async void BrowseGameExecutable_OnClick(object? sender, RoutedEventArgs e)
        {
            var files = await RunUiActionAsync(() => Shell.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Add Windows game executables",
                AllowMultiple = true,
                FileTypeFilter = [new FilePickerFileType("Windows executable") { Patterns = ["*.exe"] }]
            }));
            if (files is null) return;
            foreach (var file in files) ViewModel.Game.AddDraftGameExecutable(file.Name);
        }
        private void AddDetectedGameExecutable_OnClick(object? sender, RoutedEventArgs e) =>
            ViewModel.Game.AddDetectedGameExecutable();
        private void AddManualGameExecutable_OnClick(object? sender, RoutedEventArgs e) =>
            ViewModel.Game.AddManualGameExecutable();
        private void RemoveGameExecutable_OnClick(object? sender, RoutedEventArgs e) =>
            ViewModel.Game.RemoveDraftGameExecutable();
        private async void SaveManualGame_OnClick(object? sender, RoutedEventArgs e) =>
            await RunUiActionAsync(() => ViewModel.Game.SaveManualGameAsync());
        private async void SaveDiscoveredGame_OnClick(object? sender, RoutedEventArgs e) =>
            await RunUiActionAsync(() => ViewModel.Game.SaveDiscoveredGameExecutablesAsync());
        private async void RemoveManualGame_OnClick(object? sender, RoutedEventArgs e) =>
            await RunUiActionAsync(() => ViewModel.Game.RemoveManualGameAsync());

        internal void GameStatus_OnPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName != nameof(MainWindowViewModel.Game.GameEditorStatus)) return;
            _gameStatusTimer?.Dispose();
            GameEditorStatusText.Opacity = 0.7;
            _gameStatusTimer = DispatcherTimer.RunOnce(() => GameEditorStatusText.Opacity = 0, TimeSpan.FromSeconds(3));
        }

        internal void Stop() => _gameStatusTimer?.Dispose();
    }
}
