using System.ComponentModel;
using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Media;
using FocusRgb.Core.Commands;
using FocusRgb.Core.Configuration;
using FocusRgb.Core.Rendering;
using FocusRgb.Core.Protocol;

namespace FocusRgb.App.ViewModels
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

    public sealed class LayoutEditorViewModel : INotifyPropertyChanged
    {
        private readonly ApplicationStateService? _service;
        private readonly Action<NativeLayoutsDocument> _saved;
        private readonly InMemoryFrameSink _sink = new();
        private readonly HashSet<int> _selection = [];
        private readonly HashSet<int> _hidden = [];
        private readonly Dictionary<(string Layout, string Device, string Zone), (Placement Placement, int Size)> _remembered = [];
        private Strip[] _missing = [];
        private readonly Dictionary<(string Device, string Zone), (string Label, DriverZone Zone)> _reported = [];

        internal void SetDrivers(IReadOnlyCollection<InstalledPluginItemViewModel> drivers)
        {
            var selected = _index >= Draft.Strips.Length ? Current : null;
            if (_reported.Count == 0 && drivers.Count == 0) { return; }
            _reported.Clear();
            foreach (var driver in drivers)
            {
                foreach (var device in driver.Devices)
                {
                    var id = driver.Id + "/" + device.DeviceId;
                    foreach (var zone in device.Zones)
                    {
                        var label = $"{device.DisplayName} / {zone.ZoneId}" + (device.Online ? "" : " (offline)");
                        _reported[(id, zone.ZoneId)] = (label, zone);
                    }
                }
            }
            ResetDevices(selected);
        }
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
        public bool IsPlacedListEmpty => PlacedDevices.Length == 0;
        public bool IsUnplacedListEmpty => UnplacedDevices.Length == 0;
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

        internal string LedTooltip(int index, int led)
        {
            static string Clean(string? text) => string.Concat((text ?? "").EnumerateRunes()
                .Where(rune => Rune.GetUnicodeCategory(rune) is not (UnicodeCategory.Control or UnicodeCategory.Format
                    or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator))
                .Take(128).Select(rune => rune.ToString())).Trim();

            var strip = Draft.Strips[index];
            var label = "";
            if (_reported.TryGetValue((strip.DeviceId, strip.ZoneId), out var report)
                && report.Zone.Leds?.ElementAtOrDefault(led) is { } item && item.Id == strip.Leds[led].Id)
            {
                label = Clean(item.Label);
            }
            if (label.Length == 0) { label = $"LED {led}"; }
            return $"{Clean(Devices[index].Label)} \u00B7 {label}";
        }

        public RgbFrame? Frame => _sink.Latest;
        public IReadOnlyList<Preset> Effects { get; } = OfflineRenderer.Presets;
        public bool IsDirty => _original is null ? Draft.Strips.Length > 0 || Name.Length > 0 || GridSize != CanvasGrid.Size
            : Name != _original.Name || GridSize != _original.GridSize || !Draft.Strips.SequenceEqual(_original.Strips)
                || !Draft.Groups.SequenceEqual(_original.Groups);
        public bool CanEdit => !_busy;
        public bool CanSwitch => !_busy && !IsDirty;
        public bool CanRemove => CanSwitch && _original is not null;
        public string Status { get; private set; } = "";
        public int GridSize => Draft.GridSize;
        public string GridSizeLabel => $"{GridSize}\u00D7{GridSize}";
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
        public bool CanReverse => CanEdit && IsPlaced && Current is { Leds.Length: > 0 } strip && strip.Leds[0].Position is null;
        public bool Reversed => IsPlaced && Current?.Reversed == true;
        public string Position => Current?.Placement is { } p
            ? $"{CanvasGrid.Pixel(p.X, GridSize):0}, {CanvasGrid.Pixel(p.Y, GridSize):0}" : "";
        public string Rotation => $"{ActiveGroup?.Rotation ?? Current?.Placement?.Rotation:0.##}°";

        private LayoutGroupGeometry.Spacing? _spacing;
        internal LayoutGroupGeometry.Spacing? Spacing => CanTransform && CanEdit && !Multiple
            ? _spacing ??= new(ActiveGroup is { } group
                ? Indices(group).Select(i => Draft.Strips[i]).ToArray() : [Current!], GridSize)
            : null;

        public bool CanScaleX => Spacing?.X.Length > 0;
        public bool CanScaleY => Spacing?.Y.Length > 0;
        public string ScaleX => Percentage(Spacing?.X);
        public string ScaleY => Percentage(Spacing?.Y);
        public bool AspectLocked { get; private set; } = true;

        private static string Percentage(double[]? ratios)
        {
            if (ratios is not { Length: > 0 }) { return "-"; }
            return ratios.Max() - ratios.Min() > 1e-8 ? "Mixed" : $"{ratios[0] * 100:0.##}%";
        }

        public void ToggleAspect()
        {
            if (Spacing is not { } spacing) { return; }
            if (AspectLocked)
            {
                AspectLocked = false;
            }
            else
            {
                AspectLocked = ApplyScale(spacing, 1, 1, relock: true);
            }
            Notify();
        }

        public void IncreaseX() => Step(true, 0.1);
        public void DecreaseX() => Step(true, -0.1);
        public void IncreaseY() => Step(false, 0.1);
        public void DecreaseY() => Step(false, -0.1);

        private void Step(bool horizontal, double delta)
        {
            if (Spacing is not { } spacing) { return; }
            var ratios = horizontal ? spacing.X : spacing.Y;
            if (ratios.Length == 0) { return; }
            var factor = 1 + delta / ratios[0];
            ApplyScale(spacing, horizontal || AspectLocked ? factor : 1, !horizontal || AspectLocked ? factor : 1);
        }

        internal bool ApplyScale(LayoutGroupGeometry.Spacing spacing, double x, double y, bool relock = false,
            Point2D? pivot = null)
        {
            var updated = spacing.Scale(x, y, AspectLocked, relock, pivot: pivot);
            if (relock && spacing.IsOriginal(updated)) { return false; }
            if (ActiveGroup is { } group)
            {
                EditGroup(group, _ => updated, group.Rotation);
            }
            else
            {
                Replace(updated[0]);
            }
            return true;
        }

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
                    Select(value);
                }
            }
        }

        internal LayoutGroup? ActiveGroup => GroupOf(_index);
        public bool HasGroup => ActiveGroup is not null;
        internal string DisplayName(LayoutGroup group) => string.IsNullOrWhiteSpace(group.Name)
            ? $"Group {Array.IndexOf(Draft.Groups, group) + 1}" : group.Name;

        public string GroupName
        {
            get => ActiveGroup is { } group ? DisplayName(group) : "";
            set
            {
                if (_busy || ActiveGroup is not { } group || string.IsNullOrWhiteSpace(value) || value == GroupName)
                {
                    return;
                }
                var groups = (LayoutGroup[])Draft.Groups.Clone();
                groups[Array.IndexOf(groups, group)] = group with { Name = value };
                Draft = Draft with { Groups = groups };
                Devices[Indices(group)[0]].SetHeading(value);
                Notify();
            }
        }

        internal bool Multiple => _selection.Count > 1;
        internal bool CanGroup => Multiple && _selection.All(i => GroupOf(i) is null);

        internal LayoutGroup? GroupOf(int index)
        {
            if (Draft.Groups.Length == 0 || Draft.Strips.ElementAtOrDefault(index) is not { } strip)
            {
                return null;
            }
            var key = LayoutMember.From(strip);
            return Draft.Groups.FirstOrDefault(g => g.Members.Contains(key));
        }

        private int[] Indices(LayoutGroup group) => group.Members
            .Select(member => Array.FindIndex(Draft.Strips, s => LayoutMember.From(s) == member)).ToArray();

        internal bool IsSelected(int index) => _selection.Contains(index)
            || (!Multiple && GroupOf(index) is { } group && group == ActiveGroup);

        internal void Select(int index, bool toggle = false, bool context = false)
        {
            if (context && _selection.Contains(index))
            {
                _index = index;
                Notify();
                return;
            }
            if (!toggle)
            {
                _selection.Clear();
            }
            _index = index;
            if (Draft.Strips.ElementAtOrDefault(index)?.Placement is not null && !_selection.Add(index))
            {
                _selection.Remove(index);
                _index = _selection.LastOrDefault(-1);
            }
            Notify();
        }

        internal void SelectArea(IEnumerable<int> hits)
        {
            _selection.Clear();
            _selection.UnionWith(hits);
            _index = _selection.LastOrDefault(-1);
            if (ActiveGroup is { } group && _selection.All(i => GroupOf(i) == group))
            {
                _selection.Clear();
                _selection.Add(_index);
            }
            Notify();
        }

        internal void GroupSelected()
        {
            if (_busy || !CanGroup)
            {
                return;
            }
            var members = PlacedDevices.Where(d => _selection.Contains(d.Index))
                .Select(d => LayoutMember.From(Draft.Strips[d.Index])).ToArray();
            var number = Draft.Groups.Length + 1;
            while (Draft.Groups.Any(g => DisplayName(g) == $"Group {number}"))
            {
                number++;
            }
            var group = new LayoutGroup(Guid.NewGuid().ToString("N"), members, Name: $"Group {number}");
            Draft = Draft with { Groups = [.. Draft.Groups, group] };
            _selection.Clear();
            ResetDevices();
        }

        private LayoutGroup[] WithoutMembers(int[] indices)
        {
            var removed = indices.Select(i => LayoutMember.From(Draft.Strips[i])).ToHashSet();
            return Draft.Groups.Select(g => g.Members.Any(removed.Contains)
                ? g with { Members = g.Members.Where(m => !removed.Contains(m)).ToArray() } : g)
                .Where(g => g.Members.Length >= 2).ToArray();
        }

        internal void Ungroup(bool memberOnly)
        {
            if (!_busy && ActiveGroup is { } group)
            {
                Draft = Draft with { Groups = WithoutMembers(memberOnly ? [_index] : Indices(group)) };
                ResetDevices();
            }
        }

        internal void Stack()
        {
            if (ActiveGroup is { } group)
            {
                EditGroup(group, strips => LayoutGroupGeometry.Stack(strips, Current!, GridSize), group.Rotation);
            }
        }

        internal void Align(bool horizontal)
        {
            if (ActiveGroup is { } group)
            {
                EditGroup(group, strips => LayoutGroupGeometry.Align(strips, horizontal, GridSize), group.Rotation);
            }
        }

        private void EditGroup(LayoutGroup group, Func<Strip[], Strip[]> edit, double rotation)
        {
            if (_busy)
            {
                return;
            }
            var indices = Indices(group);
            var strips = (Strip[])Draft.Strips.Clone();
            var updated = edit(indices.Select(i => strips[i]).ToArray());
            for (var i = 0; i < indices.Length; i++)
            {
                strips[indices[i]] = updated[i];
            }
            Draft = Draft with
            {
                Strips = strips,
                Groups = Draft.Groups.Select(g => g == group ? g with { Rotation = rotation } : g).ToArray()
            };
            Status = "";
            Render();
        }

        internal void EditSelection(bool? enabled = null, bool? hidden = null, bool remove = false)
        {
            if (_busy || !Multiple)
            {
                return;
            }
            var strips = (Strip[])Draft.Strips.Clone();
            foreach (var i in _selection)
            {
                var strip = strips[i];
                if (remove)
                {
                    _remembered[(Draft.Id, strip.DeviceId, strip.ZoneId)] = (strip.Placement!, GridSize);
                    strips[i] = strip with { Placement = null, Excluded = true };
                    _hidden.Remove(i);
                }
                else if (enabled is { } value)
                {
                    strips[i] = strip with { Excluded = !value };
                }
                else if (hidden == true)
                {
                    _hidden.Add(i);
                }
                else
                {
                    _hidden.Remove(i);
                }
            }
            Draft = Draft with { Strips = strips, Groups = remove ? WithoutMembers([.. _selection]) : Draft.Groups };
            if (remove)
            {
                ResetDevices();
            }
            else
            {
                Render();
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
            _selection.Clear();
            _index = Draft.Strips.Length == 0 ? -1 : 0;
            Status = message;
            ResetDevices();
        }

        private void ResetDevices(Strip? selected = null)
        {
            _missing = Missing().Select(s => s with { Placement = null, Excluded = true }).ToArray();
            Devices = Draft.Strips.Concat(_missing).Select((s, i) =>
            {
                if (_reported.TryGetValue((s.DeviceId, s.ZoneId), out var report))
                {
                    return new LayoutDeviceViewModel(s, i, report.Label, s.Leds.Length == 0 ? report.Zone.LedCount : s.Leds.Length);
                }
                return new LayoutDeviceViewModel(s, i, s.DeviceId.Contains('/') ? $"{s.DeviceId} / {s.ZoneId} (offline)" : null);
            }).ToArray();
            if (selected is not null)
            {
                var index = Array.FindIndex(_missing, s => s.DeviceId == selected.DeviceId && s.ZoneId == selected.ZoneId);
                _index = index < 0 ? -1 : Draft.Strips.Length + index;
            }
            var placed = Devices.Where(d => Draft.Strips.ElementAtOrDefault(d.Index)?.Placement is not null);
            var rows = new List<LayoutDeviceViewModel>();
            var seen = new HashSet<LayoutGroup>();
            foreach (var device in placed)
            {
                if (GroupOf(device.Index) is not { } group)
                {
                    rows.Add(device);
                }
                else if (seen.Add(group))
                {
                    var members = Indices(group).Select(i => Devices[i]).ToArray();
                    members[0].SetHeading(DisplayName(group));
                    members[0].GroupCorners = new(6, 6, 0, 0);
                    members[^1].GroupCorners = new(0, 0, 6, 6);
                    foreach (var member in members)
                    {
                        member.Grouped = true;
                        member.GroupBorder = new(1, member == members[0] ? 1 : 0, 1, member == members[^1] ? 1 : 0);
                        rows.Add(member);
                    }
                }
            }
            PlacedDevices = rows.ToArray();
            UnplacedDevices = Devices.Except(PlacedDevices).ToArray();
            if (_index < 0 && Devices.Length > 0)
            {
                _index = 0;
            }
            _selection.RemoveWhere(i => Draft.Strips.ElementAtOrDefault(i)?.Placement is null);
            if (IsPlaced)
            {
                _selection.Add(_index);
            }
            Render();
        }

        private void Notify()
        {
            _spacing = null;
            foreach (var device in PlacedDevices)
            {
                device.Highlight(IsSelected(device.Index));
            }
            PropertyChanged?.Invoke(this, new(null));
        }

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
            // Allocate per-LED data only when adding a reported zone to the draft.
            return _reported.Keys.Select(key => new Strip(key.Device, key.Zone, []))
                .Concat(Layouts.SelectMany(l => l.Strips))
                .Where(s => known.Add((s.DeviceId, s.ZoneId)));
        }

        private Placement Centered(Strip strip)
        {
            var count = strip.Leds.Length;
            var scale = LayoutGroupGeometry.NaturalScale(strip, GridSize);
            if (strip.Leds[0].Position is not null || strip.Placement?.SamplePath is { Length: > 0 })
            {
                var placement = new Placement(0, 0, ScaleX: scale, ScaleY: scale)
                {
                    SamplePath = strip.Placement?.SamplePath
                };
                var center = LayoutGroupGeometry.Measure([strip with { Placement = placement }]).Center;
                return placement with { X = 0.5 - center.X, Y = 0.5 - center.Y };
            }

            return new Placement(CanvasGrid.Center(Math.Max(0, (GridSize - count) / 2), GridSize),
                CanvasGrid.Center(GridSize / 2, GridSize), ScaleX: scale, ScaleY: (double)CanvasGrid.Size / GridSize);
        }

        public void ShrinkCanvas() => ResizeCanvas(GridSize - 8);
        public void GrowCanvas() => ResizeCanvas(GridSize + 8);
        public void FitCanvas()
        {
            if (_busy)
            {
                return;
            }
            var placed = Draft.Strips.Where(s => s.Placement is not null && !s.Excluded).ToArray();
            if (placed.Length == 0)
            {
                ResizeCanvas(CanvasGrid.Size);
                return;
            }

            var bounds = LayoutGroupGeometry.Measure(placed);
            var span = Math.Max(bounds.Width, bounds.Height) * GridSize;
            // Count both endpoint LEDs and two cells per side. Ignore roundoff from a previous fit.
            var cells = Math.Ceiling(Math.Round(span, 10)) + 1 + 4;
            var size = (int)Math.Clamp(cells, CanvasGrid.Minimum, CanvasGrid.Maximum);
            var center = bounds.Center;
            if (size == GridSize && Math.Abs(center.X - 0.5) < 1e-12 && Math.Abs(center.Y - 0.5) < 1e-12)
            {
                return;
            }

            var ratio = (double)GridSize / size;
            var strips = (Strip[])Draft.Strips.Clone();
            for (var i = 0; i < strips.Length; i++)
            {
                var strip = strips[i];
                if (strip.Placement is not { } p)
                {
                    continue;
                }
                var placement = strip.Excluded ? ResizePlacement(strip, p, GridSize, size) : p with
                {
                    X = 0.5 + (p.X - center.X) * ratio,
                    Y = 0.5 + (p.Y - center.Y) * ratio,
                    ScaleX = p.ScaleX * ratio,
                    ScaleY = p.ScaleY * ratio
                };
                strips[i] = strip with { Placement = placement };
            }
            ApplyCanvasSize(size, strips);
        }

        private void ResizeCanvas(int size)
        {
            size = Math.Clamp(size, CanvasGrid.Minimum, CanvasGrid.Maximum);
            if (_busy || size == GridSize)
            {
                return;
            }
            var strips = (Strip[])Draft.Strips.Clone();
            foreach (var group in Draft.Groups)
            {
                var indices = Indices(group);
                var resized = LayoutGroupGeometry.Resize(indices.Select(i => strips[i]).ToArray(), GridSize, size);
                for (var i = 0; i < indices.Length; i++)
                {
                    strips[indices[i]] = resized[i];
                }
            }
            for (var i = 0; i < strips.Length; i++)
            {
                if (strips[i].Placement is { } p && GroupOf(i) is null)
                {
                    strips[i] = strips[i] with { Placement = ResizePlacement(strips[i], p, GridSize, size) };
                }
            }
            ApplyCanvasSize(size, strips);
        }

        private void ApplyCanvasSize(int size, Strip[] strips)
        {
            Draft = Draft with { GridSize = size, Strips = strips };
            Status = "";
            Render();
        }

        private static Placement ResizePlacement(Strip strip, Placement p, int oldSize, int size)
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

        public void ResetSelected()
        {
            if (ActiveGroup is { } group)
            {
                EditGroup(group, strips => LayoutGroupGeometry.Reset(
                    new LayoutGroupGeometry.Spacing(strips, GridSize).Scale(1, 1, false, reset: true), group.Rotation), 0);
            }
            else if (Current is { Placement: not null } strip)
            {
                Replace(strip with { Placement = Centered(strip) });
            }
        }

        public void AddOrEnable(LayoutDeviceViewModel device, Point2D? drop = null)
        {
            if (_busy || !device.CanQuickAdd || Devices.ElementAtOrDefault(device.Index) != device)
            {
                return;
            }
            Index = device.Index;
            _hidden.Remove(_index);
            if (CanAdd)
            {
                AddToCanvas();
            }
            else
            {
                ToggleEnabled();
            }
            if (drop is { } point && Current is { Placement: { } p })
            {
                var center = CanvasGrid.Snap(point, GridSize);
                var anchor = Current.Leds[0].Position is null ? new Point2D(p.X, p.Y)
                    : LayoutGroupGeometry.Measure([Current]).Center;
                Transform(center.X - anchor.X, center.Y - anchor.Y);
            }
        }

        public void AddToCanvas()
        {
            if (_busy || Current is not { Placement: null } strip)
            {
                return;
            }
            var key = (Draft.Id, strip.DeviceId, strip.ZoneId);
            if (_reported.TryGetValue((strip.DeviceId, strip.ZoneId), out var report))
            {
                var leds = report.Zone.Leds?.Select(led => new Led(led.Id, new(led.X, led.Y))).ToArray()
                    ?? Enumerable.Range(0, report.Zone.LedCount).Select(i => new Led($"led-{i}")).ToArray();
                if (strip.Leds.Length > 0 && !strip.Leds.SequenceEqual(leds)) { _remembered.Remove(key); }
                strip = strip with { Leds = leds };
            }
            var placement = _remembered.TryGetValue(key, out var saved)
                ? ResizePlacement(strip, saved.Placement, saved.Size, GridSize) : Centered(strip);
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
                _remembered[(Draft.Id, strip.DeviceId, strip.ZoneId)] = (placement, GridSize);
                _hidden.Remove(_index);
                Draft = Draft with { Groups = WithoutMembers([_index]) };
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
            if (!CanReverse)
            {
                return;
            }

            var strip = Current!;
            Replace(strip with { Reversed = !strip.Reversed });
        }

        public void Transform(double dx = 0, double dy = 0, double angle = 0)
        {
            if (CanTransform && Current is { Placement: { } p } strip)
            {
                var next = p with { X = p.X + dx, Y = p.Y + dy, Rotation = (p.Rotation + angle) % 360 };
                if (double.IsFinite(next.X) && double.IsFinite(next.Y) && double.IsFinite(next.Rotation))
                {
                    if (ActiveGroup is { } group)
                    {
                        EditGroup(group, strips => LayoutGroupGeometry.Transform(strips, dx, dy, angle),
                            (group.Rotation + angle) % 360);
                    }
                    else
                    {
                        Replace(angle != 0 && strip.Leds[0].Position is not null
                            ? LayoutGroupGeometry.Transform([strip], dx, dy, angle)[0]
                            : strip with { Placement = next });
                    }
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

        internal async Task<string?> RemoveDriverAsync(string driverId, IReadOnlySet<string> physicalIds)
        {
            if (_service is null || !CanSwitch) { return "Save or cancel layout edits before uninstalling."; }
            var prefix = driverId + "/";
            bool BelongsToDriver(string device) => device.StartsWith(prefix, StringComparison.Ordinal) || physicalIds.Contains(device);
            _busy = true;
            Notify();
            try
            {
                var bindings = await _service.RemoveDriverBindingsAsync(driverId);
                if (!bindings.IsSuccess) { return bindings.Error!.Message; }
                var updated = _document with
                {
                    Layouts = Layouts.Select(layout => layout with
                    {
                        Strips = layout.Strips.Where(strip => !BelongsToDriver(strip.DeviceId)).ToArray(),
                        Groups = layout.Groups.Select(group => group with
                        {
                            Members = group.Members.Where(member => !BelongsToDriver(member.DeviceId)).ToArray()
                        }).Where(group => group.Members.Length >= 2).ToArray()
                    }).ToArray()
                };
                if (Layouts.Any(layout => layout.Strips.Any(strip => BelongsToDriver(strip.DeviceId))))
                {
                    var result = await _service.SaveLayoutsAsync(updated, null);
                    if (!result.IsSuccess) { return result.Error!.Message; }
                    _document = updated;
                    var selected = Layouts.FirstOrDefault(layout => layout.Id == _original?.Id);
                    PropertyChanged?.Invoke(this, new(nameof(Layouts)));
                    _saved(updated);
                    Load(selected);
                }
                foreach (var key in _remembered.Keys.Where(key => BelongsToDriver(key.Device)).ToArray())
                {
                    _remembered.Remove(key);
                }
                return null;
            }
            finally
            {
                _busy = false;
                Notify();
            }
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
