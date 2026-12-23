using System.Text;
using System.Text.Json;
using FocusRgb.Contracts;

namespace FocusRgb.PluginSdk.Tests
{
    public sealed partial class PluginServerTests
    {
        private const string ListDevices = """{"jsonrpc":"2.0","id":2,"method":"driver/devices/list","params":{}}""";
        private const string Release = """{"jsonrpc":"2.0","id":4,"method":"driver/release","params":{"deviceIds":["a"]}}""";
        private const string Shutdown = """{"jsonrpc":"2.0","id":5,"method":"shutdown","params":{}}""";
        private const string CancelFrame = """{"jsonrpc":"2.0","method":"$/cancel","params":{"id":3}}""";

        private const string SecondDevice = """{"deviceId":"b","zones":[{"zoneId":"z","rgb":"AAAA"}]}""";

        private static string Frame(string rgb = "/wAA", long sequence = 1, string? extraDevice = null)
        {
            var device = $$$"""{"deviceId":"a","zones":[{"zoneId":"z","rgb":"{{{rgb}}}"}]}""";
            var devices = extraDevice is null ? device : device + "," + extraDevice;
            return FrameRequest($$"""{"sequence":{{sequence}},"devices":[{{devices}}]}""");
        }

        private static string FrameRequest(string parameters) =>
            $$"""{"jsonrpc":"2.0","id":3,"method":"driver/frame","params":{{parameters}} }""";

        private static async Task<JsonElement[]> RunDriverAsync(IFocusRgbPlugin plugin, params string[] requests)
        {
            using var input = new StringReader(string.Join("\r\n", requests));
            using var output = new StringWriter();
            await PluginServer.RunAsync(plugin, input, output, TextWriter.Null, TestContext.Current.CancellationToken)
                .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            return output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(line => JsonSerializer.Deserialize<JsonElement>(line)).ToArray();
        }

        private static int Error(JsonElement reply) => reply.GetProperty("error").GetProperty("code").GetInt32();

        private static string? Outcome(JsonElement reply, int index = 0) =>
            reply.GetProperty("result").GetProperty("outcomes")[index].GetProperty("outcome").GetString();

        [Theory]
        [InlineData("1.5", "1.5")]
        [InlineData("1.6", "1.5")]
        [InlineData("1.6", "1.6")]
        [InlineData("1.7", "1.5")]
        [InlineData("1.7", "1.6")]
        [InlineData("1.7", "1.7")]
        [InlineData("1.8", "1.7")]
        [InlineData("1.8", "1.8")]
        public async Task RunAsync_DispatchesDriverLifecycle_WhenNegotiated(string host, string version)
        {
            var plugin = new DriverPlugin { Notify = true, Version = version };
            var replies = await RunDriverAsync(plugin, InitializeRequest(host), ListDevices, Frame(), Release, Shutdown);

            Assert.Equal(version, replies[0].GetProperty("result").GetProperty("contractVersion").GetString());
            Assert.Equal("driver/statusChanged", replies[1].GetProperty("method").GetString());
            Assert.Empty(replies[1].GetProperty("params").EnumerateObject());
            Assert.Equal("mac:001122aabbcc", replies[2].GetProperty("result").GetProperty("devices")[0]
                .GetProperty("physicalId").GetString());
            Assert.False(replies[2].GetProperty("result").GetProperty("devices")[0]
                .GetProperty("zones")[0].TryGetProperty("leds", out _));
            Assert.Equal("accepted", Outcome(replies[3]));
            Assert.Equal("/wAA", Assert.Single(Assert.Single(plugin.LastFrame!.Devices).Zones).Rgb);
            Assert.Equal("released", Outcome(replies[4]));
            Assert.Equal(["frame", "release", "shutdown"], plugin.Events);
        }

        [Theory]
        [InlineData("1.5", "1.6")]
        [InlineData("1.7", "1.8")]
        public async Task RunAsync_RejectsDriver_WhenVersionExceedsOffer(string host, string version)
        {
            var plugin = new DriverPlugin { Version = version };
            Assert.Equal(-32603, Error(Assert.Single(await RunDriverAsync(plugin, InitializeRequest(host)))));
        }

        [Theory]
        [InlineData("1.6")]
        [InlineData("1.7")]
        [InlineData("1.8")]
        public async Task RunAsync_PreservesLedOrder_WhenGeometryIsNegotiated(string version)
        {
            var label = string.Concat(Enumerable.Repeat("\U0001F600", 128));
            var plugin = new DriverPlugin
            {
                Version = version, LedCount = 2,
                Leds = [new("z._:-", 1, 0, label), new("a", 0, 0.5)]
            };
            var replies = await RunDriverAsync(plugin, InitializeRequest(version), ListDevices, Frame(), Frame("AAAA/wAA", 2));
            var leds = replies[1].GetProperty("result").GetProperty("devices")[0].GetProperty("zones")[0].GetProperty("leds");
            Assert.Equal(plugin.Leds, leds.Deserialize<DriverLed[]>(PluginJson.Options));
            Assert.False(leds[1].TryGetProperty("label", out _));
            Assert.Equal("rejected", Outcome(replies[2]));
            Assert.Equal("accepted", Outcome(replies[3]));
            Assert.Single(plugin.Events);
        }

        [Fact]
        public async Task RunAsync_RejectsInventoryAndFrame_WhenGeometryIsInvalidOrUnavailable()
        {
            DriverLed led = new("a", 0, 1);
            DriverLed[][] invalid =
            [
                [], [null!], [led with { Id = "" }], [led with { Id = "a b" }],
                [led with { Id = new string('a', 65) }], [led with { Label = new string('a', 129) }],
                [led with { X = -0.1 }], [led with { Y = 1.1 }],
                [led with { X = double.NaN }], [led with { Y = double.PositiveInfinity }]
            ];
            foreach (var leds in invalid)
            {
                await AssertRejectedAsync(new DriverPlugin { Version = "1.6", Leds = leds });
            }
            await AssertRejectedAsync(new DriverPlugin { Version = "1.6", LedCount = 2, Leds = [led, led] });
            await AssertRejectedAsync(new DriverPlugin { Version = "1.5", Leds = [led] });
        }

        [Fact]
        public async Task RunAsync_RejectsInventoryAndFrame_WhenGeometryExceedsTransportLimit()
        {
            var label = new string('a', 128);
            var leds = Enumerable.Range(0, 8192).Select(i => new DriverLed($"k{i}", 0, 0, label)).ToArray();
            await AssertRejectedAsync(new DriverPlugin { Version = "1.6", LedCount = leds.Length, Leds = leds });
        }

        private static async Task AssertRejectedAsync(DriverPlugin plugin)
        {
            var replies = await RunDriverAsync(plugin, InitializeRequest("1.6"), ListDevices,
                Frame(new string('A', plugin.LedCount * 4)));
            Assert.Equal(-32603, Error(replies[1]));
            Assert.Equal("rejected", Outcome(replies[2]));
            Assert.Null(plugin.LastFrame);
        }

        [Fact]
        public async Task RunAsync_BlocksDriverCalls_WhenCapabilitiesAreMissingOrIncompatible()
        {
            var plugin = new DriverPlugin { DevicesSupport = "unsupported" };
            var replies = await RunDriverAsync(plugin, ListDevices, InitializeRequest("1.5"), Frame(), Release);
            Assert.Equal([-32601, -32603, -32601, -32601], replies.Select(Error));
            Assert.Equal(-32603, Error(Assert.Single(await RunDriverAsync(new DriverPlugin(), InitializeRequest("1.4")))));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                plugin.Host.NotifyDriverStatusChangedAsync(TestContext.Current.CancellationToken));
        }

        [Fact]
        public async Task RunAsync_RejectsHandshake_WhenDriverCapabilityIsDuplicated()
        {
            var plugin = new DriverPlugin { StatusId = "driver.devices" };
            Assert.Equal(-32603, Error(Assert.Single(await RunDriverAsync(plugin, InitializeRequest("1.5")))));
        }

        [Theory]
        [InlineData("")]
        [InlineData("!!!!")]
        [InlineData("AA==")]
        [InlineData("AAAA ")]
        [InlineData("AA A")]
        [InlineData("AAA")]
        public async Task RunAsync_SkipsWrite_WhenBufferIsNotRgb24(string rgb)
        {
            var plugin = new DriverPlugin();
            var replies = await RunDriverAsync(plugin, InitializeRequest("1.5"), ListDevices, Frame(rgb));
            Assert.Equal(-32602, Error(replies[^1]));
            Assert.Null(plugin.LastFrame);
        }

        [Fact]
        public async Task RunAsync_RejectsMalformedRequests_WhenTargetsOrFieldsAreInvalid()
        {
            var plugin = new DriverPlugin();
            var replies = await RunDriverAsync(plugin, InitializeRequest("1.5"), ListDevices,
                ListDevices.Replace("{}", "null", StringComparison.Ordinal),
                Frame().Replace("\"params\":", "\"params\":{},\"params\":", StringComparison.Ordinal),
                Frame(sequence: 0), Frame(sequence: 9_007_199_254_740_992),
                FrameRequest($$"""{"sequence":"1","devices":[{{SecondDevice}}]}"""),
                FrameRequest($$"""{"sequence":1,"sequence":2,"devices":[{{SecondDevice}}]}"""),
                FrameRequest($$"""{"sequence":1,"extra":0,"devices":[{{SecondDevice}}]}"""),
                FrameRequest("""{"sequence":1,"devices":[{"deviceId":"a","zones":[{"zoneId":"z","rgb":"AAAA"},{"zoneId":"z","rgb":"AAAA"}]}]}"""),
                FrameRequest($$"""{"sequence":1,"devices":[{{SecondDevice}},{{SecondDevice}}]}"""),
                Release.Replace("""["a"]""", """["a","a"]""", StringComparison.Ordinal),
                Release.Replace("""["a"]""", """["a b"]""", StringComparison.Ordinal));
            Assert.All(replies.Skip(2), reply => Assert.Equal(-32602, Error(reply)));
            Assert.Empty(plugin.Events);
        }

        [Fact]
        public async Task RunAsync_EnforcesAggregateAndSequence_WhenFrameReachesLimit()
        {
            var plugin = new DriverPlugin { LedCount = 65_536 };
            var maximum = Frame(new string('A', 262_144), 9_007_199_254_740_991);
            var replies = await RunDriverAsync(plugin, InitializeRequest("1.5"), ListDevices,
                Frame(new string('A', 262_148)),
                Frame(new string('A', 262_144), extraDevice: SecondDevice),
                maximum, maximum, Frame());
            Assert.Equal(-32602, Error(replies[2]));
            Assert.Equal(-32602, Error(replies[3]));
            Assert.Equal("accepted", Outcome(replies[4]));
            Assert.Equal(-32602, Error(replies[5]));
            Assert.Equal(-32602, Error(replies[6]));
            Assert.Single(plugin.Events);
        }

        [Fact]
        public async Task RunAsync_IsolatesDevices_WhenInventoryDoesNotMatch()
        {
            var plugin = new DriverPlugin();
            var mixed = Frame(extraDevice: SecondDevice);
            var replies = await RunDriverAsync(plugin, InitializeRequest("1.5"), ListDevices, mixed, Frame("AAAAAAAA", 2));
            Assert.Equal("accepted", Outcome(replies[2]));
            Assert.Equal("rejected", Outcome(replies[2], 1));
            Assert.Equal("rejected", Outcome(replies[3]));
            Assert.Equal("a", Assert.Single(plugin.LastFrame!.Devices).DeviceId);
            Assert.Single(plugin.Events);
        }

        [Fact]
        public async Task RunAsync_CountsUtf8Bytes_WhenEnvelopeReachesLineLimit()
        {
            var frame = Frame().Replace("driver/frame", "driver/fram\u00e9", StringComparison.Ordinal);
            frame = frame.PadRight(1024 * 1024 - (Encoding.UTF8.GetByteCount(frame) - frame.Length));
            var exact = Frame().PadRight(1024 * 1024);
            var replies = await RunDriverAsync(new DriverPlugin(), InitializeRequest("1.5"), ListDevices,
                frame + " ", Frame().PadRight(2 * 1024 * 1024), exact);
            Assert.Equal(-32602, Error(replies[2]));
            Assert.Equal(-32602, Error(replies[3]));
            Assert.Equal(3, replies[3].GetProperty("id").GetInt32());
            Assert.Equal("accepted", Outcome(replies[4]));
        }

        [Fact]
        public async Task RunAsync_RejectsPluginErrors_WhenInventoryOrOutcomesAreInvalid()
        {
            var inventory = await RunDriverAsync(new DriverPlugin { LedCount = 65_537 }, InitializeRequest("1.5"), ListDevices);
            Assert.Equal(-32603, Error(inventory[^1]));
            var replies = await RunDriverAsync(new DriverPlugin { BadResults = true },
                InitializeRequest("1.5"), ListDevices, Frame(), Release);
            Assert.Equal(-32603, Error(replies[2]));
            Assert.Equal(-32603, Error(replies[3]));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task RunAsync_DrainsFrameBeforeShutdown_WhenWriteIsPending(bool explicitCancel)
        {
            var plugin = new DriverPlugin { Block = true };
            string[] tail = explicitCancel ? [Release, CancelFrame, Shutdown] : [Shutdown];
            var replies = await RunDriverAsync(plugin, [InitializeRequest("1.5"), ListDevices, Frame(), .. tail]);
            Assert.Equal(-32800, Error(replies.Single(r => r.GetProperty("id").GetInt32() == 3)));
            Assert.Equal("cancelled", plugin.Events[1]);
            Assert.Equal("shutdown", plugin.Events[^1]);
        }

        private sealed class DriverPlugin : StubPlugin, IFocusRgbPlugin
        {
            public IPluginHost Host { get; private set; } = null!;
            public string StatusId { get; init; } = "driver.status";
            public bool Notify { get; init; }
            public bool Block { get; init; }
            public bool BadResults { get; init; }
            public string Version { get; init; } = "1.5";
            public IReadOnlyList<DriverLed>? Leds { get; init; }
            public int LedCount { get; init; } = 1;
            public string DevicesSupport { get; init; } = "unverified";
            public List<string> Events { get; } = [];
            public DriverFrameParameters? LastFrame { get; private set; }

            public void Connect(IPluginHost host) => Host = host;

            public override Task<InitializeResult> InitializeAsync(InitializeParameters parameters, CancellationToken cancellationToken) =>
                Task.FromResult(new InitializeResult
                {
                    PluginId = "test-driver", PluginVersion = "1.0.0", ContractVersion = Version,
                    Capabilities =
                    [
                        new() { Id = "driver.devices", Support = DevicesSupport },
                        new() { Id = "driver.frames", Support = "supported" },
                        new() { Id = StatusId, Support = "supported" }
                    ]
                });

            public async Task<DriverDevicesListResult> ListDriverDevicesAsync(CancellationToken cancellationToken)
            {
                if (Notify)
                {
                    await Host.NotifyDriverStatusChangedAsync(cancellationToken);
                }
                return new DriverDevicesListResult
                {
                    Devices = [new DriverDevice
                    {
                        DeviceId = "a", DisplayName = "Desk", PhysicalId = "mac:001122aabbcc", Online = true,
                        Zones = [new DriverZone { ZoneId = "z", LedCount = LedCount, Leds = Leds }]
                    }]
                };
            }

            public async Task<DriverFrameResult> WriteDriverFrameAsync(DriverFrameParameters parameters, CancellationToken cancellationToken)
            {
                LastFrame = parameters;
                Events.Add("frame");
                if (Block)
                {
                    try
                    {
                        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                    }
                    finally
                    {
                        Events.Add("cancelled");
                    }
                }
                return new DriverFrameResult
                {
                    Outcomes = [new DriverFrameOutcome { DeviceId = BadResults ? "b" : "a", Outcome = "accepted" }]
                };
            }

            public Task<DriverReleaseResult> ReleaseDriverAsync(DriverReleaseParameters parameters, CancellationToken cancellationToken)
            {
                Events.Add("release");
                return Task.FromResult(new DriverReleaseResult
                {
                    Outcomes = [new DriverReleaseOutcome { DeviceId = parameters.DeviceIds[0], Outcome = BadResults ? "accepted" : "released" }]
                });
            }

            public new Task ShutdownAsync(CancellationToken cancellationToken)
            {
                Events.Add("shutdown");
                return Task.CompletedTask;
            }
        }
    }
}
