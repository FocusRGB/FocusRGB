using System.Text.RegularExpressions;
using FocusRgb.Core.Protocol;

namespace FocusRgb.App.Plugins.Runtime
{
    internal sealed partial class DriverRouter
    {
        private Dictionary<string, InstalledPluginInfo> _installed = [];
        private readonly Dictionary<string, Preview> _previews = [];

        // One writer per recipient. Only pending work changes under the routing lock.
        private sealed class Preview(PluginProcessClient client)
        {
            public PluginProcessClient Client { get; } = client;
            public bool Replace { get; set; } = true;
            public Dictionary<string, PreviewFrame> Pending { get; set; } = [];
            public Task? Worker { get; set; }
        }

        public void UpdateInstalledPlugins(IEnumerable<InstalledPluginInfo> plugins)
        {
            lock (_gate)
            {
                _installed = plugins.Where(plugin => plugin.IsDriver).ToDictionary(plugin => plugin.Id);
                ReplaceInventory();
            }
        }

        private void AttachPreview(PluginRuntimeEntry entry, bool enabled)
        {
            if (_previews.TryGetValue(entry.PluginId, out var current) && current.Client == entry.Client) { return; }
            _previews.Remove(entry.PluginId);
            if (!enabled || entry.Client is not { } client) { return; }
            var preview = new Preview(client);
            _previews.Add(entry.PluginId, preview);
            Schedule(preview);
        }

        // A driver may use the physical address itself as its local ID. Keep aliases stable
        // across refreshes, but forget removed devices and never expose driver LED labels.
        private static Dictionary<string, PreviewDevice> ProjectDevices(Session session, DriverDevice[] devices)
        {
            var result = new Dictionary<string, PreviewDevice>();
            foreach (var device in devices)
            {
                var id = session.PreviewDevices.GetValueOrDefault(device.DeviceId)?.DeviceId
                    ?? $"{session.Id}/{Guid.NewGuid():N}";
                var name = device.DisplayName;
                if (devices.Any(d => name.Contains(d.PhysicalId, StringComparison.OrdinalIgnoreCase))
                    || Regex.IsMatch(name, @"(?:[0-9a-fA-F]{2}[:.\s-]?){5}[0-9a-fA-F]{2}"))
                {
                    name = "Device";
                }
                var zones = device.Zones.Select((zone, i) => zone.Leds is null
                    ? new DriverZone($"zone-{i}", zone.LedCount)
                    : new DriverZone($"zone-{i}", zone.LedCount,
                        zone.Leds.Select((led, j) => new DriverLed($"led-{j}", led.X, led.Y)).ToArray())).ToArray();
                result.Add(device.DeviceId, new(id, name, device.Online, zones));
            }
            return result;
        }

        private void Mirror(Session session, DriverFrameDevice target)
        {
            var device = session.PreviewDevices[target.DeviceId];
            var source = session.Devices.First(item => item.DeviceId == target.DeviceId);
            var zones = target.Zones.Select(zone => zone with
            {
                ZoneId = device.Zones[Array.FindIndex(source.Zones, z => z.ZoneId == zone.ZoneId)].ZoneId
            }).ToArray();
            var frame = new PreviewFrame(device.DeviceId, zones);
            session.Accepted[target.DeviceId] = frame;
            QueueFrame(session.Id, frame);
        }

        private void QueueFrame(string driver, PreviewFrame frame)
        {
            if (_installed.GetValueOrDefault(driver)?.IsEnabled != true) { return; }
            foreach (var (id, preview) in _previews)
            {
                if (driver == id) { continue; }
                preview.Pending[frame.DeviceId] = frame;
                Schedule(preview);
            }
        }

        private void ReplaceInventory(string? changedDriver = null)
        {
            foreach (var (id, preview) in _previews)
            {
                if (id == changedDriver) { continue; }
                preview.Replace = true;
                preview.Pending.Clear();
                Schedule(preview);
            }
        }

        private PreviewDriver[] Snapshot(Preview preview)
        {
            var drivers = new List<PreviewDriver>();
            foreach (var info in _installed.Values)
            {
                if (info.Id == preview.Client.PluginId) { continue; }
                var status = info.IsEnabled ? "unavailable" : "disabled";
                PreviewDevice[] devices = [];
                if (info.IsEnabled && _sessions.TryGetValue(info.Id, out var session)
                    && Current(session) && !session.Stale && session.Client.Health == "healthy")
                {
                    status = _blocked.Contains(info.Id) ? "blocked" : "running";
                    devices = session.Devices.Select(device =>
                        session.PreviewDevices[device.DeviceId] with { Online = device.Online }).ToArray();
                    foreach (var frame in session.Accepted.Values)
                    {
                        preview.Pending[frame.DeviceId] = frame;
                    }
                }
                drivers.Add(new(info.Id, info.DisplayName, status, devices));
            }
            return drivers.ToArray();
        }

        private void Schedule(Preview preview) =>
            preview.Worker ??= Task.Run(() => DrainPreviewAsync(preview));

        private async Task DrainPreviewAsync(Preview preview)
        {
            var client = preview.Client;
            try
            {
                while (true)
                {
                    PreviewDriver[]? inventory;
                    Dictionary<string, PreviewFrame> frames;
                    lock (_gate)
                    {
                        if (_previews.GetValueOrDefault(client.PluginId!) != preview || client.Health != "healthy"
                            || !preview.Replace && preview.Pending.Count == 0)
                        {
                            preview.Worker = null;
                            return;
                        }
                        inventory = preview.Replace ? Snapshot(preview) : null;
                        preview.Replace = false;
                        frames = preview.Pending;
                        preview.Pending = [];
                    }
                    if (inventory is not null)
                    {
                        await client.SendPreviewInventoryAsync(inventory).ConfigureAwait(false);
                    }
                    foreach (var frame in frames.Values)
                    {
                        lock (_gate)
                        {
                            if (preview.Replace || _previews.GetValueOrDefault(client.PluginId!) != preview) { break; }
                            if (preview.Pending.ContainsKey(frame.DeviceId)) { continue; }
                        }
                        await client.SendPreviewAsync(PluginMethods.PreviewFrame, frame).ConfigureAwait(false);
                    }
                }
            }
            catch (Exception exception) when (exception is IOException or TimeoutException
                or OperationCanceledException or InvalidOperationException)
            {
                lock (_gate)
                {
                    if (_previews.GetValueOrDefault(client.PluginId!) == preview) { _previews.Remove(client.PluginId!); }
                }
            }
        }
    }
}
