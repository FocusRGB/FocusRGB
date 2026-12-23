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
    public sealed partial class LayoutsPage : WindowPage
    {
        public LayoutsPage()
        {
            InitializeComponent();
            foreach (var list in new[] { PlacedDevices, UnplacedDevices })
            {
                list.AddHandler(PointerPressedEvent, DeviceDrag_OnPressed, RoutingStrategies.Tunnel);
                list.AddHandler(PointerMovedEvent, DeviceDrag_OnMoved, RoutingStrategies.Tunnel);
                list.AddHandler(PointerReleasedEvent, (_, _) => _deviceDrag = null, RoutingStrategies.Tunnel);
            }
        }

        private (PointerPressedEventArgs Press, Point Start, LayoutDeviceViewModel Device)? _deviceDrag;

        private void QuickAdd_OnClick(object? sender, RoutedEventArgs e)
        {
            if (sender is Button { DataContext: LayoutDeviceViewModel device })
            {
                ViewModel.LayoutEditor.AddOrEnable(device);
            }
        }

        private void DeviceDrag_OnPressed(object? sender, PointerPressedEventArgs e)
        {
            _deviceDrag = null;
            if (sender == PlacedDevices && e.Source is Control row
                && row.FindAncestorOfType<Button>(includeSelf: true) is null
                && row.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext is LayoutDeviceViewModel placed)
            {
                var buttons = e.GetCurrentPoint(this).Properties;
                if (buttons.IsLeftButtonPressed)
                {
                    var toggle = e.KeyModifiers.HasFlag(KeyModifiers.Control);
                    ViewModel.LayoutEditor.Select(placed.Index, toggle);
                    if (toggle)
                    {
                        e.Handled = true;
                        return;
                    }
                }
                else if (buttons.IsRightButtonPressed)
                {
                    ViewModel.LayoutEditor.Select(placed.Index, context: true);
                }
            }
            if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed && e.Source is Control source
                && source.FindAncestorOfType<Button>(includeSelf: true) is null
                && source.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext
                    is LayoutDeviceViewModel { CanQuickAdd: true } device)
            {
                _deviceDrag = (e, e.GetPosition(this), device);
            }
        }

        private async void DeviceDrag_OnMoved(object? sender, PointerEventArgs e)
        {
            if (_deviceDrag is not { } drag || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed
                || ((Vector)(e.GetPosition(this) - drag.Start)).Length < 5)
            {
                return;
            }
            _deviceDrag = null;
            var data = new DataTransfer();
            data.Add(DataTransferItem.Create(LayoutCanvas.DeviceFormat, drag.Device));
            await DragDrop.DoDragDropAsync(drag.Press, data, DragDropEffects.Move);
        }

        private void LayoutDevice_OnContextRequested(object? sender, ContextRequestedEventArgs e)
        {
            if (sender is ListBox list && e.Source is Control source &&
                source.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext is LayoutDeviceViewModel device)
            {
                ViewModel.LayoutEditor.Select(device.Index, context: true);
                LayoutCanvas.OpenDeviceMenu(list, ViewModel.LayoutEditor);
                e.Handled = true;
            }
        }
    }
}
