using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using FocusRgb.App.ViewModels;
using FocusRgb.Core.Rendering;

namespace FocusRgb.App
{
    public sealed class LayoutCanvas : Control
    {
        private static readonly IBrush BackgroundBrush = Brush.Parse("#101722");
        private static readonly Pen GridPen = new(Brush.Parse("#29364A"));
        private static readonly Pen Highlight = new(Brushes.White, 1.5);
        private LayoutEditorViewModel? _editor;
        private Point? _drag;
        private bool _panning;
        private double Unit => Math.Max(1, Math.Min(Bounds.Width, Bounds.Height) - 24) * (_editor?.Zoom ?? 1);
        public double Cell => Unit / CanvasGrid.Size;
        private Point Origin => new((Bounds.Width - Unit) / 2 + (_editor?.PanX ?? 0),
            (Bounds.Height - Unit) / 2 + (_editor?.PanY ?? 0));

        public LayoutCanvas()
        {
            ClipToBounds = true;
            Focusable = true;
            DataContextChanged += (_, _) => Bind(DataContext as LayoutEditorViewModel);
            DetachedFromVisualTree += (_, _) => Bind(null);
            AttachedToVisualTree += (_, _) => Bind(DataContext as LayoutEditorViewModel);
        }

        private void Bind(LayoutEditorViewModel? model)
        {
            if (_editor is not null)
            {
                _editor.PropertyChanged -= OnChanged;
            }
            _editor = model;
            if (model is not null)
            {
                model.PropertyChanged += OnChanged;
            }
            InvalidateVisual();
        }

        private void OnChanged(object? sender, PropertyChangedEventArgs e) => InvalidateVisual();

        public Rect LedBounds(Strip strip, int index)
        {
            var p = strip.SamplePosition(index);
            if (_editor?.Grid == true)
            {
                return new(Origin.X + CanvasGrid.Pixel(p.X) * Cell,
                    Origin.Y + CanvasGrid.Pixel(p.Y) * Cell, Cell, Cell);
            }
            var size = Math.Max(5, Cell * 0.9);
            return new(Origin.X + p.X * Unit - size / 2, Origin.Y + p.Y * Unit - size / 2, size, size);
        }

        public override void Render(DrawingContext context)
        {
            context.FillRectangle(BackgroundBrush, new Rect(Bounds.Size));
            if (_editor is not { } editor)
            {
                return;
            }
            if (editor.Grid)
            {
                for (var x = Origin.X % Cell; x < Bounds.Width; x += Cell)
                {
                    context.DrawLine(GridPen, new(x, 0), new(x, Bounds.Height));
                }
                for (var y = Origin.Y % Cell; y < Bounds.Height; y += Cell)
                {
                    context.DrawLine(GridPen, new(0, y), new(Bounds.Width, y));
                }
            }
            if (editor.Frame is not { } frame)
            {
                return;
            }
            // Fractional viewport scales must not blend the background into shared cell edges.
            using var edges = editor.Grid
                ? context.PushRenderOptions(new RenderOptions { EdgeMode = EdgeMode.Aliased })
                : default;
            var colors = frame.Samples.ToDictionary(s => s.Target, s => s.Color);
            foreach (var strip in editor.Draft.Strips.OrderBy(s => ReferenceEquals(s, editor.Current)))
            {
                if (strip.Excluded || strip.Placement is null)
                {
                    continue;
                }
                for (var i = 0; i < strip.Leds.Length; i++)
                {
                    var rect = LedBounds(strip, i);
                    if (!rect.Intersects(new Rect(Bounds.Size)))
                    {
                        continue;
                    }
                    var c = colors[new LedTarget(strip.DeviceId, strip.ZoneId, strip.Leds[i].Id)];
                    context.FillRectangle(new SolidColorBrush(Color.FromRgb(c.R, c.G, c.B)), rect);
                    if (ReferenceEquals(strip, editor.Current))
                    {
                        context.DrawRectangle(null, Highlight, rect.Inflate(i == 0 ? 3 : 0));
                    }
                }
            }
        }

        protected override void OnPointerPressed(PointerPressedEventArgs e)
        {
            base.OnPointerPressed(e);
            Focus();
            var buttons = e.GetCurrentPoint(this).Properties;
            if (_editor is not { } editor || _drag is not null ||
                (!buttons.IsLeftButtonPressed && !buttons.IsMiddleButtonPressed))
            {
                return;
            }
            var point = e.GetPosition(this);
            var hit = buttons.IsMiddleButtonPressed ? -1 : HitStrip(editor, point);
            _panning = hit < 0;
            if (_panning && editor.Zoom <= 1)
            {
                return;
            }
            if (!_panning)
            {
                editor.Index = hit;
            }
            _drag = point;
            e.Pointer.Capture(this);
            e.Handled = true;
        }

        private int HitStrip(LayoutEditorViewModel editor, Point point)
        {
            var padding = editor.Zoom > 1 ? 0 : 3;
            foreach (var index in Enumerable.Range(0, editor.Devices.Length).Reverse().OrderByDescending(i => i == editor.Index))
            {
                var strip = editor.Draft.Strips[index];
                if (!strip.Excluded && strip.Placement is not null &&
                    Enumerable.Range(0, strip.Leds.Length).Any(i => LedBounds(strip, i).Inflate(padding).Contains(point)))
                {
                    return index;
                }
            }
            return -1;
        }

        protected override void OnPointerMoved(PointerEventArgs e)
        {
            base.OnPointerMoved(e);
            if (_drag is { } start && _editor is { } editor)
            {
                var point = e.GetPosition(this);
                var delta = point - start;
                if (_panning)
                {
                    editor.Pan(delta.X, delta.Y);
                }
                else
                {
                    editor.Transform(delta.X / Unit, delta.Y / Unit);
                }
                _drag = point;
                e.Handled = true;
            }
        }

        protected override void OnPointerReleased(PointerReleasedEventArgs e)
        {
            base.OnPointerReleased(e);
            if (_drag is not null)
            {
                _drag = null;
                e.Pointer.Capture(null);
                e.Handled = true;
            }
        }

        protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
        {
            _drag = null;
            base.OnPointerCaptureLost(e);
        }

        protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
        {
            if (e.Delta.Y > 0)
            {
                _editor?.ZoomIn();
            }
            else if (e.Delta.Y < 0)
            {
                _editor?.ZoomOut();
            }
            e.Handled = true;
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (_editor is not { } editor)
            {
                return;
            }
            const double step = 1d / CanvasGrid.Size;
            switch (e.Key)
            {
                case Key.Left: editor.Transform(dx: -step); break;
                case Key.Right: editor.Transform(dx: step); break;
                case Key.Up: editor.Transform(dy: -step); break;
                case Key.Down: editor.Transform(dy: step); break;
                case Key.Q: editor.RotateLeft(); break;
                case Key.E: editor.RotateRight(); break;
                case Key.X: editor.Transform(x: e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? 1 / 1.1 : 1.1); break;
                case Key.Y: editor.Transform(y: e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? 1 / 1.1 : 1.1); break;
                case Key.R: editor.Reverse(); break;
                case Key.Add:
                case Key.OemPlus: editor.ZoomIn(); break;
                case Key.Subtract:
                case Key.OemMinus: editor.ZoomOut(); break;
                default: return;
            }
            e.Handled = true;
        }
    }
}
