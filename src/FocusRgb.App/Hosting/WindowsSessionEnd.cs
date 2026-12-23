using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using FocusRgb.App.Diagnostics;

namespace FocusRgb.App.Hosting
{
    internal sealed class WindowsSessionEnd(App app)
    {
        private Win32Properties.CustomWndProcHookCallback? _windowsMessageHook;
        internal void Desktop_OnShutdownRequested(object? sender, ShutdownRequestedEventArgs e)
        {
            if (app.ShutdownApproved || app.MainWindow is null) return;
            CompleteSessionEnd();
        }

        internal void AttachWindowsSessionEnd(Window window)
        {
            if (!OperatingSystem.IsWindows()) return;
            _windowsMessageHook ??= OnWindowsMessage;
            Win32Properties.AddWndProcHookCallback(window, _windowsMessageHook);
        }

        private IntPtr OnWindowsMessage(
            IntPtr hWnd,
            uint message,
            IntPtr wParam,
            IntPtr lParam,
            ref bool handled) => WindowsSessionEndMessage.Handle(
                message, wParam, CompleteSessionEnd, ref handled);

        private void CompleteSessionEnd()
        {
            var cleanup = CompleteSessionEndAsync();
            if (!cleanup.IsCompleted)
            {
                var frame = new DispatcherFrame();
                _ = cleanup.ContinueWith(
                    _ => Dispatcher.UIThread.Post(() => frame.Continue = false),
                    TaskScheduler.Default);
                Dispatcher.UIThread.PushFrame(frame);
            }
            try
            {
                cleanup.GetAwaiter().GetResult();
            }
            catch (Exception exception)
            {
                AppLog.Write($"Best-effort session-end cleanup failed: {exception.Message}");
            }
        }

        private async Task CompleteSessionEndAsync()
        {
            if (app.ShutdownApproved || app.Desktop is null) return;
            app.ShutdownApproved = true;
            if (app.MainWindow is not null)
            {
                using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                try
                {
                    if (!await app.MainWindow.PrepareQuitAsync(cancellation.Token))
                        AppLog.Write("Could not save runtime state during session end.");
                }
                catch (Exception exception)
                {
                    AppLog.Write($"Could not save runtime state during session end: {exception.Message}");
                }
                app.MainWindow.AllowClose();
            }
            await StopPluginsForSessionEndAsync();
            app.Desktop.Shutdown();
        }

        private async Task StopPluginsForSessionEndAsync()
        {
            try
            {
                await app.StopPluginsAsync().WaitAsync(TimeSpan.FromSeconds(1));
            }
            catch (Exception exception)
            {
                AppLog.Write($"Best-effort session-end cleanup failed: {exception.Message}");
            }
        }
    }
}
