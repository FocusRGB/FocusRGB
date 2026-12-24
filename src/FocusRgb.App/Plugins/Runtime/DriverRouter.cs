using System.Text.RegularExpressions;
using FocusRgb.Core.Configuration;
using FocusRgb.Core.Coordination;
using FocusRgb.Core.Protocol;

namespace FocusRgb.App.Plugins.Runtime
{
    // One session object per process generation. A retired session cannot claim devices again.
    internal sealed partial class DriverRouter
    {
        private readonly object _gate = new();
        private readonly Dictionary<string, Session> _sessions = [];
        private readonly Dictionary<string, (Session Session, string Device)> _claims = [];
        private readonly HashSet<string> _blocked = [];
        private readonly HashSet<string> _conflicts = [];
        private readonly HashSet<string> _seen = [];

        private volatile BrightnessSettings _brightness = new();

        public event EventHandler? InventoryChanged;

        public void SetBrightness(BrightnessSettings brightness) => _brightness = brightness;

        public bool HasDrivers
        {
            get { lock (_gate) { return _sessions.Values.Any(CanWrite); } }
        }

        private sealed class Session(string id, PluginProcessClient client, bool frames, bool geometry)
        {
            public string Id { get; } = id;
            public PluginProcessClient Client { get; } = client;
            public bool Frames { get; } = frames;
            public bool Geometry { get; } = geometry;
            public DriverDevice[] Devices { get; set; } = [];
            public Dictionary<string, HashSet<string>> Controlled { get; } = [];
            public Dictionary<string, PreviewDevice> PreviewDevices { get; set; } = [];
            public Dictionary<string, PreviewFrame> Accepted { get; } = [];
            public long Sequence { get; set; }
            public bool Refreshing { get; set; }
            public bool RefreshAgain { get; set; }
            public bool Stale { get; set; } = true;
            public IReadOnlyList<NativeFrame>? Pending { get; set; }
            public Task? Worker { get; set; }
            public Task? Stop { get; set; }
            public Task? Release { get; set; }
        }

        public void Attach(PluginRuntimeEntry entry, bool intentional)
        {
            lock (_gate)
            {
                AttachPreview(entry, entry.Supports("preview.devices"));
            }
            if (entry.Client is not { } client || !entry.Supports("driver.devices"))
            {
                lock (_gate)
                {
                    if (entry.Client is null) { _seen.Add(entry.PluginId); }
                    if (_sessions.TryGetValue(entry.PluginId, out var old)) { _ = StopAsync(old); }
                }
                return;
            }
            var session = new Session(entry.PluginId, client, entry.Supports("driver.frames"), entry.Handshake!.ContractVersion is "1.6" or "1.7" or "1.8");
            lock (_gate)
            {
                if (_sessions.TryGetValue(entry.PluginId, out var previous))
                {
                    if (previous.Client == client) { return; }
                    _ = StopAsync(previous);
                }
                if (!_seen.Add(session.Id))
                {
                    if (intentional && entry.IsRunning) { _blocked.Remove(session.Id); }
                    else { _blocked.Add(session.Id); }
                }
                _sessions[session.Id] = session;
                client.StatusChanged += (_, _) =>
                {
                    lock (_gate)
                    {
                        if (Current(session) && client.Health != "healthy")
                        {
                            session.Accepted.Clear();
                            ReplaceInventory(session.Id);
                        }
                    }
                };
                client.DriverStopping += () => StopAsync(session);
                if (entry.Supports("driver.status"))
                {
                    client.DriverStatusChanged += (_, _) => Refresh(session);
                }
                Refresh(session);
            }
        }

        public DriverDevice[]? Inventory(string id)
        {
            lock (_gate)
            {
                return _sessions.TryGetValue(id, out var session) && !session.Stale && Current(session)
                    && session.Client.Health == "healthy" ? session.Devices : null;
            }
        }

        private bool Current(Session session) =>
            _sessions.GetValueOrDefault(session.Id) == session && session.Stop is null;

        private void Refresh(Session session)
        {
            lock (_gate)
            {
                if (!Current(session)) { return; }
                if (!session.Stale) { ReplaceInventory(session.Id); }
                session.Stale = true;
                session.Accepted.Clear();
                session.Pending = null;
                if (session.Refreshing)
                {
                    session.RefreshAgain = true;
                    return;
                }
                session.Refreshing = true;
                _ = Task.Run(() => RefreshAsync(session));
            }
        }

        private async Task RefreshAsync(Session session)
        {
            while (true)
            {
                var response = await session.Client.ListDevicesAsync().ConfigureAwait(false);
                var devices = response.Value?.Devices;
                var projected = devices is not null && Valid(devices, session.Geometry)
                    ? ProjectDevices(session, devices) : null;
                lock (_gate)
                {
                    if (!Current(session)) { return; }
                    if (session.RefreshAgain && response.IsSuccess)
                    {
                        session.RefreshAgain = false;
                        continue;
                    }
                    session.Refreshing = false;
                    if (devices is null || projected is null || session.Client.Health != "healthy")
                    {
                        ReplaceInventory(session.Id);
                        break;
                    }
                    session.PreviewDevices = projected;
                    session.Devices = devices;
                    session.Stale = false;
                    ReplaceInventory(session.Id);
                    foreach (var device in devices)
                    {
                        if (_sessions.Values.Any(other => other != session &&
                            other.Devices.Any(item => item.PhysicalId == device.PhysicalId)))
                        {
                            _conflicts.Add(device.PhysicalId);
                        }
                    }
                    break;
                }
            }
            InventoryChanged?.Invoke(this, EventArgs.Empty);
        }

        private static bool Id(string? id) => id is { Length: > 0 and <= 64 }
            && id.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '.' or '_' or ':' or '-');

        internal static bool ValidZones(DriverZone[] zones, bool geometry)
        {
            bool ValidZone(DriverZone zone)
            {
                if (zone is null || !Id(zone.ZoneId) || zone.LedCount is < 1 or > 65536) { return false; }
                if (zone.Leds is not { } leds) { return true; }
                var seen = new HashSet<string>();
                return geometry && leds.Length == zone.LedCount && leds.All(led => led is not null
                    && Id(led.Id) && seen.Add(led.Id)
                    && (led.Label is not { Length: > 128 } label || !label.EnumerateRunes().Skip(128).Any())
                    && led.X is >= 0 and <= 1 && led.Y is >= 0 and <= 1);
            }

            return zones is { Length: > 0 and <= 64 }
                && zones.All(ValidZone)
                && zones.DistinctBy(zone => zone.ZoneId).Count() == zones.Length
                && zones.Sum(zone => zone.LedCount) <= 65536;
        }

        internal static bool Valid(DriverDevice[] devices, bool geometry = true)
        {
            var ids = new HashSet<string>();
            var physical = new HashSet<string>();
            return devices.Length <= 64 && devices.All(device => device is not null
                && Id(device.DeviceId) && ids.Add(device.DeviceId)
                && device.DisplayName is { Length: > 0 and <= 128 }
                && device.PhysicalId is { Length: <= 128 } && physical.Add(device.PhysicalId)
                && Regex.IsMatch(device.PhysicalId, @"\A(?:mac:[0-9a-f]{12}|(?!mac:)[a-z][a-z0-9-]*:[a-z0-9._-]+)\z")
                && ValidZones(device.Zones, geometry));
        }

        public void Block(string id, PluginProcessClient client)
        {
            lock (_gate)
            {
                if (!_sessions.TryGetValue(id, out var session) || session.Client != client
                    || !Current(session) || !_blocked.Add(session.Id)) { return; }
                session.Pending = null;
                session.Accepted.Clear();
                ReplaceInventory(session.Id);
            }
        }

        public void Approve(string id)
        {
            lock (_gate)
            {
                if (!_sessions.TryGetValue(id, out var session) || session.Client.Health != "healthy") { return; }
                if (_blocked.Remove(id)) { ReplaceInventory(session.Id); }
                foreach (var device in session.Devices)
                {
                    if (_sessions.Values.Count(s => s.Devices.Any(d => d.PhysicalId == device.PhysicalId)) == 1)
                    {
                        _conflicts.Remove(device.PhysicalId);
                    }
                }
            }
        }

        public void Publish(IReadOnlyList<NativeFrame> frames)
        {
            lock (_gate)
            {
                foreach (var session in _sessions.Values)
                {
                    if (!CanWrite(session)) { continue; }
                    session.Pending = frames;
                    session.Worker ??= Task.Run(() => DrainAsync(session));
                }
            }
        }

        private bool CanWrite(Session session) => Current(session) && session.Frames && !session.Stale
            && session.Release is not { IsCompleted: false }
            && !_blocked.Contains(session.Id) && session.Client.Health == "healthy";

        private async Task DrainAsync(Session session)
        {
            while (true)
            {
                IReadOnlyList<NativeFrame> frames;
                DriverDevice[] inventory;
                lock (_gate)
                {
                    if (!CanWrite(session) || session.Pending is null)
                    {
                        session.Pending = null;
                        session.Worker = null;
                        return;
                    }
                    frames = session.Pending;
                    session.Pending = null;
                    inventory = session.Devices;
                }
                var targets = Build(session.Id, inventory, frames, _brightness);
                string[] retired;
                lock (_gate)
                {
                    if (!CanWrite(session) || inventory != session.Devices) { continue; }
                    // An offline target expires on the device. Retain its claim for explicit release
                    // without putting a slow release call ahead of the remaining live targets.
                    retired = _claims.Where(pair => pair.Value.Session == session &&
                        !inventory.Any(device => device.DeviceId == pair.Value.Device && !device.Online) &&
                        (_conflicts.Contains(pair.Key) || !targets.Any(target => target.Device.PhysicalId == pair.Key
                            && target.Device.DeviceId == pair.Value.Device))).Select(pair => pair.Value.Device).ToArray();
                }
                if (retired.Length > 0) { await ReleaseAsync(session, retired).ConfigureAwait(false); }
                foreach (var batch in Batches(targets))
                {
                    DriverFrameParameters request;
                    lock (_gate)
                    {
                        if (!CanWrite(session) || inventory != session.Devices) { break; }
                        var devices = batch.Where(target => Claim(session, target.Device))
                            .Select(target => IncludeClears(session, target)).ToList();
                        if (devices.Count == 0) { continue; }
                        request = new(++session.Sequence, devices.ToArray());
                    }
                    var result = await session.Client.SendFrameAsync(request).ConfigureAwait(false);
                    lock (_gate)
                    {
                        if (!Current(session) || inventory != session.Devices && result.IsSuccess) { break; }
                        var outcomes = result.Value?.Outcomes;
                        if (!Matches(outcomes, request.Devices.Select(item => item.DeviceId).ToArray())
                            || outcomes!.Any(item => item.Outcome is not ("accepted" or "offline" or "rejected" or "unavailable")))
                        {
                            _blocked.Add(session.Id);
                            session.Accepted.Clear();
                            ReplaceInventory(session.Id);
                            session.Pending = null;
                            break;
                        }
                        if (CanWrite(session))
                        {
                            foreach (var target in request.Devices)
                            {
                                if (outcomes!.Any(item => item.DeviceId == target.DeviceId && item.Outcome == "accepted"))
                                {
                                    Mirror(session, target);
                                }
                            }
                        }
                        if (outcomes!.All(item => item.Outcome == "accepted")) { continue; }
                        foreach (var item in outcomes!.Where(item => item.Outcome != "accepted"))
                        {
                            session.Accepted.Remove(item.DeviceId);
                            session.Devices = session.Devices.Select(device => device.DeviceId == item.DeviceId
                                ? device with { Online = false } : device).ToArray();
                        }
                        ReplaceInventory(session.Id);
                    }
                    InventoryChanged?.Invoke(this, EventArgs.Empty);
                }
            }
        }

        // Called under the routing lock immediately before dispatch. A recovered session
        // has passed approval and can resume only its own device after process exit.
        private bool Claim(Session session, DriverDevice device)
        {
            if (_conflicts.Contains(device.PhysicalId)) { return false; }
            if (_claims.TryGetValue(device.PhysicalId, out var owner))
            {
                if (owner.Device != device.DeviceId || owner.Session.Id != session.Id) { return false; }
                if (owner.Session != session && owner.Session.Client.Health != "exited") { return false; }
            }
            if (_claims.Any(pair => pair.Value == (session, device.DeviceId) && pair.Key != device.PhysicalId))
            {
                return false;
            }
            _claims[device.PhysicalId] = (session, device.DeviceId);
            return true;
        }

        private sealed record Target(DriverDevice Device, DriverFrameDevice Pixels);

        private static List<Target> Build(string id, DriverDevice[] inventory, IReadOnlyList<NativeFrame> frames,
            BrightnessSettings brightness)
        {
            var targets = new List<Target>();
            foreach (var device in inventory.Where(item => item.Online))
            {
                var zones = new List<DriverFrameZone>();
                foreach (var frame in frames)
                {
                    var binding = frame.Binding;
                    if (binding is not null && (binding.Plugin != id || binding.DeviceScope?.Kind is not ("provider-managed" or "devices")
                        || binding.DeviceScope.Kind == "devices" && binding.DeviceScope.DeviceIds?.Contains(device.DeviceId) != true
                            && binding.DeviceScope.DeviceIds?.Contains(device.PhysicalId) != true)) { continue; }
                    foreach (var zone in device.Zones)
                    {
                        if (zones.Any(item => item.ZoneId == zone.ZoneId)) { continue; }
                        // Layouts use the physical ID or driver-qualified ID. Local IDs require a scoped binding.
                        var key = (device.PhysicalId, zone.ZoneId);
                        if (!frame.Zones.Contains(key)) { key = (id + "/" + device.DeviceId, zone.ZoneId); }
                        if (!frame.Zones.Contains(key) && binding is not null) { key = (device.DeviceId, zone.ZoneId); }
                        var samples = frame.Zones[key].ToArray();
                        if (samples.Length != zone.LedCount || !MatchesGeometry(zone, samples)) { continue; }
                        var rgb = new byte[samples.Length * 3];
                        for (var i = 0; i < samples.Length; i++)
                        {
                            var color = samples[i].Color;
                            rgb[i * 3] = color.R;
                            rgb[i * 3 + 1] = color.G;
                            rgb[i * 3 + 2] = color.B;
                        }
                        brightness.Scale(device.PhysicalId, rgb);
                        zones.Add(new(zone.ZoneId, rgb));
                    }
                }
                if (zones.Count > 0) { targets.Add(new(device, new(device.DeviceId, zones.ToArray()))); }
            }
            return targets;
        }

        private static bool MatchesGeometry(DriverZone zone, Core.Rendering.LedSample[] samples)
        {
            for (var i = 0; i < samples.Length; i++)
            {
                var led = zone.Leds?[i];
                if (led is null ? samples[i].LocalPosition is not null
                    : samples[i].Target.LedId != led.Id || samples[i].LocalPosition != new Core.Rendering.Point2D(led.X, led.Y))
                {
                    return false;
                }
            }
            return true;
        }

        private static DriverFrameDevice IncludeClears(Session session, Target target)
        {
            var device = target.Device;
            var zones = target.Pixels.Zones.ToList();
            var active = zones.Select(zone => zone.ZoneId).ToHashSet();
            if (session.Controlled.TryGetValue(device.PhysicalId, out var previous))
            {
                foreach (var zone in device.Zones)
                {
                    if (previous.Contains(zone.ZoneId) && active.Add(zone.ZoneId))
                    {
                        zones.Add(new(zone.ZoneId, new byte[3 * zone.LedCount]));
                    }
                }
            }
            session.Controlled[device.PhysicalId] = active;
            return new(device.DeviceId, zones.ToArray());
        }

        private static IEnumerable<List<Target>> Batches(List<Target> targets)
        {
            var batch = new List<Target>();
            var count = 0;
            foreach (var target in targets)
            {
                var leds = target.Device.Zones.Sum(zone => zone.LedCount);
                if (count + leds > 65536)
                {
                    yield return batch;
                    batch = [];
                    count = 0;
                }
                batch.Add(target);
                count += leds;
            }
            if (batch.Count > 0) { yield return batch; }
        }

        private static bool Matches(DriverOutcome[]? outcomes, string[] ids) =>
            outcomes is not null && outcomes.Length == ids.Length && outcomes.All(item => item is not null)
            && ids.ToHashSet(StringComparer.Ordinal).SetEquals(outcomes.Select(item => item.DeviceId));

        private async Task ReleaseAsync(Session session, string[] ids)
        {
            lock (_gate)
            {
                foreach (var id in ids)
                {
                    if (session.Accepted.Remove(id, out var frame) && Current(session))
                    {
                        QueueFrame(session.Id, frame with { Zones = [] });
                    }
                }
            }
            var response = await session.Client.ReleaseDevicesAsync(ids).ConfigureAwait(false);
            var results = response.Value?.Outcomes;
            if (!Matches(results, ids)) { return; }
            lock (_gate)
            {
                foreach (var item in results!)
                {
                    if (item.Outcome is not ("released" or "nothing-to-release")) { continue; }
                    var key = _claims.FirstOrDefault(pair => pair.Value == (session, item.DeviceId)).Key;
                    if (key is not null)
                    {
                        session.Controlled.Remove(key);
                        _claims.Remove(key);
                    }
                }
            }
        }

        private Task BeginRelease(Session session)
        {
            lock (_gate)
            {
                if (session.Release is { IsCompleted: false }) { return session.Release; }
                session.Pending = null;
                return session.Release = Task.Run(() => DrainAndReleaseAsync(session));
            }
        }

        private async Task DrainAndReleaseAsync(Session session)
        {
            Task? worker;
            lock (_gate) { worker = session.Worker; }
            if (worker is not null) { await worker.ConfigureAwait(false); }
            string[] ids;
            lock (_gate)
            {
                ids = _claims.Values.Where(item => item.Session == session).Select(item => item.Device).ToArray();
            }
            if (ids.Length > 0) { await ReleaseAsync(session, ids).ConfigureAwait(false); }
        }

        public async Task<bool> ReleaseAllAsync()
        {
            Session[] sessions;
            lock (_gate) { sessions = _sessions.Values.ToArray(); }
            await Task.WhenAll(sessions.Select(BeginRelease)).ConfigureAwait(false);
            lock (_gate) { return _claims.Count == 0; }
        }

        public Task DetachAsync(string id)
        {
            lock (_gate)
            {
                _previews.Remove(id);
                return _sessions.TryGetValue(id, out var session) ? StopAsync(session) : Task.CompletedTask;
            }
        }

        private Task StopAsync(Session session)
        {
            lock (_gate)
            {
                if (session.Stop is null)
                {
                    session.Stop = RemoveAsync(session);
                    ReplaceInventory(session.Id);
                }
                return session.Stop;
            }
        }

        private async Task RemoveAsync(Session session)
        {
            await BeginRelease(session).ConfigureAwait(false);
            lock (_gate)
            {
                if (_sessions.GetValueOrDefault(session.Id) != session) { return; }
                _sessions.Remove(session.Id);
            }
            InventoryChanged?.Invoke(this, EventArgs.Empty);
        }
    }
}
