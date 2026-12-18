using FocusRgb.Core.Configuration;
using FocusRgb.Core.Rendering;

namespace FocusRgb.TestSupport
{
    public static class LegacyLayouts
    {
        public static NativeLayoutsDocument Create() => new(1,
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
}
