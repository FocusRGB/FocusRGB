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
    public sealed partial class FocusPage : WindowPage
    {
        public FocusPage()
        {
            InitializeComponent();
        }

        private IDisposable? _focusStatusTimer;
        private async void SelectedProfile_OnSelectionChanged(object? sender, SelectionChangedEventArgs e)
        {
            if (sender is ComboBox { SelectedItem: ProfileOptionViewModel profile }
                && !ReferenceEquals(profile, ViewModel.SelectedProfile))
                await RunUiActionAsync(() => ViewModel.SelectProfileAsync(profile));
        }

        private async void ManualMode_OnClick(object? sender, RoutedEventArgs e)
        {
            if (!ViewModel.IsManual) await RunUiActionAsync(() => ViewModel.SetModeAsync(manual: true));
        }

        private async void AutomaticMode_OnClick(object? sender, RoutedEventArgs e)
        {
            if (ViewModel.IsManual) await RunUiActionAsync(() => ViewModel.SetModeAsync(manual: false));
        }

        private async void SaveMappingAs_OnClick(object? sender, RoutedEventArgs e) =>
            await SaveFocusAsync(saveAs: true);

        private void CreateFocus_OnClick(object? sender, RoutedEventArgs e)
        {
            ResetFocusStatus();
            ViewModel.MappingEditor.BeginCreate();
        }

        private void MoveMappingUp_OnClick(object? sender, RoutedEventArgs e) =>
            MoveFromButton(sender, -1);

        private void MoveMappingDown_OnClick(object? sender, RoutedEventArgs e) =>
            MoveFromButton(sender, 1);

        private async void MoveFromButton(object? sender, int offset)
        {
            if (ViewModel.IsSettingsSavePending) return;
            if (sender is Button { CommandParameter: MappingEditorItemViewModel item })
            {
                AnimateFocusMove(() => ViewModel.MappingEditor.Move(item, offset));
                await RunUiActionAsync(() => ViewModel.SaveMappingOrderAsync());
            }
        }

        private void EditMapping_OnClick(object? sender, RoutedEventArgs e)
        {
            if (sender is Button { CommandParameter: MappingEditorItemViewModel item })
                ViewModel.MappingEditor.BeginEdit(item);
            ResetFocusStatus();
        }

        private async void RemoveMapping_OnClick(object? sender, RoutedEventArgs e)
        {
            if (ViewModel.IsSettingsSavePending) return;
            if (sender is Button { CommandParameter: MappingEditorItemViewModel item })
            {
                ViewModel.MappingEditor.Remove(item);
                await RunUiActionAsync(() => ViewModel.SaveMappingOrderAsync());
            }
        }

        private async void ApplyMappings_OnClick(object? sender, RoutedEventArgs e) => await SaveFocusAsync(false);
        private void CancelMappings_OnClick(object? sender, RoutedEventArgs e)
        {
            ViewModel.MappingEditor.Cancel();
            ResetFocusStatus();
        }

        private async Task SaveFocusAsync(bool saveAs)
        {
            ResetFocusStatus();
            await RunUiActionAsync(() => ViewModel.MappingEditor.HasEditor
                ? ViewModel.SaveEditingFocusAsync(saveAs) : ViewModel.SaveMappingsAsync());
            if (!ViewModel.MappingEditor.IsDirty)
                _focusStatusTimer = DispatcherTimer.RunOnce(() => this.FindControl<TextBlock>("FocusSaveStatus")!.Opacity = 0,
                    TimeSpan.FromSeconds(3));
        }

        private void ResetFocusStatus()
        {
            _focusStatusTimer?.Dispose();
            this.FindControl<TextBlock>("FocusSaveStatus")!.Opacity = 1;
        }

        private void AnimateFocusMove(Action move)
        {
            ResetFocusStatus();
            var positions = FocusRowContainers()
                .ToDictionary(control => ((MappingEditorItemViewModel)control.DataContext!).Id,
                    control => control.TranslatePoint(default, this)?.Y ?? 0);
            move();
            foreach (var container in FocusRowContainers()) container.RenderTransform = null;
            void AfterLayout(object? sender, EventArgs args)
            {
                LayoutUpdated -= AfterLayout;
                foreach (var row in FocusRowContainers())
                {
                    if (row.DataContext is not MappingEditorItemViewModel item || !positions.TryGetValue(item.Id, out var before)) continue;
                    var transform = new TranslateTransform(0, before - (row.TranslatePoint(default, this)?.Y ?? before));
                    row.RenderTransform = transform;
                    transform.Transitions = [new DoubleTransition { Property = TranslateTransform.YProperty, Duration = TimeSpan.FromMilliseconds(180) }];
                    transform.Y = 0;
                }
            }
            LayoutUpdated += AfterLayout;
            InvalidateArrange();
        }

        internal void Stop()
        {
            FinishMappingDrag(false);
            _focusStatusTimer?.Dispose();
        }
        internal void Attach(MainWindow window)
        {
            // ListBox selection can capture and handle pointer events before they reach the row.
            window.AddHandler(PointerMovedEvent, MappingDrag_OnPointerMoved, RoutingStrategies.Tunnel, handledEventsToo: true);
            window.AddHandler(PointerReleasedEvent, MappingDrag_OnPointerReleased, RoutingStrategies.Tunnel, handledEventsToo: true);
            window.AddHandler(KeyDownEvent, MappingDrag_OnKeyDown, RoutingStrategies.Tunnel, handledEventsToo: true);
            window.Deactivated += (_, _) => FinishMappingDrag(false);
        }
    }
}
