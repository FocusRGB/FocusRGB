using Avalonia.Interactivity;

namespace FocusRgb.App.Views.Pages
{
    public sealed partial class ProfilesPage : WindowPage
    {
        public ProfilesPage()
        {
            InitializeComponent();
        }

        private CancellationTokenSource? _previewCancellation;
        private async void SaveProfile_OnClick(object? sender, RoutedEventArgs e) =>
            await RunUiActionAsync(() => ViewModel.Profile.SaveProfileAsync());

        private async void PreviewProfile_OnClick(object? sender, RoutedEventArgs e)
        {
            if (_previewCancellation is not null || ViewModel.Profile.EditingProfile is not { } profile) return;
            using var cancellation = new CancellationTokenSource();
            _previewCancellation = cancellation;
            try
            {
                await RunUiActionAsync(async () =>
                {
                    if (Shell.McpActions is { } app) await app.RequestProfilePreviewAsync(profile.Id, cancellation.Token);
                });
            }
            finally { _previewCancellation = null; }
        }

        private async void StopPreview_OnClick(object? sender, RoutedEventArgs e) =>
            await RunUiActionAsync(async () =>
            {
                _previewCancellation?.Cancel();
                if (Shell.McpActions is { } app) await app.CancelProfilePreviewAsync();
            });
        private async void SaveProfileAs_OnClick(object? sender, RoutedEventArgs e) =>
            await RunUiActionAsync(() => ViewModel.Profile.SaveProfileAsAsync());
        private async void RemoveProfile_OnClick(object? sender, RoutedEventArgs e) =>
            await RunUiActionAsync(() => ViewModel.Profile.RemoveProfileAsync());
        private void CancelProfile_OnClick(object? sender, RoutedEventArgs e) => ViewModel.Profile.CancelProfile();

        internal void CancelPreview() => _previewCancellation?.Cancel();
    }
}
