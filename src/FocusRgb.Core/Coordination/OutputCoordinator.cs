using FocusRgb.Core.Rendering;
using FocusRgb.Core.Protocol;
using FocusRgb.Core.Commands;
using FocusRgb.Core.Configuration;
using FocusRgb.Core.Selection;

namespace FocusRgb.Core.Coordination
{
    /// <summary>Provides provider-neutral plugin calls without coupling Core to process hosting.</summary>
    public interface IPluginOutputGateway
    {
        /// <summary>Returns null when deactivation is unsupported or the advisory call failed.</summary>
        Task<PluginDeactivateResult?> DeactivateAsync(string pluginId, CancellationToken cancellationToken = default)
            => Task.FromResult<PluginDeactivateResult?>(null);

        IReadOnlyList<PluginCapability>? GetCapabilities(string pluginId);

        Task<PluginGatewayResult<PluginCatalogResult>> ListCatalogAsync(
            string pluginId,
            string kind,
            CancellationToken cancellationToken = default);

        Task<PluginGatewayResult<BindingApplyResult>> ApplyBindingAsync(
            string pluginId,
            BindingApplyParameters parameters,
            CancellationToken cancellationToken = default);

        Task<PluginGatewayResult<BindingReleaseResult>> ReleaseBindingAsync(
            string pluginId,
            BindingReleaseParameters parameters,
            CancellationToken cancellationToken = default);
    }

    /// <summary>Returns a typed plugin result or one stable host/plugin failure.</summary>
    public sealed class PluginGatewayResult<T>
    {
        public PluginGatewayResult(T value) => Value = value;

        public PluginGatewayResult(string code, string message)
        {
            ErrorCode = code;
            ErrorMessage = message;
        }

        public bool IsSuccess => ErrorCode is null;
        public T? Value { get; }
        public string? ErrorCode { get; }
        public string? ErrorMessage { get; }

    }

    /// <summary>Coordinates desired profile output, fallback, ownership, and recovery consent.</summary>
    public sealed class OutputCoordinator : IDisposable
    {
        private readonly IPluginOutputGateway _gateway;
        private volatile NativeSetupDocument _nativeSetup;
        internal NativeSetupDocument NativeSetup => _nativeSetup;
        internal void UpdateNativeSetup(NativeSetupDocument setup) => _nativeSetup = setup;
        private readonly SemaphoreSlim _gate = new(1, 1);
        private readonly Dictionary<string, (string ReasonCode, string Message)> _unavailablePlugins =
            new(StringComparer.Ordinal);
        private readonly HashSet<string> _recoveryBlockedPlugins = new(StringComparer.Ordinal);
        private readonly Dictionary<string, RuntimeNotification> _notifications = new(StringComparer.Ordinal);
        private AppliedBinding? _ownedBinding;
        private OutputOwnershipSnapshot? _lastOutput;
        private SettingsDocument? _settings;
        private SelectionStateDocument? _state;
        private SelectionReason? _reason;
        private long _statusSequence;
        private int _disposed;

        private NativeLayoutsDocument _layouts;
        private readonly IRgbFrameSink _sink;
        private INativeOutput? Native => _gateway as INativeOutput;
        private NativeClock? _clock;
        private readonly IScreenCapture? _capture;

        public OutputCoordinator(IPluginOutputGateway gateway, NativeSetupDocument nativeSetup,
            NativeLayoutsDocument? layouts = null, IRgbFrameSink? sink = null, IScreenCapture? capture = null)
        {
            ArgumentNullException.ThrowIfNull(gateway);
            ArgumentNullException.ThrowIfNull(nativeSetup);
            _gateway = gateway;
            _nativeSetup = nativeSetup;
            _layouts = layouts ?? NativeLayoutsDocument.CreateDefault();
            _sink = sink ?? new InMemoryFrameSink();
            _capture = capture;
        }

        internal async Task UpdateLayoutsAsync(NativeLayoutsDocument layouts)
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            SelectionRuntimeStatus? status = null;
            try
            {
                _layouts = layouts;
                if (!IsDisposed && _settings is not null && (_clock is not null || _settings.Application?.LightingSource == "built-in")
                    && _state is not null && _reason is not null)
                {
                    status = await ApplyCoreAsync(_settings, _state, _reason, false, CancellationToken.None)
                        .ConfigureAwait(false);
                    CurrentStatus = status;
                }
            }
            finally
            {
                _gate.Release();
            }
            if (status is not null)
            {
                StatusChanged?.Invoke(this, status);
            }
        }

        public event EventHandler<SelectionRuntimeStatus>? StatusChanged;
        public event EventHandler<(string PluginId, PluginReason? Reason)>? ExternalApplicationStillRunning;

        public SelectionRuntimeStatus? CurrentStatus { get; private set; }
        public bool IsDisposed => Volatile.Read(ref _disposed) != 0;
        public OutputOwnershipSnapshot? CurrentOutput => Volatile.Read(ref _ownedBinding)?.Output;
        public DateTimeOffset? LastOutputAt => Volatile.Read(ref _lastOutput)?.AppliedAt;

        /// <summary>Applies the current desired profile or its first usable fallback.</summary>
        public Task<SelectionRuntimeStatus> ApplyAsync(
            SettingsDocument settings,
            SelectionStateDocument state,
            SelectionReason reason,
            CancellationToken cancellationToken = default) =>
            ApplyAsync(settings, state, reason, false, cancellationToken);

        /// <summary>Applies current intent and optionally treats it as recovery consent.</summary>
        public async Task<SelectionRuntimeStatus> ApplyAsync(
            SettingsDocument settings,
            SelectionStateDocument state,
            SelectionReason reason,
            bool approveRecovery,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(settings);
            ArgumentNullException.ThrowIfNull(state);
            ArgumentNullException.ThrowIfNull(reason);
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            SelectionRuntimeStatus status;
            try
            {
                if (settings.Application!.LightingSource == "built-in" && _settings?.Application?.LightingSource == "external")
                {
                    // Already under the output gate. An unconfirmed release retains the writer claim.
                    await DeactivateAsync(_ownedBinding, false, cancellationToken).ConfigureAwait(false);
                }
                _settings = settings;
                _state = state;
                _reason = reason;
                status = await ApplyCoreAsync(
                    settings, state, reason, approveRecovery, cancellationToken).ConfigureAwait(false);
                CurrentStatus = status;
            }
            finally
            {
                _gate.Release();
            }
            StatusChanged?.Invoke(this, status);
            return status;
        }

        /// <summary>Records plugin loss or exposes one consent-gated recovery notification.</summary>
        public Task<SelectionRuntimeStatus?> ReportAvailabilityAsync(
            string pluginId,
            bool available,
            CancellationToken cancellationToken = default) =>
            ReportAvailabilityAsync(pluginId, available, null, null, cancellationToken);

        public async Task<SelectionRuntimeStatus?> ReportAvailabilityAsync(
            string pluginId,
            bool available,
            string? reasonCode,
            string? message,
            CancellationToken cancellationToken = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            SelectionRuntimeStatus? status;
            try
            {
                if (!available)
                {
                    _unavailablePlugins[pluginId] = (
                        reasonCode ?? "provider-not-running",
                        message ?? "The plugin is unavailable.");
                    _recoveryBlockedPlugins.Remove(pluginId);
                    _notifications.Remove(NotificationId(pluginId));
                    var ownedBindingLost = _ownedBinding?.PluginId == pluginId;
                    if (ownedBindingLost && reasonCode is "plugin-exited" or "plugin-absent") _ownedBinding = null;
                    if (ownedBindingLost && _settings is not null && _state is not null && _reason is not null)
                    {
                        CurrentStatus = await ApplyCoreAsync(
                            _settings, _state, _reason, false, cancellationToken).ConfigureAwait(false);
                    }
                }
                else if (_unavailablePlugins.Remove(pluginId))
                {
                    _recoveryBlockedPlugins.Add(pluginId);
                    _notifications.TryAdd(NotificationId(pluginId), new RuntimeNotification
                    {
                        Id = NotificationId(pluginId),
                        Kind = "plugin-recovered",
                        PluginId = pluginId,
                        Actions = ["accept", "decline"]
                    });
                    CurrentStatus = CopyWithNotifications(CurrentStatus);
                }

                status = CurrentStatus;
            }
            finally
            {
                _gate.Release();
            }
            if (status is not null) StatusChanged?.Invoke(this, status);
            return status;
        }

        /// <summary>Accepts recovery using current intent, or declines it without resuming output.</summary>
        public async Task<SelectionRuntimeStatus?> RespondToNotificationAsync(
            string notificationId,
            string response,
            CancellationToken cancellationToken = default)
        {
            if (response is not ("accept" or "decline"))
                throw new ArgumentException("Response must be accept or decline.", nameof(response));
            ObjectDisposedException.ThrowIf(IsDisposed, this);

            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            SelectionRuntimeStatus? status;
            try
            {
                if (!_notifications.Remove(notificationId, out var notification)) return null;
                if (response == "accept")
                {
                    _recoveryBlockedPlugins.Remove(notification.PluginId);
                    Native?.Approve(notification.PluginId);
                    if (_settings is not null && _state is not null && _reason is not null)
                    {
                        CurrentStatus = await ApplyCoreAsync(
                            _settings, _state, _reason, false, cancellationToken).ConfigureAwait(false);
                    }
                }
                else
                {
                    CurrentStatus = CopyWithNotifications(CurrentStatus);
                }

                status = CurrentStatus;
            }
            finally
            {
                _gate.Release();
            }
            if (status is not null) StatusChanged?.Invoke(this, status);
            return status;
        }

        private async Task<SelectionRuntimeStatus> ApplyCoreAsync(
            SettingsDocument settings,
            SelectionStateDocument state,
            SelectionReason reason,
            bool approveRecovery,
            CancellationToken cancellationToken)
        {
            await StopNativeAsync().ConfigureAwait(false);
            var desiredId = state.Mode == "manual" ? state.ManualProfile! : state.LastSelectedProfile!;
            var desired = settings.Profiles!.Single(profile => profile.Id == desiredId);
            if (settings.Application!.LightingSource == "built-in")
            {
                var scene = Scene(desired, null);
                if (scene is not null && _ownedBinding is null && Native is not null)
                {
                    StartNative([scene], desired);
                }
                else if (Native is not null)
                {
                    await Native.ReleaseAsync().ConfigureAwait(false);
                }
                return RenderOffline(desired, state, reason);
            }
            _sink.Clear();
            var failedPlugins = new Dictionary<string, (string ReasonCode, string Message)>(StringComparer.Ordinal);
            var desiredAttempt = await TryApplyProfileAsync(
                desired, approveRecovery, failedPlugins, cancellationToken).ConfigureAwait(false);
            if (desiredAttempt.IsApplied)
            {
                return Status(state, reason, desiredId, "desired", desiredAttempt, [], []);
            }

            var skipped = new List<SkippedFallback>
            {
                new() { ProfileId = desiredId, ReasonCode = desiredAttempt.ReasonCode! }
            };
            var visited = new HashSet<string>(StringComparer.Ordinal) { desiredId };
            async Task<SelectionRuntimeStatus?> TryFallbacksAsync(ProfileSettings profile, int? rootIndex)
            {
                var candidates = profile.Fallback ?? [];
                var failedProfiles = new List<(ProfileSettings Profile, int RootIndex)>();
                for (var index = 0; index < candidates.Count; index++)
                {
                    var candidate = candidates[index];
                    var candidateIndex = rootIndex ?? index;
                    if (candidate.Kind == "native-setup")
                    {
                        if (_nativeSetup.Bindings is { Count: > 0 } bindings)
                        {
                            var native = await ApplyNativeAsync(desired, bindings, cancellationToken).ConfigureAwait(false);
                            if (!native.IsApplied && Native is not null)
                            {
                                await Native.ReleaseAsync().ConfigureAwait(false);
                            }
                            return Status(state, reason, desiredId, "fallback", native, skipped,
                                native.IsApplied ? [] : [new PendingBinding
                                {
                                    BindingId = native.BindingResult.BindingId,
                                    ReasonCode = native.ReasonCode!,
                                    Message = native.Message!
                                }], candidateIndex);
                        }
                        if (Native is not null) { await Native.ReleaseAsync().ConfigureAwait(false); }
                        return NativeFallbackStatus(
                            state, reason, desiredId, candidateIndex, desiredAttempt, skipped);
                    }

                    if (candidate.Profile is null || !visited.Add(candidate.Profile))
                    {
                        var priorReason = skipped.LastOrDefault(item => item.ProfileId == candidate.Profile)?.ReasonCode;
                        skipped.Add(new SkippedFallback
                        {
                            ProfileId = candidate.Profile ?? "unknown",
                            ReasonCode = priorReason ?? "resource-not-found"
                        });
                        continue;
                    }

                    var fallback = settings.Profiles!.SingleOrDefault(item => item.Id == candidate.Profile);
                    if (fallback is null)
                    {
                        skipped.Add(new SkippedFallback
                        {
                            ProfileId = candidate.Profile,
                            ReasonCode = "resource-not-found"
                        });
                        continue;
                    }
                    var attempt = await TryApplyProfileAsync(
                        fallback, approveRecovery: false, failedPlugins, cancellationToken).ConfigureAwait(false);
                    if (attempt.IsApplied)
                    {
                        return Status(
                            state, reason, fallback.Id!, "fallback", attempt, skipped, [], candidateIndex);
                    }
                    skipped.Add(new SkippedFallback
                    {
                        ProfileId = fallback.Id!,
                        ReasonCode = attempt.ReasonCode!
                    });
                    failedProfiles.Add((fallback, candidateIndex));
                }

                foreach (var failed in failedProfiles)
                {
                    var nested = await TryFallbacksAsync(
                        failed.Profile, failed.RootIndex).ConfigureAwait(false);
                    if (nested is not null) return nested;
                }
                return null;
            }

            var fallbackStatus = await TryFallbacksAsync(desired, null).ConfigureAwait(false);
            if (fallbackStatus is null && Native is not null)
            {
                await Native.ReleaseAsync().ConfigureAwait(false);
            }
            return fallbackStatus ?? Status(state, reason, desiredId, "fallback", desiredAttempt, skipped,
                [new PendingBinding
                {
                    BindingId = desiredAttempt.BindingResult.BindingId,
                    ReasonCode = desiredAttempt.ReasonCode!,
                    Message = desiredAttempt.Message!
                }]);
        }

        private NativeScene? Scene(ProfileSettings profile, BindingSettings? binding)
        {
            var selection = profile.BuiltIn ?? BuiltInSelection.Default;
            var layout = _layouts.Layouts.FirstOrDefault(item => item.Id == (binding?.Layout?.ResourceId ?? selection.LayoutId));
            var effect = OfflineRenderer.Effects.FirstOrDefault(item => item.Id == (binding?.Effect?.ResourceId ?? selection.EffectId));
            return layout is not null && effect is not null && layout.Strips.Any(strip => OfflineRenderer.Includes(strip, effect))
                ? new NativeScene(profile.Id!, layout, effect, binding) : null;
        }

        private void StartNative(NativeScene[] scenes, ProfileSettings profile)
        {
            var capture = scenes.Any(scene => scene.Effect.Id == OfflineRenderer.ScreenAmbienceId) ? _capture : null;
            lock (_clockGate)
            {
                if (!IsDisposed)
                {
                    _clock = new NativeClock(Native!, scenes, _settings!.Application!.LightingFramePeriod,
                        capture, profile.BuiltIn?.ScreenAmbience?.MonitorId);
                }
            }
        }

        private readonly object _clockGate = new();
        private Task _stopping = Task.CompletedTask;

        private Task StopNativeAsync()
        {
            lock (_clockGate)
            {
                if (_clock is not null)
                {
                    _stopping = _clock.DisposeAsync().AsTask();
                    _clock = null;
                }
                return _stopping;
            }
        }

        private async Task<ProfileAttempt> ApplyNativeAsync(ProfileSettings profile,
            List<BindingSettings> bindings, CancellationToken cancellationToken)
        {
            var binding = bindings[0];
            var scenes = bindings.Where(item => item.RenderingAuthority == "application")
                .Select(item => Scene(profile, item)).OfType<NativeScene>().ToArray();
            if (scenes.Length == 0 || Native is null)
            {
                return ProfileAttempt.Fail(profile.Id!, binding, "resource-not-found", "Native effect or layout unavailable.");
            }
            if (!await DeactivateAsync(_ownedBinding, false, cancellationToken).ConfigureAwait(false))
            {
                return ProfileAttempt.Fail(profile.Id!, binding, "release-unconfirmed", "External release is unconfirmed.");
            }
            StartNative(scenes, profile);
            return ProfileAttempt.Applied(profile.Id!, binding, new BindingApplyResult { Outcome = "unverified" });
        }

        private SelectionRuntimeStatus RenderOffline(ProfileSettings profile, SelectionStateDocument state, SelectionReason reason)
        {
            var choice = profile.BuiltIn ?? BuiltInSelection.Default;
            var layout = _layouts.Layouts.FirstOrDefault(item => item.Id == choice.LayoutId);
            var preset = OfflineRenderer.Effects.FirstOrDefault(item => item.Id == choice.EffectId);
            var available = layout is not null && preset is not null && layout.Strips.Any(strip => OfflineRenderer.Includes(strip, preset));
            var detail = available
                ? "Rendered offline (no active device driver)."
                : "No frame rendered. Choose an available effect and a layout with assigned LEDs in Profiles.";
            if (_clock is not null && Native?.HasDrivers == true) { detail = "Rendering built-in lighting."; }
            if (available)
            {
                OfflineRenderer.Render(profile.Id!, layout!, preset!, _sink);
            }
            else
            {
                _sink.Clear();
            }
            var pending = new List<PendingBinding>();
            if (_ownedBinding is { } owner)
            {
                const string warning = "External output release is unconfirmed. The provider may still control lights.";
                pending.Add(new() { BindingId = owner.BindingId, ReasonCode = "release-unconfirmed", Message = warning });
                detail = warning + " " + detail;
            }
            if (!available)
            {
                pending.Add(new() { BindingId = profile.Bindings!.FirstOrDefault()?.Id ?? "built-in", ReasonCode = "resource-not-found", Message = detail });
            }
            return new()
            {
                Sequence = ++_statusSequence,
                Mode = state.Mode!,
                Desired = new() { ProfileId = profile.Id!, Reason = reason },
                Effective = new() { ProfileId = profile.Id!, Source = "desired" },
                Pending = pending,
                Notifications = _notifications.Values.ToList(),
                AppliedDetail = detail
            };
        }

        private async Task<ProfileAttempt> TryApplyProfileAsync(
            ProfileSettings profile,
            bool approveRecovery,
            Dictionary<string, (string ReasonCode, string Message)> failedPlugins,
            CancellationToken cancellationToken)
        {
            var binding = profile.Bindings!.FirstOrDefault();
            if (binding is null)
            {
                return ProfileAttempt.Fail(profile.Id!, null, "resource-not-found", "No external provider configured.");
            }
            if (binding.RenderingAuthority == "application")
            {
                return await ApplyNativeAsync(profile, profile.Bindings!, cancellationToken).ConfigureAwait(false);
            }
            if (_unavailablePlugins.TryGetValue(binding.Plugin!, out var unavailable))
                return ProfileAttempt.Fail(
                    profile.Id!, binding, unavailable.ReasonCode, unavailable.Message);
            if (failedPlugins.TryGetValue(binding.Plugin!, out var failed))
                return ProfileAttempt.Fail(profile.Id!, binding, failed.ReasonCode, failed.Message);
            if (_recoveryBlockedPlugins.Contains(binding.Plugin!))
            {
                if (!approveRecovery)
                    return ProfileAttempt.Fail(profile.Id!, binding, "provider-not-running", "Plugin recovery is waiting for approval.");
                _recoveryBlockedPlugins.Remove(binding.Plugin!);
                _notifications.Remove(NotificationId(binding.Plugin!));
            }

            var capabilities = _gateway.GetCapabilities(binding.Plugin!);
            if (capabilities is null)
                return ProfileAttempt.Fail(profile.Id!, binding, "plugin-absent", "The plugin is not running.");
            if (!Supports(capabilities, "provider.effect.select"))
                return ProfileAttempt.Fail(profile.Id!, binding, "capability-unsupported", "Effect selection is unsupported.");
            if (binding.Layout is not null && !Supports(capabilities, "provider.layout.select"))
                return ProfileAttempt.Fail(profile.Id!, binding, "capability-unsupported", "Layout selection is unsupported.");

            var effect = await ResolveAsync(binding.Plugin!, "effect", binding.Effect!, cancellationToken).ConfigureAwait(false);
            if (!effect.IsSuccess)
            {
                RememberUnavailablePlugin(binding.Plugin!, effect.ErrorCode!, effect.ErrorMessage!, failedPlugins);
                return ProfileAttempt.Fail(profile.Id!, binding, effect.ErrorCode!, effect.ErrorMessage!);
            }
            ResolvedResource? layout = null;
            if (binding.Layout is not null)
            {
                layout = await ResolveAsync(binding.Plugin!, "layout", binding.Layout, cancellationToken).ConfigureAwait(false);
                if (!layout.IsSuccess)
                {
                    RememberUnavailablePlugin(binding.Plugin!, layout.ErrorCode!, layout.ErrorMessage!, failedPlugins);
                    return ProfileAttempt.Fail(profile.Id!, binding, layout.ErrorCode!, layout.ErrorMessage!);
                }
            }

            if (Native is not null && !await Native.ReleaseAsync().ConfigureAwait(false))
            {
                return ProfileAttempt.Fail(profile.Id!, binding, "release-unconfirmed", "Native release is unconfirmed.");
            }
            var ownershipFailure = await LeaveProviderAsync(
                binding, approveRecovery, cancellationToken).ConfigureAwait(false);
            if (ownershipFailure is not null)
                return ProfileAttempt.Fail(profile.Id!, binding, "device-owned-elsewhere", ownershipFailure);

            var apply = await _gateway.ApplyBindingAsync(binding.Plugin!, new BindingApplyParameters
            {
                Profile = profile.Id!,
                BindingId = binding.Id!,
                RenderingAuthority = binding.RenderingAuthority!,
                DeviceScope = new PluginDeviceScope
                {
                    Kind = binding.DeviceScope!.Kind!,
                    DeviceIds = binding.DeviceScope.DeviceIds
                },
                Effect = effect.Value,
                Layout = layout?.Value
            }, cancellationToken).ConfigureAwait(false);
            if (!apply.IsSuccess)
            {
                RememberUnavailablePlugin(binding.Plugin!, apply.ErrorCode!, apply.ErrorMessage!, failedPlugins);
                return ProfileAttempt.Fail(profile.Id!, binding, apply.ErrorCode!, apply.ErrorMessage!);
            }

            var result = apply.Value!;
            if (result.Outcome is not ("applied" or "unverified"))
            {
                var code = result.Reason?.Code ?? result.Outcome;
                return ProfileAttempt.Fail(profile.Id!, binding, code,
                    result.Reason?.Message ?? $"Plugin returned {result.Outcome}.", result.Outcome);
            }

            var applied = ProfileAttempt.Applied(profile.Id!, binding, result);
            var output = new OutputOwnershipSnapshot(profile.Id!, binding.Plugin!, binding.Id!,
                binding.RenderingAuthority!, ScopeKeys(binding).AsReadOnly(), effect.Value!.ResourceId,
                effect.Value.DisplayName, DateTimeOffset.UtcNow, result.Outcome);
            _lastOutput = output;
            _ownedBinding = new AppliedBinding(
                profile.Id!, binding.Plugin!, binding.Id!, ScopeKeys(binding), applied.BindingResult, output);
            return applied;
        }

        private static void RememberUnavailablePlugin(
            string pluginId,
            string reasonCode,
            string message,
            Dictionary<string, (string ReasonCode, string Message)> failedPlugins)
        {
            if (reasonCode is "timeout" or "plugin-exited")
                failedPlugins[pluginId] = (reasonCode, message);
        }

        /// <summary>Leaves external output. False means release was unconfirmed and transfer is unsafe.</summary>
        public async Task<bool> DeactivateAsync(CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await StopNativeAsync().ConfigureAwait(false);
                var released = Native is null || await Native.ReleaseAsync().ConfigureAwait(false);
                return await DeactivateAsync(_ownedBinding, false, cancellationToken).ConfigureAwait(false) && released;
            }
            finally
            {
                _gate.Release();
            }
        }

        private async Task<string?> LeaveProviderAsync(
            BindingSettings incoming,
            bool allowDeadOwnerOverride,
            CancellationToken cancellationToken)
        {
            if (_ownedBinding is null || _ownedBinding.PluginId == incoming.Plugin)
            {
                return null;
            }

            if (!ScopesOverlap(_ownedBinding.ScopeKeys, ScopeKeys(incoming)))
            {
                // No transfer is required. Keep the existing claim until the new apply succeeds.
                await DeactivatePluginAsync(_ownedBinding.PluginId, cancellationToken).ConfigureAwait(false);
                return null;
            }

            return await DeactivateAsync(_ownedBinding, allowDeadOwnerOverride, cancellationToken).ConfigureAwait(false)
                ? null : "The previous writer did not confirm device release.";
        }

        // Both explicit deactivation and source changes hold the output gate for this entire sequence.
        private async Task<bool> DeactivateAsync(AppliedBinding? owner, bool allowDeadOwnerOverride,
            CancellationToken cancellationToken)
        {
            if (owner is null)
            {
                return true;
            }
            if (allowDeadOwnerOverride
                && _unavailablePlugins.TryGetValue(owner.PluginId, out var unavailable)
                && unavailable.ReasonCode is "plugin-exited" or "plugin-absent")
            {
                _ownedBinding = null;
                return true;
            }

            var release = await _gateway.ReleaseBindingAsync(owner.PluginId, new BindingReleaseParameters
            {
                Profile = owner.ProfileId,
                BindingId = owner.BindingId
            }, cancellationToken).ConfigureAwait(false);
            if (!release.IsSuccess)
            {
                if (allowDeadOwnerOverride && release.ErrorCode == "plugin-exited")
                {
                    _ownedBinding = null;
                    return true;
                }
                return false;
            }
            if (release.Value!.Outcome is not ("released" or "nothing-to-release"))
            {
                return false;
            }
            _ownedBinding = null;
            await DeactivatePluginAsync(owner.PluginId, cancellationToken).ConfigureAwait(false);
            return true;
        }

        private async Task DeactivatePluginAsync(string pluginId, CancellationToken cancellationToken)
        {
            var result = await _gateway.DeactivateAsync(pluginId, cancellationToken).ConfigureAwait(false);
            if (result?.Outcome == "still-running")
            {
                ExternalApplicationStillRunning?.Invoke(this, (pluginId, result.Reason));
            }
        }

        private async Task<ResolvedResource> ResolveAsync(
            string pluginId,
            string kind,
            ResourceReference resource,
            CancellationToken cancellationToken)
        {
            if (resource.ResourceId is not null)
            {
                return ResolvedResource.Ok(new PluginResourceReference
                {
                    ResourceId = resource.ResourceId,
                    DisplayName = resource.DisplayName!
                });
            }

            var catalog = await _gateway.ListCatalogAsync(pluginId, kind, cancellationToken).ConfigureAwait(false);
            if (!catalog.IsSuccess)
                return ResolvedResource.Fail(catalog.ErrorCode!, catalog.ErrorMessage!);
            if (catalog.Value!.Support != "supported")
                return ResolvedResource.Fail("capability-unsupported", $"The plugin does not provide a {kind} catalog.");
            var matches = catalog.Value.Items
                .Where(item => item.DisplayName == resource.DisplayName)
                .ToList();
            if (matches.Count != 1)
                return ResolvedResource.Fail(matches.Count == 0 ? "resource-not-found" : "resource-ambiguous", matches.Count == 0
                    ? $"{kind} '{resource.DisplayName}' was not found."
                    : $"{kind} '{resource.DisplayName}' is ambiguous.");
            var match = matches[0];
            if (!match.Available)
                return ResolvedResource.Fail(
                    match.Reason?.Code ?? "resource-not-found",
                    match.Reason?.Message ?? $"{kind} '{resource.DisplayName}' is unavailable.");
            return ResolvedResource.Ok(new PluginResourceReference
            {
                ResourceId = match.ResourceId,
                DisplayName = match.DisplayName
            });
        }

        private SelectionRuntimeStatus NativeFallbackStatus(
            SelectionStateDocument state,
            SelectionReason reason,
            string desiredId,
            int candidateIndex,
            ProfileAttempt desiredAttempt,
            IReadOnlyList<SkippedFallback> skipped) => Status(
                state,
                reason,
                desiredId,
                "fallback",
                desiredAttempt,
                skipped,
                [new PendingBinding
                {
                    BindingId = _nativeSetup.Bindings!.FirstOrDefault()?.Id ?? "native-setup",
                    ReasonCode = "native-output-unavailable",
                    Message = "No native fallback setup has been applied."
                }],
                candidateIndex);

        private SelectionRuntimeStatus Status(
            SelectionStateDocument state,
            SelectionReason reason,
            string effectiveProfileId,
            string source,
            ProfileAttempt attempt,
            IReadOnlyList<SkippedFallback> skipped,
            IReadOnlyList<PendingBinding> pending,
            int? candidateIndex = null) => new()
            {
                Sequence = ++_statusSequence,
                Mode = state.Mode!,
                Desired = new SelectionDecision
                {
                    ProfileId = state.Mode == "manual" ? state.ManualProfile! : state.LastSelectedProfile!,
                    Reason = reason
                },
                Effective = new EffectiveSelection
                {
                    ProfileId = effectiveProfileId,
                    Source = source,
                    CandidateIndex = candidateIndex,
                    Skipped = skipped
                },
                Applied = attempt.IsApplied
                    ? new AppliedSelection
                    {
                        ProfileId = attempt.ProfileId,
                        Bindings = [attempt.BindingResult]
                    }
                    : _ownedBinding is not null && !_unavailablePlugins.ContainsKey(_ownedBinding.PluginId)
                        ? new AppliedSelection
                        {
                            ProfileId = _ownedBinding.ProfileId,
                            Bindings = [_ownedBinding.BindingResult]
                        }
                        : new AppliedSelection
                        {
                            ProfileId = attempt.ProfileId,
                            Bindings = [attempt.BindingResult]
                        },
                Pending = pending,
                Notifications = _notifications.Values.ToList(),
                AppliedDetail = attempt.IsApplied
                    ? $"{ProfileName(attempt.ProfileId)} output {attempt.BindingResult.Outcome}."
                    : attempt.Message!
            };

        private string ProfileName(string profileId) =>
            _settings?.Profiles?.FirstOrDefault(profile => profile.Id == profileId)?.DisplayName ?? profileId;

        private SelectionRuntimeStatus? CopyWithNotifications(SelectionRuntimeStatus? status) => status is null ? null : new()
        {
            Sequence = ++_statusSequence,
            Mode = status.Mode,
            Desired = status.Desired,
            Effective = status.Effective,
            Applied = status.Applied,
            Pending = status.Pending,
            Notifications = _notifications.Values.ToList(),
            AppliedDetail = status.AppliedDetail
        };

        private static bool Supports(IReadOnlyList<PluginCapability> capabilities, string id) =>
            capabilities.Any(capability => capability.Id == id && capability.Support is "supported" or "unverified");

        private static List<string> ScopeKeys(BindingSettings binding) =>
            binding.DeviceScope!.Kind == "provider-managed"
                ? ["provider-managed"]
                : binding.DeviceScope.DeviceIds!.Select(id => "device:" + id).ToList();

        private static bool ScopesOverlap(IReadOnlyList<string> current, IReadOnlyList<string> incoming) =>
            current.Contains("provider-managed", StringComparer.Ordinal)
            || incoming.Contains("provider-managed", StringComparer.Ordinal)
            || current.Intersect(incoming, StringComparer.Ordinal).Any();

        private static string NotificationId(string pluginId) => "plugin-recovered:" + pluginId;

        public void Dispose()
        {
            Interlocked.Exchange(ref _disposed, 1);
            StopNativeAsync().GetAwaiter().GetResult();
            if (Native is not null) { _ = Native.ReleaseAsync(); }
        }

        private sealed record AppliedBinding(
            string ProfileId,
            string PluginId,
            string BindingId,
            IReadOnlyList<string> ScopeKeys,
            BindingRuntimeResult BindingResult,
            OutputOwnershipSnapshot Output);

        private sealed class ResolvedResource
        {
            public bool IsSuccess => Value is not null;
            public PluginResourceReference? Value { get; private init; }
            public string? ErrorCode { get; private init; }
            public string? ErrorMessage { get; private init; }
            public static ResolvedResource Ok(PluginResourceReference value) => new() { Value = value };
            public static ResolvedResource Fail(string code, string message) => new()
            {
                ErrorCode = code,
                ErrorMessage = message
            };
        }

        private sealed class ProfileAttempt
        {
            public required string ProfileId { get; init; }
            public required BindingRuntimeResult BindingResult { get; init; }
            public bool IsApplied => BindingResult.Outcome is "applied" or "unverified";
            public string? ReasonCode => BindingResult.ReasonCode;
            public string? Message => BindingResult.Message;

            public static ProfileAttempt Applied(
                string profileId,
                BindingSettings binding,
                BindingApplyResult result) => new()
                {
                    ProfileId = profileId,
                    BindingResult = new BindingRuntimeResult
                    {
                        BindingId = binding.Id!,
                        PluginId = binding.Plugin!,
                        Outcome = result.Outcome,
                        ReasonCode = result.Reason?.Code,
                        Message = result.Reason?.Message
                    }
                };

            public static ProfileAttempt Fail(
                string profileId,
                BindingSettings? binding,
                string code,
                string message,
                string outcome = "unavailable") => new()
                {
                    ProfileId = profileId,
                    BindingResult = new BindingRuntimeResult
                    {
                        BindingId = binding?.Id ?? "external",
                        PluginId = binding?.Plugin ?? "",
                        Outcome = outcome,
                        ReasonCode = code,
                        Message = message
                    }
                };
        }
    }

    public sealed record OutputOwnershipSnapshot(
        string ProfileId, string PluginId, string BindingId, string RenderingAuthority,
        IReadOnlyList<string> Scopes, string? EffectResourceId, string? EffectName, DateTimeOffset AppliedAt, string Outcome);

    /// <summary>Reports the selected effective profile without replacing desired intent.</summary>
    public sealed class EffectiveSelection
    {
        public required string ProfileId { get; init; }
        public required string Source { get; init; }
        public int? CandidateIndex { get; init; }
        public IReadOnlyList<SkippedFallback> Skipped { get; init; } = [];
    }

    /// <summary>Explains one fallback candidate that could not take control.</summary>
    public sealed class SkippedFallback
    {
        public required string ProfileId { get; init; }
        public required string ReasonCode { get; init; }
    }

    /// <summary>Collects the latest binding outcomes reported for one profile.</summary>
    public sealed class AppliedSelection
    {
        public required string ProfileId { get; init; }
        public IReadOnlyList<BindingRuntimeResult> Bindings { get; init; } = [];
    }

    /// <summary>Reports one binding result without claiming failed output was visible.</summary>
    public sealed class BindingRuntimeResult
    {
        public required string BindingId { get; init; }
        public required string PluginId { get; init; }
        public required string Outcome { get; init; }
        public string? ReasonCode { get; init; }
        public string? Message { get; init; }
    }

    /// <summary>Reports output that cannot yet be sent.</summary>
    public sealed class PendingBinding
    {
        public required string BindingId { get; init; }
        public required string ReasonCode { get; init; }
        public required string Message { get; init; }
    }

    /// <summary>Requires an explicit response before a recovered plugin can resume.</summary>
    public sealed class RuntimeNotification
    {
        public required string Id { get; init; }
        public required string Kind { get; init; }
        public required string PluginId { get; init; }
        public IReadOnlyList<string> Actions { get; init; } = [];
    }
}
