using Avalonia;
using Avalonia.Threading;
using FocusRgb.App.Hosting;
using FocusRgb.LocalMcp;

namespace FocusRgb.App
{
    internal static class Program
    {
        [STAThread]
        public static int Main(string[] args)
        {
            if (!OperatingSystem.IsWindows()) return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
            var directory = ApplicationDataDirectory.Resolve(args);
            var scope = ApplicationDataDirectory.Scope(directory);
            using var showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, $"Local\\FocusRGB.Show.{scope}");
            using var instance = new Mutex(true, $"Local\\FocusRGB.Instance.{scope}", out var firstInstance);
            if (!firstInstance)
            {
                if (!App.ShouldStartMinimized(args, savedPreference: false))
                {
                    showSignal.Set();
                }
                return 0;
            }

            FileStream dataLock;
            try
            {
                dataLock = ApplicationDataDirectory.AcquireInstanceLock(directory);
            }
            catch (IOException exception) when ((exception.HResult & 0xffff) is 32 or 33)
            {
                instance.ReleaseMutex();
                return 0;
            }
            using var heldDataLock = dataLock;
            using var listenerCancellation = new CancellationTokenSource();
            var listener = Task.Run(() =>
            {
                while (!listenerCancellation.IsCancellationRequested)
                {
                    showSignal.WaitOne();
                    if (!listenerCancellation.IsCancellationRequested)
                        Dispatcher.UIThread.Post(() => (Application.Current as App)?.ShowMainWindow());
                }
            });
            try
            {
                return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
            }
            finally
            {
                listenerCancellation.Cancel();
                showSignal.Set();
                listener.GetAwaiter().GetResult();
                instance.ReleaseMutex();
            }
        }

        /// <summary>Configures Avalonia; also used by the Avalonia previewer.</summary>
        public static AppBuilder BuildAvaloniaApp() =>
            AppBuilder.Configure<App>()
                .UsePlatformDetect()
                .AfterSetup(_ =>
                {
                    if (OperatingSystem.IsWindows())
                    {
                        // Avalonia treats WM_QUERYENDSESSION as final; the window hook waits for WM_ENDSESSION.
                        if (!AvaloniaWindowsSessionEndWorkaround.SuppressQueryShutdown())
                            throw new InvalidOperationException("Avalonia query shutdown could not be suppressed.");
                    }
                })
                .WithInterFont()
                .LogToTrace();
    }
}
