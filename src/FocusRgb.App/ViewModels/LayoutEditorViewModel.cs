using System.ComponentModel;
using Avalonia.Media;
using FocusRgb.Core.Commands;
using FocusRgb.Core.Configuration;
using FocusRgb.Core.Rendering;

namespace FocusRgb.App.ViewModels
{
    public sealed class LayoutDeviceViewModel(Strip strip) : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;
        public string Name { get; } = (strip.DeviceId switch
        {
            "virtual-strip" => "Monitor strip",
            "virtual-wall" => "Wall strip",
            "virtual-desk" => "Desk strip",
            _ => $"{strip.DeviceId} / {strip.ZoneId}"
        }) + $"  ({strip.Leds.Length})";
        public string Mode { get; private set; } = "";
        public Color Swatch { get; private set; } = Colors.Transparent;

        internal void Refresh(Strip current, Rgb? color)
        {
            var mode = current.Excluded ? "Excluded" : current.Placement is null ? "Direct only" : "Canvas";
            if (mode != Mode)
            {
                Mode = mode;
                PropertyChanged?.Invoke(this, new(nameof(Mode)));
            }
            var swatch = color is { } c ? Color.FromRgb(c.R, c.G, c.B) : Colors.Transparent;
            if (Swatch != swatch)
            {
                Swatch = swatch;
                PropertyChanged?.Invoke(this, new(nameof(Swatch)));
            }
        }
    }

    public sealed class LayoutEditorViewModel : INotifyPropertyChanged
    {
        private readonly ApplicationStateService? _service;
        private readonly Action<NativeLayoutsDocument> _saved;
        private readonly InMemoryFrameSink _sink = new();
        private readonly Dictionary<int, Placement> _placements = [];
        private NativeLayoutsDocument _document;
        private NativeLayout? _original;
        private int _index;
        private Preset _effect = OfflineRenderer.Presets[0];
        private bool _busy;

        internal LayoutEditorViewModel(NativeLayoutsDocument document, BuiltInSelection choice,
            ApplicationStateService? service, Action<NativeLayoutsDocument> saved)
        {
            _document = document;
            _service = service;
            _saved = saved;
            _effect = Effects.FirstOrDefault(e => e.Id == choice.EffectId) ?? _effect;
            Load(Layouts.FirstOrDefault(l => l.Id == choice.LayoutId) ?? Layouts.FirstOrDefault());
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        public NativeLayout[] Layouts => _document.Layouts;
        public NativeLayout Draft { get; private set; } = null!;
        public LayoutDeviceViewModel[] Devices { get; private set; } = [];
        public RgbFrame? Frame => _sink.Latest;
        public IReadOnlyList<Preset> Effects { get; } = OfflineRenderer.Presets;
        public bool IsDirty => _original is null ? Draft.Strips.Length > 0 || Name.Length > 0
            : Name != _original.Name || !Draft.Strips.SequenceEqual(_original.Strips);
        public bool CanEdit => !_busy;
        public bool CanSwitch => !_busy && !IsDirty;
        public bool CanRemove => CanSwitch && _original is not null;
        public string Status { get; private set; } = "";
        public bool Grid { get; private set; }
        public double Zoom { get; private set; } = 1;
        public double PanX { get; private set; }
        public double PanY { get; private set; }
        public string ZoomLabel => $"{Zoom:P0}";
        public Strip? Current => Draft.Strips.ElementAtOrDefault(_index);
        public bool HasDevice => Current is not null;
        public bool CanTransform => Current is { Excluded: false, Placement: not null };
        public bool Included => Current is { Excluded: false };
        public bool Direct => Current is { Placement: null };
        public bool Reversed => Current?.Reversed == true;
        public string Position => Current?.Placement is { } p
            ? $"{CanvasGrid.Pixel(p.X):0}, {CanvasGrid.Pixel(p.Y):0}" : "";
        public string Rotation => $"{Current?.Placement?.Rotation:0.##}°";
        public string ScaleX => $"{Current?.Placement?.ScaleX:0.###}";
        public string ScaleY => $"{Current?.Placement?.ScaleY:0.###}";

        public NativeLayout? Selected
        {
            get => _original;
            set
            {
                if (value is not null && value != _original && CanSwitch)
                {
                    Load(value);
                }
            }
        }

        public int Index
        {
            get => _index;
            set
            {
                if (value >= 0 && value < Devices.Length && value != _index)
                {
                    _index = value;
                    Notify();
                }
            }
        }

        public string Name
        {
            get => Draft.Name;
            set
            {
                if (!_busy && value != Draft.Name)
                {
                    Draft = Draft with { Name = value };
                    Notify();
                }
            }
        }

        public Preset Effect
        {
            get => _effect;
            set
            {
                if (value is not null && value != _effect)
                {
                    _effect = value;
                    Phase = 0;
                    Render();
                }
            }
        }

        private void Load(NativeLayout? layout, string message = "")
        {
            _original = layout;
            Draft = layout ?? new("starter", "", []);
            _placements.Clear();
            _index = Draft.Strips.Length == 0 ? -1 : 0;
            Status = message;
            ResetDevices();
        }

        private void ResetDevices()
        {
            CanAdd = Missing().Any();
            Devices = Draft.Strips.Select(s => new LayoutDeviceViewModel(s)).ToArray();
            Render();
        }

        private void Notify() => PropertyChanged?.Invoke(this, new(null));

        public double Phase { get; private set; }

        public void SetPhase(double phase)
        {
            if (!double.IsFinite(phase))
            {
                throw new ArgumentOutOfRangeException(nameof(phase));
            }
            Phase = phase - Math.Floor(phase);
            Render(phaseOnly: true);
        }

        private void Render(bool phaseOnly = false)
        {
            OfflineRenderer.Render("preview", Draft, Effect, _sink, snapToGrid: true, phase: Phase);
            var frame = Frame;
            var offset = 0;
            for (var i = 0; i < Devices.Length; i++)
            {
                var strip = Draft.Strips[i];
                Rgb? color = null;
                if (!strip.Excluded && frame is not null)
                {
                    color = frame.Samples[offset].Color;
                    // Show a scan hit anywhere on the device, including a non-leading LED.
                    if (Effect.IsScan)
                    {
                        foreach (var sample in frame.Samples.AsSpan(offset, strip.Leds.Length))
                        {
                            if (sample.Color == Effect.Stops[0])
                            {
                                color = sample.Color;
                                break;
                            }
                        }
                    }
                }
                Devices[i].Refresh(strip, color);
                if (!strip.Excluded)
                {
                    offset += strip.Leds.Length;
                }
            }
            if (phaseOnly)
            {
                PropertyChanged?.Invoke(this, new(nameof(Phase)));
                PropertyChanged?.Invoke(this, new(nameof(Frame)));
            }
            else
            {
                Notify();
            }
        }

        public bool CanAdd { get; private set; }

        private IEnumerable<Strip> Missing()
        {
            var known = Draft.Strips.Select(s => (s.DeviceId, s.ZoneId)).ToHashSet();
            // Prefer existing hardware identities and counts over the starter templates.
            return Layouts.SelectMany(l => l.Strips).Concat(NativeLayoutsDocument.CreateDefault().Layouts[0].Strips)
                .Where(s => known.Add((s.DeviceId, s.ZoneId)));
        }

        public void AddDevices()
        {
            Draft = Draft with { Strips = [.. Draft.Strips, .. Missing()] };
            _index = Math.Max(0, _index);
            ResetDevices();
        }

        private void Replace(Strip strip)
        {
            if (_busy || strip == Current)
            {
                return;
            }
            var strips = (Strip[])Draft.Strips.Clone();
            strips[_index] = strip;
            Draft = Draft with { Strips = strips };
            Status = "";
            Render();
        }

        public void ToggleIncluded()
        {
            if (Current is { } strip)
            {
                Replace(strip with { Excluded = !strip.Excluded });
            }
        }

        public void ToggleDirect()
        {
            if (Current is { } strip)
            {
                if (strip.Placement is { } p)
                {
                    _placements[_index] = p;
                }
                Replace(strip with { Placement = Direct ? _placements.GetValueOrDefault(_index, new(0, 0.5)) : null });
            }
        }

        public void Reverse()
        {
            if (Current is { } strip)
            {
                Replace(strip with { Reversed = !strip.Reversed });
            }
        }

        public void Transform(double dx = 0, double dy = 0, double angle = 0, double x = 1, double y = 1)
        {
            if (Current is { Excluded: false, Placement: { } p } strip)
            {
                var next = new Placement(p.X + dx, p.Y + dy, (p.Rotation + angle) % 360, p.ScaleX * x, p.ScaleY * y);
                if (next.ScaleX > 0 && next.ScaleY > 0 && double.IsFinite(next.ScaleX) && double.IsFinite(next.ScaleY)
                    && double.IsFinite(next.X) && double.IsFinite(next.Y))
                {
                    Replace(strip with { Placement = next });
                }
            }
        }

        public void RotateLeft() => Transform(angle: -5);
        public void RotateRight() => Transform(angle: 5);
        public void ShrinkX() => Transform(x: 1 / 1.1);
        public void GrowX() => Transform(x: 1.1);
        public void ShrinkY() => Transform(y: 1 / 1.1);
        public void GrowY() => Transform(y: 1.1);

        public void ToggleGrid()
        {
            Grid = !Grid;
            Notify();
        }

        internal void Pan(double dx, double dy)
        {
            if (Zoom > 1)
            {
                PanX += dx;
                PanY += dy;
                Notify();
            }
        }

        public void ZoomIn() => SetZoom(Zoom + 0.05);
        public void ZoomOut() => SetZoom(Zoom - 0.05);
        public void ResetZoom() => SetZoom(1);
        private void SetZoom(double value)
        {
            Zoom = Math.Round(Math.Clamp(value, 0.25, 8), 2);
            if (Zoom <= 1)
            {
                PanX = 0;
                PanY = 0;
            }
            Notify();
        }

        public void Cancel() => Load(_original);
        public Task SaveAsync() => PersistAsync(false, false);
        public Task SaveAsAsync() => PersistAsync(true, false);
        public Task RemoveAsync() => PersistAsync(false, true);

        private async Task PersistAsync(bool copy, bool remove)
        {
            if (_busy || (remove && !CanRemove))
            {
                return;
            }
            if (_service is null || (!remove && string.IsNullOrWhiteSpace(Name)))
            {
                Status = _service is null ? "Layout storage unavailable." : "Enter a layout name.";
                Notify();
                return;
            }
            var edited = Draft with { Id = copy ? Guid.NewGuid().ToString("N") : Draft.Id, Name = Name.Trim() };
            var updated = _document with
            {
                Layouts = remove ? Layouts.Where(l => l.Id != edited.Id).ToArray()
                    : copy || _original is null ? [.. Layouts, edited]
                    : Layouts.Select(l => l.Id == edited.Id ? edited : l).ToArray()
            };
            _busy = true;
            Notify();
            try
            {
                var result = await _service.SaveLayoutsAsync(updated, remove ? edited.Id : null);
                if (!result.IsSuccess)
                {
                    Status = result.Error!.Message;
                    return;
                }
                _document = updated;
                // Populate the picker before it receives the newly saved selection.
                PropertyChanged?.Invoke(this, new(nameof(Layouts)));
                _saved(updated);
                Load(remove ? Layouts.FirstOrDefault() : edited, result.Warning?.Message ?? (remove ? "Removed." : "Saved."));
            }
            finally
            {
                _busy = false;
                Notify();
            }
        }
    }
}
