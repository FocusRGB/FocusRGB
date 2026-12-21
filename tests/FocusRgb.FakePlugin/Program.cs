using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

Console.InputEncoding = new UTF8Encoding(false);
Console.OutputEncoding = new UTF8Encoding(false);

if (Environment.GetEnvironmentVariable("FOCUSRGB_FAKE_PLUGIN_ARGS") is { Length: > 0 } environmentArguments)
    args = [.. args, .. environmentArguments.Split(' ', StringSplitOptions.RemoveEmptyEntries)];

if (ReadStringOption(args, "--grandchild") is { } grandchildPidFile)
{
    var pendingGrandchildPidFile = grandchildPidFile + ".pending";
    await File.WriteAllTextAsync(
        pendingGrandchildPidFile,
        Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
    File.Move(pendingGrandchildPidFile, grandchildPidFile, overwrite: true);
    await Task.Delay(Timeout.InfiniteTimeSpan);
    return;
}

if (ReadStringOption(args, "--spawn-grandchild") is { } childPidFile)
{
    _ = Task.Run(async () =>
    {
        await Task.Delay(250);
        Process.Start(new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            ArgumentList = { System.Reflection.Assembly.GetExecutingAssembly().Location, "--grandchild", childPidFile }
        });
    });
}

var pidFile = ReadStringOption(args, "--pid-file");
if (pidFile is not null)
{
    var pendingPidFile = pidFile + ".pending";
    await File.WriteAllTextAsync(
        pendingPidFile,
        Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
    File.Move(pendingPidFile, pidFile, overwrite: true);
}

var dataDirectoryFile = ReadStringOption(args, "--data-directory-file");
if (dataDirectoryFile is not null)
{
    await File.WriteAllTextAsync(
        dataDirectoryFile,
        Environment.GetEnvironmentVariable("FOCUSRGB_PLUGIN_DATA_DIRECTORY") ?? string.Empty);
}

var rawResponse = ReadStringOption(args, "--invalid-response");
if (args.Contains("--null-capabilities", StringComparer.Ordinal)) rawResponse = "null-capabilities";
if (args.Contains("--stall-after-initialize", StringComparer.Ordinal)) rawResponse = "stalled-stdin";
if (rawResponse is not null)
{
    await RunRawProbeAsync(rawResponse);
    return;
}

if (args.Contains("--malformed", StringComparer.Ordinal))
{
    await Console.In.ReadLineAsync();
    await Console.Out.WriteLineAsync("not-json");
    await Console.Out.FlushAsync();
    return;
}

var delay = ReadOption(args, "--delay-ms", 0);
var initializeDelay = ReadOption(args, "--initialize-delay-ms", 0);
var contractVersion = ReadStringOption(args, "--contract-version") ?? (args.Contains("--driver") ? "1.5" : Protocol.ContractVersion);
var exitOnStatus = args.Contains("--exit-on-status", StringComparer.Ordinal);
var stderrBytes = ReadOption(args, "--stderr-bytes", 0);
var stderrLineBytes = ReadOption(args, "--stderr-line-bytes", 0);
if (stderrLineBytes > 0)
{
    await Console.Error.WriteLineAsync(new string('x', stderrLineBytes));
    await Console.Error.FlushAsync();
}
if (stderrBytes > 0)
{
    while (stderrBytes > 0)
    {
        var count = Math.Min(stderrBytes, 1024);
        await Console.Error.WriteLineAsync(new string('x', count));
        stderrBytes -= count;
    }
    await Console.Error.FlushAsync();
}
await RunFakePluginAsync(
    args,
    delay,
    initializeDelay,
    contractVersion,
    exitOnStatus,
    ReadStringOption(args, "--catalog-name") ?? "Aurora",
    ReadOption(args, "--notify-count", 0),
    args.Contains("--notify-during-status", StringComparer.Ordinal));

static int ReadOption(string[] values, string name, int fallback) =>
    int.TryParse(ReadStringOption(values, name), out var parsed) ? parsed : fallback;

static string? ReadStringOption(string[] values, string name)
{
    var index = Array.IndexOf(values, name);
    return index >= 0 && index + 1 < values.Length ? values[index + 1] : null;
}

static async Task RunRawProbeAsync(string invalidResponse)
{
    var delayNextRead = invalidResponse == "delayed-read";
    var initialized = false;
    while (await ReadRequestAsync() is { } line)
    {
        using var request = JsonDocument.Parse(line);
        var root = request.RootElement;
        var method = root.GetProperty("method").GetString();
        var id = root.TryGetProperty("id", out var idValue) ? idValue.GetInt64() : 0;
        if (method == Protocol.Initialize)
        {
            if (invalidResponse == "null-capabilities")
            {
                await Console.Out.WriteLineAsync(JsonSerializer.Serialize(new
                {
                    jsonrpc = "2.0",
                    id,
                    result = new
                    {
                        pluginId = "fake-output",
                        pluginVersion = "0.1.0",
                        contractVersion = Protocol.ContractVersion,
                        capabilities = (object?)null
                    }
                }));
                await Console.Out.FlushAsync();
                continue;
            }
            await WriteAsync(new
            {
                jsonrpc = "2.0",
                id,
                result = new
                {
                    pluginId = "fake-output",
                    pluginVersion = "0.1.0",
                    contractVersion = Protocol.ContractVersion,
                    capabilities = Array.Empty<object>()
                }
            });
            initialized = true;
            if (invalidResponse == "stalled-stdin") await Task.Delay(Timeout.InfiniteTimeSpan);
            continue;
        }
        if (method == Protocol.StatusGet)
        {
            if (invalidResponse == "delayed-read")
            {
                await WriteAsync(new { jsonrpc = "2.0", id, result = new { availability = "available" } });
                continue;
            }
            if (invalidResponse == "unknown-notification")
            {
                await WriteAsync(new { jsonrpc = "2.0", method = "future/changed", @params = new { } });
                await WriteAsync(new { jsonrpc = "2.0", id, result = new { availability = "available" } });
                continue;
            }
            var malformed = invalidResponse switch
            {
                "string-id" => "{\"jsonrpc\":\"2.0\",\"id\":\"abc\",\"result\":{}}",
                "null-id" => "{\"jsonrpc\":\"2.0\",\"id\":null,\"result\":{}}",
                "array" => "[]",
                "error-string" => $$"""{"jsonrpc":"2.0","id":{{id}},"error":"bad"}""",
                "oversize" => new string('x', 1024 * 1024 + 1),
                "stray" => "plugin diagnostic output",
                "method-not-found" => JsonSerializer.Serialize(new
                {
                    jsonrpc = "2.0",
                    id,
                    error = new { code = -32601, message = "Unknown method." }
                }),
                "request-cancelled" => JsonSerializer.Serialize(new
                {
                    jsonrpc = "2.0",
                    id,
                    error = new { code = -32800, message = "Cancelled." }
                }),
                _ => "not-json"
            };
            await Console.Out.WriteLineAsync(malformed);
            await Console.Out.FlushAsync();
            if (invalidResponse is not ("error-string" or "method-not-found" or "request-cancelled"))
                await WriteAsync(new { jsonrpc = "2.0", id, result = new { availability = "available" } });
            continue;
        }
        if (method == Protocol.CatalogList)
        {
            await WriteAsync(new { jsonrpc = "2.0", id, result = new { support = "supported", items = Array.Empty<object>() } });
            continue;
        }
        if (method == Protocol.Shutdown)
        {
            await WriteAsync(new { jsonrpc = "2.0", id, result = new { } });
            return;
        }
    }

    async Task<string?> ReadRequestAsync()
    {
        if (!initialized || !delayNextRead) return await Console.In.ReadLineAsync();
        delayNextRead = false;
        var first = new char[1];
        if (await Console.In.ReadAsync(first.AsMemory()) == 0) return null;
        await Task.Delay(500);
        return first[0] + await Console.In.ReadLineAsync();
    }

    static async Task WriteAsync(object value)
    {
        await Console.Out.WriteLineAsync(JsonSerializer.Serialize(value, Protocol.JsonOptions));
        await Console.Out.FlushAsync();
    }
}

static async Task RunFakePluginAsync(
    string[] options,
    int delayMilliseconds,
    int initializeDelayMilliseconds,
    string contractVersion,
    bool exitOnStatus,
    string catalogName,
    int notifyCount,
    bool notifyDuringStatus)
{
    using var lifetime = new CancellationTokenSource();
    using var writeGate = new SemaphoreSlim(1, 1);
    var pending = new ConcurrentDictionary<long, CancellationTokenSource>();
    var tasks = new ConcurrentBag<Task>();
    var driver = ReadStringOption(options, "--driver");
    var previewSupport = ReadStringOption(options, "--preview-support")
        ?? (driver is null && contractVersion is "1.7" or "1.8" ? "supported" : "absent");
    using var inventory = new MemoryStream();
    var nextPart = 0;
    var physicalId = ReadStringOption(options, "--physical-id") ?? "mac:001122aabbcc";
    var refresh = options.Contains("--notify-driver", StringComparer.Ordinal);
    var secondOnline = options.Contains("--second-online", StringComparer.Ordinal);
    var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    long lastSequence = 0;
    var deactivateSupport = ReadStringOption(options, "--deactivate-support")
        ?? (contractVersion is "1.4" or "1.5" or "1.6" or "1.7" or "1.8" ? "supported" : "absent");
    JsonElement? currentEffect = null;
    JsonElement? currentLayout = null;

    while (await Console.In.ReadLineAsync(lifetime.Token) is { } line)
    {
        using var request = JsonDocument.Parse(line);
        var root = request.RootElement;
        var method = root.GetProperty("method").GetString()!;
        if (method is "preview/inventory" or "preview/frame")
        {
            if (root.TryGetProperty("id", out _) || previewSupport is not ("supported" or "unverified")
                || Encoding.UTF8.GetByteCount(line) > 1024 * 1024)
            {
                throw new InvalidDataException("Invalid preview notification.");
            }
            var body = root.GetProperty("params");
            if (method == "preview/inventory")
            {
                if (body.GetProperty("index").GetInt32() != nextPart++) { throw new InvalidDataException(); }
                inventory.Write(body.GetProperty("data").GetBytesFromBase64());
                if (body.GetProperty("last").GetBoolean())
                {
                    using var snapshot = JsonDocument.Parse(inventory.ToArray());
                    await Console.Error.WriteLineAsync($"inventory {nextPart} {snapshot.RootElement.GetArrayLength()}");
                    if (inventory.Length < 4096)
                    {
                        await Console.Error.WriteLineAsync($"devices {snapshot.RootElement}");
                    }
                    nextPart = 0;
                    inventory.SetLength(0);
                    await Task.Delay(ReadOption(options, "--preview-delay-ms", 0), lifetime.Token);
                }
            }
            else
            {
                if (nextPart != 0) { throw new InvalidDataException(); }
                await Console.Error.WriteLineAsync($"preview {body}");
            }
            continue;
        }
        if (method == Protocol.Cancel)
        {
            var cancelledId = root.GetProperty("params").GetProperty("id").GetInt64();
            if (pending.TryRemove(cancelledId, out var cancelled)) cancelled.Cancel();
            continue;
        }

        var id = root.GetProperty("id").GetInt64();
        var parameters = root.TryGetProperty("params", out var value)
            ? value.Clone()
            : JsonSerializer.SerializeToElement(new { });
        var requestCancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        pending[id] = requestCancellation;
        var task = HandleRequestAsync(id, method, parameters, requestCancellation.Token);
        tasks.Add(task);

        if (method == Protocol.Shutdown)
        {
            await task;
            pending.TryRemove(id, out var shutdownCancellation);
            (shutdownCancellation ?? requestCancellation).Dispose();
            break;
        }

        _ = task.ContinueWith(
            _ =>
            {
                pending.TryRemove(id, out var cancellation);
                (cancellation ?? requestCancellation).Dispose();
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    lifetime.Cancel();
    try
    {
        await Task.WhenAll(tasks);
    }
    catch (OperationCanceledException)
    {
    }

    async Task HandleRequestAsync(
        long id,
        string method,
        JsonElement parameters,
        CancellationToken cancellationToken)
    {
        try
        {
            object result;
            switch (method)
            {
                case Protocol.Initialize:
                    if (initializeDelayMilliseconds > 0)
                        await Task.Delay(initializeDelayMilliseconds, cancellationToken);
                    if (driver is not null)
                    {
                        var expected = ReadStringOption(options, "--selected");
                        var present = parameters.TryGetProperty("selectedDeviceIds", out var selected);
                        if (present != (expected is not null) || present && (contractVersion != "1.8"
                            || !selected.EnumerateArray().Select(item => item.GetString()).SequenceEqual(expected!.Split(','))))
                        {
                            throw new InvalidDataException("Unexpected driver selection.");
                        }
                        if (parameters.GetProperty("contractVersion").GetString() != contractVersion)
                        {
                            await WriteErrorAsync(id, -32602, "Wrong driver contract.", cancellationToken);
                            return;
                        }
                        result = new
                        {
                            pluginId = driver, pluginVersion = "0.1.0", contractVersion,
                            capabilities = Protocol.DriverCapabilities
                                .Select(name => new { id = name, support = "supported" })
                                .Append(new { id = "preview.devices", support = previewSupport })
                                .Where(item => item.support != "absent")
                        };
                        break;
                    }
                    result = new
                    {
                        pluginId = "fake-output",
                        pluginVersion = "0.1.0",
                        contractVersion,
                        capabilities = new[]
                        {
                            new { id = "provider.effect.catalog", support = "supported" },
                            new { id = "provider.effect.select", support = "supported" },
                            new { id = "provider.selection.observe", support = "supported" },
                            new { id = "provider.layout.catalog", support = "unsupported" },
                            new { id = "game.catalog", support = "supported" },
                            new { id = "preview.devices", support = previewSupport },
                            new { id = "plugin.deactivate", support = deactivateSupport }
                        }.Where(capability => capability.support != "absent")
                    };
                    break;
                case "driver/devices/list" when driver is not null:
                    await Task.Delay(ReadOption(options, "--inventory-delay-ms", 0), cancellationToken);
                    result = new
                    {
                        devices = new[]
                        {
                            new { deviceId = options.Contains("--private-id") ? physicalId : "strip", physicalId,
                                displayName = options.Contains("--private-id") ? "Desk 00:11:22:aa:bb:cc" : "Desk", online = !refresh,
                                zones = contractVersion is "1.6" or "1.7" or "1.8"
                                    ? new object[] { new { zoneId = "main", ledCount = 1,
                                        leds = new[] { new { id = "a", x = 0.25, y = 0.75, label = "A" } } },
                                        new { zoneId = "aux", ledCount = 1 } }
                                    : new object[] { new { zoneId = "main", ledCount = 1 } } },
                            new { deviceId = "second", physicalId = "fake:" + driver, displayName = "Second", online = secondOnline,
                                zones = new object[] { new { zoneId = "main", ledCount = 1 } } }
                        }
                    };
                    if (refresh)
                    {
                        refresh = false;
                        await WriteAsync(new { jsonrpc = "2.0", method = "driver/statusChanged", @params = new { } }, cancellationToken);
                    }
                    break;
                case "driver/frame" when driver is not null:
                    var sequence = parameters.GetProperty("sequence").GetInt64();
                    var devices = parameters.GetProperty("devices").EnumerateArray().ToArray();
                    var panel = contractVersion is "1.6" or "1.7" or "1.8" && devices.Length == 1
                        && devices[0].GetProperty("deviceId").GetString() == "strip";
                    if (sequence <= lastSequence || devices.Length != 1
                        || devices[0].GetProperty("zones").GetArrayLength() != (panel ? 2 : 1)
                        || devices[0].GetProperty("zones")[0].GetProperty("zoneId").GetString() != "main"
                        || !devices[0].GetProperty("zones")[0].GetProperty("rgb").TryGetBytesFromBase64(out var rgb)
                        || rgb.Length != 3)
                    {
                        await WriteErrorAsync(id, -32602, "Invalid driver frame.", cancellationToken);
                        return;
                    }
                    if (panel)
                    {
                        var aux = devices[0].GetProperty("zones")[1].GetProperty("rgb").GetBytesFromBase64();
                        await Console.Error.WriteLineAsync($"aux {sequence} {Convert.ToHexString(aux)}");
                    }
                    lastSequence = sequence;
                    var deviceId = devices[0].GetProperty("deviceId").GetString();
                    await Console.Error.WriteLineAsync($"frame {sequence} {deviceId} {Convert.ToHexString(rgb)}");
                    if (options.Contains("--exit-on-frame", StringComparer.Ordinal)) { Environment.Exit(23); }
                    if (options.Contains("--hold-until-status", StringComparer.Ordinal))
                    {
                        await resume.Task.WaitAsync(cancellationToken);
                    }
                    await Task.Delay(ReadOption(options, "--frame-delay-ms", 0), cancellationToken);
                    result = new { outcomes = new[] { new { deviceId, outcome = options.Contains("--reject-frame") ? "rejected" : deviceId == "strip" || secondOnline ? "accepted" : "offline" } } };
                    break;
                case "driver/release" when driver is not null:
                    await Console.Error.WriteLineAsync("release");
                    await Task.Delay(ReadOption(options, "--release-delay-ms", 0), cancellationToken);
                    result = new
                    {
                        outcomes = parameters.GetProperty("deviceIds").EnumerateArray().Select(item => new
                        {
                            deviceId = item.GetString(),
                            outcome = options.Contains("--reject-release", StringComparer.Ordinal) ? "unavailable" : "released"
                        })
                    };
                    break;
                case Protocol.StatusGet:
                    if (options.Contains("--connect-second-on-status"))
                    {
                        secondOnline = true;
                        await WriteAsync(new { jsonrpc = "2.0", method = "driver/statusChanged", @params = new { } }, cancellationToken);
                    }
                    resume.TrySetResult();
                    if (exitOnStatus) Environment.Exit(23);
                    if (notifyDuringStatus) await WriteNotificationAsync(cancellationToken);
                    if (delayMilliseconds > 0) await Task.Delay(delayMilliseconds, cancellationToken);
                    result = new
                    {
                        availability = "available",
                        current = CurrentSelection()
                    };
                    break;
                case Protocol.CatalogList:
                    result = parameters.GetProperty("kind").GetString() switch
                    {
                        "effect" => new
                        {
                            support = "supported",
                            refreshedAt = DateTimeOffset.UnixEpoch,
                            items = new[]
                            {
                                new { resourceId = "fake-aurora", displayName = catalogName, available = true }
                            },
                            reason = (object?)null
                        },
                        "game" => new
                        {
                            support = "supported",
                            refreshedAt = DateTimeOffset.UnixEpoch,
                            items = new[]
                            {
                                new
                                {
                                    resourceId = "fake-game",
                                    displayName = "Fake Game",
                                    available = true,
                                    game = new { executables = new[] { "FakeGame.exe" } }
                                }
                            },
                            reason = (object?)null
                        },
                        _ => new
                        {
                            support = "unsupported",
                            refreshedAt = (DateTimeOffset?)null,
                            items = Array.Empty<object>(),
                            reason = (object)new
                            {
                                code = "capability-unsupported",
                                message = "The fake plugin does not provide layouts."
                            }
                        }
                    };
                    break;
                case Protocol.BindingApply:
                    currentEffect = CloneOptional(parameters, "effect");
                    currentLayout = CloneOptional(parameters, "layout");
                    for (var index = 0; index < notifyCount; index++)
                        await WriteNotificationAsync(cancellationToken);
                    await Console.Error.WriteLineAsync("Applied fake output.");
                    await Console.Error.FlushAsync(cancellationToken);
                    result = new { outcome = "applied", actual = CurrentSelection() };
                    break;
                case Protocol.BindingRelease:
                    currentEffect = null;
                    currentLayout = null;
                    result = new { outcome = "nothing-to-release" };
                    break;
                case Protocol.PluginDeactivate when deactivateSupport is "supported" or "unverified":
                    if (parameters.EnumerateObject().Any())
                    {
                        await WriteErrorAsync(id, -32602, "Expected empty parameters.", cancellationToken);
                        return;
                    }
                    await Task.Delay(ReadOption(options, "--deactivate-delay-ms", 0), cancellationToken);
                    var outcome = ReadStringOption(options, "--deactivate-outcome") ?? "deactivated";
                    result = ReadStringOption(options, "--deactivate-message") is { } message
                        ? new { outcome, reason = new { code = "fake", message } }
                        : new { outcome };
                    break;
                case Protocol.Shutdown:
                    result = new { };
                    break;
                default:
                    await WriteErrorAsync(id, -32601, $"Unknown method '{method}'.", cancellationToken);
                    return;
            }

            await WriteAsync(new { jsonrpc = "2.0", id, result }, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await WriteErrorAsync(id, -32800, "Request cancelled.", lifetime.Token);
        }
        catch (JsonException exception)
        {
            await WriteErrorAsync(id, -32602, exception.Message, lifetime.Token);
        }
    }

    object? CurrentSelection() => currentEffect is null && currentLayout is null
        ? null
        : new { effect = currentEffect, layout = currentLayout };

    static JsonElement? CloneOptional(JsonElement value, string name) =>
        value.TryGetProperty(name, out var property) && property.ValueKind != JsonValueKind.Null
            ? property.Clone()
            : null;

    Task WriteNotificationAsync(CancellationToken cancellationToken) => WriteAsync(new
    {
        jsonrpc = "2.0",
        method = Protocol.StatusChanged,
        @params = new { }
    }, cancellationToken);

    Task WriteErrorAsync(long? id, int code, string message, CancellationToken cancellationToken) =>
        WriteAsync(new { jsonrpc = "2.0", id, error = new { code, message } }, cancellationToken);

    async Task WriteAsync(object response, CancellationToken cancellationToken)
    {
        var json = JsonSerializer.Serialize(response, Protocol.JsonOptions);
        await writeGate.WaitAsync(cancellationToken);
        try
        {
            await Console.Out.WriteLineAsync(json.AsMemory(), cancellationToken);
            await Console.Out.FlushAsync(cancellationToken);
        }
        finally
        {
            writeGate.Release();
        }
    }
}

internal static class Protocol
{
    public static readonly string[] DriverCapabilities = ["driver.devices", "driver.frames", "driver.status"];
    public const string ContractVersion = "1.8";
    public const string Initialize = "initialize";
    public const string StatusGet = "status/get";
    public const string CatalogList = "catalog/list";
    public const string BindingApply = "binding/apply";
    public const string PluginDeactivate = "plugin/deactivate";
    public const string BindingRelease = "binding/release";
    public const string Shutdown = "shutdown";
    public const string StatusChanged = "status/changed";
    public const string Cancel = "$/cancel";

    public static JsonSerializerOptions JsonOptions { get; } = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
}
