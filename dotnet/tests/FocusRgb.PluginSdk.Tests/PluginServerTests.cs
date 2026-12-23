using System.Text;
using System.Text.Json;
using FocusRgb.Contracts;
using FocusRgb.PluginSdk;

namespace FocusRgb.PluginSdk.Tests
{
    public sealed partial class PluginServerTests
    {
        [Theory]
        [InlineData("{\"jsonrpc\":2,\"id\":1,\"method\":\"status/get\",\"params\":{}}")]
        [InlineData("{\"jsonrpc\":\"2.0\",\"id\":\"a\",\"method\":\"status/get\",\"params\":{}}")]
        [InlineData("[]")]
        public async Task RunAsync_ReturnsInvalidRequestWithNullId_WhenFieldsHaveWrongTypes(string request)
        {
            using var input = new StringReader(request);
            using var output = new StringWriter();

            await PluginServer.RunAsync(
                new StubPlugin(), input, output, TextWriter.Null, TestContext.Current.CancellationToken);

            using var response = JsonDocument.Parse(output.ToString());
            Assert.Equal(JsonValueKind.Null, response.RootElement.GetProperty("id").ValueKind);
            Assert.Equal(-32600, response.RootElement.GetProperty("error").GetProperty("code").GetInt32());
        }

        [Fact]
        public async Task RunAsync_ReturnsParseErrorWithNullId_WhenJsonIsMalformed()
        {
            using var output = new StringWriter();

            await PluginServer.RunAsync(
                new StubPlugin(), new StringReader("{"), output, TextWriter.Null,
                TestContext.Current.CancellationToken);

            using var response = JsonDocument.Parse(output.ToString());
            Assert.Equal(JsonValueKind.Null, response.RootElement.GetProperty("id").ValueKind);
            Assert.Equal(-32700, response.RootElement.GetProperty("error").GetProperty("code").GetInt32());
        }

        [Theory]
        [InlineData("status/get")]
        [InlineData("plugin/deactivate")]
        public async Task RunAsync_ReturnsCancelledError_WhenLiveRequestIsCancelled(string method)
        {
            var responseStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var flushFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var input = new CancelRaceReader(Task.CompletedTask, flushFinished.Task, method);
            using var output = new CompletionRaceWriter(responseStarted, flushFinished);

            await PluginServer.RunAsync(
                new CancellablePlugin(), input, output, TextWriter.Null,
                TestContext.Current.CancellationToken);

            using var response = JsonDocument.Parse(Assert.Single(output.Lines));
            Assert.Equal(-32800, response.RootElement.GetProperty("error").GetProperty("code").GetInt32());
        }

        [Fact]
        public async Task RunAsync_WritesOneResponse_WhenCancellationRacesCompletedRequest()
        {
            var responseStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var flushFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var input = new CancelRaceReader(responseStarted.Task, flushFinished.Task);
            using var output = new CompletionRaceWriter(responseStarted, flushFinished);

            await PluginServer.RunAsync(
                new CompletingPlugin(), input, output, TextWriter.Null,
                TestContext.Current.CancellationToken);

            var line = Assert.Single(output.Lines);
            using var response = JsonDocument.Parse(line);
            Assert.True(response.RootElement.TryGetProperty("result", out _));
        }

        private static string InitializeRequest(string version, string[]? selectedDeviceIds = null) => JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0", id = 1, method = "initialize",
            @params = new { contractVersion = version, host = new { name = "test", version = "1.0.0" }, selectedDeviceIds }
        }, PluginJson.Options);

        [Theory]
        [InlineData("1.3", "1.4", -32602)]
        [InlineData("1.4", "1.3", -32603)]
        [InlineData("2.0", "1.4", -32602)]
        public async Task RunAsync_RejectsInitialization_WhenVersionIsUnsupported(
            string hostVersion, string pluginVersion, int error)
        {
            using var input = new StringReader(InitializeRequest(hostVersion));
            using var output = new StringWriter();
            await PluginServer.RunAsync(new InitializingPlugin(pluginVersion), input, output,
                TextWriter.Null, TestContext.Current.CancellationToken);

            using var response = JsonDocument.Parse(output.ToString());
            Assert.Equal(error, response.RootElement.GetProperty("error").GetProperty("code").GetInt32());
        }

        [Theory]
        [InlineData("1.0", "1.0")]
        [InlineData("1.1", "1.1")]
        [InlineData("1.2", "1.2")]
        [InlineData("1.4", "1.2")]
        [InlineData("1.4", "1.4")]
        [InlineData("1.5", "1.4")]
        [InlineData("1.5", "1.5")]
        [InlineData("1.6", "1.6")]
        [InlineData("1.7", "1.7")]
        [InlineData("1.8", "1.7")]
        [InlineData("1.8", "1.8")]
        public async Task RunAsync_AddsSdkIdentity_WhenVersionsAreSupported(string hostVersion, string pluginVersion)
        {
            var plugin = new InitializingPlugin(pluginVersion);
            using var input = new StringReader(InitializeRequest(hostVersion));
            using var output = new StringWriter();

            await PluginServer.RunAsync(
                plugin, input, output, TextWriter.Null, TestContext.Current.CancellationToken);

            using var response = JsonDocument.Parse(output.ToString());
            var actual = response.RootElement.GetProperty("result");
            var expected = JsonSerializer.SerializeToElement(plugin.Result, PluginJson.Options);
            var defaults = new InitializeResult
            {
                PluginId = null!,
                PluginVersion = null!,
                ContractVersion = null!
            };

            foreach (var property in typeof(InitializeResult).GetProperties()
                         .Where(property => property.Name != nameof(InitializeResult.Sdk)))
            {
                var jsonName = JsonNamingPolicy.CamelCase.ConvertName(property.Name);
                var expectedValue = expected.GetProperty(jsonName).GetRawText();
                var defaultValue = JsonSerializer.Serialize(
                    property.GetValue(defaults), property.PropertyType, PluginJson.Options);
                Assert.NotEqual(defaultValue, expectedValue);
                Assert.Equal(expectedValue, actual.GetProperty(jsonName).GetRawText());
            }

            Assert.Null(plugin.SelectedDeviceIds);
            var sdk = actual.GetProperty("sdk");
            Assert.Equal("FocusRgb.PluginSdk", sdk.GetProperty("name").GetString());
            Assert.Equal("dotnet", sdk.GetProperty("language").GetString());
            Assert.Equal("1.8.0", sdk.GetProperty("version").GetString());
        }

        [Fact]
        public async Task RunAsync_ForwardsSelectedDeviceIds_WhenHostSelectsModels()
        {
            var plugin = new InitializingPlugin("1.8");
            var reply = Assert.Single(await RunDriverAsync(plugin, InitializeRequest("1.8", ["board", "mouse"])));
            Assert.True(reply.TryGetProperty("result", out _));
            Assert.Equal(["board", "mouse"], plugin.SelectedDeviceIds);
        }

        [Fact]
        public async Task RunAsync_RoundTripsGameCatalogMetadata()
        {
            using var input = new StringReader(
                "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"catalog/list\",\"params\":{\"kind\":\"game\"}}");
            using var output = new StringWriter();

            await PluginServer.RunAsync(
                new GameCatalogPlugin(), input, output, TextWriter.Null,
                TestContext.Current.CancellationToken);

            using var response = JsonDocument.Parse(output.ToString());
            var result = response.RootElement.GetProperty("result");
            Assert.Equal("supported", result.GetProperty("support").GetString());
            var item = Assert.Single(result.GetProperty("items").EnumerateArray());
            Assert.Equal("example-game", item.GetProperty("resourceId").GetString());
            Assert.Equal("ExampleGame.exe", Assert.Single(
                item.GetProperty("game").GetProperty("executables").EnumerateArray()).GetString());
        }

        [Theory]
        [InlineData("deactivated")]
        [InlineData("still-running")]
        [InlineData("nothing-to-deactivate")]
        [InlineData("unavailable")]
        [InlineData(null)]
        public async Task RunAsync_KeepsServing_WhenDeactivationCompletes(string? outcome)
        {
            IFocusRgbPlugin plugin = outcome is null ? new CompletingPlugin() : new DeactivatingPlugin(outcome);
            using var input = new StringReader("""
                {"jsonrpc":"2.0","id":1,"method":"plugin/deactivate","params":{}}
                {"jsonrpc":"2.0","id":2,"method":"status/get","params":{}}
                """);
            using var output = new StringWriter();
            await PluginServer.RunAsync(plugin, input, output, TextWriter.Null, TestContext.Current.CancellationToken);

            var results = output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)
                .Select(line => JsonSerializer.Deserialize<JsonElement>(line))
                .ToDictionary(item => item.GetProperty("id").GetInt32(), item => item.GetProperty("result"));
            Assert.Equal("available", results[2].GetProperty("availability").GetString());
            Assert.Equal(outcome ?? "nothing-to-deactivate", results[1].GetProperty("outcome").GetString());
            if (outcome == "still-running")
            {
                var reason = results[1].GetProperty("reason");
                Assert.Equal("busy", reason.GetProperty("code").GetString());
                Assert.Equal("Still busy.", reason.GetProperty("message").GetString());
            }
            else
            {
                Assert.False(results[1].TryGetProperty("reason", out _));
            }
        }

        [Theory]
        [InlineData("""{"jsonrpc":"2.0","id":1,"method":"plugin/deactivate"}""", -32602)]
        [InlineData("""{"jsonrpc":"2.0","id":1,"method":"plugin/deactivate","params":{"x":1}}""", -32602)]
        [InlineData("""{"jsonrpc":"2.0","id":1,"method":"plugin/deactivate","params":{}}""", -32603)]
        public async Task RunAsync_ReturnsError_WhenDeactivationParametersOrOutcomeAreInvalid(string request, int code)
        {
            using var input = new StringReader(request);
            using var output = new StringWriter();
            await PluginServer.RunAsync(new DeactivatingPlugin("invalid"), input, output,
                TextWriter.Null, TestContext.Current.CancellationToken);

            using var response = JsonDocument.Parse(output.ToString());
            Assert.Equal(code, response.RootElement.GetProperty("error").GetProperty("code").GetInt32());
        }

        private sealed class DeactivatingPlugin(string outcome) : StubPlugin, IFocusRgbPlugin
        {
            public Task<PluginDeactivateResult> DeactivateAsync(CancellationToken cancellationToken) =>
                Task.FromResult(new PluginDeactivateResult
                {
                    Outcome = outcome,
                    Reason = outcome == "still-running" ? new PluginReason { Code = "busy", Message = "Still busy." } : null
                });

            public override Task<PluginStatusResult> GetStatusAsync(CancellationToken cancellationToken) =>
                Task.FromResult(new PluginStatusResult { Availability = "available" });
        }

        private class StubPlugin : IFocusRgbPlugin
        {
            public virtual Task<InitializeResult> InitializeAsync(
                InitializeParameters parameters,
                CancellationToken cancellationToken) => throw new NotSupportedException();

            public virtual Task<PluginStatusResult> GetStatusAsync(CancellationToken cancellationToken) =>
                throw new NotSupportedException();

            public virtual Task<PluginCatalogResult> ListCatalogAsync(
                CatalogListParameters parameters,
                CancellationToken cancellationToken) => throw new NotSupportedException();

            public Task<BindingApplyResult> ApplyBindingAsync(
                BindingApplyParameters parameters,
                CancellationToken cancellationToken) => throw new NotSupportedException();

            public Task<BindingReleaseResult> ReleaseBindingAsync(
                BindingReleaseParameters parameters,
                CancellationToken cancellationToken) => throw new NotSupportedException();

            public Task ShutdownAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
        }

        private sealed class CancellablePlugin : StubPlugin, IFocusRgbPlugin
        {
            public async Task<PluginDeactivateResult> DeactivateAsync(CancellationToken cancellationToken)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                throw new InvalidOperationException();
            }

            public override async Task<PluginStatusResult> GetStatusAsync(CancellationToken cancellationToken)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                throw new InvalidOperationException();
            }
        }

        private sealed class CompletingPlugin : StubPlugin
        {
            public override Task<PluginStatusResult> GetStatusAsync(CancellationToken cancellationToken) =>
                Task.FromResult(new PluginStatusResult { Availability = "available" });
        }

        private sealed class InitializingPlugin(string version = "1.2") : StubPlugin
        {
            public InitializeResult Result { get; } = new()
            {
                PluginId = "example-plugin",
                PluginVersion = "2.3.4",
                ContractVersion = version,
                Capabilities =
                [
                    new PluginCapability
                    {
                        Id = version == "1.4" ? "plugin.deactivate" : "example-capability",
                        Support = "supported"
                    }
                ]
            };

            public override Task<InitializeResult> InitializeAsync(
                InitializeParameters parameters,
                CancellationToken cancellationToken)
            {
                SelectedDeviceIds = parameters.SelectedDeviceIds;
                return Task.FromResult(Result);
            }

            public IReadOnlyList<string>? SelectedDeviceIds { get; private set; }
        }

        private sealed class GameCatalogPlugin : StubPlugin
        {
            public override Task<PluginCatalogResult> ListCatalogAsync(
                CatalogListParameters parameters,
                CancellationToken cancellationToken)
            {
                Assert.Equal("game", parameters.Kind);
                return Task.FromResult(new PluginCatalogResult
                {
                    Support = "supported",
                    Items =
                    [
                        new PluginCatalogItem
                        {
                            ResourceId = "example-game",
                            DisplayName = "Example Game",
                            Available = true,
                            Game = new PluginGameCatalogMetadata
                            {
                                Executables = ["ExampleGame.exe"]
                            }
                        }
                    ]
                });
            }
        }

        private sealed class CancelRaceReader(
            Task cancelAfter, Task finishAfter, string method = "status/get") : TextReader
        {
            private int _line;

            public override async ValueTask<int> ReadAsync(Memory<char> buffer, CancellationToken cancellationToken = default)
            {
                var line = await NextLineAsync(cancellationToken);
                if (line is null)
                {
                    return 0;
                }
                (line + "\n").AsMemory().CopyTo(buffer);
                return line.Length + 1;
            }

            private async ValueTask<string?> NextLineAsync(CancellationToken cancellationToken)
            {
                switch (_line++)
                {
                    case 0:
                        return $$$"""{"jsonrpc":"2.0","id":1,"method":"{{{method}}}","params":{}}""";
                    case 1:
                        await cancelAfter.WaitAsync(cancellationToken);
                        return "{\"jsonrpc\":\"2.0\",\"method\":\"$/cancel\",\"params\":{\"id\":1}}";
                    default:
                        await finishAfter.WaitAsync(cancellationToken);
                        return null;
                }
            }
        }

        private sealed class CompletionRaceWriter(
            TaskCompletionSource responseStarted,
            TaskCompletionSource flushFinished) : TextWriter
        {
            public override Encoding Encoding => Encoding.UTF8;
            public List<string> Lines { get; } = [];

            public override Task WriteLineAsync(
                ReadOnlyMemory<char> buffer,
                CancellationToken cancellationToken = default)
            {
                Lines.Add(buffer.ToString());
                responseStarted.TrySetResult();
                return Task.CompletedTask;
            }

            public override async Task FlushAsync(CancellationToken cancellationToken)
            {
                try
                {
                    await Task.Delay(50, cancellationToken);
                }
                finally
                {
                    flushFinished.TrySetResult();
                }
            }
        }
    }
}
