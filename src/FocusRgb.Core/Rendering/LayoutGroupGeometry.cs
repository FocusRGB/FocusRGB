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

        public static double NaturalScale(Strip strip, int size)
        {
            if (strip.Leds[0].Position is null && strip.Placement?.SamplePath is not { Length: > 0 })
            {
                return (strip.Leds.Length == 1 ? 0.5 : strip.Leds.Length - 1d) / size;
            }

            static double MinimumStep(IEnumerable<double> coordinates)
            {
                var values = coordinates.Distinct().Order().ToArray();
                var step = double.PositiveInfinity;
                for (var i = 1; i < values.Length; i++)
                {
                    var delta = values[i] - values[i - 1];
                    if (delta > 1e-9) { step = Math.Min(step, delta); }
                }
                return step;
            }

            var local = strip with { Placement = new(0, 0) { SamplePath = strip.Placement?.SamplePath } };
            var points = Enumerable.Range(0, strip.Leds.Length).Select(local.SamplePosition).ToArray();
            var min = Math.Min(MinimumStep(points.Select(p => p.X)), MinimumStep(points.Select(p => p.Y)));
            var scale = Math.Round(1 / min, 12) / size;
            return scale > 0 ? scale : 1;
        }

        // Capture the original geometry once so drag events never accumulate rounding or clamp errors.
        public sealed class Spacing
        {
            private readonly Strip[] _strips;
            public Bounds Footprint { get; }
            private readonly Point2D[] _centers;
            private readonly double[] _natural;
            private readonly double[] _naturalY;
            private readonly bool[] _x;
            private readonly bool[] _y;

            public Spacing(Strip[] strips, int size)
            {
                _strips = strips;
                Footprint = Measure(strips);
                _centers = strips.Select(s => Measure([s]).Center).ToArray();
                _natural = strips.Select(s => NaturalScale(s, size)).ToArray();
                var local = strips.Select(s => Measure([s with
                {
                    Placement = new(0, 0) { SamplePath = s.Placement!.SamplePath }
                }])).ToArray();
                var placement = strips[0].Placement!;
                Width = 1 + size * (strips.Length == 1 ? local[0].Width * placement.ScaleX : Footprint.Width);
                Height = 1 + size * (strips.Length == 1 ? local[0].Height * placement.ScaleY : Footprint.Height);
                _x = local.Select(b => b.Width > 0).ToArray();
                _y = local.Select(b => b.Height > 0).ToArray();
                // Linear strips historically use ScaleY = 1 on the default grid.
                _naturalY = strips.Select((s, i) => s.Leds[0].Position is null && s.Placement!.SamplePath is null
                    ? (double)CanvasGrid.Size / size : _natural[i]).ToArray();
                X = Ratios(true);
                Y = Ratios(false);
            }

            public bool IsOriginal(Strip[] strips) => ReferenceEquals(strips, _strips);

            public double Width { get; }
            public double Height { get; }
            public double[] X { get; }
            public double[] Y { get; }

            private double[] Ratios(bool horizontal)
            {
                var axes = horizontal ? _x : _y;
                // With no local extent, this axis can still move group member centers.
                if (!axes.Any(enabled => enabled) &&
                    _centers.Any(c => horizontal ? c.X != _centers[0].X : c.Y != _centers[0].Y))
                {
                    Array.Fill(axes, true);
                }
                return _strips.Select((s, i) => horizontal
                    ? s.Placement!.ScaleX / _natural[i] : s.Placement!.ScaleY / _naturalY[i])
                    .Where((_, i) => axes[i]).ToArray();
            }

            public double StepFactor(bool horizontal, int direction, bool locked)
            {
                // Scale the distance between outer LED centers, excluding the fixed cell width.
                var span = (horizontal ? Width : Height) - 1;
                if (span <= 0) { return 1; }
                var target = direction > 0 ? Math.Floor(span + 1e-9) + 1 : Math.Ceiling(span - 1e-9) - 1;
                var factor = target / span;
                if (locked || _strips.Length == 1 || _strips.All(s => s.Placement!.Rotation == 0)) { return factor; }

                // Rotated members can contribute a fixed extent on the unlocked axis.
                // Use the measured slope again if a different LED becomes the outermost.
                var previous = 1d;
                var extent = horizontal ? Footprint.Width : Footprint.Height;
                var goal = extent * factor;
                for (var i = 0; i < 8; i++)
                {
                    var bounds = Measure(horizontal ? Scale(factor, 1, false) : Scale(1, factor, false));
                    var actual = horizontal ? bounds.Width : bounds.Height;
                    if (Math.Abs(actual - goal) < 1e-12 || Math.Abs(actual - extent) < 1e-12) { break; }
                    var next = factor + (goal - actual) * (factor - previous) / (actual - extent);
                    if ((next - 1) * direction <= 0) { return 1; }
                    previous = factor;
                    extent = actual;
                    factor = next;
                }
                return factor;
            }

            private static double Limit(double factor, double[] ratios) => ratios.Length == 0 ? 1 :
                Math.Clamp(factor, Math.Min(1, 1 / ratios.Min()), Math.Max(1, 4 / ratios.Max()));

            public Strip[] Scale(double x, double y, bool locked, bool relock = false, bool reset = false,
                Point2D? pivot = null)
            {
                if (locked)
                {
                    x = y = Limit(x, [.. X, .. Y]);
                }
                else
                {
                    x = Limit(x, X);
                    y = Limit(y, Y);
                }
                var anchor = pivot ?? Footprint.Center;
                var result = new Strip[_strips.Length];
                var fraction = 1d;
                for (var i = 0; i < result.Length; i++)
                {
                    var strip = _strips[i];
                    var p = strip.Placement!;
                    var sx = reset ? _natural[i] : p.ScaleX * x;
                    var sy = reset ? _naturalY[i] : p.ScaleY * y;
                    if (relock && _x[i] && _y[i])
                    {
                        var ratio = Math.Min(sx / _natural[i], sy / _naturalY[i]);
                        if (ratio < 1 - 1e-10 || ratio > 4 + 1e-10) { return _strips; }
                        sx = ratio * _natural[i];
                        sy = ratio * _naturalY[i];
                    }
                    var scaled = strip with { Placement = p with { ScaleX = sx, ScaleY = sy } };
                    var center = Measure([scaled]).Center;
                    var dx = (_centers[i].X - anchor.X) * (x - 1) + (_centers[i].X - center.X);
                    var dy = (_centers[i].Y - anchor.Y) * (y - 1) + (_centers[i].Y - center.Y);
                    result[i] = scaled with { Placement = scaled.Placement! with { X = p.X + dx, Y = p.Y + dy } };
                    if (reset) { continue; }
                    for (var j = 0; j < strip.Leds.Length; j++)
                    {
                        var before = strip.SamplePosition(j);
                        var after = result[i].SamplePosition(j);
                        Restrict(before.X, after.X);
                        Restrict(before.Y, after.Y);
                    }
                }

                // With fixed rotation every LED travels in a straight line. Stop at the first boundary.
                void Restrict(double start, double end)
                {
                    if (end < 0 && end < start)
                    {
                        fraction = Math.Min(fraction, Math.Max(0, start - 1e-12) / (start - end));
                    }
                    if (end >= 1 && end > start)
                    {
                        fraction = Math.Min(fraction, Math.Max(0, 1 - 1e-12 - start) / (end - start));
                    }
                }

                if (fraction == 0 || (relock && fraction < 1)) { return _strips; }
                if (fraction == 1) { return result; }
                double Mix(double a, double b) => a + fraction * (b - a);
                return result.Select((strip, i) =>
                {
                    var a = _strips[i].Placement!;
                    var b = strip.Placement!;
                    return strip with { Placement = a with
                    {
                        X = Mix(a.X, b.X), Y = Mix(a.Y, b.Y),
                        ScaleX = Mix(a.ScaleX, b.ScaleX), ScaleY = Mix(a.ScaleY, b.ScaleY)
                    } };
                }).ToArray();
            }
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
