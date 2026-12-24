using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using FocusRgb.App.Plugins.Packages;
using FocusRgb.App.Plugins.Runtime;
using FocusRgb.App.Views.Dialogs;
using FocusRgb.Core.Configuration;
using FocusRgb.Core.Coordination;
using FocusRgb.Core.Protocol;
using FocusRgb.Core.Selection;
using FocusRgb.TestSupport;

namespace FocusRgb.App.Tests
{
    /// <summary>Exercises the real stdio process boundary against the main-repository fake plugin.</summary>
    public sealed class PluginProcessTests
    {
        [Fact]
        public async Task CatalogAndApply_ReturnTypedResults_WhenFakePluginIsHealthy()
        {
            var started = await StartAsync();
            Assert.True(started.IsSuccess, started.ErrorMessage);
            await using var client = started.Client!;

            var catalog = await client.ListCatalogAsync("effect", TestContext.Current.CancellationToken);
            var applied = await client.ApplyBindingAsync(new BindingApplyParameters
            {
                Profile = "programming",
                BindingId = "main",
                RenderingAuthority = "provider",
                DeviceScope = new PluginDeviceScope { Kind = "provider-managed" },
                Effect = new PluginResourceReference { ResourceId = "fake-aurora", DisplayName = "Aurora" }
            }, TestContext.Current.CancellationToken);
            var status = await client.GetStatusAsync(TestContext.Current.CancellationToken);

            Assert.True(catalog.IsSuccess, catalog.ErrorMessage);
            Assert.Equal("fake-aurora", Assert.Single(catalog.Value!.Items).ResourceId);
            Assert.True(applied.IsSuccess, applied.ErrorMessage);
            Assert.Equal("applied", applied.Value!.Outcome);
            Assert.Equal("fake-aurora", status.Value!.Current!.Effect!.ResourceId);
            Assert.Equal("healthy", client.Health);
        }

        [Theory]
        [InlineData("output", "1.8", "supported", true)]
        [InlineData("output", "1.7", "supported", true)]
        [InlineData("output", "1.7", "unsupported", true)]
        [InlineData("output", "1.7", "unknown", false)]
        [InlineData("driver", "1.7", "supported", false)]
        [InlineData("output", "1.6", "supported", false)]
        public async Task StartAsync_ValidatesPreview_WhenCapabilityDeclared(
            string role, string version, string support, bool accepted)
        {
            var manifest = new PluginManifest { Id = "fake-output", ContractVersion = version, Roles = [role] };
            var started = await StartAsync(manifest, "--preview-support", support, "--contract-version", version);
            await using var client = started.Client;
            Assert.Equal(accepted, started.IsSuccess);
        }

        [Fact]
        public async Task StartAsync_SendsSelectedModels_WhenDriverIsSelective()
        {
            var manifest = FakePluginPackage.Driver(devices: [new() { Id = "desk", DisplayName = "Desk" }]);
            var launch = new PluginLaunchSpec
            {
                FileName = "dotnet", SelectedDeviceIds = ["desk"],
                Arguments = [RepositoryPaths.FakePlugin, "--driver", manifest.Id!, "--contract-version", "1.8", "--selected", "desk"]
            };
            var started = await PluginProcessClient.StartAsync(launch, manifest, TestContext.Current.CancellationToken);
            await using var client = started.Client;
            Assert.True(started.IsSuccess, started.ErrorMessage);
        }

        [Theory]
        [InlineData("output", "1.7", true)]
        [InlineData("output", "1.5", true)]
        [InlineData("output", "1.6", true)]
        [InlineData("output", "1.4", false)]
        [InlineData("detector", "1.6", false)]
        public async Task StartAsync_ValidatesRoleAndVersion_WhenPluginDeclaresDriverCapabilities(
            string role, string version, bool accepted)
        {
            var manifest = new PluginManifest { Id = "fake-output", ContractVersion = version, Roles = [role] };
            var started = await StartAsync(manifest, "--driver", manifest.Id, "--contract-version", version);
            await using var client = started.Client;

            Assert.Equal(accepted, started.IsSuccess);
            if (!accepted)
            {
                Assert.Equal("contract-incompatible", started.ErrorCode);
            }
        }

        [Fact]
        public async Task StartAsync_ReturnsContractIncompatible_WhenPluginReportsDifferentMajor()
        {
            var started = await StartAsync("--contract-version", "2.0");

            Assert.False(started.IsSuccess);
            Assert.Equal("contract-incompatible", started.ErrorCode);
        }

        [Fact]
        public async Task StartAsync_ExposesHostManagedPluginDataDirectory()
        {
            await using var temporary = new TempDirectory(nameof(StartAsync_ExposesHostManagedPluginDataDirectory));
            var recorded = Path.Combine(temporary.Path, "data-directory.txt");
            var dataDirectory = Path.Combine(temporary.Path, "plugin-data", "fake-output");
            var launch = new PluginLaunchSpec
            {
                FileName = "dotnet",
                Arguments = [RepositoryPaths.FakePlugin, "--data-directory-file", recorded]
            };

            var started = await PluginProcessClient.StartAsync(
                launch, Manifest(), dataDirectory, TestContext.Current.CancellationToken);

            Assert.True(started.IsSuccess, started.ErrorMessage);
            await using var client = started.Client!;
            Assert.Equal(Path.GetFullPath(dataDirectory), await File.ReadAllTextAsync(
                recorded, TestContext.Current.CancellationToken));
        }

        [Theory]
        [InlineData("1.0", false)]
        [InlineData("1.1", false)]
        [InlineData("1.2", false)]
        [InlineData("1.3", false)]
        [InlineData("1.4", true)]
        [InlineData("1.5", true)]
        [InlineData("1.6", true)]
        public async Task StartAsync_GatesWriteAndLoopback_WhenContractVersionChanges(string version, bool valid)
        {
            foreach (var resource in new[] { "filesystem.write", "network.listen.loopback" })
            {
                var manifest = Manifest(version);
                manifest.Resources!.Add(resource);
                var started = await StartAsync(manifest, "--contract-version", version);
                await using var client = started.Client;
                Assert.Equal(valid, started.IsSuccess);
                if (!valid)
                {
                    Assert.Equal("contract-incompatible", started.ErrorCode);
                }
            }
        }

        [Fact]
        public async Task StartAsync_RejectsLegacyContract()
        {
            var started = await StartAsync(Manifest("0.1"), "--contract-version", "0.1");

            Assert.False(started.IsSuccess);
            Assert.Equal("contract-incompatible", started.ErrorCode);
        }

        [Fact]
        public async Task StartAsync_AcceptsMissingSdkIdentity()
        {
            var started = await StartAsync();

            Assert.True(started.IsSuccess, started.ErrorMessage);
            Assert.Null(started.Handshake!.Sdk);
            await started.Client!.DisposeAsync();
        }

        [Fact]
        public async Task StartAsync_RejectsNullCapabilities()
        {
            var started = await StartAsync("--null-capabilities");

            Assert.False(started.IsSuccess);
            Assert.Equal("contract-incompatible", started.ErrorCode);
        }

        [Fact]
        public async Task StartAsync_ReturnsPluginExited_WhenOnlyStdoutIsNotJson()
        {
            var started = await StartAsync("--malformed");

            Assert.False(started.IsSuccess);
            Assert.Equal("plugin-exited", started.ErrorCode);
        }

        [Fact]
        public async Task GetStatusAsync_ReturnsPluginExited_WhenChildExitsMidRequest()
        {
            var started = await StartAsync("--exit-on-status");
            Assert.True(started.IsSuccess, started.ErrorMessage);
            await using var client = started.Client!;
            var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            client.StatusChanged += (_, _) => exited.TrySetResult();

            var status = await client.GetStatusAsync(TestContext.Current.CancellationToken);
            await exited.Task.WaitAsync(TestContext.Current.CancellationToken);

            Assert.False(status.IsSuccess);
            Assert.Equal("plugin-exited", status.ErrorCode);
            Assert.Equal("exited", client.Health);
        }

        [Fact]
        public async Task GetStatusAsync_ReturnsTimeout_WithoutHangingLateResponse()
        {
            var started = await StartAsync("--delay-ms", "5500");
            Assert.True(started.IsSuccess, started.ErrorMessage);
            await using var client = started.Client!;

            var status = await client.GetStatusAsync(TestContext.Current.CancellationToken);

            Assert.False(status.IsSuccess);
            Assert.Equal("timeout", status.ErrorCode);
        }

        [Fact]
        public async Task StalledStdin_MarksClientUnhealthyAndFailsLaterCallsWithoutThrowing()
        {
            var started = await StartAsync("--stall-after-initialize");
            Assert.True(started.IsSuccess, started.ErrorMessage);
            await using var client = started.Client!;

            var stalled = await client.ListCatalogAsync(
                new string('x', 128 * 1024), TestContext.Current.CancellationToken);
            var startedAt = Stopwatch.GetTimestamp();
            var later = await client.GetStatusAsync(TestContext.Current.CancellationToken);

            Assert.Equal("timeout", stalled.ErrorCode);
            Assert.Equal("timeout", later.ErrorCode);
            Assert.Equal("unhealthy", client.Health);
            Assert.True(Stopwatch.GetElapsedTime(startedAt) < TimeSpan.FromSeconds(1));
        }

        [Fact]
        public async Task CancellationDuringWrite_DoesNotCorruptLaterRequests()
        {
            var started = await StartAsync("--invalid-response", "delayed-read");
            Assert.True(started.IsSuccess, started.ErrorMessage);
            await using var client = started.Client!;
            using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.ListCatalogAsync(
                new string('x', 128 * 1024), cancellation.Token));
            var status = await client.GetStatusAsync(TestContext.Current.CancellationToken);

            Assert.True(status.IsSuccess, status.ErrorMessage);
            Assert.Equal("healthy", client.Health);
        }

        [Theory]
        [InlineData("method-not-found", "capability-unsupported", -32601)]
        [InlineData("request-cancelled", "request-cancelled", -32800)]
        public async Task JsonRpcError_PreservesNumericCodeAndMapsKnownMeaning(
            string response,
            string expectedCode,
            int expectedJsonRpcCode)
        {
            var started = await StartAsync("--invalid-response", response);
            Assert.True(started.IsSuccess, started.ErrorMessage);
            await using var client = started.Client!;

            var status = await client.GetStatusAsync(TestContext.Current.CancellationToken);

            Assert.Equal(expectedCode, status.ErrorCode);
            Assert.Equal(expectedJsonRpcCode, status.JsonRpcErrorCode);
            Assert.Contains(expectedJsonRpcCode.ToString(System.Globalization.CultureInfo.InvariantCulture),
                status.ErrorMessage, StringComparison.Ordinal);
        }

        [Fact]
        public async Task UnknownNotification_IsIgnored()
        {
            var started = await StartAsync("--invalid-response", "unknown-notification");
            Assert.True(started.IsSuccess, started.ErrorMessage);
            await using var client = started.Client!;

            var status = await client.GetStatusAsync(TestContext.Current.CancellationToken);

            Assert.True(status.IsSuccess, status.ErrorMessage);
            Assert.Equal("healthy", client.Health);
        }

        [Theory]
        [InlineData("string-id")]
        [InlineData("null-id")]
        [InlineData("array")]
        [InlineData("error-string")]
        [InlineData("oversize")]
        public async Task MalformedLine_DoesNotStopReaderOrBreakDispose(string kind)
        {
            var started = await StartAsync("--invalid-response", kind);
            Assert.True(started.IsSuccess, started.ErrorMessage);
            await using var client = started.Client!;

            var status = await client.GetStatusAsync(TestContext.Current.CancellationToken);
            var catalog = await client.ListCatalogAsync("effect", TestContext.Current.CancellationToken);

            Assert.Equal("malformed-response", status.ErrorCode);
            Assert.True(catalog.IsSuccess, catalog.ErrorMessage);
        }

        [Fact]
        public async Task MalformedResponseRaisesStatusChangedForSupervision()
        {
            var started = await StartAsync("--invalid-response", "array");
            Assert.True(started.IsSuccess, started.ErrorMessage);
            await using var client = started.Client!;
            var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            client.StatusChanged += (_, _) => changed.TrySetResult();

            var status = await client.GetStatusAsync(TestContext.Current.CancellationToken);

            Assert.Equal("malformed-response", status.ErrorCode);
            await changed.Task.WaitAsync(TestContext.Current.CancellationToken);
            Assert.Equal("unhealthy", client.Health);
        }

        [Fact]
        public async Task StrayStdoutLine_DoesNotFailPendingRequest()
        {
            var started = await StartAsync("--invalid-response", "stray");
            Assert.True(started.IsSuccess, started.ErrorMessage);
            await using var client = started.Client!;

            var status = await client.GetStatusAsync(TestContext.Current.CancellationToken);

            Assert.True(status.IsSuccess, status.ErrorMessage);
            Assert.Equal("healthy", client.Health);
        }

        [Fact]
        public async Task StartAsync_DrainsAndBuffersUtf8StderrBeforeHandshake()
        {
            var started = await StartAsync("--stderr-bytes", "200000");
            Assert.True(started.IsSuccess, started.ErrorMessage);
            await using var client = started.Client!;
            var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var length = 0;

            client.LogReceived += (_, value) =>
            {
                if (Interlocked.Add(ref length, value.Length) == 200000) received.TrySetResult();
            };

            await received.Task.WaitAsync(TestContext.Current.CancellationToken);
            Assert.Equal(200000, length);
        }

        [Fact]
        public async Task BufferedPluginLogsAreBounded()
        {
            var started = await StartAsync("--stderr-bytes", (600 * 1024).ToString(System.Globalization.CultureInfo.InvariantCulture));
            Assert.True(started.IsSuccess, started.ErrorMessage);
            await using var client = started.Client!;
            var messages = new List<string>();

            client.LogReceived += (_, value) => messages.Add(value);

            Assert.Equal(501, messages.Count);
            Assert.StartsWith("Dropped ", messages[0], StringComparison.Ordinal);
        }

        [Fact]
        public async Task ConcurrentDisposeIsIdempotent()
        {
            var started = await StartAsync();
            Assert.True(started.IsSuccess, started.ErrorMessage);

            await Task.WhenAll(
                started.Client!.DisposeAsync().AsTask(),
                started.Client.DisposeAsync().AsTask());
        }

        [Fact]
        public async Task DisposeTerminatesPluginGrandchildren()
        {
            var pidFile = Path.Combine(Path.GetTempPath(), $"FocusRGB-grandchild-{Guid.NewGuid():N}.pid");
            var started = await StartAsync("--spawn-grandchild", pidFile);
            Assert.True(started.IsSuccess, started.ErrorMessage);
            for (var attempt = 0; attempt < 50 && !File.Exists(pidFile); attempt++)
                await Task.Delay(100, TestContext.Current.CancellationToken);
            Assert.True(File.Exists(pidFile));
            var process = Process.GetProcessById(int.Parse(
                await File.ReadAllTextAsync(pidFile, TestContext.Current.CancellationToken),
                System.Globalization.CultureInfo.InvariantCulture));

            await started.Client!.DisposeAsync();

            await process.WaitForExitAsync(TestContext.Current.CancellationToken).WaitAsync(
                TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.True(process.HasExited);
            File.Delete(pidFile);
        }

        [Fact]
        public async Task OversizedStderrLine_PublishesTruncationMarker()
        {
            var started = await StartAsync("--stderr-line-bytes", "1100000");
            Assert.True(started.IsSuccess, started.ErrorMessage);
            await using var client = started.Client!;
            var received = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            client.LogReceived += (_, value) => received.TrySetResult(value);

            var message = await received.Task.WaitAsync(TestContext.Current.CancellationToken);

            Assert.Contains("exceeded the 1 MiB limit", message, StringComparison.Ordinal);
        }

        [Fact]
        public async Task Catalog_PreservesUtf8Text()
        {
            var started = await StartAsync("--catalog-name", "Café");
            Assert.True(started.IsSuccess, started.ErrorMessage);
            await using var client = started.Client!;

            var catalog = await client.ListCatalogAsync("effect", TestContext.Current.CancellationToken);

            Assert.Equal("Café", Assert.Single(catalog.Value!.Items).DisplayName);
        }

        [Fact]
        public async Task ConcurrentCalls_CorrelateOutOfOrderResponses()
        {
            var started = await StartAsync("--delay-ms", "200");
            Assert.True(started.IsSuccess, started.ErrorMessage);
            await using var client = started.Client!;

            var status = client.GetStatusAsync(TestContext.Current.CancellationToken);
            var catalog = client.ListCatalogAsync("effect", TestContext.Current.CancellationToken);
            await Task.WhenAll(status, catalog);
            var statusResult = await status;
            var catalogResult = await catalog;

            Assert.True(statusResult.IsSuccess, statusResult.ErrorMessage);
            Assert.True(catalogResult.IsSuccess, catalogResult.ErrorMessage);
        }

        [Fact]
        public async Task StatusChanged_IsCoalescedUntilStatusIsRead()
        {
            var started = await StartAsync("--notify-count", "3");
            Assert.True(started.IsSuccess, started.ErrorMessage);
            await using var client = started.Client!;
            var notifications = 0;
            client.StatusChanged += (_, _) => Interlocked.Increment(ref notifications);
            var parameters = new BindingApplyParameters
            {
                Profile = "default",
                BindingId = "main",
                RenderingAuthority = "provider",
                DeviceScope = new PluginDeviceScope { Kind = "provider-managed" }
            };

            await client.ApplyBindingAsync(parameters, TestContext.Current.CancellationToken);
            Assert.Equal(1, notifications);
            await client.GetStatusAsync(TestContext.Current.CancellationToken);
            await client.ApplyBindingAsync(parameters, TestContext.Current.CancellationToken);

            Assert.Equal(2, notifications);
        }

        [Fact]
        public async Task StatusChanged_DuringStatusRead_IsNotLost()
        {
            var started = await StartAsync("--notify-count", "1", "--notify-during-status");
            Assert.True(started.IsSuccess, started.ErrorMessage);
            await using var client = started.Client!;
            var notifications = 0;
            client.StatusChanged += (_, _) => Interlocked.Increment(ref notifications);
            var parameters = new BindingApplyParameters
            {
                Profile = "default",
                BindingId = "main",
                RenderingAuthority = "provider",
                DeviceScope = new PluginDeviceScope { Kind = "provider-managed" }
            };
            await client.ApplyBindingAsync(parameters, TestContext.Current.CancellationToken);

            await client.GetStatusAsync(TestContext.Current.CancellationToken);

            Assert.Equal(2, notifications);
        }

        [Fact]
        public async Task StartAsync_KillsProcess_WhenInitializationIsCancelled()
        {
            var pidFile = Path.Combine(Path.GetTempPath(), $"FocusRgb.{Guid.NewGuid():N}.pid");
            using var cancellation = new CancellationTokenSource();
            try
            {
                var start = StartAsync(cancellation.Token, "--pid-file", pidFile, "--initialize-delay-ms", "5000");
                while (!File.Exists(pidFile))
                    await Task.Delay(20, TestContext.Current.CancellationToken);
                var pid = int.Parse(
                    await File.ReadAllTextAsync(pidFile, TestContext.Current.CancellationToken),
                    System.Globalization.CultureInfo.InvariantCulture);
                cancellation.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start);

                try
                {
                    await Process.GetProcessById(pid).WaitForExitAsync(TestContext.Current.CancellationToken)
                        .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
                }
                catch (ArgumentException)
                {
                }
            }
            finally
            {
                await DeleteWithRetryAsync(pidFile, TestContext.Current.CancellationToken);
            }
        }

        private static async Task DeleteWithRetryAsync(string path, CancellationToken cancellationToken)
        {
            for (var attempt = 0; File.Exists(path); attempt++)
            {
                try
                {
                    File.Delete(path);
                }
                catch (IOException) when (attempt < 49)
                {
                    await Task.Delay(20, cancellationToken);
                }
            }
        }

        [Fact]
        public async Task Runtime_ReportsMissingEnabledPackage_WithoutFailingStartup()
        {
            var tempDirectory = new TempDirectory(nameof(PluginProcessTests));
            var directory = tempDirectory.Path;
            try
            {
                await using var runtime = await PluginRuntime.StartAsync(
                    directory, ["missing-plugin"], TestContext.Current.CancellationToken);

                var entry = Assert.Single(runtime.Entries);
                Assert.False(entry.IsRunning);
                Assert.Equal("plugin-absent", entry.ErrorCode);
            }
            finally
            {
                tempDirectory.Dispose();
            }
        }

        [Fact]
        public async Task Runtime_RestartsOnlyRequestedPlugin_AndKeepsHealthyPeerRunning()
        {
            var tempDirectory = new TempDirectory(nameof(PluginProcessTests));
            var directory = tempDirectory.Path;
            try
            {
                await FakePluginPackage.CreateAsync(directory, TestContext.Current.CancellationToken);
                await using var runtime = await PluginRuntime.StartAsync(
                    directory, ["fake-output", "missing-plugin"], TestContext.Current.CancellationToken);
                var healthy = runtime.Entries.Single(entry => entry.PluginId == "fake-output");
                Assert.True(healthy.IsRunning);

                var restarted = await runtime.RestartAsync(
                    directory, "missing-plugin", TestContext.Current.CancellationToken);

                Assert.False(restarted.IsRunning);
                Assert.Same(healthy, runtime.Entries.Single(entry => entry.PluginId == "fake-output"));
                var status = await healthy.Client!.GetStatusAsync(TestContext.Current.CancellationToken);
                Assert.True(status.IsSuccess, status.ErrorMessage);
            }
            finally
            {
                tempDirectory.Dispose();
            }
        }

        [Fact]
        public async Task Runtime_StopsAndStartsOnlyRequestedPlugin_AndKeepsHealthyPeerRunning()
        {
            var tempDirectory = new TempDirectory(nameof(PluginProcessTests));
            var directory = tempDirectory.Path;
            try
            {
                await FakePluginPackage.CreateAsync(directory, TestContext.Current.CancellationToken);
                await using var runtime = await PluginRuntime.StartAsync(
                    directory, ["fake-output", "missing-plugin"], TestContext.Current.CancellationToken);
                var healthy = runtime.Entries.Single(entry => entry.PluginId == "fake-output");

                Assert.True(await runtime.StopAsync(
                    "missing-plugin", TestContext.Current.CancellationToken));
                Assert.DoesNotContain(runtime.Entries, entry => entry.PluginId == "missing-plugin");
                Assert.Same(healthy, runtime.Entries.Single(entry => entry.PluginId == "fake-output"));

                var started = await runtime.StartPluginAsync(
                    directory, "missing-plugin", TestContext.Current.CancellationToken);

                Assert.False(started.IsRunning);
                Assert.Same(started, runtime.Entries.Single(entry => entry.PluginId == "missing-plugin"));
                Assert.Same(healthy, runtime.Entries.Single(entry => entry.PluginId == "fake-output"));
                var status = await healthy.Client!.GetStatusAsync(TestContext.Current.CancellationToken);
                Assert.True(status.IsSuccess, status.ErrorMessage);
            }
            finally
            {
                tempDirectory.Dispose();
            }
        }

        [Fact]
        public async Task Runtime_StopAsync_StopsRunningPluginAndRemovesItsEntry()
        {
            var tempDirectory = new TempDirectory(nameof(PluginProcessTests));
            var directory = tempDirectory.Path;
            try
            {
                await FakePluginPackage.CreateAsync(directory, TestContext.Current.CancellationToken);
                await using var runtime = await PluginRuntime.StartAsync(
                    directory, ["fake-output"], TestContext.Current.CancellationToken);
                var client = Assert.Single(runtime.Entries).Client!;

                Assert.True(await runtime.StopAsync(
                    "fake-output", TestContext.Current.CancellationToken));

                Assert.Empty(runtime.Entries);
                Assert.Equal("exited", client.Health);
            }
            finally
            {
                tempDirectory.Dispose();
            }
        }

        [Fact]
        public async Task Runtime_StartPluginAsync_RejectsAlreadyRunningPlugin()
        {
            var tempDirectory = new TempDirectory(nameof(PluginProcessTests));
            var directory = tempDirectory.Path;
            try
            {
                await FakePluginPackage.CreateAsync(directory, TestContext.Current.CancellationToken);
                await using var runtime = await PluginRuntime.StartAsync(
                    directory, ["fake-output"], TestContext.Current.CancellationToken);
                var running = Assert.Single(runtime.Entries);

                var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    runtime.StartPluginAsync(
                        directory, "fake-output", TestContext.Current.CancellationToken));

                Assert.Contains("must be stopped", exception.Message, StringComparison.Ordinal);
                Assert.Same(running, Assert.Single(runtime.Entries));
            }
            finally
            {
                tempDirectory.Dispose();
            }
        }

        [Theory]
        [InlineData("enable")]
        [InlineData("save")]
        [InlineData("reinstall")]
        [InlineData("failed-save")]
        public async Task ManagedStart_ResumesOnlyOnSuccess_WhenPluginPreviouslyRecovered(string action)
        {
            const string id = "fake-output";
            var token = TestContext.Current.CancellationToken;
            using var temp = new TempDirectory(nameof(PluginProcessTests));
            var packages = Path.Combine(temp.Path, "plugins");
            await FakePluginPackage.CreateAsync(packages, token);
            var archive = Path.Combine(temp.Path, "plugin.zip");
            System.IO.Compression.ZipFile.CreateFromDirectory(Path.Combine(packages, id), archive);
            var store = new Core.Persistence.LocalStateStore(temp.Path);
            var startup = await store.InitializeAsync(DateTimeOffset.UtcNow, token);
            using var app = new App();
            app.ViewModel = ViewModels.MainWindowViewModel.CreatePersistent(startup.Snapshot!, store);
            var manager = app.Manager;
            var gateway = new PluginRuntimeGateway([]);
            manager.Initialize(temp.Path, packages, gateway);
            await manager.StartPluginsAsync(packages, []);
            using var output = new OutputCoordinator(gateway, NativeSetupJson.CreateDefault());
            manager.Output = output;
            try
            {
                Assert.True((await manager.SetPluginEnabledAsync(id, true, token)).IsSuccess);
                await output.ApplyAsync(startup.Snapshot!.Settings, startup.Snapshot.State, SelectionReason.Manual(), token);
                await output.ReportAvailabilityAsync(id, false, token);
                await output.ReportAvailabilityAsync(id, true, token);
                Assert.Single(output.CurrentStatus!.Notifications);
                PluginManagementResult result;
                if (action == "enable")
                {
                    Assert.True((await manager.SetPluginEnabledAsync(id, false, token)).IsSuccess);
                    result = await manager.SetPluginEnabledAsync(id, true, token);
                }
                else if (action == "reinstall")
                {
                    var approval = await manager.InspectCustomPluginAsync(archive, false, token);
                    Assert.True(approval.IsSuccess, approval.ErrorMessage);
                    result = await manager.InstallCustomPluginAsync(archive, id, approval.Sha256!, true, false, cancellationToken: token);
                }
                else
                {
                    if (action == "save") { Assert.Single(manager.Runtime!.Entries).Client!.MarkUnhealthy(); }
                    var schema = new PluginConfigurationSchema
                    {
                        SchemaVersion = 1,
                        Fields = [new PluginConfigurationField
                        {
                            Id = "name", DisplayName = "Name", Type = "string", Default = JsonElement.Parse("\"desk\"")
                        }]
                    };
                    var values = PluginConfigurationStore.Defaults(schema);
                    result = await manager.SavePluginConfigurationAsync(id, schema,
                        action == "save" ? values : new Dictionary<string, JsonElement>(), token);
                }
                Assert.Equal(action != "failed-save", result.IsSuccess);
                Assert.True(Assert.Single(manager.Runtime!.Entries).IsRunning, result.Message);
                Assert.Equal(action == "failed-save", output.CurrentStatus.Notifications.Any());
            }
            finally { await manager.StopAsync(); }
        }

        [Fact]
        public async Task Coordinator_AppliesDesiredProfile_ThroughRealFakeProcess()
        {
            var started = await StartAsync();
            Assert.True(started.IsSuccess, started.ErrorMessage);
            await using var client = started.Client!;
            var gateway = new PluginRuntimeGateway([]);
            gateway.Attach([PluginRuntimeEntry.Ok("fake-output", client, started.Handshake!)]);
            using var coordinator = new OutputCoordinator(gateway, NativeSetupJson.CreateDefault());
            var root = JsonNode.Parse(SettingsJson.Serialize(TestSupport.ExternalSettings.Create()))!;
            root["profiles"]![0]!["bindings"]![0]!["plugin"] = "fake-output";
            var settings = SettingsJson.Load(root.ToJsonString()).Settings!;

            var status = await coordinator.ApplyAsync(settings, new SelectionStateDocument
            {
                SchemaVersion = 1,
                Mode = "manual",
                ManualProfile = "default",
                LastSelectedProfile = "default",
                UpdatedAt = DateTimeOffset.UtcNow
            }, SelectionReason.Manual(), TestContext.Current.CancellationToken);

            Assert.Equal("desired", status.Effective.Source);
            Assert.Equal("applied", Assert.Single(status.Applied!.Bindings).Outcome);
            Assert.Empty(status.Pending);
        }

        [Fact]
        public async Task Gateway_PreservesPluginExitedAvailabilityReason()
        {
            var started = await StartAsync("--exit-on-status");
            Assert.True(started.IsSuccess, started.ErrorMessage);
            await using var client = started.Client!;
            var gateway = new PluginRuntimeGateway([]);
            gateway.Attach([PluginRuntimeEntry.Ok("fake-output", client, started.Handshake!)]);
            var unavailable = new TaskCompletionSource<PluginAvailabilityChangedEventArgs>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            gateway.AvailabilityChanged += (_, change) =>
            {
                if (!change.IsAvailable) unavailable.TrySetResult(change);
            };

            await client.GetStatusAsync(TestContext.Current.CancellationToken);
            var change = await unavailable.Task.WaitAsync(
                TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            Assert.Equal("plugin-exited", change.ReasonCode);
        }

        [Fact]
        public async Task Gateway_ListsGames_OnlyWhenCapabilityWasNegotiated()
        {
            var started = await StartAsync();
            Assert.True(started.IsSuccess, started.ErrorMessage);
            await using var client = started.Client!;
            var handshake = Assert.IsType<InitializeResult>(started.Handshake);
            var gateway = new PluginRuntimeGateway([
                PluginRuntimeEntry.Ok("fake-output", client, handshake)]);

            var catalog = await gateway.ListGameCatalogAsync(
                "fake-output", TestContext.Current.CancellationToken);

            Assert.True(catalog.IsSuccess, catalog.ErrorMessage);
            var game = Assert.Single(catalog.Value!.Items);
            Assert.Equal("fake-game", game.ResourceId);
            Assert.Equal(["FakeGame.exe"], game.Game!.Executables);

            gateway.Attach([PluginRuntimeEntry.Ok("unverified-games", client,
                handshake with
                {
                    Capabilities = handshake.Capabilities.Select(capability =>
                        capability.Id == "game.catalog"
                            ? new PluginCapability
                            {
                                Id = capability.Id,
                                Support = "unverified",
                                Reason = capability.Reason
                            }
                            : capability).ToArray()
                })]);
            var unverified = await gateway.ListGameCatalogAsync(
                "unverified-games", TestContext.Current.CancellationToken);
            Assert.True(unverified.IsSuccess, unverified.ErrorMessage);

            gateway.Attach([PluginRuntimeEntry.Ok("without-games", client,
                handshake with
                {
                    Capabilities = handshake.Capabilities
                        .Where(capability => capability.Id != "game.catalog").ToArray()
                })]);
            var rejected = await gateway.ListGameCatalogAsync(
                "without-games", TestContext.Current.CancellationToken);

            Assert.False(rejected.IsSuccess);
            Assert.Equal("capability-unsupported", rejected.ErrorCode);
        }

        [Theory]
        [InlineData("1.0", "supported", false)]
        [InlineData("1.1", "supported", false)]
        [InlineData("1.2", "supported", false)]
        [InlineData("1.4", "absent", false)]
        [InlineData("1.4", "unsupported", false)]
        [InlineData("1.4", "supported", true)]
        [InlineData("1.4", "unverified", true)]
        public async Task DeactivateAsync_CallsPluginOnlyWhenNegotiated_WhenCapabilityVaries(
            string version, string support, bool expected)
        {
            var started = await StartAsync(Manifest(version), "--contract-version", version,
                "--deactivate-support", support, "--deactivate-outcome", "still-running",
                "--deactivate-message", "Still open.");
            Assert.True(started.IsSuccess, started.ErrorMessage);
            await using var client = started.Client!;
            var gateway = new PluginRuntimeGateway([PluginRuntimeEntry.Ok("fake-output", client, started.Handshake!)]);
            var result = await gateway.DeactivateAsync("fake-output", TestContext.Current.CancellationToken);
            Assert.Equal(expected ? "still-running" : null, result?.Outcome);
            Assert.Equal(expected ? "Still open." : null, result?.Reason?.Message);
        }

        [Fact]
        public async Task DeactivateAsync_RejectsMalformedResponse_WhenOutcomeIsUnknown()
        {
            var started = await StartAsync("--deactivate-outcome", "released");
            await using var client = started.Client!;
            var result = await client.DeactivateAsync(TestContext.Current.CancellationToken);
            Assert.Equal("malformed-response", result.ErrorCode);
        }

        [Fact]
        public async Task DeactivateAsync_TimesOutAfterFiveSeconds_WhenPluginStalls()
        {
            var started = await StartAsync("--deactivate-delay-ms", "30000");
            await using var client = started.Client!;
            var start = Stopwatch.GetTimestamp();
            var result = await client.DeactivateAsync(TestContext.Current.CancellationToken);
            Assert.Equal("timeout", result.ErrorCode);
            Assert.InRange(Stopwatch.GetElapsedTime(start), TimeSpan.FromSeconds(4.8), TimeSpan.FromSeconds(9));
        }

        [Fact]
        public async Task DeactivateAsync_PropagatesCancellation_WhenCallerStopsWaiting()
        {
            var started = await StartAsync("--deactivate-delay-ms", "30000");
            await using var client = started.Client!;
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            stop.CancelAfter(100);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.DeactivateAsync(stop.Token));
            Assert.Equal("healthy", client.Health);
        }

        [Fact]
        public void DeactivationMessage_SanitizesReason_WhenPluginSuppliesUntrustedText()
        {
            const string prompt = "Please close the external application for Example.";
            Assert.Equal(prompt, ProfileChangePopupWindow.DeactivationMessage("Example", null));
            Assert.Equal(prompt, ProfileChangePopupWindow.DeactivationMessage("Example", "\r\n\u202e"));
            var text = ProfileChangePopupWindow.DeactivationMessage("Example",
                "Busy\r\n\u202e\u2028\u2029" + new string('x', 500));
            Assert.StartsWith(prompt + " Busy  xxx", text);
            Assert.True(text.Length <= prompt.Length + 161);
            Assert.DoesNotContain("hunter2", ProfileChangePopupWindow.DeactivationMessage(
                "Example", "password=hunter2"));
        }

        private static Task<PluginStartResult> StartAsync(params string[] arguments)
            => StartAsync(TestContext.Current.CancellationToken, arguments);

        private static Task<PluginStartResult> StartAsync(
            CancellationToken cancellationToken,
            params string[] arguments)
            => StartAsync(Manifest(), cancellationToken, arguments);

        private static Task<PluginStartResult> StartAsync(
            PluginManifest manifest,
            params string[] arguments)
            => StartAsync(manifest, TestContext.Current.CancellationToken, arguments);

        private static Task<PluginStartResult> StartAsync(
            PluginManifest manifest,
            CancellationToken cancellationToken,
            params string[] arguments)
        {
            var launchArguments = new List<string> { RepositoryPaths.FakePlugin };
            launchArguments.AddRange(arguments);
            return PluginProcessClient.StartAsync(
                new PluginLaunchSpec { FileName = "dotnet", Arguments = launchArguments },
                manifest,
                cancellationToken);
        }

        private static PluginManifest Manifest(string? contractVersion = null) =>
            FakePluginPackage.Manifest(contractVersion: contractVersion ?? ContractVersion.Current);

    }
}
