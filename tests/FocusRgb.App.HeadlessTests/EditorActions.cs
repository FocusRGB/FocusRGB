using FocusRgb.App.Views;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using FocusRgb.App.ViewModels;
using FocusRgb.Core.Configuration;
using FocusRgb.Core.Persistence;

namespace FocusRgb.App.HeadlessTests
{
    internal static class EditorActions
    {
        public static Button VisibleButton(this Window window, string label)
        {
            window.UpdateLayout();
            return window.GetVisualDescendants().OfType<Button>()
                .Single(button => Equals(button.Content, label) && button.IsEffectivelyVisible);
        }

        public static void ClickButton(this Window window, string label)
        {
            var button = window.VisibleButton(label);
            Assert.True(button.IsEffectivelyEnabled, label);
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }

        public static async Task<SettingsDocument> ClickAndReadSettingsAsync(this MainWindow window, string label, string directory)
        {
            var model = (MainWindowViewModel)window.DataContext!;
            var saved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
            {
                if (args.PropertyName == nameof(model.IsSettingsSavePending) && !model.IsSettingsSavePending)
                {
                    saved.TrySetResult();
                }
            }

            model.PropertyChanged += OnChanged;
            try
            {
                window.ClickButton(label);
                var token = TestContext.Current.CancellationToken;
                await saved.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
                var path = Path.Combine(directory, LocalStateStore.SettingsFileName);
                return SettingsJson.Load(await File.ReadAllTextAsync(path, token)).Settings!;
            }
            finally
            {
                model.PropertyChanged -= OnChanged;
            }
        }
    }
}
