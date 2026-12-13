using FocusRgb.Core.Rendering;
using SkiaSharp;

namespace FocusRgb.App.HeadlessTests
{
    public sealed class RenderedFrameTests
    {
        // Set FOCUSRGB_FRAME_DIRECTORY to the workspace run directory to export the verified frames.
        [Fact]
        public void Render_ExportsPhysicalLedColors_WhenGivenPresetAndPlacementExamples()
        {
            static Led[] Pixels(int count) => Enumerable.Range(0, count).Select(i => new Led($"led-{i}")).ToArray();
            var strip = new Strip("strip", "main", Pixels(30), new Placement(0, 0.5));
            foreach (var preset in OfflineRenderer.Presets)
            {
                Example(preset.Id, preset.Name, preset, strip);
            }
            var gradient = OfflineRenderer.Presets[3];
            Example("rotation", "Rotation   /   0 and 180 degrees", gradient,
                strip, strip with { DeviceId = "rotated", Placement = new Placement(1, 0.5, 180) });
            Example("reversal", "Reversal   /   forward and reversed", OfflineRenderer.Presets[2],
                strip, strip with { DeviceId = "reversed", Reversed = true });
            Example("unequal", "Normalized sampling   /   30 and 10 LEDs", OfflineRenderer.Presets[4],
                strip, strip with { DeviceId = "short", Leds = Pixels(10) });
        }

        private static void Example(string file, string title, Preset preset, params Strip[] strips)
        {
            var sink = new InMemoryFrameSink();
            OfflineRenderer.Render("example", new("demo", title, strips), preset, sink);
            var samples = sink.Latest!.Samples;
            Assert.Equal(strips.Sum(item => item.Leds.Length), samples.Length);
            Assert.Equal(preset.Stops[0], samples[0].Color);
            Assert.Equal(preset.Stops[^1], samples[strips[0].Leds.Length - 1].Color);
            var directory = Environment.GetEnvironmentVariable("FOCUSRGB_FRAME_DIRECTORY");
            if (string.IsNullOrEmpty(directory))
            {
                return;
            }

            Directory.CreateDirectory(directory);
            using var bitmap = new SKBitmap(1120, 126 + 72 * strips.Length);
            using var canvas = new SKCanvas(bitmap);
            using var paint = new SKPaint { IsAntialias = true, Color = SKColors.White };
            using var font = new SKFont(SKTypeface.Default, 26);
            canvas.Clear(new SKColor(17, 22, 32));
            canvas.DrawText(title, 40, 48, SKTextAlign.Left, font, paint);
            font.Size = 16;
            paint.Color = new SKColor(173, 186, 204);
            canvas.DrawText("Physical LED order, starting at index 0", 40, 78, SKTextAlign.Left, font, paint);
            for (var row = 0; row < strips.Length; row++)
            {
                var strip = strips[row];
                foreach (var sample in samples.Where(item => item.Target.DeviceId == strip.DeviceId))
                {
                    var color = sample.Color;
                    paint.Color = new SKColor(color.R, color.G, color.B);
                    var x = 56 + 1008f * sample.Index / (strip.Leds.Length - 1);
                    canvas.DrawRoundRect(x - 15, 112 + row * 72, 30, 44, 5, 5, paint);
                }
            }
            using var image = SKImage.FromBitmap(bitmap);
            using var data = image.Encode(SKEncodedImageFormat.Png, 100);
            using var stream = File.Create(Path.Combine(directory, file + ".png"));
            data.SaveTo(stream);
        }
    }
}
