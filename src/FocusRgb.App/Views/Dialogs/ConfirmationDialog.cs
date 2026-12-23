using FocusRgb.App.Plugins.Packages;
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
namespace FocusRgb.App.Views.Dialogs
{
    public static class ConfirmationDialog
    {
        internal static async Task<PluginInstallChoice> ConfirmInstallAsync(MainWindow shell,
            PluginArchiveResult approval,
            string source,
            string resources,
            string? sha256,
            bool custom,
            bool collision,
            bool enableInitially = true, Window? owner = null)
        {
            var id = approval.Manifest!.Id!;
            var version = approval.Manifest.Version;
            var enable = new CheckBox
            {
                Content = "Enable and start this plugin after installation",
                IsChecked = enableInitially
            };
            var message = new StackPanel { Spacing = 8 };
            message.Children.Add(new TextBlock { Text = $"Plugin: {id}" });
            message.Children.Add(new TextBlock { Text = $"Version: {version}" });
            message.Children.Add(new TextBlock { Text = $"Source: {source}", TextWrapping = Avalonia.Media.TextWrapping.Wrap });
            message.Children.Add(new TextBlock { Text = resources, TextWrapping = Avalonia.Media.TextWrapping.Wrap });
            if (sha256 is not null)
                message.Children.Add(new TextBlock { Text = $"SHA-256: {sha256}", TextWrapping = Avalonia.Media.TextWrapping.Wrap });
            if (custom)
                message.Children.Add(new TextBlock { Text = "Custom, unverified. FocusRGB does not verify this publisher.", FontWeight = Avalonia.Media.FontWeight.SemiBold });
            if (collision)
                message.Children.Add(new TextBlock
                {
                    Text = "This custom package uses an official plugin ID. Continuing will replace the installed package with unverified code.",
                    TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                    FontWeight = Avalonia.Media.FontWeight.Bold
                });
            message.Children.Add(new TextBlock
            {
                Text = "Plugins run as your user and have your full user permissions.",
                TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                FontWeight = Avalonia.Media.FontWeight.Bold
            });
            message.Children.Add(enable);
            var dialog = CreateConfirmationWindow("Install plugin", message, "Install");
            DriverSelectionViewModel? selection = null;
            if (approval.Manifest.Devices is { } devices)
            {
                var installed = shell.ViewModel.Device.Drivers.FirstOrDefault(driver => driver.Plugin.Id == id)?.Plugin;
                selection = new DriverSelectionViewModel(devices, installed?.SelectedDeviceIds);
                message.Children.Add(CreateDevicePicker(selection, dialog.Confirm));
            }
            var confirmed = await dialog.Window.ShowDialog<bool>(owner ?? shell);
            approval.SelectedDeviceIds = selection?.Selected.ToArray();
            return new PluginInstallChoice(confirmed, enable.IsChecked == true);
        }

        private static StackPanel CreateDevicePicker(DriverSelectionViewModel selection, Button confirm)
        {
            var search = new TextBox { PlaceholderText = "Search models by name, ID or type" };
            var all = new Button { Content = "Select all" };
            var clear = new Button { Content = "Clear" };
            var count = new TextBlock { VerticalAlignment = VerticalAlignment.Center };
            var list = new StackPanel();

            void UpdateCount()
            {
                count.Text = $"{selection.Selected.Count} selected";
                confirm.IsEnabled = selection.Selected.Count > 0;
            }

            void Refresh(bool? select = null)
            {
                list.Children.Clear();
                foreach (var model in selection.Filter(search.Text?.Trim() ?? ""))
                {
                    if (select == true) { selection.Selected.Add(model.Id); }
                    if (select == false) { selection.Selected.Remove(model.Id); }
                    var box = new CheckBox
                    {
                        Content = new TextBlock
                        {
                            Text = $"{model.DisplayName} ({model.Id}) {model.Type}",
                            TextWrapping = TextWrapping.Wrap
                        },
                        IsChecked = selection.Selected.Contains(model.Id)
                    };
                    box.IsCheckedChanged += (_, _) =>
                    {
                        if (box.IsChecked == true) { selection.Selected.Add(model.Id); }
                        else { selection.Selected.Remove(model.Id); }
                        UpdateCount();
                    };
                    list.Children.Add(box);
                }
                UpdateCount();
            }

            search.TextChanged += (_, _) => Refresh();
            all.Click += (_, _) => Refresh(true);
            clear.Click += (_, _) => Refresh(false);
            Refresh();
            return new StackPanel
            {
                Spacing = 6,
                Children =
                {
                    search,
                    new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Children = { all, clear, count } },
                    new ScrollViewer { Height = 180, Content = list }
                }
            };
        }

        internal static async Task<bool> ConfirmActionAsync(MainWindow shell, string title, string text)
        {
            var content = new TextBlock { Text = text, TextWrapping = Avalonia.Media.TextWrapping.Wrap };
            var dialog = CreateConfirmationWindow(title, content, "Continue");
            return await dialog.Window.ShowDialog<bool>(shell);
        }

        private static ConfirmationWindow CreateConfirmationWindow(
            string title,
            Control content,
            string confirmText)
        {
            var confirm = new Button { Content = confirmText };
            var cancel = new Button { Content = "Cancel" };
            var buttons = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                Spacing = 8,
                Children = { cancel, confirm }
            };
            var window = new Window
            {
                Name = "Confirmation",
                Title = title,
                Width = 560,
                SizeToContent = SizeToContent.Height,
                MaxHeight = 620,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Content = new StackPanel { Margin = new Thickness(20), Spacing = 16, Children = { new ScrollViewer { Content = content, MaxHeight = 500 }, buttons } }
            };
            confirm.Click += (_, _) => window.Close(true);
            cancel.Click += (_, _) => window.Close(false);
            return new ConfirmationWindow(window, confirm);
        }

        internal readonly record struct PluginInstallChoice(bool Confirmed, bool Enable);
        private sealed record ConfirmationWindow(Window Window, Button Confirm);
    }
}
