using System.ComponentModel;
using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Media;
using FocusRgb.Core.Commands;
using FocusRgb.Core.Configuration;
using FocusRgb.Core.Rendering;
using FocusRgb.Core.Protocol;

namespace FocusRgb.App.ViewModels.Items
{
    public sealed class LayoutDeviceViewModel(Strip strip, int index, string? label = null, int? count = null) : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;
        internal int Index { get; } = index;
        public string Label { get; } = label ?? strip.DeviceId switch
        {
            "virtual-strip" => "Monitor strip",
            "virtual-wall" => "Wall strip",
            "virtual-desk" => "Desk strip",
            _ => $"{strip.DeviceId} / {strip.ZoneId}"
        };
        private readonly int _count = count ?? strip.Leds.Length;
        public string Name => $"{Label}  ({_count})";
        public string? GroupHeading { get; private set; }
        public Thickness GroupBorder { get; internal set; }
        public CornerRadius GroupCorners { get; internal set; }

        internal void SetHeading(string name)
        {
            GroupHeading = name;
            PropertyChanged?.Invoke(this, new(nameof(GroupHeading)));
        }
        public bool Grouped { get; internal set; }
        public bool Highlighted { get; private set; }

        internal void Highlight(bool value)
        {
            if (Highlighted != value)
            {
                Highlighted = value;
                PropertyChanged?.Invoke(this, new(nameof(Highlighted)));
            }
        }

        public string Mode { get; private set; } = "Not on canvas";
        public bool CanQuickAdd => Mode is "Not on canvas" or "Disabled";
        public Color Swatch { get; private set; } = Colors.Transparent;

        internal void RefreshMode(Strip current, bool hidden)
        {
            var mode = current.Placement is null ? "Not on canvas" : current.Excluded ? "Disabled" : hidden ? "Hidden" : "Canvas";
            if (mode != Mode)
            {
                Mode = mode;
                PropertyChanged?.Invoke(this, new(nameof(Mode)));
                PropertyChanged?.Invoke(this, new(nameof(CanQuickAdd)));
            }
        }

        internal void RefreshSwatch(Rgb? color)
        {
            var swatch = color is { } c ? Color.FromRgb(c.R, c.G, c.B) : Colors.Transparent;
            if (Swatch != swatch)
            {
                Swatch = swatch;
                PropertyChanged?.Invoke(this, new(nameof(Swatch)));
            }
        }
    }

}
