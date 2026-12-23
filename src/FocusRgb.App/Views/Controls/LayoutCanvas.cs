using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FocusRgb.App.ViewModels.Items;
using FocusRgb.App.ViewModels.Pages;
using FocusRgb.Core.Rendering;

namespace FocusRgb.App.Views.Controls
{
    public sealed class LayoutCanvas : Control
    {
        private static readonly IBrush BackgroundBrush = Brush.Parse("#101722");
        private static readonly IBrush LabelBackground = Brush.Parse("#CC0B1220");
        private readonly Dictionary<string, FormattedText> _labels = [];
        private LayoutDeviceViewModel[]? _labelDevices;
        private readonly List<Rect> _labelBounds = [];
        private static readonly Pen GridPen = new(Brush.Parse("#4064758A"), 0.75);
        private static readonly Pen FramePen = new(Brush.Parse("#99A0AEC0"));
        private static readonly Pen Shadow = new(Brush.Parse("#CD080F1A"), 2.5);
        private static readonly Pen Outline = new(Brush.Parse("#BBDCE6F2"), 0.85);
        private const double DevicePadding = 6;
        private const double GroupPadding = 11;
        private static readonly Pen GroupOutline = new(Brush.Parse("#D0658BAF"), 1.5);
        private static readonly Pen ActiveGroupOutline = new(Brushes.DeepSkyBlue, 2);
        private readonly Dictionary<LayoutGroup, Rect> _groupBounds = [];
        private static readonly Pen Highlight = new(Brushes.White, 1.35);
        private static readonly Pen StartMarker = new(Brushes.DeepSkyBlue, 1.5);
        internal static readonly DataFormat<LayoutDeviceViewModel> DeviceFormat =
            DataFormat.CreateInProcessFormat<LayoutDeviceViewModel>("focusrgb-layout-device");
        private SolidColorBrush[] _columns = [];
        private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(33) };
        private long _lastTick;
        internal bool IsAnimationTimerRunning => _timer.IsEnabled;
        private LayoutEditorViewModel? _editor;
        private Point? _drag;
        private Vector _moveOffset;
        private readonly Dictionary<Strip, Rect[]> _moveRects = [];
        private bool _panning;
        private (LayoutGroupGeometry.Spacing Start, Vector Span, Point2D Pivot, LayoutGroupGeometry.Spacing Current)? _resize;

        internal IEnumerable<(Rect Box, Vector Span, Point2D Pivot)> Handles()
        {
            if (_editor?.Spacing is not { } spacing || spacing.X.Length + spacing.Y.Length == 0)
            {
                yield break;
            }
            var b = spacing.Footprint;
            var bounds = new Rect(Origin.X + CanvasGrid.Pixel(b.Left, GridSize) * Cell,
                Origin.Y + CanvasGrid.Pixel(b.Top, GridSize) * Cell,
                (CanvasGrid.Pixel(b.Right, GridSize) - CanvasGrid.Pixel(b.Left, GridSize) + 1) * Cell,
                (CanvasGrid.Pixel(b.Bottom, GridSize) - CanvasGrid.Pixel(b.Top, GridSize) + 1) * Cell).Inflate(
                    _editor.ActiveGroup is null ? DevicePadding : GroupPadding);
            for (var x = -1; x <= 1; x++)
            {
                for (var y = -1; y <= 1; y++)
                {
                    if (x == 0 && y == 0) { continue; }
                    var center = bounds.Center + new Vector(x * bounds.Width / 2, y * bounds.Height / 2);
                    var pivot = new Point2D(x > 0 ? b.Left : x < 0 ? b.Right : b.Center.X,
                        y > 0 ? b.Top : y < 0 ? b.Bottom : b.Center.Y);
                    var span = new Vector(x * Math.Max(Cell, b.Width * Unit),
                        y * Math.Max(Cell, b.Height * Unit));
                    yield return (new Rect(center.X - 4, center.Y - 4, 8, 8), span, pivot);
                }
            }
        }

        private Point? _anchor;
        private Rect? _marquee;
        private static readonly IBrush MarqueeFill = Brush.Parse("#403894FF");
        private double Unit => Math.Max(1, Math.Min(Bounds.Width, Bounds.Height) - 24) * (_editor?.Zoom ?? 1);
        private int GridSize => _editor?.GridSize ?? CanvasGrid.Size;
        public double Cell => Unit / GridSize;
        private Point Origin => new((Bounds.Width - Unit) / 2 + (_editor?.PanX ?? 0),
            (Bounds.Height - Unit) / 2 + (_editor?.PanY ?? 0));

        public LayoutCanvas()
        {
            ClipToBounds = true;
            Focusable = true;
            DragDrop.SetAllowDrop(this, true);
            DragDrop.AddDragOverHandler(this, DeviceDrag);
            DragDrop.AddDropHandler(this, DeviceDrag);
            PointerExited += (_, _) => ToolTip.SetTip(this, null);
            ContextRequested += (_, e) =>
            {
                if (_editor is { } editor && e.TryGetPosition(this, out var point))
                {
                    var hit = HitLed(point)?.Strip ?? -1;
                    if (hit >= 0)
                    {
                        editor.Select(hit, context: true);
                        OpenDeviceMenu(this, editor);
                        e.Handled = true;
                    }
                }
            };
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

        private void DeviceDrag(object? sender, DragEventArgs e)
        {
            var device = e.DataTransfer.TryGetValue(DeviceFormat);
            var offset = e.GetPosition(this) - Origin;
            e.DragEffects = DragDropEffects.None;
            if (_editor is { CanEdit: true } editor && device is { CanQuickAdd: true }
                && editor.Devices.ElementAtOrDefault(device.Index) == device
                && offset.X >= 0 && offset.X < Unit && offset.Y >= 0 && offset.Y < Unit)
            {
                e.DragEffects = DragDropEffects.Move;
                if (e.RoutedEvent == DragDrop.DropEvent)
                {
                    editor.AddOrEnable(device, new Point2D(offset.X / Unit, offset.Y / Unit));
                }
            }
            e.Handled = true;
        }

        public Rect LedBounds(Strip strip, int index)
        {
            var p = strip.SamplePosition(index);
            return new(Origin.X + CanvasGrid.Pixel(p.X, GridSize) * Cell,
                Origin.Y + CanvasGrid.Pixel(p.Y, GridSize) * Cell, Cell, Cell);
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
            if (_columns.Length != editor.GridSize)
            {
                _columns = Enumerable.Range(0, editor.GridSize).Select(_ => new SolidColorBrush()).ToArray();
            }
            // All built-in effects are constant along Y. Sample the same column centers as the grid.
            using (context.PushRenderOptions(new RenderOptions { EdgeMode = EdgeMode.Aliased }))
            {
                for (var i = 0; i < _columns.Length; i++)
                {
                    var color = editor.Effect.Sample(new(CanvasGrid.Center(i, GridSize), 0.5), editor.Phase, GridSize);
                    _columns[i].Color = Color.FromRgb(color.R, color.G, color.B);
                    context.FillRectangle(_columns[i], new Rect(origin.X + i * cell, origin.Y, cell, unit));
                }
            }
            if (editor.Grid)
            {
                for (var i = 1; i < GridSize; i++)
                {
                    var x = origin.X + i * cell;
                    var y = origin.Y + i * cell;
                    context.DrawLine(GridPen, new(x, origin.Y), new(x, origin.Y + unit));
                    context.DrawLine(GridPen, new(origin.X, y), new(origin.X + unit, y));
                }
            }
            context.DrawRectangle(null, FramePen, new Rect(origin, new Size(unit, unit)));
            if (_labelDevices != editor.Devices)
            {
                _labels.Clear();
                _labelDevices = editor.Devices;
            }
            _labelBounds.Clear();
            _groupBounds.Clear();
            foreach (var index in VisibleStrips(editor).OrderBy(i => i == editor.Index))
            {
                var strip = editor.Draft.Strips[index];
                var selected = editor.IsSelected(index);
                _moveRects.TryGetValue(strip, out var frozen);
                var offset = selected ? _moveOffset : default;
                using var translation = offset == default ? (DrawingContext.PushedState?)null
                    : context.PushTransform(Matrix.CreateTranslation(offset));
                var viewport = new Rect(Bounds.Size).Translate(-offset);
                var first = frozen?[0] ?? LedBounds(strip, 0);
                var bounds = first;
                for (var i = 0; i < strip.Leds.Length; i++)
                {
                    var rect = frozen?[i] ?? LedBounds(strip, i);
                    bounds = bounds.Union(rect);
                    if (!rect.Intersects(viewport))
                    {
                        continue;
                    }
                    context.DrawRectangle(null, Shadow, rect);
                    context.DrawRectangle(null, selected ? Highlight : Outline, rect);
                    if (selected && i == 0)
                    {
                        context.DrawRectangle(null, Shadow, rect.Inflate(3));
                        context.DrawRectangle(null, StartMarker, rect.Inflate(3));
                    }
                }
                var border = bounds.Inflate(DevicePadding);
                context.DrawRectangle(null, selected ? ActiveGroupOutline : GroupOutline, border, 4, 4);
                if (editor.GroupOf(index) is { } group)
                {
                    _groupBounds[group] = _groupBounds.TryGetValue(group, out var previous)
                        ? previous.Union(bounds) : bounds;
                }
                if (bounds.Intersects(viewport))
                {
                    DrawLabel(context, editor.Devices[index].Label, first, selected);
                }
            }
            foreach (var (group, bounds) in _groupBounds)
            {
                var outline = bounds.Inflate(GroupPadding);
                var active = group == editor.ActiveGroup;
                var offset = active ? _moveOffset : default;
                if (outline.Translate(offset).Intersects(new Rect(Bounds.Size)))
                {
                    using var translation = offset == default ? (DrawingContext.PushedState?)null
                        : context.PushTransform(Matrix.CreateTranslation(offset));
                    context.DrawRectangle(null, active ? ActiveGroupOutline : GroupOutline, outline, 6, 6);
                    DrawLabel(context, editor.DisplayName(group), outline, active, cache: false);
                }
            }
            foreach (var handle in Handles())
            {
                context.DrawRectangle(null, ActiveGroupOutline, handle.Box.Translate(_moveOffset));
            }
            if (_marquee is { } area)
            {
                context.DrawRectangle(MarqueeFill, StartMarker, area);
            }
        }

        private void DrawLabel(DrawingContext context, string label, Rect bounds, bool selected, bool cache = true)
        {
            if (!cache || !_labels.TryGetValue(label, out var text))
            {
                text = new FormattedText(label, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                    Typeface.Default, 12, Brushes.White)
                {
                    MaxLineCount = 1,
                    Trimming = TextTrimming.CharacterEllipsis
                };
                if (cache)
                {
                    _labels.Add(label, text);
                }
            }
            var left = Math.Max(1, Origin.X + 1);
            var right = Math.Min(Bounds.Width, Origin.X + Unit) - 1;
            var available = Math.Max(1, right - left - 14);
            if (text.MaxTextWidth != available)
            {
                text.MaxTextWidth = available;
            }
            var width = text.Width + 14;
            var height = text.Height + 6;
            var top = Math.Max(1, Origin.Y + 1);
            var bottom = Math.Min(Bounds.Height, Origin.Y + Unit) - 1;
            var x = Math.Clamp(bounds.Center.X - width / 2, left, Math.Max(left, right - width));
            var y = Math.Clamp(bounds.Top - height - 5, top, Math.Max(top, bottom - height));
            var pill = new Rect(Math.Round(x), Math.Round(y), width, height);
            // Stacked strips can have identical bounds. Keep their labels separate.
            while (_labelBounds.Any(pill.Intersects) && pill.Y - height - 2 >= top)
            {
                pill = pill.Translate(new Vector(0, -Math.Ceiling(height + 2)));
            }
            while (_labelBounds.Any(pill.Intersects) && pill.Bottom + height + 2 <= bottom)
            {
                pill = pill.Translate(new Vector(0, Math.Ceiling(height + 2)));
            }
            _labelBounds.Add(pill);
            context.DrawRectangle(LabelBackground, selected ? FramePen : null, pill, 8, 8);
            context.DrawText(text, new Point(pill.X + 7, pill.Y + 3));
        }

        internal static void OpenDeviceMenu(Control target, LayoutEditorViewModel editor)
        {
            var menu = new ContextMenu();
            void Add(string header, Action action, bool enabled = true)
            {
                var item = new MenuItem { Header = header, IsEnabled = enabled };
                item.Click += (_, _) => action();
                menu.Items.Add(item);
            }

            if (editor.Multiple)
            {
                if (editor.CanGroup)
                {
                    Add("Group selected", editor.GroupSelected);
                    menu.Items.Add(new Separator());
                }
                Add("Enable", () => editor.EditSelection(enabled: true));
                Add("Disable", () => editor.EditSelection(enabled: false));
                Add("Hide on canvas", () => editor.EditSelection(hidden: true));
                Add("Show on canvas", () => editor.EditSelection(hidden: false));
                Add("Remove from canvas", () => editor.EditSelection(remove: true));
            }
            else if (editor.IsPlaced)
            {
                if (editor.ActiveGroup is not null)
                {
                    Add("Ungroup", () => editor.Ungroup(false));
                    Add("Remove from group", () => editor.Ungroup(true));
                    Add("Stack on top", editor.Stack);
                    Add("Align horizontally", () => editor.Align(true));
                    Add("Align vertically", () => editor.Align(false));
                    menu.Items.Add(new Separator());
                }
                Add("Reset Device in Layout", editor.ResetSelected);
                Add("Reverse", editor.Reverse, editor.CanReverse);
                Add(editor.Hidden ? "Show on canvas" : "Hide on canvas", editor.ToggleHidden, editor.CanHide);
                Add(editor.Enabled ? "Disable" : "Enable", editor.ToggleEnabled);
                Add("Remove from canvas", editor.RemoveFromCanvas);
            }
            else
            {
                Add("Add to canvas", editor.AddToCanvas);
            }
            target.ContextMenu = menu;
            menu.Closed += (_, _) => target.ContextMenu = null;
            menu.Open(target);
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
            var hit = buttons.IsMiddleButtonPressed ? -1 : (HitLed(point)?.Strip ?? -1);
            _panning = buttons.IsMiddleButtonPressed;
            if (_panning && editor.Zoom <= 1)
            {
                return;
            }
            if (!_panning && !e.KeyModifiers.HasFlag(KeyModifiers.Control))
            {
                foreach (var handle in Handles())
                {
                    if (handle.Box.Contains(point))
                    {
                        _resize = (editor.Spacing!, handle.Span, handle.Pivot, editor.Spacing!);
                        break;
                    }
                }
            }
            if (_resize is null && hit >= 0)
            {
                var toggle = e.KeyModifiers.HasFlag(KeyModifiers.Control);
                editor.Select(hit, toggle);
                if (toggle)
                {
                    e.Handled = true;
                    return;
                }
                foreach (var index in VisibleStrips(editor).Where(editor.IsSelected))
                {
                    var strip = editor.Draft.Strips[index];
                    _moveRects[strip] = Enumerable.Range(0, strip.Leds.Length).Select(i => LedBounds(strip, i)).ToArray();
                }
            }
            else if (!_panning && _resize is null)
            {
                _anchor = point;
            }
            ToolTip.SetTip(this, null);
            _drag = point;
            e.Pointer.Capture(this);
            e.Handled = true;
        }

        private static IEnumerable<int> VisibleStrips(LayoutEditorViewModel editor) =>
            Enumerable.Range(0, editor.Draft.Strips.Length).Where(i =>
                editor.Available(editor.Draft.Strips[i]) && !editor.IsHidden(i) && editor.Draft.Strips[i] is { Excluded: false, Placement: not null });

        internal (int Strip, int Led)? HitLed(Point point)
        {
            if (_editor is not { } editor)
            {
                return null;
            }
            foreach (var index in VisibleStrips(editor).Reverse().OrderByDescending(i => i == editor.Index))
            {
                var strip = editor.Draft.Strips[index];
                for (var i = 0; i < strip.Leds.Length; i++)
                {
                    if (LedBounds(strip, i).Contains(point))
                    {
                        return (index, i);
                    }
                }
            }
            return null;
        }

        protected override void OnPointerMoved(PointerEventArgs e)
        {
            base.OnPointerMoved(e);
            if (_drag is null && _editor is { } model)
            {
                var tip = HitLed(e.GetPosition(this)) is { } hit
                    ? model.LedTooltip(hit.Strip, hit.Led) : null;
                if (!Equals(ToolTip.GetTip(this), tip))
                {
                    ToolTip.SetTip(this, tip);
                }
            }
            if (_drag is { } start && _editor is { } editor)
            {
                var point = e.GetPosition(this);
                var delta = point - start;
                if (_resize is { } drag)
                {
                    if (editor.Spacing == drag.Current)
                    {
                        var r = drag.Span;
                        var x = r.X == 0 ? 1 : 1 + delta.X / r.X;
                        var y = r.Y == 0 ? 1 : 1 + delta.Y / r.Y;
                        if (editor.AspectLocked || drag.Start.X.Length == 0 || drag.Start.Y.Length == 0)
                        {
                            x = y = 1 + (delta.X * r.X + delta.Y * r.Y) / (r.X * r.X + r.Y * r.Y);
                        }
                        editor.ApplyScale(drag.Start, x, y, pivot: drag.Pivot);
                        _resize = drag with { Current = editor.Spacing! };
                    }
                    e.Handled = true;
                    return;
                }
                if (_anchor is { } anchor)
                {
                    _marquee = new Rect(anchor, point).Normalize();
                    InvalidateVisual();
                }
                else if (_panning)
                {
                    editor.Pan(delta.X, delta.Y);
                }
                else
                {
                    _moveOffset = delta;
                    InvalidateVisual();
                    e.Handled = true;
                    return;
                }
                _drag = point;
                e.Handled = true;
            }
        }

        protected override void OnPointerReleased(PointerReleasedEventArgs e)
        {
            base.OnPointerReleased(e);
            if (_drag is { } start)
            {
                _drag = null;
                _moveOffset = default;
                _moveRects.Clear();
                if (_anchor is { } anchor && _editor is { } editor)
                {
                    var area = new Rect(anchor, e.GetPosition(this)).Normalize();
                    editor.SelectArea(VisibleStrips(editor).Where(index =>
                    {
                        var strip = editor.Draft.Strips[index];
                        return Enumerable.Range(0, strip.Leds.Length).Any(i => area.Intersects(LedBounds(strip, i)));
                    }));
                }
                else if (_anchor is null && !_panning && _resize is null && _editor is { } target)
                {
                    var delta = e.GetPosition(this) - start;
                    var cells = new Vector(Math.Round(delta.X / Cell), Math.Round(delta.Y / Cell));
                    if (cells != default)
                    {
                        target.Transform(cells.X / GridSize, cells.Y / GridSize);
                    }
                }
                _anchor = null;
                _marquee = null;
                _resize = null;
                e.Pointer.Capture(null);
                InvalidateVisual();
                e.Handled = true;
            }
        }

        protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
        {
            _resize = null;
            _drag = null;
            _moveOffset = default;
            _moveRects.Clear();
            _anchor = null;
            _marquee = null;
            InvalidateVisual();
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
            var step = 1d / GridSize;
            switch (e.Key)
            {
                case Key.Left: editor.Transform(dx: -step); break;
                case Key.Right: editor.Transform(dx: step); break;
                case Key.Up: editor.Transform(dy: -step); break;
                case Key.Down: editor.Transform(dy: step); break;
                case Key.Q: editor.RotateLeft(); break;
                case Key.E: editor.RotateRight(); break;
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
