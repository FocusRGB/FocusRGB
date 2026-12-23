using FocusRgb.App.Plugins.Packages;
using FocusRgb.TestSupport;
using SkiaSharp;

namespace FocusRgb.App.Tests
{
    public sealed class DeviceViewAssetsTests
    {
        [Theory]
        [InlineData("../map")]
        [InlineData("dir/../map")]
        [InlineData("dir\\map")]
        [InlineData("https://example.com/map")]
        [InlineData("C:/map")]
        [InlineData("//server/map")]
        public void Zones_RejectsUnsafePath_BeforeReading(string path)
        {
            Assert.Throws<InvalidDataException>(() => DeviceViewAssets.Zones(".", path, int.MaxValue, out _));
        }

        [Fact]
        public void Zones_RejectsReparsePoints_WhenDirectoryIsLinked()
        {
            using var temp = new TempDirectory(nameof(DeviceViewAssetsTests));
            var target = Directory.CreateDirectory(Path.Combine(temp.Path, "actual"));
            var link = Path.Combine(temp.Path, "link");
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe",
                $"/c mklink /J \"{link}\" \"{target.FullName}\"") { CreateNoWindow = true })!;
            process.WaitForExit();
            Assert.Equal(0, process.ExitCode);
            try
            {
                Assert.Throws<InvalidDataException>(() => DeviceViewAssets.Zones(link, "map", int.MaxValue, out _));
                Assert.Throws<InvalidDataException>(() => DeviceViewAssets.Zones(temp.Path, "link/map", int.MaxValue, out _));
            }
            finally { Directory.Delete(link); }
        }

        [Fact]
        public void Zones_EnforcesLimits_WhenReadingMap()
        {
            using var temp = new TempDirectory(nameof(DeviceViewAssetsTests));
            var path = Path.Combine(temp.Path, "map");
            void Write(int count, string x) => File.WriteAllText(path,
                """{"zones":[{"zoneId":"z","leds":[""" +
                string.Join(",", Enumerable.Range(0, count).Select(i => $$"""{"id":"{{i}}","x":{{x}},"y":1}""")) + "]}]}");
            Write(4096, "0");
            Assert.Equal(4096, Assert.Single(DeviceViewAssets.Zones(temp.Path, "map", int.MaxValue, out _)).LedCount);
            Assert.Throws<InvalidDataException>(() => DeviceViewAssets.Zones(temp.Path, "map", 1, out _));
            Write(2, "0");
            File.WriteAllText(path, File.ReadAllText(path).Replace("\"1\"", "\"0\""));
            Assert.Throws<InvalidDataException>(() => DeviceViewAssets.Zones(temp.Path, "map", int.MaxValue, out _));
            Write(4097, "0");
            Assert.Throws<InvalidDataException>(() => DeviceViewAssets.Zones(temp.Path, "map", int.MaxValue, out _));
            Write(1, "1e999");
            Assert.Throws<InvalidDataException>(() => DeviceViewAssets.Zones(temp.Path, "map", int.MaxValue, out _));
            File.WriteAllBytes(path, new byte[1024 * 1024 + 1]);
            Assert.Throws<InvalidDataException>(() => DeviceViewAssets.Zones(temp.Path, "map", int.MaxValue, out _));
            File.WriteAllText(path, "{");
            Assert.ThrowsAny<System.Text.Json.JsonException>(() => DeviceViewAssets.Zones(temp.Path, "map", int.MaxValue, out _));
        }

        [Fact]
        public void Image_RejectsOversizeOrInvalidFiles_BeforeAvaloniaDecode()
        {
            using var temp = new TempDirectory(nameof(DeviceViewAssetsTests));
            var path = Path.Combine(temp.Path, "image");
            void Reject(byte[] bytes)
            {
                File.WriteAllBytes(path, bytes);
                Assert.Throws<InvalidDataException>(() => DeviceViewAssets.Image(temp.Path, "image", DeviceViewAssets.MaxPixels));
            }
            Reject([1, 2]);
            Reject(new byte[5 * 1024 * 1024 + 1]);
            foreach (var size in new[] { (4097, 1), (4001, 4000) })
            {
                using var bitmap = new SKBitmap(size.Item1, size.Item2);
                using var encoded = bitmap.Encode(SKEncodedImageFormat.Png, 100);
                Reject(encoded.ToArray());
            }
        }
    }
}
