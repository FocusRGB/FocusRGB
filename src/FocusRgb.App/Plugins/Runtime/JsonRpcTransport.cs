using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using FocusRgb.Core.Protocol;

namespace FocusRgb.App.Plugins.Runtime
{
    internal sealed class JsonRpcTransport : IDisposable
    {
        private const int MaxLineLength = 1024 * 1024;
        private const string WriteFailureMessage = "The plugin stopped reading requests.";
        private readonly Process _process;
        private readonly StreamWriter _input;
        private readonly SemaphoreSlim _writeGate = new(1, 1);
        private readonly ConcurrentDictionary<long, TaskCompletionSource<RpcResponse>> _pending = new();
        private long _nextId;
        private int _statusChangePending;
        private int _writeFailed;
        private static readonly JsonSerializerOptions DriverJson = new(PluginJson.Options)
        {
            PropertyNameCaseInsensitive = false,
            UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
            RespectNullableAnnotations = true,
            RespectRequiredConstructorParameters = true,
            NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.Strict
        };
        private readonly PluginProcessClient _client;
        private readonly CancellationTokenSource _lifetime;

        internal JsonRpcTransport(PluginProcessClient client, Process process, CancellationTokenSource lifetime)
        {
            _client = client;
            _process = process;
            _lifetime = lifetime;
            _input = process.StandardInput;
            _input.AutoFlush = true;
        }

        internal void ResetStatusNotification() => Interlocked.Exchange(ref _statusChangePending, 0);
        internal void CloseInput() => _input.Dispose();
        public void Dispose() => _writeGate.Dispose();

        internal async Task<PluginCallResult<T>> CallAsync<T>(
            string method,
            object parameters,
            TimeSpan timeout,
            CancellationToken cancellationToken)
        {
            if (_client.IsDisposed || _process.HasExited)
                return new PluginCallResult<T>("plugin-exited", "The plugin process exited.");
            if (Volatile.Read(ref _writeFailed) != 0)
                return new PluginCallResult<T>("timeout", WriteFailureMessage);

            var id = Interlocked.Increment(ref _nextId);
            var completion = new TaskCompletionSource<RpcResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
            while (!_pending.TryAdd(id, completion)) id = Interlocked.Increment(ref _nextId);
            var requestWritten = false;
            using var deadline = method.StartsWith("driver/", StringComparison.Ordinal)
                ? new CancellationTokenSource(timeout) : null;
            var token = deadline?.Token ?? cancellationToken;

            try
            {
                await WriteAsync(new { jsonrpc = "2.0", id, method, @params = parameters }, token, deadline is not null)
                    .ConfigureAwait(false);
                requestWritten = true;
                RpcResponse response;
                try
                {
                    response = await completion.Task.WaitAsync(timeout, token).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    if (deadline is null) { await CancelRequestAsync(id).ConfigureAwait(false); }
                    else { _ = CancelRequestAsync(id); }
                    _client.SetTimedOut();
                    _client.RaiseStatusChanged();
                    return new PluginCallResult<T>("timeout", $"Plugin request '{method}' timed out.");
                }

                if (response.ErrorCode is not null)
                    return new PluginCallResult<T>(
                        response.ErrorCode, response.ErrorMessage!, response.JsonRpcErrorCode);
                try
                {
                    var value = response.Result.Deserialize<T>(deadline is null ? PluginJson.Options : DriverJson);
                    return value is null
                        ? new PluginCallResult<T>("malformed-response", "The plugin response had no result.")
                        : new PluginCallResult<T>(value);
                }
                catch (JsonException exception)
                {
                    return new PluginCallResult<T>("malformed-response", exception.Message);
                }
            }
            catch (OperationCanceledException)
            {
                if (deadline is not null)
                {
                    if (requestWritten) { _ = CancelRequestAsync(id); }
                    _client.MarkUnhealthy();
                    return new PluginCallResult<T>("timeout", $"Plugin request '{method}' timed out.");
                }
                if (requestWritten) await CancelRequestAsync(id).ConfigureAwait(false);
                throw;
            }
            catch (TimeoutException)
            {
                if (deadline is not null) { _client.MarkUnhealthy(); }
                return new PluginCallResult<T>("timeout", $"Writing plugin request '{method}' timed out.");
            }
            catch (InvalidOperationException exception)
            {
                MarkWriteFailure(exception.Message);
                return new PluginCallResult<T>("timeout", WriteFailureMessage);
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException)
            {
                return new PluginCallResult<T>("plugin-exited", exception.Message);
            }
            finally
            {
                _pending.TryRemove(id, out _);
            }
        }

        private async Task CancelRequestAsync(long id)
        {
            _pending.TryRemove(id, out _);
            try
            {
                await WriteAsync(new
                {
                    jsonrpc = "2.0",
                    method = PluginMethods.Cancel,
                    @params = new CancelParameters { Id = id }
                }, _lifetime.Token).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is OperationCanceledException
                or TimeoutException or IOException or InvalidOperationException or ObjectDisposedException)
            {
            }
        }

        internal async Task WriteAsync(object message, CancellationToken cancellationToken, bool driver = false)
        {
            var json = JsonSerializer.Serialize(message, PluginJson.Options);
            if (driver && Encoding.UTF8.GetByteCount(json) > MaxLineLength)
            {
                throw new IOException("Driver message exceeds 1 MiB.");
            }
            if (Volatile.Read(ref _writeFailed) != 0) throw new TimeoutException(WriteFailureMessage);
            if (!await _writeGate.WaitAsync(PluginProcessClient.DefaultTimeout, cancellationToken).ConfigureAwait(false))
            {
                throw new TimeoutException("Writing to the plugin timed out.");
            }
            try
            {
                if (Volatile.Read(ref _writeFailed) != 0) throw new TimeoutException(WriteFailureMessage);
                var write = _input.WriteLineAsync(json.AsMemory(), _lifetime.Token);
                try
                {
                    await write.WaitAsync(PluginProcessClient.DefaultTimeout, driver ? cancellationToken : _lifetime.Token).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is TimeoutException or OperationCanceledException)
                {
                    _ = ObserveWithoutThrowingAsync(write);
                    MarkWriteFailure(WriteFailureMessage);
                    throw;
                }
                catch (InvalidOperationException exception)
                {
                    MarkWriteFailure(exception.Message);
                    throw;
                }
            }
            finally
            {
                _writeGate.Release();
            }
        }

        internal async Task ReadResponsesAsync()
        {
            try
            {
                while (!_lifetime.IsCancellationRequested)
                {
                    var line = await ReadLineAsync(
                        _process.StandardOutput, MaxLineLength, _lifetime.Token).ConfigureAwait(false);
                    if (line.EndOfStream) break;
                    if (line.WasTooLong || Encoding.UTF8.GetByteCount(line.Value!) > MaxLineLength)
                    {
                        _client.MarkUnhealthy();
                        FailOnlyPendingMalformed("The plugin response exceeded the 1 MiB limit.");
                        continue;
                    }
                    ProcessResponse(line.Value!);
                }
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
            {
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException)
            {
                FailPending("plugin-exited", exception.Message);
            }
            catch (Exception exception) when (exception is JsonException or InvalidOperationException)
            {
                _client.MarkUnhealthy();
                FailPending("malformed-response", exception.Message);
            }
        }

        private void ProcessResponse(string line)
        {
            JsonDocument document;
            try
            {
                document = JsonDocument.Parse(line);
            }
            catch (JsonException)
            {
                _client.PublishLog($"Ignored non-JSON plugin stdout: {line}");
                return;
            }

            using (document)
            {
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    _client.MarkUnhealthy();
                    FailOnlyPendingMalformed("The plugin response was not a JSON object.");
                    return;
                }
                if (root.TryGetProperty("method", out var method)
                    && method.ValueKind == JsonValueKind.String
                    && !root.TryGetProperty("id", out _))
                {
                    if (method.GetString() == PluginMethods.DriverStatusChanged
                        && root.TryGetProperty("params", out var args) && args.ValueKind == JsonValueKind.Object
                        && !args.EnumerateObject().Any() && root.EnumerateObject().Count() == 3
                        && root.TryGetProperty("jsonrpc", out var rpc) && rpc.ValueKind == JsonValueKind.String
                        && rpc.GetString() == "2.0")
                    {
                        _client.RaiseDriverStatusChanged();
                    }
                    if (method.GetString() == PluginMethods.StatusChanged
                        && Interlocked.Exchange(ref _statusChangePending, 1) == 0)
                    {
                        _client.RaiseStatusChanged();
                    }
                    return;
                }
                if (!root.TryGetProperty("id", out var idValue)
                    || idValue.ValueKind != JsonValueKind.Number
                    || !idValue.TryGetInt64(out var id))
                {
                    _client.MarkUnhealthy();
                    FailOnlyPendingMalformed("The plugin response had no valid request id.");
                    return;
                }
                if (!_pending.TryRemove(id, out var completion)) return;
                if (!root.TryGetProperty("jsonrpc", out var version) || version.ValueKind != JsonValueKind.String
                    || version.GetString() != "2.0" || root.EnumerateObject().Count() != 3)
                {
                    CompleteMalformed(completion, "Invalid JSON-RPC response envelope.");
                    return;
                }
                if (root.TryGetProperty("error", out var error))
                {
                    if (error.ValueKind != JsonValueKind.Object
                        || !error.TryGetProperty("code", out var code)
                        || code.ValueKind != JsonValueKind.Number
                        || !code.TryGetInt32(out var jsonRpcCode)
                        || !error.TryGetProperty("message", out var message)
                        || message.ValueKind != JsonValueKind.String)
                    {
                        CompleteMalformed(completion, "The plugin response contained an invalid error object.");
                        return;
                    }
                    completion.TrySetResult(new RpcResponse
                    {
                        ErrorCode = jsonRpcCode switch
                        {
                            -32601 => "capability-unsupported",
                            -32800 => "request-cancelled",
                            _ => "malformed-response"
                        },
                        ErrorMessage = $"JSON-RPC error {jsonRpcCode}: {message.GetString() ?? "Plugin request failed."}",
                        JsonRpcErrorCode = jsonRpcCode
                    });
                }
                else if (root.TryGetProperty("result", out var result))
                {
                    completion.TrySetResult(new RpcResponse { Result = result.Clone() });
                }
                else
                {
                    CompleteMalformed(completion, "The plugin response had neither result nor error.");
                }
            }
        }

        private void CompleteMalformed(TaskCompletionSource<RpcResponse> completion, string message)
        {
            _client.MarkUnhealthy();
            completion.TrySetResult(new RpcResponse
            {
                ErrorCode = "malformed-response",
                ErrorMessage = message
            });
        }

        private void FailOnlyPendingMalformed(string message)
        {
            if (_pending.Count != 1) return;
            var pending = _pending.First();
            if (_pending.TryRemove(pending.Key, out var completion))
                CompleteMalformed(completion, message);
        }

        internal async Task ReadErrorsAsync()
        {
            try
            {
                while (!_lifetime.IsCancellationRequested)
                {
                    var line = await ReadLineAsync(
                        _process.StandardError, MaxLineLength, _lifetime.Token).ConfigureAwait(false);
                    if (line.EndOfStream) break;
                    if (line.WasTooLong)
                        _client.PublishLog("Plugin stderr line exceeded the 1 MiB limit and was truncated.");
                    else if (!string.IsNullOrWhiteSpace(line.Value))
                        _client.PublishLog(line.Value);
                }
            }
            catch (Exception exception) when (exception is OperationCanceledException
                or IOException or ObjectDisposedException)
            {
            }
        }

        internal void FailPending(string code, string message)
        {
            _client.LastErrorCode = code;
            foreach (var request in _pending.ToArray())
            {
                if (_pending.TryRemove(request.Key, out var completion))
                    completion.TrySetResult(new RpcResponse { ErrorCode = code, ErrorMessage = message });
            }
        }

        private void MarkWriteFailure(string message)
        {
            if (Interlocked.Exchange(ref _writeFailed, 1) != 0) return;
            _client.SetWriteFailedHealth();
            FailPending("timeout", string.IsNullOrWhiteSpace(message) ? WriteFailureMessage : message);
            _client.RaiseStatusChanged();
        }

        private static async Task<BoundedLine> ReadLineAsync(
            StreamReader reader,
            int maxLength,
            CancellationToken cancellationToken)
        {
            var value = new StringBuilder(Math.Min(maxLength, 4096));
            var character = new char[1];
            var tooLong = false;
            while (await reader.ReadAsync(character.AsMemory(), cancellationToken).ConfigureAwait(false) > 0)
            {
                if (character[0] == '\n') return new BoundedLine(value.ToString(), tooLong, false);
                if (character[0] == '\r') continue;
                if (value.Length < maxLength) value.Append(character[0]);
                else tooLong = true;
            }
            return value.Length == 0 && !tooLong
                ? new BoundedLine(null, false, true)
                : new BoundedLine(value.ToString(), tooLong, false);
        }

        internal static async Task ObserveWithoutThrowingAsync(Task task)
        {
            try
            {
                await task.ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        }

        private readonly record struct BoundedLine(string? Value, bool WasTooLong, bool EndOfStream);

        private sealed class RpcResponse
        {
            public JsonElement Result { get; init; }
            public string? ErrorCode { get; init; }
            public string? ErrorMessage { get; init; }
            public int? JsonRpcErrorCode { get; init; }
        }
    }
}
