using FocusRgb.App.Views;
using FocusRgb.App.Hosting;
using FocusRgb.App.Views.Dialogs;
using System.Collections.Concurrent;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Threading;
using FocusRgb.App.Diagnostics;
using FocusRgb.App.Mcp;
using FocusRgb.App.Plugins;
using FocusRgb.App.ViewModels;
using FocusRgb.Core.Commands;
using FocusRgb.Core.Coordination;
using FocusRgb.Core.Persistence;
using FocusRgb.Core.Protocol;
using FocusRgb.LocalMcp;
using FocusRgb.Platform.Windows;

namespace FocusRgb.App.Hosting
{
    internal sealed class TrayIconController
    {
        internal TrayIcon? Icon { get; set; }
        internal NativeMenuItem? ReviewItem { get; set; }
        internal TrayIcon CreateTrayIcon(
            MainWindow mainWindow,
            WindowIcon icon, Action review, Action quitApp)
        {
            var show = new NativeMenuItem("Show FocusRGB");
            show.Click += (_, _) => mainWindow.ShowFromTray();
            var reviewMcp = new NativeMenuItem("Review command request") { IsEnabled = false };
            reviewMcp.Click += (_, _) => review();
            ReviewItem = reviewMcp;
            var quit = new NativeMenuItem("Quit");
            quit.Click += (_, _) => quitApp();
            var menu = new NativeMenu();
            menu.Items.Add(new NativeMenuItem(ApplicationVersion.DisplayName) { IsEnabled = false });
            menu.Items.Add(show);
            menu.Items.Add(reviewMcp);
            menu.Items.Add(new NativeMenuItemSeparator());
            menu.Items.Add(quit);
            var trayIcon = new TrayIcon
            {
                Icon = icon,
                ToolTipText = ApplicationVersion.DisplayName,
                Menu = menu,
                IsVisible = true
            };
            trayIcon.Clicked += (_, _) => mainWindow.ShowFromTray();
            return trayIcon;
        }
    }
}
