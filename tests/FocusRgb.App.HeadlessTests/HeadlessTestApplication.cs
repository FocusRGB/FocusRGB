using Avalonia;
using Avalonia.Headless;

[assembly: AvaloniaTestApplication(typeof(FocusRgb.App.HeadlessTests.HeadlessTestApplication))]

namespace FocusRgb.App.HeadlessTests
{
    public static class HeadlessTestApplication
    {
        public static AppBuilder BuildAvaloniaApp() => AppBuilder
            .Configure<App>()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions());
    }
}
