using FocusRgb.App.Plugins.Runtime;
using System.Text.Json;
using Avalonia.Media.Imaging;
using FocusRgb.Core.Protocol;
using SkiaSharp;

namespace FocusRgb.App.Plugins.Packages
{
    internal static class DeviceViewAssets
    {
        internal const int MaxPixels = 16_000_000;
        internal const int MaxLeds = 4096;

        private static byte[] Read(string directory, string relative, int maxBytes)
        {
            if (!PluginPackageInstaller.SafePath(relative))
            {
                throw new InvalidDataException();
            }
            var path = directory;
            foreach (var segment in relative.Split('/'))
            {
                RejectLink(path);
                path = Path.Combine(path, segment);
            }
            RejectLink(path);
            using var stream = File.OpenRead(path);
            if (stream.Length > maxBytes)
            {
                throw new InvalidDataException();
            }
            var bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
            return bytes;

            static void RejectLink(string path)
            {
                if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                {
                    throw new InvalidDataException();
                }
            }
        }

        internal static Bitmap Image(string directory, string relative, int remainingPixels)
        {
            var bytes = Read(directory, relative, 5 * 1024 * 1024);
            using var data = SKData.CreateCopy(bytes);
            using var codec = SKCodec.Create(data);
            if (codec is null || codec.EncodedFormat is not (SKEncodedImageFormat.Png or SKEncodedImageFormat.Jpeg or SKEncodedImageFormat.Webp)
                || codec.Info.Width is < 1 or > 4096 || codec.Info.Height is < 1 or > 4096
                || codec.Info.Width * codec.Info.Height > Math.Min(MaxPixels, remainingPixels))
            {
                throw new InvalidDataException();
            }
            return new Bitmap(new MemoryStream(bytes));
        }

        internal static DriverZone[] Zones(string directory, string relative, int remainingBytes, out int size)
        {
            var bytes = Read(directory, relative, Math.Min(remainingBytes, 1024 * 1024));
            using var document = JsonDocument.Parse(bytes);
            var zones = new List<DriverZone>();
            var count = 0;
            foreach (var zone in document.RootElement.GetProperty("zones").EnumerateArray())
            {
                var id = RequiredId(zone, "zoneId");
                var leds = new List<DriverLed>();
                foreach (var led in zone.GetProperty("leds").EnumerateArray())
                {
                    var x = led.GetProperty("x").GetDouble();
                    var y = led.GetProperty("y").GetDouble();
                    if (++count > MaxLeds)
                    {
                        throw new InvalidDataException();
                    }
                    leds.Add(new DriverLed(RequiredId(led, "id"), x, y,
                        led.TryGetProperty("label", out var label) ? label.GetString() ?? throw new InvalidDataException() : string.Empty));
                }
                if (leds.Count == 0) { throw new InvalidDataException(); }
                zones.Add(new DriverZone(id, leds.Count, leds.ToArray()));
            }
            var result = zones.ToArray();
            if (!DriverRouter.ValidZones(result, geometry: true)) { throw new InvalidDataException(); }
            size = bytes.Length;
            return result;

            static string RequiredId(JsonElement item, string key) =>
                item.GetProperty(key).GetString() is { Length: > 0 } id ? id : throw new InvalidDataException();
        }
    }
}
