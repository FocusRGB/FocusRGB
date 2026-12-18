namespace FocusRgb.Core.Rendering
{
    // All operations use unsnapped canvas coordinates. Only rendering rounds to cells.
    public static class LayoutGroupGeometry
    {
        public readonly record struct Bounds(double Left, double Top, double Right, double Bottom)
        {
            public double Width => Right - Left;
            public double Height => Bottom - Top;
            public Point2D Center => new(Left + Width / 2, Top + Height / 2);
        }

        public static Bounds Measure(IEnumerable<Strip> strips)
        {
            double left = double.PositiveInfinity, top = double.PositiveInfinity;
            double right = double.NegativeInfinity, bottom = double.NegativeInfinity;
            foreach (var strip in strips)
            {
                for (var i = 0; i < strip.Leds.Length; i++)
                {
                    var p = strip.SamplePosition(i);
                    left = Math.Min(left, p.X);
                    top = Math.Min(top, p.Y);
                    right = Math.Max(right, p.X);
                    bottom = Math.Max(bottom, p.Y);
                }
            }
            return new(left, top, right, bottom);
        }

        public static Strip[] Transform(Strip[] strips, double dx, double dy, double angle = 0)
        {
            var pivot = Measure(strips).Center;
            var rotation = new Placement(pivot.X + dx, pivot.Y + dy, angle);
            return strips.Select(strip =>
            {
                var p = strip.Placement!;
                var origin = angle == 0 ? new Point2D(p.X + dx, p.Y + dy)
                    : rotation.Transform(new(p.X - pivot.X, p.Y - pivot.Y));
                return strip with { Placement = p with
                {
                    X = origin.X, Y = origin.Y, Rotation = (p.Rotation + angle) % 360
                } };
            }).ToArray();
        }

        public static Strip[] Reset(Strip[] strips, double rotation)
        {
            var restored = Transform(strips, 0, 0, -rotation);
            var center = Measure(restored).Center;
            return Transform(restored, 0.5 - center.X, 0.5 - center.Y);
        }

        public static Strip[] Stack(Strip[] strips, Strip active, int size = CanvasGrid.Size)
        {
            var anchor = active.Placement!;
            var stacked = strips.Select(strip => strip with
            {
                Placement = strip.Placement! with { X = anchor.X, Y = anchor.Y, Rotation = anchor.Rotation }
            }).ToArray();
            return KeepInBounds(stacked, size, preserveOrigin: true);
        }

        public static Strip[] Align(Strip[] strips, bool horizontal, int size)
        {
            var center = Measure(strips).Center;
            var bounds = strips.Select(s => Measure([s])).ToArray();
            // Adjacent LED centers are one cell apart.
            var gap = 1d / size;
            var length = bounds.Sum(b => horizontal ? b.Width : b.Height) + gap * (strips.Length - 1);
            var cursor = (horizontal ? center.X : center.Y) - length / 2;
            return strips.Select((strip, i) =>
            {
                var b = bounds[i];
                var p = strip.Placement!;
                var dx = horizontal ? cursor - b.Left : center.X - b.Center.X;
                var dy = horizontal ? center.Y - b.Center.Y : cursor - b.Top;
                cursor += (horizontal ? b.Width : b.Height) + gap;
                return strip with { Placement = p with { X = p.X + dx, Y = p.Y + dy } };
            }).ToArray();
        }

        public static Strip[] Resize(Strip[] strips, int oldSize, int size)
        {
            var ratio = (double)oldSize / size;
            if (strips.Any(strip => strip.Leds[0].Position is not null))
            {
                var bounds = Measure(strips);
                var span = Math.Max(bounds.Width, bounds.Height);
                if (span > 0) { ratio = Math.Min(ratio, (size - 1d) / size / span); }
            }
            var scaled = strips.Select(strip =>
            {
                var p = strip.Placement!;
                return strip with { Placement = p with
                {
                    X = p.X * ratio, Y = p.Y * ratio, ScaleX = p.ScaleX * ratio, ScaleY = p.ScaleY * ratio
                } };
            }).ToArray();
            return KeepInBounds(scaled, size, preserveOrigin: false);
        }

        private static Strip[] KeepInBounds(Strip[] strips, int size, bool preserveOrigin)
        {
            var bounds = Measure(strips);
            double Shift(double min, double max)
            {
                if (preserveOrigin && min >= 0 && max < 1)
                {
                    return 0;
                }
                var low = 0.5 / size - min;
                var high = 1 - 0.5 / size - max;
                return low <= high ? Math.Clamp(0, low, high) : (low + high) / 2;
            }
            var dx = Shift(bounds.Left, bounds.Right);
            var dy = Shift(bounds.Top, bounds.Bottom);
            return dx == 0 && dy == 0 ? strips : Transform(strips, dx, dy);
        }
    }
}
