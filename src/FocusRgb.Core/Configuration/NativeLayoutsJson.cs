using System.Text.Json;
using FocusRgb.Core.Rendering;

namespace FocusRgb.Core.Configuration
{
    public sealed record NativeLayoutsDocument(int SchemaVersion, NativeLayout[] Layouts)
    {
        public static NativeLayoutsDocument CreateDefault() => new(1,
        [
            new("starter", "Default", [
                VirtualStrip("virtual-strip", 30, 24),
                VirtualStrip("virtual-wall", 60, 10),
                VirtualStrip("virtual-desk", 16, 42)
            ])
        ]);

        private static Strip VirtualStrip(string id, int count, int row)
        {
            // The first and last LED centers are count - 1 cells apart.
            var start = (CanvasGrid.Size - count) / 2;
            var placement = new Placement(CanvasGrid.Center(start), CanvasGrid.Center(row),
                ScaleX: (count - 1d) / CanvasGrid.Size);
            return new(id, "main", Enumerable.Range(0, count).Select(i => new Led($"led-{i}")).ToArray(), placement);
        }
    }

    public static class NativeLayoutsJson
    {
        public static string Serialize(NativeLayoutsDocument document) =>
            JsonSerializer.Serialize(document, ConfigurationJson.Options);

        public static NativeLayoutsDocument? Load(string json, out List<ConfigurationError> errors)
        {
            try
            {
                var document = JsonSerializer.Deserialize<NativeLayoutsDocument>(json, ConfigurationJson.Options);
                errors = Validate(document);
                if (errors.Count != 0 || document is null)
                {
                    return null;
                }
                foreach (var layout in document.Layouts)
                {
                    for (var i = 0; i < layout.Groups.Length; i++)
                    {
                        var group = layout.Groups[i];
                        if (string.IsNullOrWhiteSpace(group.Name))
                        {
                            layout.Groups[i] = group with { Name = $"Group {i + 1}" };
                        }
                    }
                }
                return document;
            }
            catch (JsonException ex)
            {
                errors = [new() { Path = ex.Path ?? "$", Message = ex.Message }];
                return null;
            }
        }

        public static List<ConfigurationError> Validate(NativeLayoutsDocument? document)
        {
            var errors = new List<ConfigurationError>();
            void Invalid(string path) => errors.Add(new() { Path = path, Message = "Invalid or duplicate layout data." });
            if (document is not { SchemaVersion: 1, Layouts: not null })
            {
                Invalid("$");
                return errors;
            }
            var layouts = new HashSet<string>(StringComparer.Ordinal);
            foreach (var layout in document.Layouts)
            {
                if (layout?.Strips is null || string.IsNullOrWhiteSpace(layout.Id)
                    || string.IsNullOrWhiteSpace(layout.Name) || !layouts.Add(layout.Id))
                {
                    Invalid("layouts");
                    continue;
                }
                if (layout.GridSize is < CanvasGrid.Minimum or > CanvasGrid.Maximum)
                {
                    Invalid($"layouts[{layout.Id}].gridSize");
                }
                var zones = new HashSet<(string, string)>();
                foreach (var strip in layout.Strips)
                {
                    if (strip?.Leds is not { Length: > 0 } || string.IsNullOrWhiteSpace(strip.DeviceId)
                        || string.IsNullOrWhiteSpace(strip.ZoneId) || !zones.Add((strip.DeviceId, strip.ZoneId))
                        || strip.Placement is { } p && (!(p.ScaleX > 0 && p.ScaleY > 0)
                            || p.SamplePath is { Length: 0 } || p.SamplePath?.Any(v => !double.IsFinite(v.X) || !double.IsFinite(v.Y)) == true
                            || !double.IsFinite(p.Rotation) || !double.IsFinite(p.ScaleX) || !double.IsFinite(p.ScaleY)))
                    {
                        Invalid($"layouts[{layout.Id}].strips");
                        continue;
                    }
                    var ids = new HashSet<string>(StringComparer.Ordinal);
                    for (int i = 0; i < strip.Leds.Length; i++)
                    {
                        var led = strip.Leds[i];
                        if (string.IsNullOrWhiteSpace(led?.Id) || !ids.Add(led.Id))
                        {
                            Invalid($"layouts[{layout.Id}].strips[{strip.ZoneId}].leds[{i}]");
                            break;
                        }
                        var point = strip.SamplePosition(i);
                        if (!double.IsFinite(point.X) || !double.IsFinite(point.Y))
                        {
                            Invalid($"layouts[{layout.Id}].strips[{strip.ZoneId}].placement");
                            break;
                        }
                    }
                }
                if (layout.Groups is null)
                {
                    Invalid($"layouts[{layout.Id}].groups");
                    continue;
                }
                var idsInLayout = new HashSet<string>(StringComparer.Ordinal);
                var available = layout.Strips.Where(s => s?.Placement is not null).Select(LayoutMember.From).ToHashSet();
                foreach (var group in layout.Groups)
                {
                    if (group?.Members is not { Length: >= 2 } || string.IsNullOrWhiteSpace(group.Id)
                        || !idsInLayout.Add(group.Id) || !double.IsFinite(group.Rotation)
                        || group.Members.Any(member => !available.Remove(member)))
                    {
                        Invalid($"layouts[{layout.Id}].groups");
                    }
                }
            }
            return errors;
        }
    }
}
