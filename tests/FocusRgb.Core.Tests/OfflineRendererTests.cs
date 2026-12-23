using FocusRgb.Core.Configuration;
using FocusRgb.Core.Rendering;

namespace FocusRgb.Core.Tests
{
    public sealed class OfflineRendererTests
    {
        [Fact]
        public void Render_UsesDistinctTestGeometry_WhenManuallyPlaced()
        {
            var strips = TestDevices.All.Select(s => s with { Placement = new(0, 0) }).ToArray();
            Assert.Equal([75, 6, 30], strips.Select(s => s.Leds.Length));
            Assert.Equal(15, strips[0].Leds.Select(led => led.Position!.Value.X).Distinct().Count());
            Assert.Equal(5, strips[0].Leds.Select(led => led.Position!.Value.Y).Distinct().Count());
            Assert.All(strips, strip => Assert.Equal(strip.Leds.Length,
                Enumerable.Range(0, strip.Leds.Length).Select(strip.SamplePosition).Distinct().Count()));
            Assert.All(strips[2].Leds, led => Assert.Null(led.Position));
            var layout = new NativeLayout("id", "Test", strips);
            var sink = new InMemoryFrameSink();
            foreach (var effect in OfflineRenderer.Effects)
            {
                OfflineRenderer.Render("test", layout, effect, sink);
                Assert.Equal(111, sink.Latest!.Samples.Length);
                OfflineRenderer.Render("test", layout, effect, sink, testDevicesEnabled: false);
                Assert.Null(sink.Latest);
            }
        }

        [Fact]
        public void Scale_PreservesSamplePositions_WhenRoundTrippedThroughSchemaOne()
        {
            var strip = new Strip("panel", "zone", [new("0"), new("1"), new("2")],
                new(0.5, 0.5, 30, 1d / 64, 1d / 64) { SamplePath = [new(0, 0), new(1, 0), new(1, 1)] });
            var scaled = new LayoutGroupGeometry.Spacing([strip], 64).Scale(2, 3, false);
            var json = NativeLayoutsJson.Serialize(new(1, [new("id", "layout", scaled)]));
            var loaded = NativeLayoutsJson.Load(json, out var errors);
            Assert.Empty(errors);
            var saved = loaded!.Layouts[0].Strips[0];
            Assert.Equal(2d / 64, saved.Placement!.ScaleX);
            Assert.Equal(3d / 64, saved.Placement.ScaleY);
            for (var i = 0; i < 3; i++)
            {
                Assert.Equal(scaled[0].SamplePosition(i), saved.SamplePosition(i));
            }
        }

        [Fact]
        public void Render_MapsPlacedLedsOnly_WhenScreenAmbienceUsesStackedTransformedPaths()
        {
            var strip = new Strip("device", "a", [new("0"), new("1")],
                new(1, 0, Rotation: 90) { SamplePath = [new(0, 1), new(1, 0)] });
            var layout = new NativeLayout("id", "Screen", [
                strip, strip with { ZoneId = "b", Reversed = true },
                strip with { ZoneId = "desk", Excluded = true },
                strip with { ZoneId = "direct", Placement = null }]);
            int[] pixels = [0xff0000, 0x00ff00, 0, 0x0000ff];
            var image = new ScreenImage(2, 2, pixels);
            var sink = new InMemoryFrameSink();
            var effect = OfflineRenderer.Effects.Single(item => item.Id == OfflineRenderer.ScreenAmbienceId);
            OfflineRenderer.Render("test", layout, effect, sink, screen: image);
            Rgb red = new(255, 0, 0), blue = new(0, 0, 255);
            Assert.Equal([red, blue, blue, red], sink.Latest!.Samples.Select(item => item.Color));
            OfflineRenderer.Render("test", layout, OfflineRenderer.Presets[0], sink);
            Assert.Equal(6, sink.Latest!.Samples.Length);
        }

        [Fact]
        public void Render_ProducesNoSamples_WhenUsingEmptyDefaultLayout()
        {
            var document = NativeLayoutsDocument.CreateDefault();
            var layout = Assert.Single(document.Layouts);
            Assert.Empty(layout.Strips);
            Assert.Equal(64, layout.GridSize);
            Assert.Empty(NativeLayoutsJson.Validate(document));
            var sink = new InMemoryFrameSink();
            OfflineRenderer.Render("test", layout, OfflineRenderer.Presets[0], sink);
            Assert.Null(sink.Latest);
        }

        [Fact]
        public void Render_SamplesSharedFootprintAtPhysicalResolution_WhenStackedAndReversed()
        {
            static Strip Make(string zone, int count) => new("device", zone,
                Enumerable.Range(0, count).Select(i => new Led($"led{i}")).ToArray(), new(0, 0, ScaleX: 0.8));
            var active = Make("long", 100) with { Placement = new(0.1, 0.25, ScaleX: 0.8) };
            var strips = LayoutGroupGeometry.Stack([Make("short", 30) with { Reversed = true }, active,
                Make("single", 1), Make("off", 20) with { Excluded = true }], active);
            var layout = new NativeLayout("id", "Stack", strips)
            {
                Groups = [new("stack", strips.Select(LayoutMember.From).ToArray())]
            };
            var sink = new InMemoryFrameSink();
            var effect = OfflineRenderer.Presets[2];
            OfflineRenderer.Render("test", layout, effect, sink);
            var samples = sink.Latest!.Samples;
            Assert.Equal(131, samples.Length);
            var offset = 0;
            foreach (var strip in strips.Take(3))
            {
                for (var i = 0; i < strip.Leds.Length; i++)
                {
                    var t = strip.Leds.Length == 1 ? 0.5 : strip.Reversed ? (29 - i) / 29d : i / 99d;
                    var sample = samples[offset++];
                    Assert.Equal(new LedTarget("device", strip.ZoneId, $"led{i}"), sample.Target);
                    Assert.Equal(effect.Sample(new(0.1 + t * 0.8, 0.25)), sample.Color);
                }
            }
        }

        private static readonly Led[] Leds = [new("a"), new("b"), new("c")];

        [Fact]
        public void Load_RoundTripsCustomGridAndDefaultsLegacyLayouts_WhenSchemaIsOne()
        {
            const string legacy = """{"schemaVersion":1,"layouts":[{"id":"starter","name":"Existing","strips":[]}]}""";
            var loaded = NativeLayoutsJson.Load(legacy, out var errors);
            Assert.Empty(errors);
            Assert.Equal(64, loaded!.Layouts[0].GridSize);
            Assert.Equal("Existing", loaded.Layouts[0].Name);
            var document = NativeLayoutsDocument.CreateDefault();
            var layout = document.Layouts[0];
            Assert.Equal("starter", layout.Id);
            Assert.Equal("Default", layout.Name);
            foreach (var size in new[] { 15, 16, 93, 256, 512, 513 })
            {
                document.Layouts[0] = layout with { GridSize = size };
                var saved = NativeLayoutsJson.Load(NativeLayoutsJson.Serialize(document), out errors);
                if (size is < 16 or > 512)
                {
                    Assert.Null(saved);
                    Assert.Contains(errors, error => error.Path.EndsWith(".gridSize", StringComparison.Ordinal));
                }
                else
                {
                    Assert.Empty(errors);
                    Assert.Equal(size, saved!.Layouts[0].GridSize);
                }
            }
        }

        [Fact]
        public void Render_UsesLayoutResolution_WhenScanningAdjacentCells()
        {
            var strip = new Strip("test", "main", Leds, new Placement(0.5 / 128, 0, ScaleX: 2d / 128));
            var sink = new InMemoryFrameSink();
            OfflineRenderer.Render("test", new("id", "name", [strip], 128), OfflineRenderer.Presets[5],
                sink, snapToGrid: true, phase: 1d / 128);
            Assert.Equal([new Rgb(), new Rgb(0, 255, 0), new Rgb()], sink.Latest!.Samples.Select(s => s.Color));
        }

        [Fact]
        public void Sample_PreservesOriginalColorsAndOrdering_WhenPhaseIsZero()
        {
            Assert.Equal(["warm-white", "cool-blue", "aurora", "sunset", "rainbow", "green-scan"],
                OfflineRenderer.Presets.Select(p => p.Id));
            Rgb[] expected = [new(255, 216, 168), new(64, 158, 255), new(22, 149, 255),
                new(255, 72, 56), new(0, 255, 255)];
            for (var i = 0; i < expected.Length; i++)
            {
                var preset = OfflineRenderer.Presets[i];
                var point = new Point2D(0.5, 0.3);
                Assert.Equal(expected[i], preset.Sample(point));
                Assert.Equal(expected[i], preset.Sample(point, 0));
                Assert.Equal(expected[i], preset.Sample(point, 1));
                Assert.Equal(i >= 2, preset.Sample(point, 0.125) != expected[i]);
            }
        }

        [Fact]
        public void Render_LightsOnlyTheCrossedColumn_WhenGreenScanAdvances()
        {
            var preset = OfflineRenderer.Presets[5];
            var sink = new InMemoryFrameSink();
            var strip = new Strip("desk", "edge", Leds, new Placement(0, 0, ScaleX: 0.5));
            var layout = new NativeLayout("id", "test", [strip]);
            var green = new Rgb(0, 255, 0);
            var black = new Rgb(0, 0, 0);
            Assert.Equal(black, preset.Sample(new(-0.001, 0)));
            Assert.Equal(black, preset.Sample(new(1, 0)));
            Assert.Equal(green, preset.Sample(new(0.251, 0.99), 0.25));
            Assert.Equal(black, preset.Sample(new(0.25 + 1d / 64, 0.99), 0.25));
            for (var i = 0; i < 3; i++)
            {
                OfflineRenderer.Render("test", layout, preset, sink, snapToGrid: true, phase: i * 0.25);
                Assert.Equal(3, sink.Latest!.Samples.Length);
                foreach (var sample in sink.Latest.Samples)
                {
                    Assert.Equal(sample.Index == i ? green : black, sample.Color);
                }
            }
        }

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
