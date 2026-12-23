using System.Collections.Immutable;

namespace FocusRgb.Core.Rendering
{
    public readonly record struct LedTarget(string DeviceId, string ZoneId, string LedId);
    public readonly record struct Point2D(double X, double Y);

    public static class CanvasGrid
    {
        public const int Size = 64;

        public const int Minimum = 16;
        public const int Maximum = 512;
        // Whole-cell translations can land just below a boundary on grids such as 72 x 72.
        public static double Pixel(double coordinate, int size = Size) => Math.Floor(coordinate * size + 1e-10);
        public static double Center(double pixel, int size = Size) => (pixel + 0.5) / size;
        public static Point2D Snap(Point2D point, int size = Size) =>
            new(Center(Pixel(point.X, size), size), Center(Pixel(point.Y, size), size));
    }

    public readonly record struct Rgb(byte R, byte G, byte B);
    public readonly record struct LedSample(LedTarget Target, int Index, Rgb Color, Point2D? LocalPosition = null);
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
        // Preserve custom placement paths without rewriting physical LEDs.
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public Point2D[]? SamplePath { get; init; }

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
        private Point2D LocalPosition(int index)
        {
            double t = Leds.Length == 1 ? 0.5 : (double)index / (Leds.Length - 1);
            if (Placement?.SamplePath is not { Length: > 0 } path)
            {
                return Leds[index].Position ?? new Point2D(t, 0);
            }
            var offset = t * (path.Length - 1);
            var first = (int)offset;
            var a = path[first];
            var b = path[Math.Min(first + 1, path.Length - 1)];
            return new(a.X + (b.X - a.X) * (offset - first), a.Y + (b.Y - a.Y) * (offset - first));
        }

        public Point2D SamplePosition(int index)
        {
            var position = Reversed ? Leds.Length - 1 - index : index;
            double t = Leds.Length == 1 ? 0.5 : (double)position / (Leds.Length - 1);
            return Placement?.Transform(LocalPosition(position)) ?? new Point2D(t, 0);
        }
    }

    public sealed record LayoutMember(string DeviceId, string ZoneId)
    {
        public static LayoutMember From(Strip strip) => new(strip.DeviceId, strip.ZoneId);
    }

    public sealed record LayoutGroup(string Id, LayoutMember[] Members, double Rotation = 0, string Name = "");

    public sealed record NativeLayout(string Id, string Name, Strip[] Strips, int GridSize = CanvasGrid.Size)
    {
        public LayoutGroup[] Groups { get; init; } = [];
    }
    public sealed record Preset(string Id, string Name, ImmutableArray<Rgb> Stops)
    {
        public bool IsScan => Id == "green-scan";

        public Rgb Sample(Point2D point, double phase = 0, int size = CanvasGrid.Size)
        {
            phase -= Math.Floor(phase);
            if (IsScan)
            {
                return CanvasGrid.Pixel(point.X, size) == CanvasGrid.Pixel(phase, size) ? Stops[0] : Stops[1];
            }

            var x = Math.Clamp(point.X, 0, 1);
            if (phase != 0 && Stops.Length > 1)
            {
                // Mirror non-looping gradients at their ends to avoid a visible seam.
                x = Stops[0] == Stops[^1]
                    ? (x - phase + 1) % 1
                    : Math.Abs(x - 2 * phase);
                if (x > 1)
                {
                    x = 2 - x;
                }
            }
            var offset = x * (Stops.Length - 1);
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
                new(0, 255, 255), new(0, 0, 255), new(255, 0, 255), new(255, 0, 0)]),
            new("green-scan", "Green Scan Line", [new(0, 255, 0), new(0, 0, 0)])
        ];

        public const string ScreenAmbienceId = "screen-ambience";
        public static ImmutableArray<Preset> Effects { get; } =
            Presets.Add(new(ScreenAmbienceId, "Screen Ambience", [default]));

        public static bool Includes(Strip strip, Preset effect, bool testDevicesEnabled = true) =>
            (testDevicesEnabled || TestDevices.Name(strip.DeviceId) is null) &&
            !strip.Excluded && (effect.Id != ScreenAmbienceId || strip.Placement is not null);

        // The selected layout is the profile's assignment list. Omitted devices have no samples.
        public static void Render(string profileId, NativeLayout layout, Preset effect, IRgbFrameSink sink,
            bool snapToGrid = false, double phase = 0, ScreenImage? screen = null, bool testDevicesEnabled = true)
        {
            var samples = ImmutableArray.CreateBuilder<LedSample>();
            foreach (var strip in layout.Strips)
            {
                if (!Includes(strip, effect, testDevicesEnabled))
                {
                    continue;
                }
                for (var i = 0; i < strip.Leds.Length; i++)
                {
                    var target = new LedTarget(strip.DeviceId, strip.ZoneId, strip.Leds[i].Id);
                    var point = strip.SamplePosition(i);
                    if (snapToGrid && strip.Placement is not null)
                    {
                        point = CanvasGrid.Snap(point, layout.GridSize);
                    }
                    var color = effect.Id == ScreenAmbienceId
                        ? screen?.Sample(point, layout.GridSize) ?? default
                        : effect.Sample(point, phase, layout.GridSize);
                    samples.Add(new(target, i, color, strip.Leds[i].Position));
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
