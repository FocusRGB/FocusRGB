using System.ComponentModel;
using Avalonia.Media;
using FocusRgb.Core.Commands;
using FocusRgb.Core.Configuration;
using FocusRgb.Core.Rendering;

namespace FocusRgb.App.ViewModels
{
    public sealed class LayoutDeviceViewModel(Strip strip, int index) : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;
        internal int Index { get; } = index;
        public string Label { get; } = strip.DeviceId switch
        {
            "virtual-strip" => "Monitor strip",
            "virtual-wall" => "Wall strip",
            "virtual-desk" => "Desk strip",
            _ => $"{strip.DeviceId} / {strip.ZoneId}"
        };
        private readonly int _count = strip.Leds.Length;
        public string Name => $"{Label}  ({_count})";
        public string Mode { get; private set; } = "Not on canvas";
        public Color Swatch { get; private set; } = Colors.Transparent;

        internal void RefreshMode(Strip current, bool hidden)
        {
            var mode = current.Placement is null ? "Not on canvas" : current.Excluded ? "Disabled" : hidden ? "Hidden" : "Canvas";
            if (mode != Mode)
            {
                Mode = mode;
                PropertyChanged?.Invoke(this, new(nameof(Mode)));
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

    public sealed class LayoutEditorViewModel : INotifyPropertyChanged
    {
        private readonly ApplicationStateService? _service;
        private readonly Action<NativeLayoutsDocument> _saved;
        private readonly InMemoryFrameSink _sink = new();
        private readonly HashSet<int> _hidden = [];
        private readonly Dictionary<(string Layout, string Device, string Zone), Placement> _remembered = [];
        private readonly Strip[] _starters = NativeLayoutsDocument.CreateDefault().Layouts[0].Strips;
        private Strip[] _missing = [];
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
        public LayoutDeviceViewModel[] PlacedDevices { get; private set; } = [];
        public LayoutDeviceViewModel[] UnplacedDevices { get; private set; } = [];
        public LayoutDeviceViewModel? SelectedPlaced
        {
            get => IsPlaced ? Devices[_index] : null;
            set => SelectDevice(value);
        }

        public LayoutDeviceViewModel? SelectedUnplaced
        {
            get => CanAdd ? Devices[_index] : null;
            set => SelectDevice(value);
        }

        private void SelectDevice(LayoutDeviceViewModel? device)
        {
            if (device is not null && Devices.ElementAtOrDefault(device.Index) == device)
            {
                Index = device.Index;
            }
        }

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
        public Strip? Current => _index < Draft.Strips.Length
            ? Draft.Strips.ElementAtOrDefault(_index)
            : _missing.ElementAtOrDefault(_index - Draft.Strips.Length);
        public bool IsPlaced => Current?.Placement is not null;
        public bool CanAdd => Current is { Placement: null };
        public bool Enabled => CanHide;
        public bool CanHide => Current is { Excluded: false, Placement: not null };
        public bool Hidden => _hidden.Contains(_index);
        internal bool IsHidden(int index) => _hidden.Contains(index);
        public bool CanTransform => CanHide && !Hidden;
        public bool Reversed => IsPlaced && Current?.Reversed == true;
        public string Position => Current?.Placement is { } p
            ? $"{CanvasGrid.Pixel(p.X):0}, {CanvasGrid.Pixel(p.Y):0}" : "";
        public string Rotation => $"{Current?.Placement?.Rotation:0.##}°";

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
            _hidden.Clear();
            _index = Draft.Strips.Length == 0 ? -1 : 0;
            Status = message;
            ResetDevices();
        }

        private void ResetDevices()
        {
            _missing = Missing().Select(s => s with { Placement = null, Excluded = true }).ToArray();
            Devices = Draft.Strips.Concat(_missing).Select((s, i) => new LayoutDeviceViewModel(s, i)).ToArray();
            PlacedDevices = Devices.Where(d => Draft.Strips.ElementAtOrDefault(d.Index)?.Placement is not null).ToArray();
            UnplacedDevices = Devices.Except(PlacedDevices).ToArray();
            if (_index < 0 && Devices.Length > 0)
            {
                _index = 0;
            }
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
            for (var i = 0; i < Draft.Strips.Length; i++)
            {
                var strip = Draft.Strips[i];
                Rgb? color = null;
                if (!strip.Excluded && strip.Placement is not null && frame is not null)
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
                if (!phaseOnly)
                {
                    Devices[i].RefreshMode(strip, IsHidden(i));
                }
                Devices[i].RefreshSwatch(color);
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

        private IEnumerable<Strip> Missing()
        {
            var known = Draft.Strips.Select(s => (s.DeviceId, s.ZoneId)).ToHashSet();
            // Prefer existing hardware identities and counts over the starter templates.
            return Layouts.SelectMany(l => l.Strips).Concat(_starters)
                .Where(s => known.Add((s.DeviceId, s.ZoneId)));
        }

        private Placement DefaultPlacement(Strip strip)
        {
            var starter = _starters.FirstOrDefault(s => s.DeviceId == strip.DeviceId && s.ZoneId == strip.ZoneId);
            if (starter?.Placement is { } placement)
            {
                return placement;
            }
            var scale = strip.Placement?.ScaleX ?? Math.Max(1, strip.Leds.Length - 1) / (double)CanvasGrid.Size;
            return new Placement((1 - scale) / 2, CanvasGrid.Center(32), ScaleX: scale);
        }

        public void ResetSelected()
        {
            if (Current is { Placement: { } p } strip)
            {
                var start = DefaultPlacement(strip);
                Replace(strip with { Placement = p with { X = start.X, Y = start.Y, Rotation = 0 } });
            }
        }

        public void AddToCanvas()
        {
            if (_busy || Current is not { Placement: null } strip)
            {
                return;
            }
            var key = (Draft.Id, strip.DeviceId, strip.ZoneId);
            var placement = _remembered.GetValueOrDefault(key) ?? DefaultPlacement(strip);
            var placed = strip with { Placement = placement, Excluded = false };
            if (_index >= Draft.Strips.Length)
            {
                _index = Draft.Strips.Length;
                Draft = Draft with { Strips = [.. Draft.Strips, placed] };
                ResetDevices();
            }
            else
            {
                Replace(placed);
            }
        }

        public void RemoveFromCanvas()
        {
            if (!_busy && Current is { Placement: { } placement } strip)
            {
                _remembered[(Draft.Id, strip.DeviceId, strip.ZoneId)] = placement;
                _hidden.Remove(_index);
                Replace(strip with { Placement = null, Excluded = true });
            }
        }

        private void Replace(Strip strip)
        {
            if (_busy || strip == Current)
            {
                return;
            }
            var regroup = IsPlaced != (strip.Placement is not null);
            var strips = (Strip[])Draft.Strips.Clone();
            strips[_index] = strip;
            Draft = Draft with { Strips = strips };
            Status = "";
            if (regroup)
            {
                ResetDevices();
                return;
            }
            Render();
        }

        public void ToggleEnabled()
        {
            if (Current is { Placement: not null } strip)
            {
                Replace(strip with { Excluded = !strip.Excluded });
            }
        }

        public void ToggleHidden()
        {
            if (!CanHide || Current is not { } strip)
            {
                return;
            }
            if (!_hidden.Add(_index))
            {
                _hidden.Remove(_index);
            }
            Devices[_index].RefreshMode(strip, Hidden);
            Notify();
        }

        public void Reverse()
        {
            if (Current is { Placement: not null } strip)
            {
                Replace(strip with { Reversed = !strip.Reversed });
            }
        }

        public void Transform(double dx = 0, double dy = 0, double angle = 0)
        {
            if (CanTransform && Current is { Placement: { } p } strip)
            {
                var next = p with { X = p.X + dx, Y = p.Y + dy, Rotation = (p.Rotation + angle) % 360 };
                if (double.IsFinite(next.X) && double.IsFinite(next.Y) && double.IsFinite(next.Rotation))
                {
                    Replace(strip with { Placement = next });
                }
            }
        }

        public void RotateLeft() => Transform(angle: -5);
        public void RotateRight() => Transform(angle: 5);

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
