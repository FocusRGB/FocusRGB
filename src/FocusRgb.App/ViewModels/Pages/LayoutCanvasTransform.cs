using FocusRgb.App.ViewModels.Items;
using System.ComponentModel;
using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Media;
using FocusRgb.Core.Commands;
using FocusRgb.Core.Configuration;
using FocusRgb.Core.Rendering;
using FocusRgb.Core.Protocol;

namespace FocusRgb.App.ViewModels.Pages
{
    internal static class LayoutCanvasTransform
    {
        internal static void FitCanvas(LayoutEditorViewModel editor)
        {
            if (editor.IsBusy)
            {
                return;
            }
            var placed = editor.Draft.Strips.Where(s => s.Placement is not null && !s.Excluded).ToArray();
            if (placed.Length == 0)
            {
                ResizeCanvas(editor, CanvasGrid.Size);
                return;
            }

            var bounds = LayoutGroupGeometry.Measure(placed);
            var span = Math.Max(bounds.Width, bounds.Height) * editor.GridSize;
            // Count both endpoint LEDs and two cells per side. Ignore roundoff from a previous fit.
            var cells = Math.Ceiling(Math.Round(span, 10)) + 1 + 4;
            var size = (int)Math.Clamp(cells, CanvasGrid.Minimum, CanvasGrid.Maximum);
            var center = bounds.Center;
            if (size == editor.GridSize && Math.Abs(center.X - 0.5) < 1e-12 && Math.Abs(center.Y - 0.5) < 1e-12)
            {
                return;
            }

            var ratio = (double)editor.GridSize / size;
            var strips = (Strip[])editor.Draft.Strips.Clone();
            for (var i = 0; i < strips.Length; i++)
            {
                var strip = strips[i];
                if (strip.Placement is not { } p)
                {
                    continue;
                }
                var placement = strip.Excluded ? ResizePlacement(strip, p, editor.GridSize, size) : p with
                {
                    X = 0.5 + (p.X - center.X) * ratio,
                    Y = 0.5 + (p.Y - center.Y) * ratio,
                    ScaleX = p.ScaleX * ratio,
                    ScaleY = p.ScaleY * ratio
                };
                strips[i] = strip with { Placement = placement };
            }
            editor.ApplyCanvasSize(size, strips);
        }

        internal static void ResizeCanvas(LayoutEditorViewModel editor, int size)
        {
            size = Math.Clamp(size, CanvasGrid.Minimum, CanvasGrid.Maximum);
            if (editor.IsBusy || size == editor.GridSize)
            {
                return;
            }
            var strips = (Strip[])editor.Draft.Strips.Clone();
            foreach (var group in editor.Draft.Groups)
            {
                var indices = editor.Indices(group);
                var resized = LayoutGroupGeometry.Resize(indices.Select(i => strips[i]).ToArray(), editor.GridSize, size);
                for (var i = 0; i < indices.Length; i++)
                {
                    strips[indices[i]] = resized[i];
                }
            }
            for (var i = 0; i < strips.Length; i++)
            {
                if (strips[i].Placement is { } p && editor.GroupOf(i) is null)
                {
                    strips[i] = strips[i] with { Placement = ResizePlacement(strips[i], p, editor.GridSize, size) };
                }
            }
            editor.ApplyCanvasSize(size, strips);
        }

        internal static Placement ResizePlacement(Strip strip, Placement p, int oldSize, int size)
        {
            if (oldSize == size)
            {
                return p;
            }
            if (strip.Leds[0].Position is not null)
            {
                return LayoutGroupGeometry.Resize([strip with { Placement = p }], oldSize, size)[0].Placement!;
            }
            // Measure offsets in cells so rotations and custom LED coordinates survive resizing.
            var scaled = p with { X = 0, Y = 0, ScaleX = p.ScaleX * oldSize, ScaleY = p.ScaleY * oldSize };
            var local = strip with { Placement = scaled };
            double left = 0, right = 0, top = 0, bottom = 0;
            for (var i = 0; i < strip.Leds.Length; i++)
            {
                var point = local.SamplePosition(i);
                left = Math.Min(left, point.X);
                right = Math.Max(right, point.X);
                top = Math.Min(top, point.Y);
                bottom = Math.Max(bottom, point.Y);
            }
            double ClampOrigin(double origin, double min, double max)
            {
                var low = 0.5 - min;
                var high = size - 0.5 - max;
                // When a strip exceeds the grid, keep its origin reachable without compressing it.
                var cell = low <= high ? Math.Clamp(origin * oldSize, low, high)
                    : Math.Clamp((low + high) / 2, 0.5, size - 0.5);
                return cell / size;
            }
            return p with
            {
                X = ClampOrigin(p.X, left, right), Y = ClampOrigin(p.Y, top, bottom),
                ScaleX = scaled.ScaleX / size, ScaleY = scaled.ScaleY / size
            };
        }

    }
}
