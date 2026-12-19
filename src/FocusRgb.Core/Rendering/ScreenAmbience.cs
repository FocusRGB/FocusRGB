namespace FocusRgb.Core.Rendering
{
    public sealed record ScreenMonitor(string Id, string Name);

    public interface IScreenCapture
    {
        IReadOnlyList<ScreenMonitor> GetMonitors();
        IScreenSession Open(string? monitorId);
    }

    public interface IScreenSession : IDisposable
    {
        // Null means unavailable. Pixels are borrowed until the next capture.
        ScreenImage? Capture(CancellationToken cancellationToken);
    }

    // Top-down, packed 0xXXRRGGBB pixels.
    public sealed class ScreenImage(int width, int height, ReadOnlyMemory<int> pixels)
    {
        public Rgb Sample(Point2D point, int gridSize)
        {
            static (int Start, int End) Bounds(double coordinate, int length, int size)
            {
                var cell = (int)Math.Clamp(CanvasGrid.Pixel(coordinate, size), 0, size - 1);
                var start = cell * length / size;
                return (start, Math.Max(start + 1, (cell + 1) * length / size));
            }

            var (left, right) = Bounds(point.X, width, gridSize);
            var (top, bottom) = Bounds(point.Y, height, gridSize);
            long red = 0, green = 0, blue = 0;
            var data = pixels.Span;
            for (var y = top; y < bottom; y++)
            {
                foreach (var pixel in data.Slice(y * width + left, right - left))
                {
                    red += (pixel >> 16) & 255;
                    green += (pixel >> 8) & 255;
                    blue += pixel & 255;
                }
            }
            var count = (right - left) * (bottom - top);
            byte Average(long sum) => (byte)((sum + count / 2) / count);
            return new(Average(red), Average(green), Average(blue));
        }
    }
}
