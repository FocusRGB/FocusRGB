using FocusRgb.Core.Rendering;

namespace FocusRgb.Core.Tests
{
    public sealed class ScreenAmbienceTests
    {
        [Theory]
        [InlineData(64, 32, 16)]
        [InlineData(32, 64, 16)]
        [InlineData(128, 128, 64)]
        [InlineData(5, 3, 512)]
        public void Sample_AveragesGradientAtCorners_WhenGridOrAspectChanges(int width, int height, int size)
        {
            var pixels = Enumerable.Range(0, width * height)
                .Select(i => ((i % width * 2) << 16) | ((i / width * 2) << 8) | 42).ToArray();
            var image = new ScreenImage(width, height, pixels);
            var x = (byte)Math.Max(0, width / size - 1);
            var y = (byte)Math.Max(0, height / size - 1);
            var right = (byte)(2 * (width - 1) - x);
            var bottom = (byte)(2 * (height - 1) - y);
            Assert.Equal(new Rgb(x, y, 42), image.Sample(new(0, 0), size));
            Assert.Equal(new Rgb(right, y, 42), image.Sample(new(1, -3), size));
            Assert.Equal(new Rgb(x, bottom, 42), image.Sample(new(-1, 1), size));
            Assert.Equal(new Rgb(right, bottom, 42), image.Sample(new(2, 1.5), size));
        }

        [Fact]
        public void Sample_IncludesLastPixel_WhenCellWidthsAreUneven()
        {
            var pixels = new int[17];
            pixels[^1] = 0xff8040;
            Assert.Equal(new Rgb(128, 64, 32), new ScreenImage(17, 1, pixels).Sample(new(1, 1), 16));
        }
    }
}
