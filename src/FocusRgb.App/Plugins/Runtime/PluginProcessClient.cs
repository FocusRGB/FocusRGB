using FocusRgb.App.Plugins.Packages;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using FocusRgb.Core.Protocol;

namespace FocusRgb.App.Plugins.Runtime
{
    /// <summary>Owns one plugin process and tracks its health.</summary>
    public sealed class PluginProcessClient : IAsyncDisposable
    {
        private const int MaxBufferedLogs = 500;
        private const int HealthStarting = 0;
        private const int HealthHealthy = 1;
        private const int HealthUnhealthy = 2;
        private const int HealthWriteFailed = 3;
        private const int HealthExited = 4;
        internal static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(5);
        private static readonly TimeSpan InitializeTimeout = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan ExitGrace = TimeSpan.FromMilliseconds(500);
        private readonly Process _process;
        private readonly JsonRpcTransport _transport;
        private readonly CancellationTokenSource _lifetime = new();
        private readonly object _logGate = new();
        private readonly Queue<string> _bufferedLogs = new();
        private readonly Task _reader;
        private readonly Task _errorReader;
        private readonly Task _exitObserver;
        private IntPtr _job;
        private EventHandler<string>? _logReceived;
        private int _droppedLogs;
        private int _health;
        private int _disposeStarted;
        private bool _disposed;
        private readonly TaskCompletionSource _disposeCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private PluginProcessClient(Process process)
        {
            _process = process;
            ProcessId = process.Id;
            StartedAt = new DateTimeOffset(process.StartTime.ToUniversalTime());
            _job = CreateKillOnCloseJob(process);
            _transport = new JsonRpcTransport(this, process, _lifetime);
            _reader = _transport.ReadResponsesAsync();
            _errorReader = _transport.ReadErrorsAsync();
            _exitObserver = ObserveExitAsync();
        }

        public string Health => Volatile.Read(ref _health) switch
        {
            HealthStarting => "starting",
            HealthHealthy => "healthy",
            HealthExited => "exited",
            _ => "unhealthy"
        };
        public string? PluginId { get; private set; }
        public int ProcessId { get; }
        public DateTimeOffset StartedAt { get; }
        public string? LastErrorCode { get; internal set; }
        public event EventHandler? StatusChanged;
        internal event EventHandler? DriverStatusChanged;
        internal event Func<Task>? DriverStopping;
        internal bool IsDisposed => _disposed;
        internal void SetTimedOut() => SetRecoverableHealth(HealthUnhealthy);
        internal void RaiseDriverStatusChanged() => DriverStatusChanged?.Invoke(this, EventArgs.Empty);

        public event EventHandler<string>? LogReceived
        {
            add
            {
                List<string> buffered;
                lock (_logGate)
                {
                    _logReceived += value;
                    buffered = [.. _bufferedLogs];
                    _bufferedLogs.Clear();
                    if (_droppedLogs > 0)
                    {
                        buffered.Insert(0, $"Dropped {_droppedLogs} earlier plugin log lines.");
                        _droppedLogs = 0;
                    }
                    foreach (var message in buffered) value?.Invoke(this, message);
                }
            }
            remove
            {
                lock (_logGate) _logReceived -= value;
            }
        }

        public static async Task<PluginStartResult> StartAsync(
            PluginLaunchSpec launch,
            PluginManifest manifest,
            CancellationToken cancellationToken = default) =>
            await StartAsync(launch, manifest, null, cancellationToken).ConfigureAwait(false);

        internal static async Task<PluginStartResult> StartAsync(
            PluginLaunchSpec launch,
            PluginManifest manifest,
            string? pluginDataDirectory,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(launch);
            ArgumentNullException.ThrowIfNull(manifest);
            if (!PluginPackage.ValidSelection(manifest, launch.SelectedDeviceIds))
            {
                return PluginStartResult.Fail("selection-invalid", "Invalid device selection. Reinstall the driver.");
            }
            var utf8 = new UTF8Encoding(false);
            var startInfo = new ProcessStartInfo
            {
                FileName = launch.FileName,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardInputEncoding = utf8,
                StandardOutputEncoding = utf8,
                StandardErrorEncoding = utf8,
                CreateNoWindow = true
            };
            foreach (var argument in launch.Arguments) startInfo.ArgumentList.Add(argument);
            if (pluginDataDirectory is not null)
                startInfo.Environment["FOCUSRGB_PLUGIN_DATA_DIRECTORY"] = Path.GetFullPath(pluginDataDirectory);

            Process process;
            try
            {
                process = Process.Start(startInfo)
                    ?? throw new InvalidOperationException("The plugin process did not start.");
            }
            catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                return PluginStartResult.Fail("plugin-absent", exception.Message);
            }

            var client = new PluginProcessClient(process);
            try
            {
                var initialized = await client._transport.CallAsync<InitializeResult>(
                    PluginMethods.Initialize,
                    new InitializeParameters
                    {
                        ContractVersion = manifest.ContractVersion!,
                        SelectedDeviceIds = launch.SelectedDeviceIds,
                        Host = new PluginHostInfo { Name = "FocusRGB", Version = "0.1.0" }
                    },
                    InitializeTimeout,
                    cancellationToken).ConfigureAwait(false);
                if (!initialized.IsSuccess)
                {
                    await client.DisposeAsync().ConfigureAwait(false);
                    return PluginStartResult.Fail(initialized.ErrorCode!, initialized.ErrorMessage!);
                }

                var handshake = initialized.Value!;
                if (handshake.PluginId != manifest.Id
                    || handshake.Capabilities is null
                    || !ValidDriverCapabilities(manifest, handshake)
                    || handshake.ContractVersion != manifest.ContractVersion
                    || !PluginPackage.IsContractCompatible(
                        handshake.ContractVersion, ContractVersion.Major, ContractVersion.Minor))
                {
                    await client.DisposeAsync().ConfigureAwait(false);
                    return PluginStartResult.Fail("contract-incompatible", "The plugin handshake does not match its manifest.");
                }

                client.PluginId = handshake.PluginId;
                client.SetRecoverableHealth(HealthHealthy);
                return PluginStartResult.Ok(client, handshake);
            }
            catch
            {
                await client.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        private static bool ValidDriverCapabilities(PluginManifest manifest, InitializeResult handshake)
        {
            var capabilities = handshake.Capabilities;
            if (!PluginPackage.AllowsWriteAndLoopback(manifest.Resources, handshake.ContractVersion)) { return false; }
            if (handshake.ContractVersion is not ("1.5" or "1.6" or "1.7" or "1.8") && (manifest.Roles?.Contains("driver") == true
                || manifest.Resources?.Contains("network.lan") == true)) { return false; }
            if (manifest.Resources?.Contains("usb.hid") == true && handshake.ContractVersion is not ("1.6" or "1.7" or "1.8")) { return false; }
            if (capabilities.Any(item => item is null)
                || capabilities.DistinctBy(item => item.Id).Count() != capabilities.Count)
            {
                return false;
            }
            if (capabilities.Any(item => item.Id == "preview.devices" &&
                (handshake.ContractVersion is not ("1.7" or "1.8") || manifest.Roles?.Contains("output") != true
                    || item.Support is not ("supported" or "unverified" or "unsupported"))))
            {
                return false;
            }
            var driver = capabilities.Where(item => item.Id is "driver.devices" or "driver.frames" or "driver.status").ToArray();
            return driver.Length == 0 || (handshake.ContractVersion is ("1.5" or "1.6" or "1.7" or "1.8")
                && manifest.Roles?.Any(role => role is "driver" or "output") == true
                && driver.All(item => item.Support is "supported" or "unsupported" or "unverified")
                && (driver.All(item => item.Support == "unsupported")
                    || driver.Any(item => item.Id == "driver.devices" && item.Support != "unsupported")));
        }

        internal Task<PluginCallResult<DriverDevicesListResult>> ListDevicesAsync() =>
            _transport.CallAsync<DriverDevicesListResult>(PluginMethods.DriverDevicesList, new { }, DefaultTimeout, CancellationToken.None);

        internal Task<PluginCallResult<DriverResult>> SendFrameAsync(DriverFrameParameters frame) =>
            _transport.CallAsync<DriverResult>(PluginMethods.DriverFrame, frame, TimeSpan.FromMilliseconds(500), CancellationToken.None);

        internal Task<PluginCallResult<DriverResult>> ReleaseDevicesAsync(string[] ids) =>
            _transport.CallAsync<DriverResult>(PluginMethods.DriverRelease, new DriverReleaseParameters(ids), DefaultTimeout, CancellationToken.None);

        public async Task<PluginCallResult<PluginStatusResult>> GetStatusAsync(
            CancellationToken cancellationToken = default)
        {
            _transport.ResetStatusNotification();
            return await _transport.CallAsync<PluginStatusResult>(
                PluginMethods.StatusGet, new { }, DefaultTimeout, cancellationToken).ConfigureAwait(false);
        }

        public Task<PluginCallResult<PluginCatalogResult>> ListCatalogAsync(
            string kind,
            CancellationToken cancellationToken = default) =>
            _transport.CallAsync<PluginCatalogResult>(PluginMethods.CatalogList,
                new CatalogListParameters { Kind = kind }, DefaultTimeout, cancellationToken);

        public Task<PluginCallResult<BindingApplyResult>> ApplyBindingAsync(
            BindingApplyParameters parameters,
            CancellationToken cancellationToken = default) =>
            _transport.CallAsync<BindingApplyResult>(PluginMethods.BindingApply, parameters, DefaultTimeout, cancellationToken);

        public Task<PluginCallResult<BindingReleaseResult>> ReleaseBindingAsync(
            BindingReleaseParameters parameters,
            CancellationToken cancellationToken = default) =>
            _transport.CallAsync<BindingReleaseResult>(PluginMethods.BindingRelease, parameters, DefaultTimeout, cancellationToken);

        internal async Task<PluginCallResult<PluginDeactivateResult>> DeactivateAsync(
            CancellationToken cancellationToken)
        {
            var result = await _transport.CallAsync<PluginDeactivateResult>(
                PluginMethods.PluginDeactivate, new { }, DefaultTimeout, cancellationToken).ConfigureAwait(false);
            if (result.IsSuccess && (result.Value!.Outcome is not
                ("deactivated" or "still-running" or "nothing-to-deactivate" or "unavailable")
                || result.Value.Reason is { Code: null } or { Message: null }))
            {
                return new PluginCallResult<PluginDeactivateResult>(
                    "malformed-response", "Invalid plugin deactivation result.");
            }
            return result;
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposeStarted, 1) != 0)
            {
                await _disposeCompleted.Task.ConfigureAwait(false);
                return;
            }
            try
            {
                if (DriverStopping is { } stop) { await stop().ConfigureAwait(false); }
                if (!_process.HasExited)
                {
                    using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    try
                    {
                        await _transport.CallAsync<JsonElement>(PluginMethods.Shutdown, new { }, DefaultTimeout, shutdown.Token)
                            .ConfigureAwait(false);
                        await _process.WaitForExitAsync().WaitAsync(ExitGrace).ConfigureAwait(false);
                    }
                    catch (Exception exception) when (exception is OperationCanceledException
                        or TimeoutException or IOException or InvalidOperationException or ObjectDisposedException)
                    {
                    }
                }

                _disposed = true;
                _lifetime.Cancel();
                try
                {
                    if (!_process.HasExited) _process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException)
                {
                }

                await JsonRpcTransport.ObserveWithoutThrowingAsync(_reader).ConfigureAwait(false);
                await JsonRpcTransport.ObserveWithoutThrowingAsync(_errorReader).ConfigureAwait(false);
                await JsonRpcTransport.ObserveWithoutThrowingAsync(_exitObserver).ConfigureAwait(false);
                _transport.FailPending("plugin-exited", "The plugin process exited.");
                try
                {
                    _transport.CloseInput();
                }
                catch (IOException)
                {
                }
                _process.Dispose();
                CloseJob();
                _transport.Dispose();
                _lifetime.Dispose();
            }
            finally
            {
                _disposeCompleted.TrySetResult();
            }
        }

        internal async Task SendPreviewInventoryAsync(PreviewDriver[] drivers)
        {
            // Leave room for base64 expansion and the JSON-RPC envelope, even for one huge zone.
            const int chunk = 768_000;
            var bytes = JsonSerializer.SerializeToUtf8Bytes(drivers, PluginJson.Options);
            for (var offset = 0; offset < bytes.Length; offset += chunk)
            {
                var end = Math.Min(offset + chunk, bytes.Length);
                await SendPreviewAsync(PluginMethods.PreviewInventory,
                    new PreviewInventoryPart(offset / chunk, end == bytes.Length, bytes[offset..end])).ConfigureAwait(false);
            }
        }

        internal Task SendPreviewAsync(string method, object parameters) =>
            _transport.WriteAsync(new { jsonrpc = "2.0", method, @params = parameters }, _lifetime.Token, driver: true);

        internal void PublishLog(string message)
        {
            EventHandler<string>? handler;
            lock (_logGate)
            {
                handler = _logReceived;
                if (handler is null)
                {
                    if (_bufferedLogs.Count == MaxBufferedLogs)
                    {
                        _bufferedLogs.Dequeue();
                        _droppedLogs++;
                    }
                    _bufferedLogs.Enqueue(message);
                    return;
                }
            }
            try
            {
                handler.Invoke(this, message);
            }
            catch (Exception)
            {
            }
        }

        private async Task ObserveExitAsync()
        {
            try
            {
                await _process.WaitForExitAsync().ConfigureAwait(false);
                Interlocked.Exchange(ref _health, HealthExited);
                CloseJob();
                _transport.FailPending("plugin-exited", "The plugin process exited.");
                RaiseStatusChanged();
            }
            catch (Exception exception) when (exception is InvalidOperationException or ObjectDisposedException)
            {
            }
        }

        private void SetRecoverableHealth(int health)
        {
            while (true)
            {
                var current = Volatile.Read(ref _health);
                if (current >= HealthWriteFailed) return;
                if (Interlocked.CompareExchange(ref _health, health, current) == current) return;
            }
        }

        internal void MarkUnhealthy()
        {
            LastErrorCode = "unhealthy";
            var wasHealthy = Health == "healthy";
            SetRecoverableHealth(HealthUnhealthy);
            if (wasHealthy && Health == "unhealthy") RaiseStatusChanged();
        }

        internal void SetWriteFailedHealth()
        {
            while (true)
            {
                var current = Volatile.Read(ref _health);
                if (current == HealthExited || current == HealthWriteFailed) return;
                if (Interlocked.CompareExchange(ref _health, HealthWriteFailed, current) == current) return;
            }
        }

        internal void RaiseStatusChanged()
        {
            try
            {
                StatusChanged?.Invoke(this, EventArgs.Empty);
            }
            catch (Exception)
            {
            }
        }

        private static IntPtr CreateKillOnCloseJob(Process process)
        {
            if (!OperatingSystem.IsWindows()) return IntPtr.Zero;
            var job = CreateJobObject(IntPtr.Zero, null);
            if (job == IntPtr.Zero) return IntPtr.Zero;
            var information = new JobObjectExtendedLimitInformation
            {
                BasicLimitInformation = new JobObjectBasicLimitInformation { LimitFlags = 0x2000 }
            };
            var size = Marshal.SizeOf<JobObjectExtendedLimitInformation>();
            var pointer = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(information, pointer, false);
                if (SetInformationJobObject(job, 9, pointer, (uint)size)
                    && AssignProcessToJobObject(job, process.Handle))
                    return job;
            }
            finally
            {
                Marshal.FreeHGlobal(pointer);
            }
            CloseHandle(job);
            return IntPtr.Zero;
        }

        private void CloseJob()
        {
            var job = Interlocked.Exchange(ref _job, IntPtr.Zero);
            if (job != IntPtr.Zero) CloseHandle(job);
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateJobObject(IntPtr securityAttributes, string? name);

        [DllImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetInformationJobObject(IntPtr job, int informationClass, IntPtr information, uint length);

        [DllImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

        [DllImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr handle);

        [StructLayout(LayoutKind.Sequential)]
        private struct JobObjectBasicLimitInformation
        {
            public long PerProcessUserTimeLimit;
            public long PerJobUserTimeLimit;
            public uint LimitFlags;
            public nuint MinimumWorkingSetSize;
            public nuint MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public nuint Affinity;
            public uint PriorityClass;
            public uint SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IoCounters
        {
            public ulong ReadOperationCount;
            public ulong WriteOperationCount;
            public ulong OtherOperationCount;
            public ulong ReadTransferCount;
            public ulong WriteTransferCount;
            public ulong OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JobObjectExtendedLimitInformation
        {
            public JobObjectBasicLimitInformation BasicLimitInformation;
            public IoCounters IoInfo;
            public nuint ProcessMemoryLimit;
            public nuint JobMemoryLimit;
            public nuint PeakProcessMemoryUsed;
            public nuint PeakJobMemoryUsed;
        }
    }

    /// <summary>Returns either one initialized process client or one startup failure.</summary>
    public sealed class PluginStartResult
    {
        public bool IsSuccess => Client is not null;
        public PluginProcessClient? Client { get; private init; }
        public InitializeResult? Handshake { get; private init; }
        public string? ErrorCode { get; private init; }
        public string? ErrorMessage { get; private init; }

        public static PluginStartResult Ok(PluginProcessClient client, InitializeResult handshake) => new()
        {
            Client = client,
            Handshake = handshake
        };

        public static PluginStartResult Fail(string code, string message) => new()
        {
            ErrorCode = code,
            ErrorMessage = message
        };
    }

    /// <summary>Returns either one typed plugin response or one stable host/plugin error.</summary>
    public sealed class PluginCallResult<T>
    {
        internal PluginCallResult(T value) => Value = value;

        internal PluginCallResult(string code, string message, int? jsonRpcErrorCode = null)
        {
            ErrorCode = code;
            ErrorMessage = message;
            JsonRpcErrorCode = jsonRpcErrorCode;
        }

        public bool IsSuccess => ErrorCode is null;
        public T? Value { get; private init; }
        public string? ErrorCode { get; private init; }
        public string? ErrorMessage { get; private init; }
        public int? JsonRpcErrorCode { get; private init; }
    }
}
