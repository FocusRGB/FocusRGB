using FocusRgb.Core.Configuration;
using FocusRgb.Core.Rendering;

namespace FocusRgb.Core.Coordination
{
    internal sealed class NativeRendering(INativeOutput? output, NativeLayoutsDocument layouts,
        IRgbFrameSink sink, IScreenCapture? captureSource, Func<bool> isDisposed) : IDisposable
    {
        private NativeClock? _clock;
        internal NativeLayoutsDocument Layouts { get; set; } = layouts;
        internal bool IsRunning => _clock is not null;
        internal void Clear() => sink.Clear();

        internal NativeScene? Scene(ProfileSettings profile, BindingSettings? binding, bool testDevicesEnabled)
        {
            var selection = profile.BuiltIn ?? BuiltInSelection.Default;
            var layout = Layouts.Layouts.FirstOrDefault(item => item.Id == (binding?.Layout?.ResourceId ?? selection.LayoutId));
            var effect = OfflineRenderer.Effects.FirstOrDefault(item => item.Id == (binding?.Effect?.ResourceId ?? selection.EffectId));
            return layout is not null && effect is not null
                && layout.Strips.Any(strip => OfflineRenderer.Includes(strip, effect, testDevicesEnabled))
                ? new NativeScene(profile.Id!, layout, effect, binding, testDevicesEnabled) : null;
        }

        internal void Start(NativeScene[] scenes, ProfileSettings profile, TimeSpan framePeriod)
        {
            var capture = scenes.Any(scene => scene.Effect.Id == OfflineRenderer.ScreenAmbienceId) ? captureSource : null;
            lock (_clockGate)
            {
                if (!isDisposed())
                {
                    _clock = new NativeClock(output!, scenes, framePeriod,
                        capture, profile.BuiltIn?.ScreenAmbience?.MonitorId);
                }
            }
        }

        private readonly object _clockGate = new();
        private Task _stopping = Task.CompletedTask;

        public void Dispose() => StopAsync().GetAwaiter().GetResult();

        internal Task StopAsync()
        {
            lock (_clockGate)
            {
                if (_clock is not null)
                {
                    _stopping = _clock.DisposeAsync().AsTask();
                    _clock = null;
                }
                return _stopping;
            }
        }

        internal string RenderOffline(NativeScene? scene)
        {
            var detail = scene is not null
                ? "Rendered offline (no active device driver)."
                : "No frame rendered. Choose an available effect and a layout with assigned LEDs in Profiles.";
            if (_clock is not null && output?.HasDrivers == true) { detail = "Rendering built-in lighting."; }
            if (scene is not null)
            {
                OfflineRenderer.Render(scene.Profile, scene.Layout, scene.Effect, sink, testDevicesEnabled: scene.TestDevicesEnabled);
            }
            else
            {
                sink.Clear();
            }
            return detail;
        }
    }
}
