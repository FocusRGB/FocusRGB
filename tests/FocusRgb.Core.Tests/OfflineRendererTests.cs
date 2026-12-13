using FocusRgb.Core.Configuration;
using FocusRgb.Core.Rendering;

namespace FocusRgb.Core.Tests
{
    public sealed class OfflineRendererTests
    {
        private static readonly Led[] Leds = [new("a"), new("b"), new("c")];

        [Fact]
        public void Render_ChangesSamplingWithoutReorderingTargets_WhenRotatedStretchedAndReversed()
        {
            var strip = new Strip("desk", "edge", Leds, new Placement(1, 0.25, 180, 0.5, 2));
            var transformed = strip.Placement!.Transform(new(1, 0.125));
            Assert.Equal(0.5, transformed.X, 8);
            Assert.Equal(0, transformed.Y, 8);
            var sink = new InMemoryFrameSink();
            var preset = OfflineRenderer.Presets[3];
            OfflineRenderer.Render("test", new("id", "test", [strip]), preset, sink);
            var first = sink.Latest!.Samples;
            Assert.Equal(preset.Stops[^1], first[0].Color);
            Assert.Equal(preset.Stops[1], first[2].Color);
            OfflineRenderer.Render("test", new("id", "test", [strip with { Reversed = true }]), preset, sink);
            var reversed = sink.Latest!.Samples;
            Assert.Equal(first.Select(item => item.Color).Reverse(), reversed.Select(item => item.Color));
            Assert.Equal(first.Select(item => item.Target), reversed.Select(item => item.Target));
            Assert.Equal([0, 1, 2], reversed.Select(item => item.Index));
        }

        [Fact]
        public void Render_SamplesSharedNormalizedPositions_WhenDirectAndCanvasLengthsDiffer()
        {
            var direct = new Strip("direct", "one", Leds);
            var canvas = new Strip("canvas", "two", [.. Leds, new("d"), new("e")], new Placement(0, 0));
            var single = new Strip("direct", "two", [new("a")]);
            var sink = new InMemoryFrameSink();
            var layout = new NativeLayout("id", "test", [direct, canvas, single, direct with { DeviceId = "off", Excluded = true }]);
            OfflineRenderer.Render("test", layout, OfflineRenderer.Presets[2], sink);
            var samples = sink.Latest!.Samples;
            Assert.Equal(9, samples.Length);
            Assert.All(samples, item => Assert.True(item.Target.DeviceId is "direct" or "canvas"));
            Assert.Equal(samples[0].Color, samples[3].Color);
            Assert.Equal(samples[1].Color, samples[5].Color);
            Assert.Equal(samples[1].Color, samples[8].Color);
            Assert.Equal(samples[2].Color, samples[7].Color);
            OfflineRenderer.Render("other", layout with { Strips = [layout.Strips[^1]] }, OfflineRenderer.Presets[0], sink);
            Assert.Null(sink.Latest);
        }

        [Fact]
        public void Validate_RejectsAmbiguousTargets_WhenIdsRepeat()
        {
            var strip = new Strip("desk", "one", Leds);
            Assert.NotEmpty(NativeLayoutsJson.Validate(new(1, [new("id", "test", [strip, strip])])));
            Assert.NotEmpty(NativeLayoutsJson.Validate(new(1, [new("id", "test", [strip with { Leds = [new("a"), new("a")] }])])));
        }
    }
}
