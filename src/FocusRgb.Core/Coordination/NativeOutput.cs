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
        /// <summary>Applies from the next published frame, without a release or restart.</summary>
        void SetBrightness(BrightnessSettings brightness);
        Task<bool> ReleaseAsync();
        void Approve(string pluginId);
    }

    internal sealed record NativeScene(string Profile, NativeLayout Layout, Preset Effect, BindingSettings? Binding,
        bool TestDevicesEnabled)
    {
        public NativeFrame Render(double phase, ScreenImage? screen)
        {
            var sink = new InMemoryFrameSink();
            OfflineRenderer.Render(Profile, Layout, Effect, sink, phase: phase, screen: screen, testDevicesEnabled: TestDevicesEnabled);
            return new NativeFrame(sink.Latest!, Binding);
        }
    }

    // Only the coordinator owns a live clock. Layout previews retain their own in-memory sink.
    internal sealed class NativeClock : IAsyncDisposable
    {
        private readonly object _gate = new();
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _worker;

        public NativeClock(INativeOutput output, NativeScene[] scenes, TimeSpan period,
            IScreenCapture? capture, string? monitorId)
        {
            _worker = Task.Run(async () =>
            {
                var start = System.Diagnostics.Stopwatch.GetTimestamp();
                using var timer = new PeriodicTimer(period);
                IScreenSession? session = null;
                try
                {
                    do
                    {
                        _stop.Token.ThrowIfCancellationRequested();
                        if (!output.HasDrivers)
                        {
                            session?.Dispose();
                            session = null;
                            continue;
                        }
                        session ??= capture?.Open(monitorId);
                        var screen = session?.Capture(_stop.Token);
                        _stop.Token.ThrowIfCancellationRequested();
                        var phase = System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalSeconds;
                        var frames = scenes.Select(scene => scene.Render(phase, screen)).ToArray();
                        lock (_gate)
                        {
                            if (_stop.IsCancellationRequested)
                            {
                                return;
                            }
                            output.Publish(frames);
                        }
                    }
                    while (await timer.WaitForNextTickAsync(_stop.Token).ConfigureAwait(false));
                }
                catch (OperationCanceledException) when (_stop.IsCancellationRequested)
                {
                }
                finally
                {
                    session?.Dispose();
                }
            });
        }

        public async ValueTask DisposeAsync()
        {
            lock (_gate)
            {
                _stop.Cancel();
            }
            await _worker.ConfigureAwait(false);
            _stop.Dispose();
        }
    }
}
