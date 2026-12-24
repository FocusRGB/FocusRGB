using System.ComponentModel;
using System.Globalization;
using System.Text;
using FocusRgb.App.ViewModels.Items;
using FocusRgb.Core.Commands;
using FocusRgb.Core.Configuration;
using FocusRgb.Core.Protocol;
using FocusRgb.Core.Rendering;

namespace FocusRgb.App.ViewModels.Pages
{
    public sealed class LayoutEditorViewModel : INotifyPropertyChanged
    {
        private readonly ApplicationStateService? _service;
        private readonly Action<NativeLayoutsDocument> _saved;
        private readonly InMemoryFrameSink _sink = new();
        private readonly LayoutSelection _selected = new();
        internal bool IsBusy => _busy;
        private readonly HashSet<int> _hidden = [];
        private readonly Dictionary<(string Layout, string Device, string Zone), (Placement Placement, int Size)> _remembered = [];
        private Strip[] _missing = [];
        private readonly Dictionary<(string Device, string Zone), (string Label, DriverZone Zone)> _reported = [];

        private readonly HashSet<string> _onlineDevices = [];
        private bool _refreshPending;
        private bool _testDevicesEnabled = true;

        internal bool Available(Strip strip) => _testDevicesEnabled || TestDevices.Name(strip.DeviceId) is null;

        internal void SetTestDevicesEnabled(bool enabled)
        {
            if (_testDevicesEnabled == enabled) { return; }
            _testDevicesEnabled = enabled;
            ResetDevices(_selected.Index >= Draft.Strips.Length ? Current : null);
        }

        internal void SetDrivers(IReadOnlyCollection<InstalledPluginItemViewModel> drivers)
        {
            if (_reported.Count == 0 && _onlineDevices.Count == 0 && drivers.Count == 0) { return; }
            _reported.Clear();
            _onlineDevices.Clear();
            foreach (var driver in drivers)
            {
                foreach (var device in driver.Devices)
                {
                    var id = driver.Id + "/" + device.DeviceId;
                    if (device.Online)
                    {
                        _onlineDevices.Add(id);
                        if (!string.IsNullOrEmpty(device.PhysicalId)) { _onlineDevices.Add(device.PhysicalId); }
                    }
                    foreach (var zone in device.Zones)
                    {
                        var label = $"{device.DisplayName} / {zone.ZoneId}" + (device.Online ? "" : " (offline)");
                        _reported[(id, zone.ZoneId)] = (label, zone);
                    }
                }
            }
            RefreshDrivers();
        }

        private static Led[] ZoneLeds(DriverZone zone) =>
            zone.Leds?.Select(led => new Led(led.Id, new(led.X, led.Y))).ToArray()
            ?? Enumerable.Range(0, zone.LedCount).Select(i => new Led($"led-{i}")).ToArray();

        private NativeLayout SyncZones(NativeLayout layout)
        {
            Strip[]? strips = null;
            HashSet<LayoutMember>? removed = null;
            for (var i = 0; i < layout.Strips.Length; i++)
            {
                var strip = layout.Strips[i];
                if (!_onlineDevices.Contains(strip.DeviceId)) { continue; }
                if (!_reported.TryGetValue((strip.DeviceId, strip.ZoneId), out var report))
                {
                    (removed ??= []).Add(LayoutMember.From(strip));
                }
                else if (strip.Leds.Length != report.Zone.LedCount && strip.Leds.All(led => led.Position is null))
                {
                    strips ??= (Strip[])layout.Strips.Clone();
                    strips[i] = strip with { Leds = ZoneLeds(report.Zone) };
                }
            }
            if (strips is not null) { layout = layout with { Strips = strips }; }
            return removed is null ? layout : WithoutStrips(layout, removed);
        }

        private void RefreshDrivers()
        {
            // A save replaces the document on completion. Apply the latest report after that swap.
            _refreshPending = _busy;
            if (_busy) { return; }

            var selected = _selected.Index >= Draft.Strips.Length ? Current : null;
            var dirty = IsDirty;
            var layouts = Layouts.Select(SyncZones).ToArray();
            var changed = !layouts.SequenceEqual(Layouts);
            if (changed)
            {
                _document = _document with { Layouts = layouts };
                _original = layouts.FirstOrDefault(l => l.Id == _original?.Id);
            }
            UpdateDraft(!dirty && _original is not null ? _original : SyncZones(Draft));
            ResetDevices(selected);
            if (changed && _service is not null) { _ = SaveZonesAsync(_service); }
        }

        private async Task SaveZonesAsync(ApplicationStateService service)
        {
            _busy = true;
            try
            {
                Notify();
                var result = await service.SaveLayoutsAsync(_document, null);
                if (result.IsSuccess) { _saved(_document); }
                else { Status = result.Error!.Message; }
            }
            catch (Exception ex)
            {
                Status = ex.Message;
            }
            finally
            {
                FinishSave();
            }
        }

        private void FinishSave()
        {
            _busy = false;
            if (_refreshPending) { RefreshDrivers(); }
            else { Notify(); }
        }

        private void UpdateDraft(NativeLayout updated)
        {
            if (updated.Strips.Length != Draft.Strips.Length)
            {
                var indices = updated.Strips.Select((strip, i) => (Key: LayoutMember.From(strip), Index: i))
                    .ToDictionary(item => item.Key, item => item.Index);
                int Remap(int i) => Draft.Strips.ElementAtOrDefault(i) is { } strip
                    ? indices.GetValueOrDefault(LayoutMember.From(strip), -1) : -1;
                void RemapSet(HashSet<int> set)
                {
                    var kept = set.Select(Remap).Where(i => i >= 0).ToArray();
                    set.Clear();
                    set.UnionWith(kept);
                }
                RemapSet(_hidden);
                RemapSet(_selected.Members);
                _selected.Index = Remap(_selected.Index);
                if (_selected.Index < 0) { _selected.Index = _selected.Members.FirstOrDefault(-1); }
            }
            Draft = updated;
        }

        private NativeLayoutsDocument _document;
        private NativeLayout? _original;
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
            get => IsPlaced ? Devices[_selected.Index] : null;
            set => SelectDevice(value);
        }

        public LayoutDeviceViewModel? SelectedUnplaced
        {
            get => CanAdd ? Devices[_selected.Index] : null;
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
        public Strip? Current => _selected.Index < Draft.Strips.Length
            ? Draft.Strips.ElementAtOrDefault(_selected.Index)
            : _missing.ElementAtOrDefault(_selected.Index - Draft.Strips.Length);
        public bool IsPlaced => Current?.Placement is not null;
        public bool CanAdd => Current is { Placement: null };
        public bool Enabled => CanHide;
        public bool CanHide => Current is { Excluded: false, Placement: not null };
        public bool Hidden => _hidden.Contains(_selected.Index);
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
        public string ScaleX => Spacing is { } spacing ? $"{spacing.Width:0.##}" : "-";
        public string ScaleY => Spacing is { } spacing ? $"{spacing.Height:0.##}" : "-";
        public bool AspectLocked { get; private set; } = true;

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

        public void IncreaseX() => Step(true, 1);
        public void DecreaseX() => Step(true, -1);
        public void IncreaseY() => Step(false, 1);
        public void DecreaseY() => Step(false, -1);

        private void Step(bool horizontal, int direction)
        {
            if (Spacing is not { } spacing || !(horizontal ? CanScaleX : CanScaleY)) { return; }
            var factor = spacing.StepFactor(horizontal, direction, AspectLocked);
            if (factor == 1) { return; }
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
            get => _selected.Index;
            set
            {
                if (value >= 0 && value < Devices.Length && value != _selected.Index)
                {
                    Select(value);
                }
            }
        }

        internal LayoutGroup? ActiveGroup => GroupOf(_selected.Index);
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

        internal bool Multiple => _selected.Members.Count > 1;
        internal bool CanGroup => Multiple && _selected.Members.All(i => GroupOf(i) is null);

        internal LayoutGroup? GroupOf(int index)
        {
            if (Draft.Groups.Length == 0 || Draft.Strips.ElementAtOrDefault(index) is not { } strip)
            {
                return null;
            }
            var key = LayoutMember.From(strip);
            return Draft.Groups.FirstOrDefault(g => g.Members.Contains(key));
        }

        internal int[] Indices(LayoutGroup group) => group.Members
            .Select(member => Array.FindIndex(Draft.Strips, s => LayoutMember.From(s) == member))
            .Where(i => Available(Draft.Strips[i])).ToArray();

        internal bool IsSelected(int index) => _selected.Members.Contains(index)
            || (!Multiple && GroupOf(index) is { } group && group == ActiveGroup);

        internal void Select(int index, bool toggle = false, bool context = false)
        {
            _selected.Select(Draft, index, toggle, context);
            Notify();
        }

        internal void SelectArea(IEnumerable<int> hits)
        {
            _selected.SelectArea(hits, GroupOf);
            Notify();
        }

        internal void GroupSelected()
        {
            if (_busy || !CanGroup)
            {
                return;
            }
            var members = PlacedDevices.Where(d => _selected.Members.Contains(d.Index))
                .Select(d => LayoutMember.From(Draft.Strips[d.Index])).ToArray();
            var number = Draft.Groups.Length + 1;
            while (Draft.Groups.Any(g => DisplayName(g) == $"Group {number}"))
            {
                number++;
            }
            var group = new LayoutGroup(Guid.NewGuid().ToString("N"), members, Name: $"Group {number}");
            Draft = Draft with { Groups = [.. Draft.Groups, group] };
            _selected.Members.Clear();
            ResetDevices();
        }

        private LayoutGroup[] WithoutMembers(int[] indices)
        {
            return WithoutMembers(Draft, indices.Select(i => LayoutMember.From(Draft.Strips[i])).ToHashSet());
        }

        private static NativeLayout WithoutStrips(NativeLayout layout, HashSet<LayoutMember> removed) => layout with
        {
            Strips = layout.Strips.Where(s => !removed.Contains(LayoutMember.From(s))).ToArray(),
            Groups = WithoutMembers(layout, removed)
        };

        private static LayoutGroup[] WithoutMembers(NativeLayout layout, HashSet<LayoutMember> removed)
        {
            return layout.Groups.Select(g => g.Members.Any(removed.Contains)
                ? g with { Members = g.Members.Where(m => !removed.Contains(m)).ToArray() } : g)
                .Where(g => g.Members.Length >= 2).ToArray();
        }

        internal void Ungroup(bool memberOnly)
        {
            if (!_busy && ActiveGroup is { } group)
            {
                Draft = Draft with { Groups = WithoutMembers(memberOnly ? [_selected.Index] : Indices(group)) };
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
            foreach (var i in _selected.Members)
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
            Draft = Draft with { Strips = strips, Groups = remove ? WithoutMembers([.. _selected.Members]) : Draft.Groups };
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
            _selected.Members.Clear();
            _selected.Index = Draft.Strips.Length == 0 ? -1 : 0;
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
                _selected.Index = index < 0 ? -1 : Draft.Strips.Length + index;
            }
            // Keep the full index map for draft edits, even when some rows are unavailable.
            var visible = Devices.Where(d => d.Index >= Draft.Strips.Length || Available(Draft.Strips[d.Index])).ToArray();
            var placed = visible.Where(d => Draft.Strips.ElementAtOrDefault(d.Index)?.Placement is not null);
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
            UnplacedDevices = visible.Except(PlacedDevices).ToArray();
            if (Current is null || !Available(Current))
            {
                _selected.Index = visible.FirstOrDefault()?.Index ?? -1;
            }
            _selected.Members.RemoveWhere(i => Draft.Strips.ElementAtOrDefault(i)?.Placement is null || !Available(Draft.Strips[i]));
            if (IsPlaced)
            {
                _selected.Members.Add(_selected.Index);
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
            OfflineRenderer.Render("preview", Draft, Effect, _sink, snapToGrid: true, phase: Phase,
                testDevicesEnabled: _testDevicesEnabled);
            var frame = Frame;
            var offset = 0;
            for (var i = 0; i < Draft.Strips.Length; i++)
            {
                var strip = Draft.Strips[i];
                if (!Available(strip)) { continue; }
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
                .Concat(Layouts.SelectMany(l => l.Strips).Where(s => !s.DeviceId.Contains('/')))
                .Concat(TestDevices.All)
                .Where(s => Available(s) && known.Add((s.DeviceId, s.ZoneId)));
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

        public void ShrinkCanvas() => LayoutCanvasTransform.ResizeCanvas(this, GridSize - 8);
        public void GrowCanvas() => LayoutCanvasTransform.ResizeCanvas(this, GridSize + 8);
        public void FitCanvas() => LayoutCanvasTransform.FitCanvas(this);

        internal void ApplyCanvasSize(int size, Strip[] strips)
        {
            Draft = Draft with { GridSize = size, Strips = strips };
            Status = "";
            Render();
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
            _hidden.Remove(_selected.Index);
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
                var leds = ZoneLeds(report.Zone);
                if (strip.Leds.Length > 0 && !strip.Leds.SequenceEqual(leds)) { _remembered.Remove(key); }
                strip = strip with { Leds = leds };
            }
            var placement = _remembered.TryGetValue(key, out var saved)
                ? LayoutCanvasTransform.ResizePlacement(strip, saved.Placement, saved.Size, GridSize) : Centered(strip);
            var placed = strip with { Placement = placement, Excluded = false };
            if (_selected.Index >= Draft.Strips.Length)
            {
                _selected.Index = Draft.Strips.Length;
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
                if (strip.DeviceId.Contains('/') && !_reported.ContainsKey((strip.DeviceId, strip.ZoneId)))
                {
                    UpdateDraft(WithoutStrips(Draft, [LayoutMember.From(strip)]));
                    ResetDevices();
                    return;
                }
                _remembered[(Draft.Id, strip.DeviceId, strip.ZoneId)] = (placement, GridSize);
                _hidden.Remove(_selected.Index);
                Draft = Draft with { Groups = WithoutMembers([_selected.Index]) };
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
            strips[_selected.Index] = strip;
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
            if (!_hidden.Add(_selected.Index))
            {
                _hidden.Remove(_selected.Index);
            }
            Devices[_selected.Index].RefreshMode(strip, Hidden);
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
                FinishSave();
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
                FinishSave();
            }
        }
    }
}
