using System.Collections.Concurrent;
using System.Diagnostics;
using FocusRgb.App.Plugins.Packages;
using FocusRgb.App.Plugins.Runtime;
using FocusRgb.Core.Configuration;
using FocusRgb.Core.Coordination;
using FocusRgb.Core.Protocol;
using FocusRgb.Core.Rendering;
using FocusRgb.Core.Selection;
using FocusRgb.TestSupport;

namespace FocusRgb.App.Tests
{
    public sealed class DriverRuntimeTests
    {
        private const string Physical = "mac:001122aabbcc";
        private const string Second = "mac:001122aabbcd";
        private readonly PluginRuntimeGateway _gateway = new([]);
        private readonly ConcurrentQueue<string> _logs = new();
        private static CancellationToken Token => TestContext.Current.CancellationToken;

        private Task<PluginProcessClient> StartAsync(string id, params string[] args) => StartAsync(id, false, args);

        private async Task<PluginProcessClient> StartAsync(string id, bool intentional, params string[] args)
        {
            var index = Array.IndexOf(args, "--contract-version");
            var version = index >= 0 ? args[index + 1] : "1.5";
            var launch = new PluginLaunchSpec
            {
                FileName = "dotnet", Arguments = [RepositoryPaths.FakePlugin, "--driver", id, .. args]
            };
            var started = await PluginProcessClient.StartAsync(launch, new PluginManifest
            {
                Id = id, ContractVersion = version, Roles = args.Contains("--preview-support") ? ["output"] : ["driver"]
            }, Token);
            Assert.True(started.IsSuccess, started.ErrorMessage);
            var client = started.Client!;
            client.LogReceived += (_, line) => _logs.Enqueue(id + " " + line);
            _gateway.Attach([PluginRuntimeEntry.Ok(id, client, started.Handshake!)], intentional);
            return client;
        }

        private static InstalledPluginInfo Installed(string id, bool enabled = true, string? name = null) => new()
        {
            Id = id, DisplayName = name ?? id, IsEnabled = enabled,
            Manifest = new PluginManifest { Roles = ["driver"] }
        };

        private Task<PluginProcessClient> PreviewAsync() =>
            StartAsync("viewer", "--preview-support", "unverified", "--contract-version", "1.8",
                "--physical-id", "fake:viewer-strip");

        private bool Received(string text) => _logs.Any(line =>
            line.StartsWith("viewer ", StringComparison.Ordinal) && line.Contains(text, StringComparison.Ordinal));

        [Fact]
        public async Task Inventory_ReplacesPrivateSnapshot_WhenDriversChange()
        {
            _gateway.UpdateInstalledPlugins([Installed("viewer"), Installed("a", false, "Studio")]);
            await using var preview = await PreviewAsync();
            await WaitAsync(() => Received("\"status\":\"disabled\",\"devices\":[]"));
            Assert.True(Received("\"driverId\":\"a\",\"displayName\":\"Studio\""));
            await using var driver = await StartAsync("a", "--private-id", "--notify-driver", "--connect-second-on-status");
            await WaitAsync(() => _gateway.GetDevices("a")?[0].Online == true);
            _gateway.UpdateInstalledPlugins([Installed("viewer"), Installed("a")]);
            await WaitAsync(() => Received("\"deviceId\":\"a/"));
            Assert.True(Received("\"online\":false"));
            Assert.True(Received("\"ledCount\":1}"));
            Assert.False(Received("\"driverId\":\"viewer\""));
            Assert.False(Received("physicalId"));
            Assert.False(Received("001122aabbcc"));
            Assert.False(Received("00:11:22"));
            Assert.True((await driver.GetStatusAsync(Token)).IsSuccess);
            await WaitAsync(() => Received("\"displayName\":\"Second\",\"online\":true"));
            await _gateway.DetachAsync("a");
            await WaitAsync(() => Received("\"status\":\"unavailable\",\"devices\":[]"));
            _gateway.UpdateInstalledPlugins([]);
            await WaitAsync(() => Received("devices []"));
        }

        [Fact]
        public async Task Preview_SuppressesRejectedPixelsAndRequiresApproval_WhenDriverRestarts()
        {
            _gateway.UpdateInstalledPlugins([Installed("a")]);
            await using var driver = await StartAsync("a", "--reject-frame");
            await using var preview = await PreviewAsync();
            await WaitAsync(() => Received("\"online\":true"));
            Publish();
            await WaitAsync(() => _gateway.GetDevices("a")?[0].Online == false);
            await driver.DisposeAsync();
            await WaitAsync(() => Received("\"status\":\"unavailable\""));
            await using var replacement = await StartAsync("a");
            await WaitAsync(() => Received("\"status\":\"blocked\""));
            Assert.False(Received("preview {"));
            _gateway.Approve("a");
            Publish(9);
            await WaitAsync(() => Received("\"rgb\":\"CQID\""));
            await _gateway.DetachAsync("viewer");
            await preview.DisposeAsync();
            await using var restarted = await PreviewAsync();
            await WaitAsync(() => _gateway.GetDevices("viewer") is not null);
            await WaitAsync(() => _logs.Count(line => line.Contains("\"rgb\":\"CQID\"", StringComparison.Ordinal)) == 2);
            Assert.True(await _gateway.ReleaseAsync());
            await WaitAsync(() => Received("\"zones\":[]"));
        }

        [Fact]
        public async Task Preview_CoalescesFramesAndSplitsInventory_WhenReaderStalls()
        {
            await using var driver = await StartAsync("a");
            await WaitAsync(() => _gateway.GetDevices("a") is not null);
            // Shared maximum-length names keep the snapshot above 768,000 bytes with fewer drivers.
            var name = new string('D', 128);
            InstalledPluginInfo[] inventory = [Installed("a"),
                .. Enumerable.Range(0, 4000).Select(i => Installed($"disabled-driver-{i}", false, name))];

            var started = await PluginProcessClient.StartAsync(new PluginLaunchSpec
            {
                FileName = "dotnet", Arguments = [RepositoryPaths.FakePlugin, "--preview-delay-ms", "1200"]
            }, new PluginManifest { Id = "fake-output", ContractVersion = ContractVersion.Current, Roles = ["output"] }, Token);
            await using var preview = started.Client!;
            preview.LogReceived += (_, line) => _logs.Enqueue("viewer " + line);

            // Complete a cold frame round trip before the viewer starts its timed stall.
            Publish(7);
            await WaitAsync(() => _logs.Contains("a frame 1 strip 070203"));
            Assert.True(await _gateway.ReleaseAsync());

            _gateway.Attach([PluginRuntimeEntry.Ok("fake-output", preview, started.Handshake!)]);
            await WaitAsync(() => Received("inventory 1 0"));
            _gateway.UpdateInstalledPlugins(inventory);
            Publish();
            await WaitAsync(() => _logs.Contains("a frame 2 strip 010203"));
            Publish(9);
            await WaitAsync(() => _logs.Contains("a frame 3 strip 090203"));
            Assert.DoesNotContain("viewer inventory 2 4001", _logs);
            await WaitAsync(() => Received("\"rgb\":\"CQID\""));
            Assert.Contains("viewer inventory 2 4001", _logs);
            Assert.False(Received("\"rgb\":\"AQID\""));
        }

        private static async Task WaitAsync(Func<bool> condition)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            while (!condition()) { await Task.Delay(10, timeout.Token); }
        }

        private void Publish(byte red = 1)
        {
            LedSample Sample(string id) => new(new(id, "main", "0"), 0, new(red, 2, 3));
            _gateway.Publish([new(new("default", [Sample(Physical), Sample(Second), Sample("fake:a"), Sample("fake:b")]), null)]);
        }

        [Fact]
        public async Task Publish_ScalesOnlyTheChosenDevice_WhenBrightnessChangesLive()
        {
            await using var first = await StartAsync("a");
            await using var other = await StartAsync("b", "--physical-id", Second);
            await WaitAsync(() => _gateway.GetDevices("a") is not null && _gateway.GetDevices("b") is not null);
            Publish(200);
            await WaitAsync(() => _logs.Contains("a frame 1 strip C80203") && _logs.Contains("b frame 1 strip C80203"));
            // 75% x 50% = 37.5% for the first device, 75% for the other.
            _gateway.SetBrightness(new BrightnessSettings().WithGlobal(75).WithDevice(Physical, 50));
            Publish(200);
            await WaitAsync(() => _logs.Contains("a frame 2 strip 4B0101") && _logs.Contains("b frame 2 strip 960202"));
            Assert.DoesNotContain("a release", _logs);
        }

        [Theory]
        [InlineData("built-in")]
        [InlineData("application")]
        [InlineData("fallback")]
        public async Task ApplyAsync_StreamsAndReleases_WhenNativeIsSelected(string mode)
        {
            await using var driver = await StartAsync("a", "--notify-driver");
            await WaitAsync(() => _gateway.GetDevices("a")?[0].Online == true);
            Assert.False(_gateway.GetDevices("a")![1].Online);
            var binding = new BindingSettings
            {
                Id = "native", Plugin = "a", RenderingAuthority = "application",
                DeviceScope = new() { Kind = "devices", DeviceIds = ["strip"] },
                Layout = new() { ResourceId = "starter" }, Effect = new() { ResourceId = "warm-white" }
            };
            var setup = NativeSetupJson.Load(NativeSetupJson.Serialize(new()
            {
                SchemaVersion = 1, Origin = "user-applied", AppliedAt = DateTimeOffset.UtcNow, Bindings = [binding]
            }));
            var layouts = new NativeLayoutsDocument(1, [new("starter", "Desk", [
                new(Physical, "main", [new("0")]), new("fake:a", "main", [new("0")])])]);
            using var coordinator = new OutputCoordinator(_gateway, setup.NativeSetup!, layouts);
            var settings = new SettingsDocument
            {
                Application = new() { LightingSource = mode == "built-in" ? "built-in" : "external" },
                Profiles = [new()
                {
                    Id = "default", Bindings = mode == "application" ? [binding] :
                        [new() { Id = "external", Plugin = "missing", RenderingAuthority = "provider" }],
                    Fallback = [new() { Kind = "native-setup" }]
                }]
            };
            var status = await coordinator.ApplyAsync(settings, new() { Mode = "manual", ManualProfile = "default" },
                SelectionReason.Manual(), Token);
            Assert.Empty(status.Pending);
            Assert.Equal(mode == "fallback" ? "fallback" : "desired", status.Effective.Source);
            await WaitAsync(() => _logs.Contains("a frame 2 strip FFD8A8"));
            Assert.True(await coordinator.DeactivateAsync(Token));
            await WaitAsync(() => _logs.Contains("a release"));
            Assert.DoesNotContain(_logs, line => line.Contains("second", StringComparison.Ordinal));
        }

        [Fact]
        public async Task Publish_ReplacesPendingFrame_WhenDriverIsBusy()
        {
            await using var driver = await StartAsync("a", "--hold-until-status");
            await WaitAsync(() => _gateway.GetDevices("a") is not null);
            Publish();
            await WaitAsync(() => _logs.Contains("a frame 1 strip 010203"));
            Publish(2);
            Publish(3);
            Assert.True((await driver.GetStatusAsync(Token)).IsSuccess);
            await WaitAsync(() => _logs.Contains("a frame 2 strip 030203"));
            Assert.True(await _gateway.ReleaseAsync());
            Assert.DoesNotContain("a frame 2 strip 020203", _logs);
        }

        [Fact]
        public async Task Publish_IsolatesTimeoutAndDropsPending_WhenOneDriverStalls()
        {
            await using var slow = await StartAsync("a", "--frame-delay-ms", "30000");
            await using var healthy = await StartAsync("b", "--physical-id", Second);
            await WaitAsync(() => _gateway.GetDevices("a") is not null && _gateway.GetDevices("b") is not null);
            var start = Stopwatch.GetTimestamp();
            Publish();
            await WaitAsync(() => _logs.Contains("a frame 1 strip 010203") && _logs.Contains("b frame 1 strip 010203"));
            Publish(2);
            await WaitAsync(() => slow.Health == "unhealthy");
            Assert.InRange(Stopwatch.GetElapsedTime(start).TotalMilliseconds, 450, 2500);
            Publish(3);
            await WaitAsync(() => _logs.Any(line => line.StartsWith("b frame", StringComparison.Ordinal)
                && line.EndsWith("030203", StringComparison.Ordinal)));
            Assert.Single(_logs, line => line.StartsWith("a frame", StringComparison.Ordinal));
        }

        [Fact]
        public async Task Publish_BlocksBothClaimsAndAutomaticTakeover_WhenPhysicalIdsConflict()
        {
            await using var first = await StartAsync("a", "--second-online");
            await using var other = await StartAsync("b", "--second-online");
            await WaitAsync(() => _gateway.GetDevices("a") is not null && _gateway.GetDevices("b") is not null);
            Publish();
            await WaitAsync(() => _logs.Contains("a frame 1 second 010203") && _logs.Contains("b frame 1 second 010203"));
            await _gateway.DetachAsync("b");
            Publish(2);
            await WaitAsync(() => _logs.Contains("a frame 2 second 020203"));
            Assert.DoesNotContain(_logs, line => line.Contains("strip", StringComparison.Ordinal));
            _gateway.Approve("a");
            _gateway.Publish([new(new("default", [new(new(Physical, "main", "0"), 0, new(1, 2, 3))]), null)]);
            await WaitAsync(() => _logs.Contains("a frame 3 strip 010203"));
        }

        [Fact]
        public async Task ReleaseAsync_BlocksTransfer_WhenDriverRefusesRelease()
        {
            await using var first = await StartAsync("a", "--reject-release");
            await WaitAsync(() => _gateway.GetDevices("a") is not null);
            Publish();
            await WaitAsync(() => _logs.Contains("a frame 1 strip 010203"));
            Assert.False(await _gateway.ReleaseAsync());
            await _gateway.DetachAsync("a");
            await using var other = await StartAsync("b");
            await WaitAsync(() => _gateway.GetDevices("b") is not null);
            Publish();
            Assert.False(await _gateway.ReleaseAsync());
            Assert.DoesNotContain(_logs, message => message.StartsWith("b frame", StringComparison.Ordinal));
        }

        [Fact]
        public async Task DetachAsync_KeepsOtherDriverStreaming_WhenOneIsRemovedAndReplaced()
        {
            await using var first = await StartAsync("a");
            await using var other = await StartAsync("b", "--physical-id", Second);
            await WaitAsync(() => _gateway.GetDevices("a") is not null && _gateway.GetDevices("b") is not null);
            Publish();
            await WaitAsync(() => _logs.Contains("a frame 1 strip 010203") && _logs.Contains("b frame 1 strip 010203"));
            await _gateway.DetachAsync("a");
            Assert.Null(_gateway.GetDevices("a"));
            await using var replacement = await StartAsync("a");
            await WaitAsync(() => _gateway.GetDevices("a") is not null);
            Publish(9);
            await WaitAsync(() => _logs.Contains("b frame 2 strip 090203"));
            Assert.DoesNotContain("a frame 1 strip 090203", _logs);
            await _gateway.DetachAsync("a");
            Publish(8);
            await WaitAsync(() => _logs.Contains("b frame 3 strip 080203"));
        }

        [Fact]
        public async Task Attach_ResumesBlockedDriver_WhenRestartIsIntentional()
        {
            await using var first = await StartAsync("a");
            await _gateway.DetachAsync("a");
            await using var recovered = await StartAsync("a");
            await WaitAsync(() => _gateway.GetDevices("a") is not null);
            Assert.False(_gateway.HasDrivers);
            await _gateway.DetachAsync("a");
            await using var replacement = await StartAsync("a", intentional: true);
            await WaitAsync(() => _gateway.GetDevices("a") is not null);
            var changes = new ConcurrentQueue<PluginAvailabilityChangedEventArgs>();
            _gateway.AvailabilityChanged += (_, change) => changes.Enqueue(change);
            recovered.MarkUnhealthy();
            _gateway.ReportAvailability(recovered, new("a", false));
            Assert.Empty(changes);
            Assert.True(_gateway.HasDrivers);
            Publish();
            await WaitAsync(() => _logs.Contains("a frame 1 strip 010203"));
        }

        [Fact]
        public async Task ReportAvailability_BlocksFramesButKeepsDevices_WhenSameDriverRecovers()
        {
            await using var driver = await StartAsync("a");
            await WaitAsync(() => _gateway.GetDevices("a") is not null);
            _gateway.ReportAvailability(driver, new("a", false));
            _gateway.ReportAvailability(driver, new("a", true));
            Assert.False(_gateway.HasDrivers);
            Assert.NotEmpty(_gateway.GetDevices("a")!);
            _gateway.Approve("a");
            Assert.True(_gateway.HasDrivers);
        }

        [Fact]
        public async Task Attach_RequiresRecoveryConsent_WhenProcessIsReplaced()
        {
            await using var first = await StartAsync("a");
            await WaitAsync(() => _gateway.GetDevices("a") is not null);
            Publish();
            await WaitAsync(() => _logs.Contains("a frame 1 strip 010203"));
            await _gateway.DetachAsync("a");
            using var coordinator = new OutputCoordinator(_gateway, NativeSetupJson.CreateDefault());
            await coordinator.ReportAvailabilityAsync("a", false, cancellationToken: Token);
            await using var replacement = await StartAsync("a");
            await WaitAsync(() => _gateway.GetDevices("a") is not null);
            await coordinator.ReportAvailabilityAsync("a", true, cancellationToken: Token);
            Publish(4);
            Assert.True(await _gateway.ReleaseAsync());
            Assert.DoesNotContain("a frame 1 strip 040203", _logs);
            await coordinator.RespondToNotificationAsync("plugin-recovered:a", "accept", Token);
            Publish(5);
            await WaitAsync(() => _logs.Contains("a frame 1 strip 050203"));
        }

        [Fact]
        public async Task Attach_ResumesSameDeviceOnlyAfterApproval_WhenDriverExitedDuringFrame()
        {
            await using var first = await StartAsync("a", "--exit-on-frame");
            await WaitAsync(() => _gateway.GetDevices("a") is not null);
            Publish();
            await WaitAsync(() => first.Health == "exited");
            Assert.Null(_gateway.GetDevices("a"));
            await using var replacement = await StartAsync("a");
            await WaitAsync(() => _gateway.GetDevices("a") is not null);
            Assert.False(_gateway.HasDrivers);
            _gateway.Approve("a");
            Publish(9);
            await WaitAsync(() => _logs.Contains("a frame 1 strip 090203"));
            Assert.True(await _gateway.ReleaseAsync());
        }

        [Fact]
        public async Task ReleaseAsync_RetainsClaimAndMarksInventoryStale_WhenControlCallsTimeOut()
        {
            await using var writer = await StartAsync("a", "--release-delay-ms", "30000");
            await WaitAsync(() => _gateway.GetDevices("a") is not null);
            Publish();
            await WaitAsync(() => _logs.Contains("a frame 1 strip 010203"));
            await using var pending = await StartAsync("b", "--inventory-delay-ms", "30000");
            var start = Stopwatch.GetTimestamp();
            Assert.False(await _gateway.ReleaseAsync());
            await WaitAsync(() => pending.Health == "unhealthy");
            Assert.InRange(Stopwatch.GetElapsedTime(start).TotalSeconds, 4.8, 9);
            Assert.Null(_gateway.GetDevices("b"));
            Assert.Equal("unhealthy", writer.Health);
        }

        [Fact]
        public async Task StartAsync_RejectsUsbHid_WhenDriverUsesContract15()
        {
            var launch = new PluginLaunchSpec
            {
                FileName = "dotnet", Arguments = [RepositoryPaths.FakePlugin, "--driver", "fake-output"]
            };
            var manifest = new PluginManifest
            {
                Id = "fake-output", ContractVersion = "1.5", Roles = ["driver"], Resources = ["usb.hid"]
            };
            var result = await PluginProcessClient.StartAsync(launch, manifest, Token);
            await using var client = result.Client;
            Assert.Equal("contract-incompatible", result.ErrorCode);
        }

        [Fact]
        public async Task StartAsync_RejectsDriverCapabilities_WhenRoleIsMissing()
        {
            var launch = new PluginLaunchSpec
            {
                FileName = "dotnet", Arguments = [RepositoryPaths.FakePlugin, "--driver", "fake-output", "--contract-version", "1.6"]
            };
            var manifest = new PluginManifest { Id = "fake-output", ContractVersion = "1.6", Roles = ["discovery"] };
            var result = await PluginProcessClient.StartAsync(launch, manifest, Token);
            Assert.Equal("contract-incompatible", result.ErrorCode);
        }

        [Fact]
        public async Task Publish_ClearsOmittedZoneAndReleases_WhenGeometryBecomesStale()
        {
            await using var driver = await StartAsync("a", "--contract-version", "1.6");
            await WaitAsync(() => _gateway.GetDevices("a") is not null);
            _gateway.UpdateInstalledPlugins([Installed("a")]);
            await using var preview = await PreviewAsync();
            await WaitAsync(() => Received("\"x\":0.25,\"y\":0.75"));
            var main = new LedSample(new(Physical, "main", "a"), 0, new(1, 2, 3), new(0.25, 0.75));
            var aux = new LedSample(new(Physical, "aux", "0"), 0, new(4, 5, 6));
            _gateway.Publish([new(new("default", [main, aux]), null)]);
            await WaitAsync(() => _logs.Contains("a aux 1 040506") && Received("\"rgb\":\"BAUG\""));
            _gateway.Publish([new(new("default", [main]), null)]);
            await WaitAsync(() => _logs.Contains("a aux 2 000000") && Received("\"rgb\":\"AAAA\""));
            _gateway.Publish([new(new("default", [main with { LocalPosition = new(0, 0) }]), null)]);
            await WaitAsync(() => _logs.Contains("a release"));
            Assert.True(await _gateway.ReleaseAsync());
            Assert.DoesNotContain(_logs, line => line.Contains("frame 3", StringComparison.Ordinal));
        }

        [Fact]
        public void Valid_RejectsInvalidMetadata_WhenGeometryIsSupplied()
        {
            var led = new DriverLed("a", 0, 1);
            static DriverDevice Device(params DriverLed[] leds) =>
                new("strip", Physical, "Desk", true, [new("main", 2, leds)]);
            var other = led with { Id = "b", Label = new string('B', 127) + "\U0001F600" };
            Assert.False(DriverRouter.Valid([Device(led, other with { Label = new string('B', 129) })]));
            Assert.True(DriverRouter.Valid([Device(led, other)]));
            Assert.False(DriverRouter.Valid([Device(led, other)], geometry: false));
            Assert.False(DriverRouter.Valid([Device(led)]));
            Assert.False(DriverRouter.Valid([Device(led, led)]));
            Assert.False(DriverRouter.Valid([Device(led, other with { X = double.NaN })]));
            Assert.False(DriverRouter.Valid([Device(led, other with { Y = 1.01 })]));
            Assert.False(DriverRouter.Valid([Device(led, other with { Id = "" })]));
        }

        [Fact]
        public void Valid_RejectsAmbiguousAndOversizedInventory_WhenZonesAccumulate()
        {
            var device = new DriverDevice("strip", Physical, "Desk", true, [new("main", 65536)]);
            Assert.True(DriverRouter.Valid([device]));
            Assert.False(DriverRouter.Valid([device, device with { DeviceId = "other" }]));
            Assert.False(DriverRouter.Valid([device with { Zones = [new("a", 65536), new("b", 1)] }]));
            Assert.False(DriverRouter.Valid([device with { PhysicalId = "mac:INVALID" }]));
        }
    }
}
