using FocusRgb.Core.Configuration;
using FocusRgb.Core.Rendering;

namespace FocusRgb.Core.Coordination
{
    public sealed record NativeFrame(RgbFrame Frame, BindingSettings? Binding)
    {
        public ILookup<(string Device, string Zone), LedSample> Zones { get; } =
            Frame.Samples.ToLookup(sample => (sample.Target.DeviceId, sample.Target.ZoneId));
    }

    public interface INativeOutput
    {
        bool HasDrivers { get; }
        void Publish(IReadOnlyList<NativeFrame> frames);
        Task<bool> ReleaseAsync();
        void Approve(string pluginId);
    }

    internal sealed record NativeScene(string Profile, NativeLayout Layout, Preset Effect, BindingSettings? Binding)
    {
        public NativeFrame Render(double phase)
        {
            var sink = new InMemoryFrameSink();
            OfflineRenderer.Render(Profile, Layout, Effect, sink, phase: phase);
            return new NativeFrame(sink.Latest!, Binding);
        }
    }

    // Only the coordinator owns a live clock. Layout previews retain their own in-memory sink.
    internal sealed class NativeClock(INativeOutput output, NativeScene[] scenes, TimeSpan period) : IDisposable
    {
        private readonly object _gate = new();
        private readonly PeriodicTimer _timer = new(period);
        private bool _stopped;

        public async Task RunAsync()
        {
            var start = System.Diagnostics.Stopwatch.GetTimestamp();
            do
            {
                if (!output.HasDrivers) { continue; }
                var phase = System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalSeconds;
                var frames = scenes.Select(scene => scene.Render(phase)).ToArray();
                lock (_gate)
                {
                    if (_stopped) { return; }
                    output.Publish(frames);
                }
            }
            while (await _timer.WaitForNextTickAsync().ConfigureAwait(false));
        }

        public void Dispose()
        {
            lock (_gate)
            {
                _stopped = true;
                _timer.Dispose();
            }
        }
    }
}
