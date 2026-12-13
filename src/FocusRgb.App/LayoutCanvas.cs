using System.ComponentModel;
using System.Diagnostics;
using Avalonia.Threading;
using Avalonia.VisualTree;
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
        private static readonly Pen GridPen = new(Brush.Parse("#4064758A"), 0.75);
        private static readonly Pen FramePen = new(Brush.Parse("#99A0AEC0"));
        private static readonly Pen Shadow = new(Brush.Parse("#CD080F1A"), 2.5);
        private static readonly Pen Outline = new(Brush.Parse("#BBDCE6F2"), 0.85);
        private static readonly Pen Highlight = new(Brushes.White, 1.35);
        private static readonly Pen StartMarker = new(Brushes.DeepSkyBlue, 1.5);
        private readonly SolidColorBrush[] _columns = Enumerable.Range(0, CanvasGrid.Size)
            .Select(_ => new SolidColorBrush()).ToArray();
        private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(33) };
        private long _lastTick;
        internal bool IsAnimationTimerRunning => _timer.IsEnabled;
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
            _timer.Tick += (_, _) =>
            {
                var now = Stopwatch.GetTimestamp();
                var elapsed = Stopwatch.GetElapsedTime(_lastTick, now);
                _lastTick = now;
                _editor?.SetPhase(_editor.Phase + elapsed.TotalSeconds / 3);
            };
            DataContextChanged += (_, _) =>
            {
                if (this.IsAttachedToVisualTree())
                {
                    Bind(DataContext as LayoutEditorViewModel);
                }
            };
            DetachedFromVisualTree += (_, _) => Bind(null);
            AttachedToVisualTree += (_, _) => Bind(DataContext as LayoutEditorViewModel);
        }

        private void Bind(LayoutEditorViewModel? model)
        {
            if (_editor is not null)
            {
                _editor.PropertyChanged -= OnChanged;
            }
            _timer.Stop();
            _editor = model;
            if (model is not null)
            {
                model.PropertyChanged += OnChanged;
                UpdateTimer();
            }
            InvalidateVisual();
        }

        private void UpdateTimer()
        {
            if (_editor?.Effect.Stops.Length > 1)
            {
                if (!_timer.IsEnabled)
                {
                    _lastTick = Stopwatch.GetTimestamp();
                    _timer.Start();
                }
            }
            else
            {
                _timer.Stop();
            }
        }

        private void OnChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName is null or nameof(LayoutEditorViewModel.Effect))
            {
                UpdateTimer();
            }
            InvalidateVisual();
        }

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
            var origin = Origin;
            var unit = Unit;
            var cell = Cell;
            // All built-in effects are constant along Y. Sample the same column centers as the grid.
            using (context.PushRenderOptions(new RenderOptions { EdgeMode = EdgeMode.Aliased }))
            {
                for (var i = 0; i < _columns.Length; i++)
                {
                    var color = editor.Effect.Sample(new(CanvasGrid.Center(i), 0.5), editor.Phase);
                    _columns[i].Color = Color.FromRgb(color.R, color.G, color.B);
                    context.FillRectangle(_columns[i], new Rect(origin.X + i * cell, origin.Y, cell, unit));
                }
            }
            if (editor.Grid)
            {
                for (var i = 1; i < CanvasGrid.Size; i++)
                {
                    var x = origin.X + i * cell;
                    var y = origin.Y + i * cell;
                    context.DrawLine(GridPen, new(x, origin.Y), new(x, origin.Y + unit));
                    context.DrawLine(GridPen, new(origin.X, y), new(origin.X + unit, y));
                }
            }
            context.DrawRectangle(null, FramePen, new Rect(origin, new Size(unit, unit)));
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
                    var selected = ReferenceEquals(strip, editor.Current);
                    context.DrawRectangle(null, Shadow, rect);
                    context.DrawRectangle(null, selected ? Highlight : Outline, rect);
                    if (selected && i == 0)
                    {
                        context.DrawRectangle(null, Shadow, rect.Inflate(3));
                        context.DrawRectangle(null, StartMarker, rect.Inflate(3));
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
