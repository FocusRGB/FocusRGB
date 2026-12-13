using System.Collections.Immutable;

namespace FocusRgb.Core.Rendering
{
    public readonly record struct LedTarget(string DeviceId, string ZoneId, string LedId);
    public readonly record struct Point2D(double X, double Y);

    public static class CanvasGrid
    {
        public const int Size = 64;

        // Normalized coordinates describe pixel edges. The first pixel spans [0, 1/64).
        public static double Pixel(double coordinate) => Math.Floor(coordinate * Size);
        public static double Center(double pixel) => (pixel + 0.5) / Size;
        public static Point2D Snap(Point2D point) =>
            new(Center(Pixel(point.X)), Center(Pixel(point.Y)));
    }

    public readonly record struct Rgb(byte R, byte G, byte B);
    public readonly record struct LedSample(LedTarget Target, int Index, Rgb Color);
    public sealed record RgbFrame(string ProfileId, ImmutableArray<LedSample> Samples);

    public interface IRgbFrameSink
    {
        void Publish(RgbFrame frame);
        void Clear();
    }

    public sealed class InMemoryFrameSink : IRgbFrameSink
    {
        private RgbFrame? _latest;
        public RgbFrame? Latest => Volatile.Read(ref _latest);
        public void Publish(RgbFrame frame) => Volatile.Write(ref _latest, frame);
        public void Clear() => Volatile.Write(ref _latest, null);
    }

    // Local LED positions are in physical index order. A null transform means direct-only.
    public sealed record Led(string Id, Point2D? Position = null);
    public sealed record Placement(double X, double Y, double Rotation = 0, double ScaleX = 1, double ScaleY = 1)
    {
        public Point2D Transform(Point2D local)
        {
            var (sin, cos) = Math.SinCos((Rotation % 360) * Math.PI / 180);
            return new(X + local.X * ScaleX * cos - local.Y * ScaleY * sin,
                Y + local.X * ScaleX * sin + local.Y * ScaleY * cos);
        }
    }

    public sealed record Strip(string DeviceId, string ZoneId, Led[] Leds, Placement? Placement = null,
        bool Reversed = false, bool Excluded = false)
    {
        public Point2D SamplePosition(int index)
        {
            var position = Reversed ? Leds.Length - 1 - index : index;
            double t = Leds.Length == 1 ? 0.5 : (double)position / (Leds.Length - 1);
            return Placement?.Transform(Leds[position].Position ?? new Point2D(t, 0)) ?? new Point2D(t, 0);
        }
    }

    public sealed record NativeLayout(string Id, string Name, Strip[] Strips);
    public sealed record Preset(string Id, string Name, ImmutableArray<Rgb> Stops)
    {
        public Rgb Sample(Point2D point)
        {
            var offset = Math.Clamp(point.X, 0, 1) * (Stops.Length - 1);
            var index = (int)offset;
            var a = Stops[index];
            var b = Stops[Math.Min(index + 1, Stops.Length - 1)];
            byte Mix(byte start, byte end) => (byte)Math.Round(start + (end - start) * (offset - index));
            return new(Mix(a.R, b.R), Mix(a.G, b.G), Mix(a.B, b.B));
        }
    }

    public static class OfflineRenderer
    {
        public static ImmutableArray<Preset> Presets { get; } =
        [
            new("warm-white", "Solid Warm White", [new(255, 216, 168)]),
            new("cool-blue", "Solid Cool Blue", [new(64, 158, 255)]),
            new("aurora", "Aurora Gradient", [new(29, 243, 163), new(22, 149, 255), new(153, 49, 255)]),
            new("sunset", "Sunset Gradient", [new(255, 196, 44), new(255, 72, 56), new(118, 20, 162)]),
            new("rainbow", "Horizontal Rainbow", [new(255, 0, 0), new(255, 255, 0), new(0, 255, 0),
                new(0, 255, 255), new(0, 0, 255), new(255, 0, 255), new(255, 0, 0)])
        ];

        // The selected layout is the profile's assignment list. Omitted devices have no samples.
        public static void Render(string profileId, NativeLayout layout, Preset effect, IRgbFrameSink sink,
            bool snapToGrid = false)
        {
            var samples = ImmutableArray.CreateBuilder<LedSample>();
            foreach (var strip in layout.Strips)
            {
                if (strip.Excluded)
                {
                    continue;
                }
                for (var i = 0; i < strip.Leds.Length; i++)
                {
                    var target = new LedTarget(strip.DeviceId, strip.ZoneId, strip.Leds[i].Id);
                    var point = strip.SamplePosition(i);
                    if (snapToGrid && strip.Placement is not null)
                    {
                        point = CanvasGrid.Snap(point);
                    }
                    samples.Add(new(target, i, effect.Sample(point)));
                }
            }
            if (samples.Count == 0)
            {
                sink.Clear();
                return;
            }
            sink.Publish(new(profileId, samples.ToImmutable()));
        }
    }
}
