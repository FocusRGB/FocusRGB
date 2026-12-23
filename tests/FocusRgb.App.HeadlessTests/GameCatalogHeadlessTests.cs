using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;
using FocusRgb.App.ViewModels;
using FocusRgb.App.ViewModels.Items;
using FocusRgb.App.Views;
using FocusRgb.Core.Configuration;

namespace FocusRgb.App.HeadlessTests
{
    public sealed class GameCatalogHeadlessTests
    {
        [AvaloniaFact]
        public void ExecutableSource_SwitchesInputsAndRetainsManualFallbackAndDraft()
        {
            var model = MainWindowViewModel.CreatePreview();
            var window = new MainWindow(model);
            window.GetLogicalDescendants().OfType<TabItem>()
                .Single(tab => Equals(tab.Header, "Games")).IsSelected = true;
            window.Show();
            try
            {
                var toggle = window.GamesView.FindControl<ToggleSwitch>("GameExecutableSourceSwitch")!;
                var files = window.GamesView.FindControl<StackPanel>("GameFilePathControls")!;
                var running = window.GamesView.FindControl<Grid>("GameRunningApplicationControls")!;
                var fileLabel = window.GamesView.FindControl<TextBlock>("GameFilePathSourceLabel")!;
                var runningLabel = window.GamesView.FindControl<TextBlock>("GameRunningApplicationsSourceLabel")!;
                Assert.Equal("From file path", fileLabel.Text);
                Assert.Equal("From running applications", runningLabel.Text);
                foreach (var fromRunning in new[] { false, true })
                {
                    toggle.IsChecked = fromRunning;
                    window.UpdateLayout();
                    Assert.True(fileLabel.IsEffectivelyVisible);
                    Assert.True(runningLabel.IsEffectivelyVisible);
                    Assert.True(fileLabel.Bounds.Right <= toggle.Bounds.Left);
                    Assert.True(toggle.Bounds.Right <= runningLabel.Bounds.Left);
                    Assert.Equal(!fromRunning, files.IsEffectivelyVisible);
                    Assert.Equal(fromRunning, running.IsEffectivelyVisible);
                }
                toggle.IsChecked = false;
                Assert.True(files.IsVisible);
                Assert.False(running.IsVisible);
                model.Game.AddDraftGameExecutable("Picked.exe");
                toggle.IsChecked = true;
                Assert.False(files.IsVisible);
                Assert.True(running.IsVisible);
                model.DetectedExecutables.Add("Running.exe");
                model.SelectedDetectedExecutable = "Running.exe";
                model.Game.AddDetectedGameExecutable();
                toggle.IsChecked = false;
                Assert.True(files.IsVisible);
                Assert.False(running.IsVisible);
                model.Game.ManualGameExecutable = "Typed.exe";
                model.Game.AddManualGameExecutable();
                Assert.Equal(["Picked.exe", "Running.exe", "Typed.exe"], model.Game.DraftGameExecutables);
            }
            finally { window.AllowClose(); window.Close(); }
        }

        [AvaloniaFact]
        public async Task GamesStatus_FadesAfterThreeSecondsAndRestartsForRepeatedValidation()
        {
            var viewModel = MainWindowViewModel.CreatePreview();
            var window = new MainWindow(viewModel);
            window.Show();
            try
            {
                var picker = window.GamesView.FindControl<ComboBox>("GamePicker")!;
                Assert.Null(picker.SelectedItem);
                Assert.Equal("No games have been added or discovered", picker.PlaceholderText);
                viewModel.Game.ManualGameExecutable = "invalid";
                viewModel.Game.AddManualGameExecutable();
                var status = window.GamesView.FindControl<TextBlock>("GameEditorStatusText")!;
                Assert.Contains(".exe", status.Text, StringComparison.Ordinal);
                await Task.Delay(3300);
                Assert.Equal(0, status.GetBaseValue(Avalonia.Visual.OpacityProperty).Value);
                viewModel.Game.AddManualGameExecutable();
                Assert.Equal(0.7, status.GetBaseValue(Avalonia.Visual.OpacityProperty).Value);
            }
            finally
            {
                window.AllowClose();
                window.Close();
            }
        }

        [AvaloniaFact]
        public void GamesTab_ExplainsWhySharedExecutablesDoNotTriggerSpecificRules()
        {
            var viewModel = MainWindowViewModel.CreatePreview(SettingsJson.LoadDefaults().Settings!,
                new GameCatalogDocument
                {
                    SchemaVersion = 1,
                    Games = [new GameCatalogEntry
                    {
                        Launcher = "manual", Id = "first", DisplayName = "First", Available = true,
                        Executables = ["Shared.exe", "First.exe"]
                    }, new GameCatalogEntry
                    {
                        Launcher = "manual", Id = "second", DisplayName = "Second", Available = true,
                        Executables = ["SHARED.EXE", "Second.exe"]
                    }]
                });
            viewModel.Game.EditingGame = viewModel.Game.Games.First();
            var window = new MainWindow(viewModel);
            window.GetLogicalDescendants().OfType<TabItem>()
                .Single(tab => Equals(tab.Header, "Games")).IsSelected = true;
            window.Show();
            try
            {
                var notice = window.GamesView.FindControl<TextBlock>("GameMatchingNotice")!;
                Assert.True(notice.IsVisible);
                Assert.Contains("Shared.exe", notice.Text, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("specific rules", notice.Text, StringComparison.Ordinal);
                Assert.DoesNotContain("First.exe", notice.Text, StringComparison.Ordinal);
            }
            finally
            {
                window.AllowClose();
                window.Close();
            }
        }

        [AvaloniaFact]
        public void DiscoveredGame_AllowsSavingExecutableChoicesWithoutEditingDiscoveredMetadata()
        {
            var viewModel = MainWindowViewModel.CreatePreview(
                SettingsJson.LoadDefaults().Settings!,
                new GameCatalogDocument
                {
                    SchemaVersion = GameCatalogJson.CurrentSchemaVersion,
                    Games =
                    [
                        new GameCatalogEntry
                        {
                            Launcher = "example",
                            Id = "sample-game",
                            DisplayName = "Sample Game",
                            Executables = ["Sample.exe", "Tool.exe"],
                            Available = true,
                            LastRefreshedAt = new DateTimeOffset(2026, 10, 24, 12, 0, 0, TimeSpan.Zero)
                        }
                    ]
                });
            Assert.Same(Assert.Single(viewModel.Game.Games), viewModel.Game.EditingGame);
            var window = new MainWindow(viewModel);
            window.GetLogicalDescendants().OfType<TabItem>()
                .Single(tab => Equals(tab.Header, "Games")).IsSelected = true;

            window.Show();
            try
            {
                var executables = window.GamesView.FindControl<ListBox>("DiscoveredGameExecutables")!;
                var editControls = window.GamesView.FindControl<StackPanel>("GameEditControls")!;
                var tabs = window.GetLogicalDescendants().OfType<TabControl>().Single();
                tabs.SelectedItem = tabs.Items.OfType<TabItem>().Single(tab => Equals(tab.Header, "Games"));
                Assert.True(executables.IsVisible);
                Assert.Equal(["Sample.exe", "Tool.exe"], executables.Items.Cast<GameExecutableOptionViewModel>().Select(option => option.Name));
                window.UpdateLayout();
                Assert.True(executables.IsEffectivelyVisible);
                executables.ScrollIntoView(viewModel.Game.GameExecutableOptions.Single(option => option.Name == "Tool.exe"));
                window.UpdateLayout();
                var checkboxes = executables.GetVisualDescendants().OfType<CheckBox>().ToArray();
                Assert.Contains("Tool.exe", checkboxes.Select(box => box.Content));
                var tool = checkboxes.Single(box => Equals(box.Content, "Tool.exe"));
                tool.IsChecked = false;
                var save = window.GamesView.FindControl<Button>("SaveDiscoveredGameButton")!;
                Assert.True(save.IsEnabled);
                save.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                Assert.Equal(["Sample.exe"], viewModel.Game.EditingGame!.MatchingExecutables);
                Assert.False(editControls.IsEnabled);
                var picker = window.GamesView.FindControl<ComboBox>("GamePicker")!;
                Assert.Same(viewModel.Game.EditingGame, picker.SelectedItem);
                Assert.Equal("Choose a game", picker.PlaceholderText);
            }
            finally
            {
                window.AllowClose();
                window.Close();
            }
        }
    }
}
