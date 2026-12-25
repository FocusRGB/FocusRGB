using System.Text.Json.Nodes;
using FocusRgb.Core.Rendering;
using FocusRgb.Core.Protocol;
using FocusRgb.Core.Configuration;
using FocusRgb.Core.Coordination;
using FocusRgb.Core.Selection;
using FocusRgb.TestSupport;

namespace FocusRgb.Core.Tests
{
    public sealed class OutputCoordinatorTests
    {
        private static readonly DateTimeOffset Now = new(2026, 10, 15, 12, 0, 0, TimeSpan.Zero);

        [Fact]
        public async Task ApplyAsync_ResolvesCatalogAndAppliesDesiredProfile()
        {
            var gateway = new FakeGateway("fake-output");
            using var coordinator = new OutputCoordinator(gateway, NativeSetupJson.CreateDefault());

            var status = await coordinator.ApplyAsync(
                Settings(("default", "fake-output", "provider-managed", null)),
                State("default"),
                SelectionReason.Manual(),
                TestContext.Current.CancellationToken);

            var applied = Assert.Single(status.Applied!.Bindings);
            Assert.Equal("default", status.Desired.ProfileId);
            Assert.Equal("desired", status.Effective.Source);
            Assert.Equal("applied", applied.Outcome);
            Assert.Equal("fake-aurora", Assert.Single(gateway.Applied).Effect!.ResourceId);
            Assert.Equal("fake-output", coordinator.CurrentOutput!.PluginId);
            Assert.Equal("provider", coordinator.CurrentOutput.RenderingAuthority);
            Assert.Equal(["provider-managed"], coordinator.CurrentOutput.Scopes);
            Assert.Equal(coordinator.CurrentOutput.AppliedAt, coordinator.LastOutputAt);
        }

        [Fact]
        public async Task ApplyAsync_RetainsDesiredAndReportsPendingNativeFallback_WhenPluginIsAbsent()
        {
            using var coordinator = new OutputCoordinator(new FakeGateway(), NativeSetupJson.CreateDefault());

            var status = await coordinator.ApplyAsync(
                Settings(("default", "missing", "provider-managed", null)),
                State("default"),
                SelectionReason.Manual(),
                TestContext.Current.CancellationToken);

            Assert.Equal("default", status.Desired.ProfileId);
            Assert.Equal("fallback", status.Effective.Source);
            Assert.Equal("unavailable", Assert.Single(status.Applied!.Bindings).Outcome);
            Assert.Equal("plugin-absent", Assert.Single(status.Effective.Skipped).ReasonCode);
            Assert.Null(coordinator.CurrentOutput);
            Assert.Null(coordinator.LastOutputAt);
            Assert.Equal("native-output-unavailable", Assert.Single(status.Pending).ReasonCode);
        }

        [Fact]
        public async Task ApplyAsync_DoesNotStartCompetingWriter_WhenReleaseIsNotConfirmed()
        {
            var gateway = new FakeGateway("plugin-a", "plugin-b") { ReleaseOutcome = "unsupported" };
            using var coordinator = new OutputCoordinator(gateway, NativeSetupJson.CreateDefault());
            var settings = Settings(
                ("default", "plugin-a", "devices", "desk"),
                ("movie", "plugin-b", "devices", "desk"));
            await coordinator.ApplyAsync(settings, State("default"), SelectionReason.Manual(),
                TestContext.Current.CancellationToken);

            var status = await coordinator.ApplyAsync(settings, State("movie"), SelectionReason.Manual(),
                TestContext.Current.CancellationToken);

            Assert.Equal("movie", status.Desired.ProfileId);
            Assert.Equal("default", status.Applied!.ProfileId);
            Assert.Equal("applied", Assert.Single(status.Applied.Bindings).Outcome);
            Assert.Equal("device-owned-elsewhere", Assert.Single(status.Effective.Skipped).ReasonCode);
            Assert.DoesNotContain("deactivate plugin-a", gateway.Calls);
            Assert.DoesNotContain(gateway.Applied, request => request.Profile == "movie");
        }

        [Fact]
        public async Task Recovery_ReplaysOnlyCurrentIntent_WhenRestartIsIntentional()
        {
            var token = TestContext.Current.CancellationToken;
            var gateway = new FakeGateway("fake-output", "other");
            using var coordinator = new OutputCoordinator(gateway, NativeSetupJson.CreateDefault());
            var settings = Settings(("default", "fake-output", "provider-managed", null),
                ("movie", "fake-output", "provider-managed", null));
            await coordinator.ApplyAsync(settings, State("default"), SelectionReason.Manual(), token);
            foreach (var id in new[] { "fake-output", "other" })
            {
                await coordinator.ReportAvailabilityAsync(id, false, token);
                await coordinator.ReportAvailabilityAsync(id, true, token);
            }
            await coordinator.ApplyAsync(settings, State("movie"), SelectionReason.Manual(), token);
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                coordinator.ReportIntentionalStartAsync("fake-output", cancelled.Token));
            Assert.Equal(2, coordinator.CurrentStatus!.Notifications.Count);
            Assert.Single(gateway.Applied);
            await coordinator.ReportIntentionalStartAsync("fake-output", token);
            Assert.Equal("other", Assert.Single(coordinator.CurrentStatus!.Notifications).PluginId);
            Assert.Equal("movie", gateway.Applied.Last().Profile);
        }

        [Fact]
        public async Task Recovery_CoalescesAndWaitsForAccept_ThenUsesCurrentIntent()
        {
            var gateway = new FakeGateway();
            using var coordinator = new OutputCoordinator(gateway, NativeSetupJson.CreateDefault());
            var settings = Settings(
                ("default", "fake-output", "provider-managed", null),
                ("movie", "fake-output", "provider-managed", null));
            await coordinator.ApplyAsync(settings, State("default"), SelectionReason.Manual(),
                TestContext.Current.CancellationToken);

            await coordinator.ReportAvailabilityAsync("fake-output", available: false,
                TestContext.Current.CancellationToken);
            gateway.Enable("fake-output");
            await coordinator.ReportAvailabilityAsync("fake-output", available: true,
                TestContext.Current.CancellationToken);
            var recovered = await coordinator.ReportAvailabilityAsync("fake-output", available: true,
                TestContext.Current.CancellationToken);

            Assert.Single(recovered!.Notifications);
            Assert.Empty(gateway.Applied);

            var newerIntent = await coordinator.ApplyAsync(
                settings, State("movie"), SelectionReason.Manual(), TestContext.Current.CancellationToken);
            Assert.Equal("movie", newerIntent.Desired.ProfileId);
            Assert.Empty(gateway.Applied);

            var accepted = await coordinator.RespondToNotificationAsync(
                recovered.Notifications[0].Id, "accept", TestContext.Current.CancellationToken);

            Assert.Empty(accepted!.Notifications);
            Assert.Equal("movie", Assert.Single(gateway.Applied).Profile);
        }

        [Fact]
        public async Task AvailabilityLoss_ActivatesFallbackWithoutRetryingUnavailablePlugin()
        {
            var gateway = new FakeGateway("fake-output");
            using var coordinator = new OutputCoordinator(gateway, NativeSetupJson.CreateDefault());
            var settings = Settings(("default", "fake-output", "provider-managed", null));
            var applied = await coordinator.ApplyAsync(settings, State("default"), SelectionReason.Manual(),
                TestContext.Current.CancellationToken);

            var unavailable = await coordinator.ReportAvailabilityAsync(
                "fake-output", available: false, TestContext.Current.CancellationToken);

            Assert.Single(gateway.Applied);
            Assert.True(unavailable!.Sequence > applied.Sequence);
            Assert.Equal("fallback", unavailable!.Effective.Source);
            Assert.Equal("native-output-unavailable", Assert.Single(unavailable.Pending).ReasonCode);
        }

        [Fact]
        public async Task Recovery_DeclineKeepsFallbackAndDoesNotApply()
        {
            var gateway = new FakeGateway();
            using var coordinator = new OutputCoordinator(gateway, NativeSetupJson.CreateDefault());
            var settings = Settings(("default", "fake-output", "provider-managed", null));
            await coordinator.ApplyAsync(settings, State("default"), SelectionReason.Manual(),
                TestContext.Current.CancellationToken);
            await coordinator.ReportAvailabilityAsync("fake-output", available: false,
                TestContext.Current.CancellationToken);
            gateway.Enable("fake-output");
            var recovered = await coordinator.ReportAvailabilityAsync("fake-output", available: true,
                TestContext.Current.CancellationToken);

            var declined = await coordinator.RespondToNotificationAsync(
                recovered!.Notifications[0].Id, "decline", TestContext.Current.CancellationToken);

            Assert.Empty(declined!.Notifications);
            Assert.Empty(gateway.Applied);
            Assert.Equal("fallback", declined.Effective.Source);
        }

        [Fact]
        public async Task ApplyAsync_TriesRemainingSiblingBeforeNestedFallbacks()
        {
            var gateway = new FakeGateway("plugin-music");
            using var coordinator = new OutputCoordinator(gateway, NativeSetupJson.CreateDefault());
            var settings = Settings(
                ("default", "missing-default", "provider-managed", null),
                ("movie", "missing-movie", "provider-managed", null),
                ("programming", "missing-programming", "provider-managed", null),
                ("music", "plugin-music", "provider-managed", null));
            SetFallback(settings, "default", "movie", "music");
            SetFallback(settings, "movie", "programming");

            var status = await coordinator.ApplyAsync(
                settings, State("default"), SelectionReason.Manual(), TestContext.Current.CancellationToken);

            Assert.Equal("music", status.Effective.ProfileId);
            Assert.Equal(1, status.Effective.CandidateIndex);
            Assert.Equal(["default", "movie"],
                status.Effective.Skipped.Select(item => item.ProfileId));
        }

        [Fact]
        public async Task ApplyAsync_TriesFailedFallbackProfilesOwnFallbacks()
        {
            var gateway = new FakeGateway("plugin-music");
            using var coordinator = new OutputCoordinator(gateway, NativeSetupJson.CreateDefault());
            var settings = Settings(
                ("default", "missing-default", "provider-managed", null),
                ("movie", "missing-movie", "provider-managed", null),
                ("music", "plugin-music", "provider-managed", null));
            SetFallback(settings, "default", "movie");
            SetFallback(settings, "movie", "music");

            var status = await coordinator.ApplyAsync(
                settings, State("default"), SelectionReason.Manual(), TestContext.Current.CancellationToken);

            Assert.Equal("music", status.Effective.ProfileId);
            Assert.Equal(0, status.Effective.CandidateIndex);
            Assert.Equal(["default", "movie"],
                status.Effective.Skipped.Select(item => item.ProfileId));
        }

        [Fact]
        public async Task ApplyAsync_ReportsDesiredFailure_WhenEveryFallbackFails()
        {
            using var coordinator = new OutputCoordinator(new FakeGateway(), NativeSetupJson.CreateDefault());
            var original = Settings(
                ("default", "missing-default", "provider-managed", null),
                ("movie", "missing-movie", "provider-managed", null));
            var root = JsonNode.Parse(SettingsJson.Serialize(original))!;
            var movie = root["profiles"]!.AsArray()
                .Single(profile => profile!["id"]!.GetValue<string>() == "movie")!;
            movie["bindings"]![0]!["id"] = "movie-binding";
            var settings = SettingsJson.Load(root.ToJsonString()).Settings!;
            SetFallback(settings, "default", "movie");
            SetFallback(settings, "movie");

            var status = await coordinator.ApplyAsync(
                settings, State("default"), SelectionReason.Manual(), TestContext.Current.CancellationToken);

            Assert.Equal("default", status.Applied!.ProfileId);
            Assert.Equal("plugin-absent", Assert.Single(status.Applied.Bindings).ReasonCode);
            var pending = Assert.Single(status.Pending);
            Assert.Equal("main", pending.BindingId);
            Assert.Equal("plugin-absent", pending.ReasonCode);
            Assert.Contains(status.Effective.Skipped, item => item.ProfileId == "movie");
        }

        [Theory]
        [InlineData("timeout")]
        [InlineData("malformed-response")]
        [InlineData("plugin-exited")]
        public async Task ApplyAsync_RetriesAfterTransientGatewayFailure(string errorCode)
        {
            var gateway = new FakeGateway("fake-output") { ApplyErrorCode = errorCode };
            using var coordinator = new OutputCoordinator(gateway, NativeSetupJson.CreateDefault());
            var settings = Settings(("default", "fake-output", "provider-managed", null));

            var failed = await coordinator.ApplyAsync(
                settings, State("default"), SelectionReason.Manual(), TestContext.Current.CancellationToken);
            gateway.ApplyErrorCode = null;
            var retried = await coordinator.ApplyAsync(
                settings, State("default"), SelectionReason.Manual(), TestContext.Current.CancellationToken);

            Assert.Equal(errorCode, Assert.Single(failed.Effective.Skipped).ReasonCode);
            Assert.Equal("applied", Assert.Single(retried.Applied!.Bindings).Outcome);
            Assert.Single(gateway.Applied);
        }

        [Fact]
        public async Task ApplyAsync_DoesNotRetryTimedOutPluginThroughFallbacks()
        {
            var gateway = new FakeGateway("fake-output") { ApplyErrorCode = "timeout" };
            using var coordinator = new OutputCoordinator(gateway, NativeSetupJson.CreateDefault());
            var settings = Settings(
                ("default", "fake-output", "provider-managed", null),
                ("movie", "fake-output", "provider-managed", null),
                ("music", "fake-output", "provider-managed", null));
            SetFallback(settings, "default", "movie", "music");

            var status = await coordinator.ApplyAsync(
                settings, State("default"), SelectionReason.Manual(), TestContext.Current.CancellationToken);

            Assert.Equal(1, gateway.ApplyCalls);
            Assert.Equal("Transient request failure.", status.AppliedDetail);
        }

        [Fact]
        public async Task Recovery_DeclineCanBeOverriddenByExplicitSelection()
        {
            var gateway = new FakeGateway();
            using var coordinator = new OutputCoordinator(gateway, NativeSetupJson.CreateDefault());
            var settings = Settings(("default", "fake-output", "provider-managed", null));
            await coordinator.ApplyAsync(
                settings, State("default"), SelectionReason.Manual(), TestContext.Current.CancellationToken);
            await coordinator.ReportAvailabilityAsync(
                "fake-output", false, TestContext.Current.CancellationToken);
            gateway.Enable("fake-output");
            var recovered = await coordinator.ReportAvailabilityAsync(
                "fake-output", true, TestContext.Current.CancellationToken);
            await coordinator.RespondToNotificationAsync(
                recovered!.Notifications[0].Id, "decline", TestContext.Current.CancellationToken);

            var selected = await coordinator.ApplyAsync(
                settings, State("default"), SelectionReason.Manual(), approveRecovery: true,
                TestContext.Current.CancellationToken);

            Assert.Equal("applied", Assert.Single(selected.Applied!.Bindings).Outcome);
            Assert.Empty(selected.Notifications);
        }

        [Fact]
        public async Task ApplyAsync_AcceptsNothingToReleaseAndOverlapsProviderManagedScope()
        {
            var gateway = new FakeGateway("plugin-a", "plugin-b") { ReleaseOutcome = "nothing-to-release" };
            using var coordinator = new OutputCoordinator(gateway, NativeSetupJson.CreateDefault());
            var settings = Settings(
                ("default", "plugin-a", "provider-managed", null),
                ("movie", "plugin-b", "devices", "desk"));
            await coordinator.ApplyAsync(
                settings, State("default"), SelectionReason.Manual(), TestContext.Current.CancellationToken);

            var status = await coordinator.ApplyAsync(
                settings, State("movie"), SelectionReason.Manual(), TestContext.Current.CancellationToken);

            Assert.Equal("movie", status.Applied!.ProfileId);
            Assert.Single(gateway.Released);
        }

        [Fact]
        public async Task DeadOwnerDoesNotBlockAutomaticSwitching()
        {
            var gateway = new FakeGateway("plugin-a", "plugin-b") { ReleaseErrorCode = "plugin-exited" };
            using var coordinator = new OutputCoordinator(gateway, NativeSetupJson.CreateDefault());
            var settings = Settings(
                ("default", "plugin-a", "devices", "desk"),
                ("movie", "plugin-b", "devices", "desk"));
            await coordinator.ApplyAsync(
                settings, State("default"), SelectionReason.Manual(), TestContext.Current.CancellationToken);

            var unavailable = await coordinator.ReportAvailabilityAsync(
                "plugin-a", false, "plugin-exited", "The plugin process exited.",
                TestContext.Current.CancellationToken);
            var automatic = await coordinator.ApplyAsync(
                settings, State("movie"), SelectionReason.Manual(), TestContext.Current.CancellationToken);
            var selected = await coordinator.ApplyAsync(
                settings, State("movie"), SelectionReason.Manual(), approveRecovery: true,
                TestContext.Current.CancellationToken);

            Assert.Equal("unavailable", Assert.Single(unavailable!.Applied!.Bindings).Outcome);
            Assert.Equal("plugin-exited", Assert.Single(unavailable.Applied.Bindings).ReasonCode);
            Assert.Equal("movie", automatic.Applied!.ProfileId);
            Assert.Equal("applied", Assert.Single(automatic.Applied.Bindings).Outcome);
            Assert.Equal("movie", selected.Applied!.ProfileId);
            Assert.Equal("applied", Assert.Single(selected.Applied.Bindings).Outcome);
            Assert.Contains(gateway.Applied, item => item.Profile == "movie");
        }

        [Fact]
        public async Task ExplicitSelectionAsksUnavailableLiveOwnerToRelease()
        {
            var gateway = new FakeGateway("plugin-a", "plugin-b");
            using var coordinator = new OutputCoordinator(gateway, NativeSetupJson.CreateDefault());
            var settings = Settings(
                ("default", "plugin-a", "devices", "desk"),
                ("movie", "plugin-b", "devices", "desk"));
            await coordinator.ApplyAsync(
                settings, State("default"), SelectionReason.Manual(), TestContext.Current.CancellationToken);
            await coordinator.ReportAvailabilityAsync(
                "plugin-a", false, "provider-not-running", "The provider is unavailable.",
                TestContext.Current.CancellationToken);

            var selected = await coordinator.ApplyAsync(
                settings, State("movie"), SelectionReason.Manual(), approveRecovery: true,
                TestContext.Current.CancellationToken);

            Assert.Single(gateway.Released);
            Assert.Equal("movie", selected.Applied!.ProfileId);
        }

        [Fact]
        public async Task ApplyAsync_ReportsAmbiguousAndRestrictedCatalogEntries()
        {
            var gateway = new FakeGateway("fake-output")
            {
                CatalogItems =
                [
                    Item("Aurora", "one"),
                    Item("Aurora", "two")
                ]
            };
            using var coordinator = new OutputCoordinator(gateway, NativeSetupJson.CreateDefault());
            var settings = Settings(("default", "fake-output", "provider-managed", null));

            var ambiguous = await coordinator.ApplyAsync(
                settings, State("default"), SelectionReason.Manual(), TestContext.Current.CancellationToken);
            gateway.CatalogItems =
            [
                Item("Aurora", "paid", false, "account-restricted")
            ];
            var restricted = await coordinator.ApplyAsync(
                settings, State("default"), SelectionReason.Manual(), TestContext.Current.CancellationToken);

            Assert.Equal("resource-ambiguous", Assert.Single(ambiguous.Effective.Skipped).ReasonCode);
            Assert.Equal("account-restricted", Assert.Single(restricted.Effective.Skipped).ReasonCode);
        }

        [Theory]
        [InlineData("rejected", "account-restricted")]
        [InlineData("unsupported", "capability-unsupported")]
        public async Task ApplyAsync_PreservesPluginBusinessOutcome(string outcome, string reasonCode)
        {
            var gateway = new FakeGateway("fake-output")
            {
                ApplyOutcome = outcome,
                ApplyReason = new PluginReason { Code = reasonCode, Message = "Request was not applied." }
            };
            using var coordinator = new OutputCoordinator(gateway, NativeSetupJson.CreateDefault());

            var status = await coordinator.ApplyAsync(
                Settings(("default", "fake-output", "provider-managed", null)),
                State("default"), SelectionReason.Manual(), TestContext.Current.CancellationToken);

            var binding = Assert.Single(status.Applied!.Bindings);
            Assert.Equal(outcome, binding.Outcome);
            Assert.Equal(reasonCode, binding.ReasonCode);
        }

        [Fact]
        public async Task ApplyAsync_UsesCaseSensitiveCatalogNames()
        {
            var gateway = new FakeGateway("fake-output")
            {
                CatalogItems = [Item("aurora", "wrong-case")]
            };
            using var coordinator = new OutputCoordinator(gateway, NativeSetupJson.CreateDefault());

            var status = await coordinator.ApplyAsync(
                Settings(("default", "fake-output", "provider-managed", null)),
                State("default"), SelectionReason.Manual(), TestContext.Current.CancellationToken);

            Assert.Equal("resource-not-found", Assert.Single(status.Effective.Skipped).ReasonCode);
            Assert.Empty(gateway.Applied);
        }

        [Fact]
        public async Task ApplyAsync_BoundsFallbackCyclesWithoutInventingAReasonCode()
        {
            using var coordinator = new OutputCoordinator(new FakeGateway(), NativeSetupJson.CreateDefault());
            var settings = Settings(
                ("default", "missing-default", "provider-managed", null),
                ("movie", "missing-movie", "provider-managed", null));
            SetFallback(settings, "default", "movie");
            SetFallback(settings, "movie", "default");

            var status = await coordinator.ApplyAsync(
                settings, State("default"), SelectionReason.Manual(), TestContext.Current.CancellationToken);

            Assert.Equal(3, status.Effective.Skipped.Count);
            Assert.DoesNotContain(status.Effective.Skipped, item => item.ReasonCode == "fallback-cycle");
        }

        [Fact]
        public async Task RespondToNotificationAsync_ReturnsNullForUnknownId()
        {
            using var coordinator = new OutputCoordinator(new FakeGateway(), NativeSetupJson.CreateDefault());

            var status = await coordinator.RespondToNotificationAsync(
                "missing", "decline", TestContext.Current.CancellationToken);

            Assert.Null(status);
        }

        [Theory]
        [InlineData("deactivated", false)]
        [InlineData("still-running", true)]
        [InlineData("nothing-to-deactivate", false)]
        [InlineData("unavailable", false)]
        [InlineData(null, false)]
        public async Task ApplyAsync_CompletesSwitchAfterRelease_WhenDeactivationReturns(
            string? outcome, bool expectPrompt)
        {
            var gateway = new FakeGateway("plugin-a", "plugin-b") { DeactivationOutcome = outcome };
            using var coordinator = new OutputCoordinator(gateway, NativeSetupJson.CreateDefault());
            var prompts = new List<string>();
            coordinator.ExternalApplicationStillRunning += (_, notice) =>
                prompts.Add($"{notice.PluginId} {notice.Reason?.Message}");
            var settings = Settings(
                ("default", "plugin-a", "provider-managed", null),
                ("movie", "plugin-b", "provider-managed", null));
            var token = TestContext.Current.CancellationToken;
            await coordinator.ApplyAsync(settings, State("default"), SelectionReason.Manual(), token);
            var status = await coordinator.ApplyAsync(settings, State("movie"), SelectionReason.Manual(), token);

            Assert.Equal(["apply plugin-a", "release plugin-a", "deactivate plugin-a", "apply plugin-b"], gateway.Calls);
            Assert.Equal("movie", status.Applied!.ProfileId);
            Assert.Empty(status.Notifications);
            if (expectPrompt)
            {
                Assert.Equal("plugin-a Still open.", Assert.Single(prompts));
            }
            else
            {
                Assert.Empty(prompts);
            }
        }

        [Theory]
        [InlineData("plugin-a", false)]
        [InlineData("plugin-b", true)]
        public async Task ApplyAsync_DeactivatesOnlyDifferentPlugin_WhenDeviceScopesAreDisjoint(
            string incoming, bool expected)
        {
            var gateway = new FakeGateway("plugin-a", "plugin-b");
            using var coordinator = new OutputCoordinator(gateway, NativeSetupJson.CreateDefault());
            var settings = Settings(
                ("default", "plugin-a", "devices", "desk"),
                ("movie", incoming, "devices", "wall"));
            var token = TestContext.Current.CancellationToken;
            await coordinator.ApplyAsync(settings, State("default"), SelectionReason.Manual(), token);
            await coordinator.ApplyAsync(settings, State("movie"), SelectionReason.Manual(), token);

            Assert.Empty(gateway.Released);
            Assert.Equal(expected, gateway.Calls.Contains("deactivate plugin-a"));
            Assert.Equal($"apply {incoming}", gateway.Calls.Last());
        }

        [Theory]
        [InlineData("released", true)]
        [InlineData("unsupported", false)]
        public async Task DeactivateAsync_LeavesExternalOutputOnlyWhenReleaseConfirmed_WhenCalledExplicitly(
            string release, bool expected)
        {
            var gateway = new FakeGateway("plugin-a") { ReleaseOutcome = release };
            using var coordinator = new OutputCoordinator(gateway, NativeSetupJson.CreateDefault());
            var token = TestContext.Current.CancellationToken;
            await coordinator.ApplyAsync(Settings(("default", "plugin-a", "provider-managed", null)),
                State("default"), SelectionReason.Manual(), token);

            Assert.Equal(expected, await coordinator.DeactivateAsync(token));
            Assert.Equal(expected, coordinator.CurrentOutput is null);
            Assert.Equal(expected, gateway.Calls.Contains("deactivate plugin-a"));
            if (expected)
            {
                Assert.True(await coordinator.DeactivateAsync(token));
                Assert.Equal(["apply plugin-a", "release plugin-a", "deactivate plugin-a"], gateway.Calls);
            }
        }

        [Theory]
        [InlineData("released", true)]
        [InlineData("unsupported", false)]
        public async Task ApplyAsync_RendersOfflineAndRetainsUnconfirmedOwnership_WhenChangingSource(string outcome, bool confirmed)
        {
            var token = TestContext.Current.CancellationToken;
            var gateway = new FakeGateway("plugin-a") { ReleaseOutcome = outcome, DeactivationOutcome = "still-running" };
            var sink = new InMemoryFrameSink();
            using var coordinator = new OutputCoordinator(gateway, NativeSetupJson.CreateDefault(), LegacyLayouts.Create(), sink);
            var external = Settings(("default", "plugin-a", "provider-managed", null));
            var json = JsonNode.Parse(SettingsJson.Serialize(external))!;
            json["application"]!["lightingSource"] = "built-in";
            var native = SettingsJson.Load(json.ToJsonString()).Settings!;
            var notices = 0;
            coordinator.ExternalApplicationStillRunning += (_, _) => notices++;
            await coordinator.ApplyAsync(external, State("default"), SelectionReason.Manual(), token);
            var status = await coordinator.ApplyAsync(native, State("default"), SelectionReason.Manual(), token);
            Assert.Null(status.Applied);
            Assert.Contains("Rendered offline", status.AppliedDetail);
            Assert.Equal(confirmed, coordinator.CurrentOutput is null);
            Assert.Equal(!confirmed, status.Pending.Any(p => p.ReasonCode == "release-unconfirmed"));
            Assert.Equal(confirmed ? 1 : 0, notices);
            Assert.Equal(106, sink.Latest!.Samples.Length);
            await coordinator.ApplyAsync(native, State("movie"), SelectionReason.Manual(), token);
            Assert.Equal("movie", sink.Latest!.ProfileId);
            Assert.Single(gateway.Released);
            await coordinator.ApplyAsync(external, State("default"), SelectionReason.Manual(), token);
            Assert.Null(sink.Latest);
            List<string> expected = confirmed
                ? ["apply plugin-a", "release plugin-a", "deactivate plugin-a", "apply plugin-a"]
                : ["apply plugin-a", "release plugin-a", "apply plugin-a"];
            Assert.Equal(expected, gateway.Calls);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ApplyAsync_OmitsTestDevicesOfflineAndLive_WhenDisabled(bool mixed)
        {
            var token = TestContext.Current.CancellationToken;
            var gateway = new ScreenGateway { Attached = true };
            var sink = new InMemoryFrameSink();
            var legacy = LegacyLayouts.Create().Layouts[0];
            var strips = TestDevices.All.Select(s => s with { Placement = new(0, 0) }).ToList();
            if (mixed) { strips.Add(legacy.Strips.Single(s => s.DeviceId == "virtual-desk")); }
            using var coordinator = new OutputCoordinator(gateway, NativeSetupJson.CreateDefault(),
                new(1, [legacy with { Strips = strips.ToArray() }]), sink);
            var settings = SettingsJson.LoadDefaults().Settings!;
            await coordinator.ApplyAsync(settings, State("default"), SelectionReason.Manual(), token);
            Assert.Equal(mixed ? 127 : 111, sink.Latest!.Samples.Length);
            var json = JsonNode.Parse(SettingsJson.Serialize(settings))!;
            json["application"]!["testDevicesEnabled"] = false;
            await coordinator.ApplyAsync(SettingsJson.Load(json.ToJsonString()).Settings!, State("default"), SelectionReason.Manual(), token);
            if (!mixed)
            {
                Assert.Null(sink.Latest);
                return;
            }
            Assert.Equal(16, sink.Latest!.Samples.Length);
            Assert.All(sink.Latest.Samples, s => Assert.Equal("virtual-desk", s.Target.DeviceId));
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            RgbFrame frame;
            do
            {
                frame = await gateway.Frames.Reader.ReadAsync(timeout.Token);
            } while (frame.Samples.Length == 127);
            Assert.Equal(
                sink.Latest.Samples.Select(s => (s.Target, s.Index, s.LocalPosition)),
                frame.Samples.Select(s => (s.Target, s.Index, s.LocalPosition)));
        }

        [Fact]
        public async Task ApplyAsync_PassesBrightnessToNativeOutput_WhenSettingsContainLevels()
        {
            var gateway = new ScreenGateway();
            using var coordinator = new OutputCoordinator(gateway, NativeSetupJson.CreateDefault());
            var json = JsonNode.Parse(SettingsJson.Serialize(SettingsJson.LoadDefaults().Settings!))!;
            json["application"]!["brightness"] = JsonNode.Parse("""{"global":75,"devices":{"fake:a":50}}""");
            await coordinator.ApplyAsync(SettingsJson.Load(json.ToJsonString()).Settings!, State("default"),
                SelectionReason.Manual(), TestContext.Current.CancellationToken);
            Assert.Equal(75, gateway.Brightness!.Global);
            Assert.Equal(50, gateway.Brightness.ForDevice("fake:a"));
        }

        [Fact]
        public async Task ApplyAsync_ClearsFrameWithoutProviderFallback_WhenLayoutDisappears()
        {
            var token = TestContext.Current.CancellationToken;
            var gateway = new FakeGateway();
            var sink = new InMemoryFrameSink();
            using var coordinator = new OutputCoordinator(gateway, NativeSetupJson.CreateDefault(), LegacyLayouts.Create(), sink);
            var json = JsonNode.Parse(SettingsJson.Serialize(Settings()))!;
            json["application"]!["lightingSource"] = "built-in";
            await coordinator.ApplyAsync(SettingsJson.Load(json.ToJsonString()).Settings!, State("default"), SelectionReason.Manual(), token);
            Assert.NotNull(sink.Latest);
            json["profiles"]![0]!["builtIn"] = JsonNode.Parse("""{"effectId":"sunset","layoutId":"gone"}""");
            var status = await coordinator.ApplyAsync(SettingsJson.Load(json.ToJsonString()).Settings!, State("default"), SelectionReason.Manual(), token);
            Assert.Null(sink.Latest);
            Assert.Contains("Choose", status.AppliedDetail);
            Assert.Empty(gateway.Calls);
        }

        private static SelectionStateDocument State(string profile) => new()
        {
            SchemaVersion = 1,
            Mode = "manual",
            ManualProfile = profile,
            LastSelectedProfile = profile,
            UpdatedAt = Now
        };

        private static SettingsDocument Settings(
            params (string Profile, string Plugin, string Scope, string? Device)[] changes)
        {
            var root = JsonNode.Parse(SettingsJson.Serialize(TestSupport.ExternalSettings.Create()))!;
            foreach (var change in changes)
            {
                var profile = root["profiles"]!.AsArray().Single(item => item!["id"]!.GetValue<string>() == change.Profile)!;
                var binding = profile["bindings"]![0]!;
                binding["plugin"] = change.Plugin;
                binding["deviceScope"] = change.Scope == "devices"
                    ? JsonNode.Parse($$"""{"kind":"devices","deviceIds":["{{change.Device}}"]}""")
                    : JsonNode.Parse("""{"kind":"provider-managed"}""");
            }
            return SettingsJson.Load(root.ToJsonString()).Settings!;
        }

        private static void SetFallback(SettingsDocument settings, string profileId, params string[] profileIds)
        {
            var profile = settings.Profiles!.Single(item => item.Id == profileId);
            profile.Fallback!.Clear();
            profile.Fallback.AddRange(profileIds.Select(id => new FallbackSettings
            {
                Kind = "profile",
                Profile = id
            }));
        }

        private static PluginCatalogItem Item(
            string displayName,
            string resourceId,
            bool available = true,
            string? reasonCode = null) => new()
            {
                ResourceId = resourceId,
                DisplayName = displayName,
                Available = available,
                Reason = reasonCode is null ? null : new PluginReason
                {
                    Code = reasonCode,
                    Message = "Resource is restricted."
                }
            };

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ApplyAsync_WaitsForCaptureAndDropsLateFrame_WhenSwitchingOrStopping(bool switchProfile)
        {
            var token = TestContext.Current.CancellationToken;
            var timeout = TimeSpan.FromSeconds(5);
            var gateway = new ScreenGateway();
            using var capture = new FakeCapture();
            using var coordinator = new OutputCoordinator(gateway, NativeSetupJson.CreateDefault(),
                LegacyLayouts.Create(), capture: capture);
            var json = JsonNode.Parse(SettingsJson.Serialize(Settings()))!;
            json["application"]!["lightingSource"] = "built-in";
            json["profiles"]![0]!["builtIn"] = JsonNode.Parse("""
                {"effectId":"screen-ambience","layoutId":"starter","screenAmbience":{"monitorId":"second"}}
                """);
            var settings = SettingsJson.Load(json.ToJsonString()).Settings!;
            await coordinator.ApplyAsync(settings, State("default"), SelectionReason.Manual(), token);
            await gateway.DriverChecked.Task.WaitAsync(timeout, token);
            Assert.Null(capture.Monitor);
            gateway.Attached = true;
            var frames = gateway.Frames.Reader;
            var first = await frames.ReadAsync(token).AsTask().WaitAsync(timeout, token);
            Assert.Equal("second", capture.Monitor);
            Assert.All(first.Samples, sample => Assert.Equal(default, sample.Color));
            var recovered = await frames.ReadAsync(token).AsTask().WaitAsync(timeout, token);
            Assert.All(recovered.Samples, sample => Assert.Equal(new Rgb(1, 2, 3), sample.Color));
            await capture.InFlight.Task.WaitAsync(timeout, token);
            Task stop = switchProfile
                ? coordinator.ApplyAsync(settings, State("movie"), SelectionReason.Manual(), token)
                : coordinator.DeactivateAsync(token);
            try
            {
                await capture.Disposing.Task.WaitAsync(timeout, token);
                Assert.False(stop.IsCompleted);
                Assert.False(frames.TryPeek(out _));
            }
            finally
            {
                capture.AllowDispose.Set();
            }
            await stop.WaitAsync(timeout, token);
            if (switchProfile)
            {
                var next = await frames.ReadAsync(token).AsTask().WaitAsync(timeout, token);
                Assert.Equal("movie", next.ProfileId);
            }
            else
            {
                Assert.False(frames.TryPeek(out _));
            }
        }

        private sealed class ScreenGateway : FakeGateway, INativeOutput
        {
            public volatile bool Attached;
            public TaskCompletionSource DriverChecked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public System.Threading.Channels.Channel<RgbFrame> Frames { get; } =
                System.Threading.Channels.Channel.CreateUnbounded<RgbFrame>();
            public bool HasDrivers
            {
                get
                {
                    var attached = Attached;
                    DriverChecked.TrySetResult();
                    return attached;
                }
            }

            public void Publish(IReadOnlyList<NativeFrame> frames) => Frames.Writer.TryWrite(frames[0].Frame);
            public BrightnessSettings? Brightness { get; private set; }
            public void SetBrightness(BrightnessSettings brightness) => Brightness = brightness;
            public Task<bool> ReleaseAsync() => Task.FromResult(true);
            public void Approve(string pluginId) { }
        }

        private sealed class FakeCapture : IScreenCapture, IDisposable
        {
            public string? Monitor { get; private set; }
            public TaskCompletionSource InFlight { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public TaskCompletionSource Disposing { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public ManualResetEventSlim AllowDispose { get; } = new();
            public IReadOnlyList<ScreenMonitor> GetMonitors() => [];
            public IScreenSession Open(string? monitorId)
            {
                Monitor = monitorId;
                return new Session(this);
            }
            public void Dispose() => AllowDispose.Dispose();

            private sealed class Session(FakeCapture capture) : IScreenSession
            {
                private static readonly ScreenImage Recovered = new(1, 1, new[] { 0x010203 });
                private static readonly ScreenImage Late = new(1, 1, new[] { 0xffffff });
                private int _calls;
                public ScreenImage? Capture(CancellationToken cancellationToken)
                {
                    if (++_calls == 1)
                    {
                        return null;
                    }
                    if (_calls == 2)
                    {
                        return Recovered;
                    }
                    capture.InFlight.TrySetResult();
                    cancellationToken.WaitHandle.WaitOne(TimeSpan.FromSeconds(5));
                    return Late;
                }

                public void Dispose()
                {
                    capture.Disposing.TrySetResult();
                    capture.AllowDispose.Wait(TimeSpan.FromSeconds(5));
                }
            }
        }

        private class FakeGateway(params string[] enabled) : IPluginOutputGateway
        {
            private readonly HashSet<string> _enabled = new(enabled, StringComparer.Ordinal);
            public List<BindingApplyParameters> Applied { get; } = [];
            public List<BindingReleaseParameters> Released { get; } = [];
            public List<string> Calls { get; } = [];
            public string? DeactivationOutcome { get; init; } = "deactivated";

            public Task<PluginDeactivateResult?> DeactivateAsync(
                string pluginId, CancellationToken cancellationToken = default)
            {
                Calls.Add($"deactivate {pluginId}");
                return Task.FromResult(DeactivationOutcome is null ? null : new PluginDeactivateResult
                {
                    Outcome = DeactivationOutcome,
                    Reason = new PluginReason { Code = "busy", Message = "Still open." }
                });
            }

            public string ReleaseOutcome { get; init; } = "released";
            public string? ReleaseErrorCode { get; init; }
            public string? ApplyErrorCode { get; set; }
            public int ApplyCalls { get; private set; }
            public string ApplyOutcome { get; init; } = "applied";
            public PluginReason? ApplyReason { get; init; }
            public IReadOnlyList<PluginCatalogItem> CatalogItems { get; set; } =
            [
                Item("Aurora", "fake-aurora"),
                Item("Screen Ambience", "fake-screen"),
                Item("Logarithmic Visualizer", "fake-music")
            ];

            public void Enable(string pluginId) => _enabled.Add(pluginId);

            public IReadOnlyList<PluginCapability>? GetCapabilities(string pluginId) =>
                _enabled.Contains(pluginId)
                    ?
                    [
                        new PluginCapability { Id = "provider.effect.catalog", Support = "supported" },
                        new PluginCapability { Id = "provider.effect.select", Support = "supported" },
                        new PluginCapability { Id = "provider.layout.select", Support = "supported" }
                    ]
                    : null;

            public Task<PluginGatewayResult<PluginCatalogResult>> ListCatalogAsync(
                string pluginId,
                string kind,
                CancellationToken cancellationToken = default) => Task.FromResult(
                    new PluginGatewayResult<PluginCatalogResult>(new PluginCatalogResult
                    {
                        Support = "supported",
                        Items = CatalogItems
                    }));

            public Task<PluginGatewayResult<BindingApplyResult>> ApplyBindingAsync(
                string pluginId,
                BindingApplyParameters parameters,
                CancellationToken cancellationToken = default)
            {
                Calls.Add($"apply {pluginId}");
                ApplyCalls++;
                if (ApplyErrorCode is not null)
                    return Task.FromResult(new PluginGatewayResult<BindingApplyResult>(
                        ApplyErrorCode, "Transient request failure."));
                Applied.Add(parameters);
                return Task.FromResult(new PluginGatewayResult<BindingApplyResult>(new BindingApplyResult
                {
                    Outcome = ApplyOutcome,
                    Reason = ApplyReason,
                    Actual = new PluginSelection { Effect = parameters.Effect, Layout = parameters.Layout }
                }));
            }

            public Task<PluginGatewayResult<BindingReleaseResult>> ReleaseBindingAsync(
                string pluginId,
                BindingReleaseParameters parameters,
                CancellationToken cancellationToken = default)
            {
                Calls.Add($"release {pluginId}");
                Released.Add(parameters);
                return Task.FromResult(ReleaseErrorCode is null
                    ? new PluginGatewayResult<BindingReleaseResult>(new BindingReleaseResult
                    {
                        Outcome = ReleaseOutcome
                    })
                    : new PluginGatewayResult<BindingReleaseResult>(ReleaseErrorCode, "Release failed."));
            }
        }
    }
}
