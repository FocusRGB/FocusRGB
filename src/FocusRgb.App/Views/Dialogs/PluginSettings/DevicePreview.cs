using FocusRgb.App.Plugins.Packages;
using static FocusRgb.App.Views.Dialogs.PluginSettings.SettingsForm;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.LogicalTree;
using FocusRgb.Core.Protocol;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Platform.Storage;

namespace FocusRgb.App.Views.Dialogs.PluginSettings
{
    internal sealed class DevicePreview(SettingsNode node) : StackPanel
    {
        private Bitmap? _image;
        internal bool AssetsLoaded { get; private set; }
        internal int MapBytes { get; private set; }
        internal int Pixels => _image is null ? 0 : _image.PixelSize.Width * _image.PixelSize.Height;

        internal void UnloadAssets()
        {
            Children.Clear();
            _image?.Dispose();
            _image = null;
            MapBytes = 0;
            AssetsLoaded = false;
        }

        private TextBlock Note(string text)
        {
            var block = new TextBlock { Text = SafeDisplayText(text), TextWrapping = TextWrapping.Wrap };
            Children.Add(block);
            return block;
        }

        internal void LoadAssets(string directory, IReadOnlyList<DriverDevice> devices, int pixels, int bytes)
        {
            AssetsLoaded = true;
            Spacing = 6;
            if (node.Title is { } title) { Note(title).FontWeight = FontWeight.SemiBold; }
            if (node.Description is { } description) { Note(description); }
            if (node.Image is { } image)
            {
                try { _image = DeviceViewAssets.Image(directory, image, pixels); }
                catch (Exception) { Note("Device image unavailable or exceeds the image limits."); }
            }
            var readout = Note("");
            var surface = new LedSurface(_image, node.Inset, readout);
            var frame = new Border
            {
                BorderBrush = new SolidColorBrush(Colors.Gray, 0.4),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(8),
                Child = surface
            };
            frame.Bind(IsVisibleProperty, surface.GetObservable(IsVisibleProperty));
            Children.Insert(Children.IndexOf(readout), frame);
            if (node.LedsFile is { } file)
            {
                try
                {
                    surface.ShowZones(DeviceViewAssets.Zones(directory, file, bytes, out var size));
                    MapBytes = size;
                }
                catch (Exception)
                {
                    surface.IsVisible = _image is not null;
                    readout.Text = "LED map unavailable or invalid.";
                }
            }
            else if (devices.Count > 1)
            {
                var selector = new ComboBox
                {
                    ItemsSource = devices.Select(device => SafeDisplayText(device.DisplayName)).ToArray(),
                    SelectedIndex = 0
                };
                Children.Insert(Children.IndexOf(frame), selector);
                selector.SelectionChanged += (_, _) =>
                {
                    if (selector.SelectedIndex >= 0) { surface.ShowZones(devices[selector.SelectedIndex].Zones); }
                };
                surface.ShowZones(devices[0].Zones);
            }
            else
            {
                surface.ShowZones(devices.Count == 0 ? [] : devices[0].Zones);
            }
        }
    }

    internal sealed class LedSurface(Bitmap? image, DeviceInset? inset, TextBlock readout) : Control
    {
        private readonly List<(DriverLed Led, string Zone, int Index)> _points = [];
        private static readonly Pen Outline = new(Brushes.Black, 1.5);
        private const double MarginSize = 8;
        private Rect _extent;
        private int _hovered = -1;
        private int _pinned = -1;
        internal TextBlock Readout { get; } = readout;

        internal void ShowZones(DriverZone[] zones)
        {
            _points.Clear();
            _hovered = _pinned = -1;
            var index = 0;
            foreach (var zone in zones)
            {
                foreach (var led in zone.Leds ?? [])
                {
                    if (_points.Count == DeviceViewAssets.MaxLeds) { break; }
                    _points.Add((led, zone.ZoneId, index++));
                }
                if (zone.Leds is null) { index += zone.LedCount; }
            }
            if (image is null && _points.Count > 0)
            {
                _extent = new Rect(
                    new Point(_points.Min(p => p.Led.X), _points.Min(p => p.Led.Y)),
                    new Point(_points.Max(p => p.Led.X), _points.Max(p => p.Led.Y)));
            }
            IsVisible = image is not null || _points.Count > 0;
            Readout.Text = _points.Count == 0 ? "No 2D LEDs available. Check that the driver is running." : "";
            InvalidateMeasure();
            InvalidateVisual();
        }

        protected override Size MeasureOverride(Size availableSize)
        {
            if (image is not null) { return new Size(0, 220); }
            var width = Math.Max(0, availableSize.Width - 2 * MarginSize);
            if (_extent.Height == 0) { return new Size(0, 96); }
            if (_extent.Width == 0) { return new Size(0, 220); }
            var height = width * _extent.Height / _extent.Width;
            if (inset is not null) { height *= inset.Width / inset.Height; }
            return new Size(0, Math.Clamp(height + 2 * MarginSize, 96, 220));
        }

        private Rect Fit()
        {
            var area = new Rect(Bounds.Size);
            if (image is null) { return area.Deflate(new Thickness(MarginSize)); }
            var scale = Math.Min(area.Width / image.Size.Width, area.Height / image.Size.Height);
            return area.CenterRect(new Rect(image.Size * scale));
        }

        private Rect Map()
        {
            var area = Fit();
            if (inset is not null)
            {
                area = new Rect(area.X + inset.X * area.Width, area.Y + inset.Y * area.Height,
                    inset.Width * area.Width, inset.Height * area.Height);
            }
            if (image is not null) { return area; }
            var scale = Math.Min(_extent.Width > 0 ? area.Width / _extent.Width : double.PositiveInfinity,
                _extent.Height > 0 ? area.Height / _extent.Height : double.PositiveInfinity);
            if (!double.IsFinite(scale)) { scale = 0; }
            return new Rect(area.Center.X - scale * _extent.Center.X, area.Center.Y - scale * _extent.Center.Y, scale, scale);
        }

        private static Point Position(Rect area, DriverLed led) =>
            new(area.X + area.Width * led.X, area.Y + area.Height * led.Y);

        public override void Render(DrawingContext context)
        {
            context.DrawRectangle(Brushes.Transparent, null, new Rect(Bounds.Size));
            if (image is not null) { context.DrawImage(image, Fit()); }
            var area = Map();
            for (var i = 0; i < _points.Count; i++)
            {
                var fill = i == _hovered ? Brushes.White : i == _pinned ? Brushes.Gold : Brushes.DeepSkyBlue;
                var radius = i == _hovered || i == _pinned ? 6 : 4;
                context.DrawEllipse(fill, Outline, Position(area, _points[i].Led), radius, radius);
            }
        }

        private int Inspect(Point cursor)
        {
            var area = Map();
            double nearest = 9;
            var hit = -1;
            for (var i = 0; i < _points.Count; i++)
            {
                var distance = ((Vector)(Position(area, _points[i].Led) - cursor)).Length;
                if (distance > nearest) { continue; }
                nearest = distance;
                hit = i;
            }
            return hit;
        }

        private void UpdateInspection(int hovered, bool pin = false)
        {
            if (_hovered == hovered && (!pin || _pinned == hovered)) { return; }
            _hovered = hovered;
            if (pin) { _pinned = hovered; }
            InvalidateVisual();
            var hit = _hovered >= 0 ? _hovered : _pinned;
            if (hit < 0) { Readout.Text = ""; return; }
            var (led, zone, index) = _points[hit];
            Readout.Text = SafeDisplayText($"{led.Label}  ID {led.Id}  Zone {zone}  Index {index}");
        }

        protected override void OnPointerMoved(Avalonia.Input.PointerEventArgs e)
        {
            base.OnPointerMoved(e);
            UpdateInspection(Inspect(e.GetPosition(this)));
        }

        protected override void OnPointerExited(Avalonia.Input.PointerEventArgs e)
        {
            base.OnPointerExited(e);
            UpdateInspection(-1);
        }

        protected override void OnPointerPressed(Avalonia.Input.PointerPressedEventArgs e)
        {
            base.OnPointerPressed(e);
            UpdateInspection(Inspect(e.GetPosition(this)), pin: true);
        }
    }

}
