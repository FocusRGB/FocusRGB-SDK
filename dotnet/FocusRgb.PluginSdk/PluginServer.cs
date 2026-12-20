using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FocusRgb.Contracts;

namespace FocusRgb.PluginSdk
{
    /// <summary>Serves newline-delimited JSON-RPC while reserving stdout exclusively for protocol data.</summary>
    public static partial class PluginServer
    {
        private const int MaxLineBytes = 1024 * 1024;

        public static async Task RunAsync(
            IFocusRgbPlugin plugin,
            TextReader input,
            TextWriter output,
            TextWriter error,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(plugin);
            ArgumentNullException.ThrowIfNull(input);
            ArgumentNullException.ThrowIfNull(output);
            ArgumentNullException.ThrowIfNull(error);

            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var pending = new ConcurrentDictionary<long, CancellationTokenSource>();
            var tasks = new List<Task>();
            using var driver = new DriverSession(plugin);
            using var writeGate = new SemaphoreSlim(1, 1);
            using var errorGate = new SemaphoreSlim(1, 1);
            plugin.Connect(new PluginHost(driver, output, error, writeGate, errorGate));

            try
            {
                await foreach (var line in ReadLinesAsync(input, lifetime.Token).ConfigureAwait(false))
                {
                    if (Encoding.UTF8.GetByteCount(line) > MaxLineBytes)
                    {
                        var prefixId = ReadPrefixId(line, out var preview);
                        if (prefixId is null && preview is not null)
                        {
                            if (preview == PluginMethods.PreviewInventory)
                            {
                                driver.DiscardPreview();
                            }
                            continue;
                        }
                        await WriteErrorAsync(output, writeGate, prefixId, -32602,
                            "Message exceeds 1 MiB.", lifetime.Token).ConfigureAwait(false);
                        continue;
                    }

                    JsonDocument document;
                    try
                    {
                        document = JsonDocument.Parse(line);
                    }
                    catch (JsonException exception)
                    {
                        await WriteErrorAsync(output, writeGate, null, -32700, exception.Message, lifetime.Token)
                            .ConfigureAwait(false);
                        continue;
                    }

                    using (document)
                    {
                        var root = document.RootElement;
                        if (!TryReadMethod(root, out var method))
                        {
                            await WriteErrorAsync(output, writeGate, null, -32600,
                                "Invalid JSON-RPC request.", lifetime.Token).ConfigureAwait(false);
                            continue;
                        }

                        if (method == PluginMethods.Cancel)
                        {
                            if (TryReadCancelId(root, out var cancelledId)
                                && pending.TryRemove(cancelledId, out var cancelledRequest))
                            {
                                Cancel(cancelledRequest);
                            }
                            continue;
                        }

                        if (method is PluginMethods.PreviewInventory or PluginMethods.PreviewFrame
                            && !root.TryGetProperty("id", out _))
                        {
                            try
                            {
                                await driver.PreviewAsync(method, root, lifetime.Token).ConfigureAwait(false);
                            }
                            catch (Exception exception) when (!lifetime.IsCancellationRequested)
                            {
                                await WriteLogAsync(error, errorGate, exception.Message, lifetime.Token).ConfigureAwait(false);
                            }
                            continue;
                        }

                        if (!root.TryGetProperty("id", out var idValue)
                            || idValue.ValueKind != JsonValueKind.Number
                            || !idValue.TryGetInt64(out var id))
                        {
                            await WriteErrorAsync(output, writeGate, null, -32600,
                                "Invalid JSON-RPC request.", lifetime.Token).ConfigureAwait(false);
                            continue;
                        }

                        if (method is PluginMethods.DriverDevicesList or PluginMethods.DriverFrame or PluginMethods.DriverRelease
                            && (!root.TryGetProperty("params", out _) || root.EnumerateObject().Count() != 4))
                        {
                            await WriteErrorAsync(output, writeGate, id, -32602, "Invalid driver request.", lifetime.Token)
                                .ConfigureAwait(false);
                            continue;
                        }

                        tasks.RemoveAll(task => task.IsCompletedSuccessfully);
                        if (method == PluginMethods.Shutdown)
                        {
                            foreach (var request in pending.Values)
                            {
                                Cancel(request);
                            }
                            await Task.WhenAll(tasks).ConfigureAwait(false);
                        }

                        var parameters = root.TryGetProperty("params", out var value)
                            ? value.Clone()
                            : method == PluginMethods.PluginDeactivate
                                ? default
                                : JsonSerializer.SerializeToElement(new { }, PluginJson.Options);
                        var requestCancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                        pending[id] = requestCancellation;
                        var task = HandleRequestAsync(
                            plugin,
                            driver,
                            output,
                            error,
                            writeGate,
                            errorGate,
                            id,
                            method,
                            parameters,
                            requestCancellation.Token,
                            lifetime.Token);
                        tasks.Add(task);

                        if (method == PluginMethods.Shutdown)
                        {
                            await task.ConfigureAwait(false);
                            break;
                        }

                        _ = task.ContinueWith(
                            completed =>
                            {
                                pending.TryRemove(id, out _);
                                requestCancellation.Dispose();
                            },
                            CancellationToken.None,
                            TaskContinuationOptions.ExecuteSynchronously,
                            TaskScheduler.Default);
                    }
                }
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
            {
            }
            finally
            {
                lifetime.Cancel();
                try
                {
                    await Task.WhenAll(tasks).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
                foreach (var request in pending.ToArray())
                {
                    if (pending.TryRemove(request.Key, out var cancellation)) cancellation.Dispose();
                }
            }
        }

        private static async IAsyncEnumerable<string> ReadLinesAsync(
            TextReader input, [EnumeratorCancellation] CancellationToken token)
        {
            var buffer = new char[8192];
            var line = new StringBuilder();
            int read;
            while ((read = await input.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false)) > 0)
            {
                var start = 0;
                while (start < read)
                {
                    token.ThrowIfCancellationRequested();
                    var end = Array.IndexOf(buffer, '\n', start, read - start);
                    var length = (end < 0 ? read : end) - start;
                    // Retain a bounded prefix and drain excess through LF, including split CRLF.
                    line.Append(buffer, start, Math.Min(length, MaxLineBytes + 2 - line.Length));
                    if (end < 0)
                    {
                        break;
                    }
                    if (line.Length > 0 && line[^1] == '\r')
                    {
                        line.Length--;
                    }
                    yield return line.ToString();
                    line.Clear();
                    start = end + 1;
                }
            }
            if (line.Length > 0)
            {
                yield return line.ToString();
            }
        }

        private static long? ReadPrefixId(string line, out string? preview)
        {
            preview = null;
            var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(line), isFinalBlock: false, state: default);
            try
            {
                while (reader.Read())
                {
                    if (reader.CurrentDepth != 1 || reader.TokenType != JsonTokenType.PropertyName)
                    {
                        continue;
                    }
                    if (reader.ValueTextEquals("method"))
                    {
                        if (reader.Read() && reader.TokenType == JsonTokenType.String)
                        {
                            preview = reader.ValueTextEquals(PluginMethods.PreviewInventory) ? PluginMethods.PreviewInventory
                                : reader.ValueTextEquals(PluginMethods.PreviewFrame) ? PluginMethods.PreviewFrame : null;
                        }
                    }
                    else if (reader.ValueTextEquals("id") && reader.Read() && reader.TokenType == JsonTokenType.Number
                        && reader.TryGetInt64(out var id))
                    {
                        return id;
                    }
                }
            }
            catch (JsonException)
            {
                // A truncated or invalid envelope may have no readable request ID.
            }
            return null;
        }

        private static void Cancel(CancellationTokenSource request)
        {
            try
            {
                request.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Completion can race cancellation.
            }
        }

        private static async Task HandleRequestAsync(
            IFocusRgbPlugin plugin,
            DriverSession driver,
            TextWriter output,
            TextWriter error,
            SemaphoreSlim writeGate,
            SemaphoreSlim errorGate,
            long id,
            string method,
            JsonElement parameters,
            CancellationToken requestCancellationToken,
            CancellationToken responseCancellationToken)
        {
            try
            {
                object result = method switch
                {
                    PluginMethods.Initialize => await InitializeAsync(
                        plugin, driver, Deserialize<InitializeParameters>(parameters), requestCancellationToken)
                        .ConfigureAwait(false),
                    PluginMethods.StatusGet => await plugin.GetStatusAsync(requestCancellationToken).ConfigureAwait(false),
                    PluginMethods.CatalogList => await plugin.ListCatalogAsync(
                        Deserialize<CatalogListParameters>(parameters), requestCancellationToken).ConfigureAwait(false),
                    PluginMethods.BindingApply => await plugin.ApplyBindingAsync(
                        Deserialize<BindingApplyParameters>(parameters), requestCancellationToken).ConfigureAwait(false),
                    PluginMethods.BindingRelease => await plugin.ReleaseBindingAsync(
                        Deserialize<BindingReleaseParameters>(parameters), requestCancellationToken).ConfigureAwait(false),
                    PluginMethods.PluginDeactivate => await DeactivateAsync(
                        plugin, parameters, requestCancellationToken).ConfigureAwait(false),
                    PluginMethods.DriverDevicesList or PluginMethods.DriverFrame or PluginMethods.DriverRelease =>
                        await driver.DispatchAsync(method, parameters, requestCancellationToken).ConfigureAwait(false),
                    PluginMethods.Shutdown => await ShutdownAsync(plugin, requestCancellationToken).ConfigureAwait(false),
                    _ => throw new JsonRpcDispatchException(-32601, $"Unknown method '{method}'.")
                };
                var publish = result is DriverDevicesListResult inventory ? driver.PrepareInventory(inventory) : null;
                await WriteAsync(output, writeGate, new { jsonrpc = "2.0", id, result }, responseCancellationToken, publish)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (requestCancellationToken.IsCancellationRequested)
            {
                await WriteErrorAsync(
                    output, writeGate, id, -32800, "Request cancelled.", responseCancellationToken)
                    .ConfigureAwait(false);
            }
            catch (JsonException exception)
            {
                await WriteErrorAsync(output, writeGate, id, -32602, exception.Message, responseCancellationToken)
                    .ConfigureAwait(false);
            }
            catch (JsonRpcDispatchException exception)
            {
                await WriteErrorAsync(
                    output, writeGate, id, exception.Code, exception.Message, responseCancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                await WriteLogAsync(error, errorGate, exception.ToString(), CancellationToken.None)
                    .ConfigureAwait(false);
                await WriteErrorAsync(
                    output, writeGate, id, -32603, "Plugin request failed.", responseCancellationToken)
                    .ConfigureAwait(false);
            }
        }

        private static async Task<InitializeResult> InitializeAsync(
            IFocusRgbPlugin plugin,
            DriverSession driver,
            InitializeParameters parameters,
            CancellationToken cancellationToken)
        {
            if (!ContractVersion.IsSupported(parameters.ContractVersion))
            {
                throw new JsonRpcDispatchException(-32602, "Unsupported host contract version.");
            }

            var result = await plugin.InitializeAsync(parameters, cancellationToken).ConfigureAwait(false);
            if (!ContractVersion.IsSupported(result.ContractVersion))
            {
                throw new JsonRpcDispatchException(-32603, "Unsupported plugin contract version.");
            }

            driver.Configure(parameters.ContractVersion, result);
            var version = typeof(PluginServer).Assembly.GetName().Version
                ?? throw new InvalidOperationException("The SDK assembly version is unavailable.");
            return result with
            {
                Sdk = new PluginSdkInfo
                {
                    Name = "FocusRgb.PluginSdk",
                    Language = "dotnet",
                    Version = $"{version.Major}.{version.Minor}.{version.Build}"
                }
            };
        }

        private static async Task<PluginDeactivateResult> DeactivateAsync(
            IFocusRgbPlugin plugin, JsonElement parameters, CancellationToken cancellationToken)
        {
            if (parameters.ValueKind != JsonValueKind.Object || parameters.EnumerateObject().Any())
            {
                throw new JsonRpcDispatchException(-32602, "plugin/deactivate requires an empty object.");
            }

            var result = await plugin.DeactivateAsync(cancellationToken).ConfigureAwait(false);
            if (result.Outcome is not ("deactivated" or "still-running" or "nothing-to-deactivate" or "unavailable"))
            {
                throw new JsonRpcDispatchException(-32603, "Invalid deactivation outcome.");
            }

            return result;
        }

        private static async Task<object> ShutdownAsync(
            IFocusRgbPlugin plugin,
            CancellationToken cancellationToken)
        {
            await plugin.ShutdownAsync(cancellationToken).ConfigureAwait(false);
            return new { };
        }

        private static T Deserialize<T>(JsonElement parameters) =>
            parameters.Deserialize<T>(PluginJson.Options)
            ?? throw new JsonException("Request parameters are required.");

        private static bool TryReadMethod(JsonElement root, out string method)
        {
            method = string.Empty;
            return root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("jsonrpc", out var version)
                && version.ValueKind == JsonValueKind.String
                && version.GetString() == "2.0"
                && root.TryGetProperty("method", out var methodValue)
                && methodValue.ValueKind == JsonValueKind.String
                && (method = methodValue.GetString() ?? string.Empty).Length > 0;
        }

        private static bool TryReadCancelId(JsonElement root, out long id)
        {
            id = 0;
            return root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("params", out var parameters)
                && parameters.ValueKind == JsonValueKind.Object
                && parameters.TryGetProperty("id", out var idValue)
                && idValue.ValueKind == JsonValueKind.Number
                && idValue.TryGetInt64(out id);
        }

        private static async Task WriteErrorAsync(
            TextWriter output,
            SemaphoreSlim writeGate,
            long? id,
            int code,
            string message,
            CancellationToken cancellationToken) =>
            await WriteAsync(output, writeGate, new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id,
                ["error"] = new JsonObject { ["code"] = code, ["message"] = message.Length > 4096 ? "Invalid request." : message }
            }, cancellationToken).ConfigureAwait(false);

        private static async Task WriteAsync(
            TextWriter output,
            SemaphoreSlim writeGate,
            object response,
            CancellationToken cancellationToken,
            Action? beforeWrite = null)
        {
            var json = JsonSerializer.Serialize(response, PluginJson.Options);
            if (Encoding.UTF8.GetByteCount(json) > MaxLineBytes)
            {
                throw new JsonRpcDispatchException(-32603, "Response exceeds 1 MiB.");
            }
            await writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                beforeWrite?.Invoke();
                await output.WriteLineAsync(json.AsMemory(), cancellationToken).ConfigureAwait(false);
                await output.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                writeGate.Release();
            }
        }

        private static async Task WriteLogAsync(
            TextWriter error,
            SemaphoreSlim errorGate,
            string message,
            CancellationToken cancellationToken)
        {
            await errorGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await error.WriteLineAsync(message.AsMemory(), cancellationToken).ConfigureAwait(false);
                await error.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                errorGate.Release();
            }
        }

        private sealed class JsonRpcDispatchException(int code, string message) : Exception(message)
        {
            public int Code { get; } = code;
        }

        private sealed class PluginHost(
            DriverSession driver,
            TextWriter output,
            TextWriter error,
            SemaphoreSlim writeGate,
            SemaphoreSlim errorGate) : IPluginHost
        {
            public Task NotifyStatusChangedAsync(CancellationToken cancellationToken = default) =>
                NotifyAsync(PluginMethods.StatusChanged, cancellationToken);

            public Task NotifyDriverStatusChangedAsync(CancellationToken cancellationToken = default)
            {
                if (!driver.StatusEnabled)
                {
                    throw new InvalidOperationException("driver.status was not negotiated.");
                }

                return NotifyAsync(PluginMethods.DriverStatusChanged, cancellationToken);
            }

            private Task NotifyAsync(string method, CancellationToken cancellationToken) =>
                WriteAsync(output, writeGate, new
                {
                    jsonrpc = "2.0",
                    method,
                    @params = new { }
                }, cancellationToken);

            public async Task LogAsync(string message, CancellationToken cancellationToken = default)
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(message);
                await WriteLogAsync(error, errorGate, message, cancellationToken).ConfigureAwait(false);
            }
        }
    }
}
