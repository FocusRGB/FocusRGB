using Avalonia.Interactivity;
using Avalonia.Platform.Storage;

namespace FocusRgb.App.Views.Pages
{
    public sealed partial class ApplicationGroupsPage : WindowPage
    {
        public ApplicationGroupsPage()
        {
            InitializeComponent();
        }

        private async void SaveApplicationGroup_OnClick(object? sender, RoutedEventArgs e) =>
            await RunUiActionAsync(() => ViewModel.Groups.SaveApplicationGroupAsync());
        private async void SaveApplicationGroupAs_OnClick(object? sender, RoutedEventArgs e) =>
            await RunUiActionAsync(() => ViewModel.Groups.SaveApplicationGroupAsAsync());
        private async void RemoveApplicationGroup_OnClick(object? sender, RoutedEventArgs e) =>
            await RunUiActionAsync(() => ViewModel.Groups.RemoveApplicationGroupAsync());

        private async void BrowseExecutable_OnClick(object? sender, RoutedEventArgs e)
        {
            var files = await RunUiActionAsync(() => Shell.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Add Windows executables",
                AllowMultiple = true,
                FileTypeFilter = [new FilePickerFileType("Windows executable") { Patterns = ["*.exe"] }]
            }));
            if (files is null) return;
            foreach (var file in files) ViewModel.Groups.AddDraftExecutable(file.Name);
        }

        private void RemoveExecutable_OnClick(object? sender, RoutedEventArgs e)
        {
            ViewModel.Groups.RemoveDraftExecutable();
        }

        private void AddDetectedExecutable_OnClick(object? sender, RoutedEventArgs e) =>
            ViewModel.Groups.AddDetectedExecutable();

        private void AddManualExecutable_OnClick(object? sender, RoutedEventArgs e) =>
            ViewModel.Groups.AddManualExecutable();
    }
}
