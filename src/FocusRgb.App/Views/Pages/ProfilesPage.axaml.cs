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
                    if (Application.Current is App app) await app.RequestProfilePreviewAsync(profile.Id, cancellation.Token);
                });
            }
            finally { _previewCancellation = null; }
        }

        private async void StopPreview_OnClick(object? sender, RoutedEventArgs e) =>
            await RunUiActionAsync(async () =>
            {
                _previewCancellation?.Cancel();
                if (Application.Current is App app) await app.CancelProfilePreviewAsync();
            });
        private async void SaveProfileAs_OnClick(object? sender, RoutedEventArgs e) =>
            await RunUiActionAsync(() => ViewModel.Profile.SaveProfileAsAsync());
        private async void RemoveProfile_OnClick(object? sender, RoutedEventArgs e) =>
            await RunUiActionAsync(() => ViewModel.Profile.RemoveProfileAsync());
        private void CancelProfile_OnClick(object? sender, RoutedEventArgs e) => ViewModel.Profile.CancelProfile();

        internal void CancelPreview() => _previewCancellation?.Cancel();
    }
}
