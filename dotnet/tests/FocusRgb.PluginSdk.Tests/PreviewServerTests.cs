using System.Text;
using System.Text.Json;
using FocusRgb.Contracts;

namespace FocusRgb.PluginSdk.Tests
{
    public sealed partial class PluginServerTests
    {
        private const string Inventory = """
            [{"driverId":"demo","displayName":"Demo","status":"running","devices":[
              {"deviceId":"demo/a","displayName":"A","online":true,"zones":[{"zoneId":"z","ledCount":1}]}
            ]}]
            """;

        private static string Part(string json, int index = 0, bool last = true) =>
            EncodedPart(Convert.ToBase64String(Encoding.UTF8.GetBytes(json)), index, last);

        private static string EncodedPart(string data, int index = 0, bool last = true) =>
            JsonSerializer.Serialize(new { jsonrpc = "2.0", method = "preview/inventory", @params = new { index, last, data } });

        private static string Mirror(string id = "demo/a", string rgb = "AQID") =>
            JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0", method = "preview/frame",
                @params = new { deviceId = id, zones = new[] { new { zoneId = "z", rgb } } }
            });

        private const string Clear = """{"jsonrpc":"2.0","method":"preview/frame","params":{"deviceId":"demo/a","zones":[]}}""";

        private static async Task<PreviewPlugin> PreviewAsync(params string[] notifications)
        {
            var plugin = new PreviewPlugin();
            var reply = Assert.Single(await RunDriverAsync(plugin, [InitializeRequest("1.7"), .. notifications]));
            Assert.True(reply.TryGetProperty("result", out _));
            return plugin;
        }

        [Theory]
        [InlineData("1.7", "1.8", "supported")]
        [InlineData("1.6", "1.7", "supported")]
        [InlineData("1.7", "1.6", "unsupported")]
        [InlineData("1.6", "1.6", "unverified")]
        [InlineData("1.7", "1.7", "unknown")]
        public async Task RunAsync_RejectsPreview_WhenNegotiationIsInvalid(string host, string version, string support)
        {
            var plugin = new PreviewPlugin(version, support);
            var reply = Assert.Single(await RunDriverAsync(plugin, InitializeRequest(host), Part(Inventory), Mirror()));
            Assert.Equal(-32603, Error(reply));
            Assert.Empty(plugin.Events);
        }

        [Theory]
        [InlineData("supported", true, "1.8", "1.8")]
        [InlineData("supported", true, "1.8", "1.7")]
        [InlineData("supported", true)]
        [InlineData("unverified", true)]
        [InlineData("unsupported", false)]
        [InlineData(null, false)]
        public async Task RunAsync_DispatchesOnlyNegotiatedNotifications_WhenPreviewIsOffered(
            string? support, bool enabled, string host = "1.7", string version = "1.7")
        {
            var plugin = new PreviewPlugin(version, support);
            var reply = Assert.Single(await RunDriverAsync(plugin, Part(Inventory), InitializeRequest(host),
                Mirror(), Part(Inventory), Mirror(), Clear));
            Assert.True(reply.TryGetProperty("result", out _));
            Assert.Equal(enabled ? ["running", "AQID", "clear"] : Array.Empty<string>(), plugin.Events);
        }

        [Fact]
        public async Task RunAsync_ReplacesAtomically_WhenPartsSplitUtf8AndFramesInterleave()
        {
            var bytes = Encoding.UTF8.GetBytes(Inventory.Replace("Demo", "D\u00e9mo").Replace("running", "blocked"));
            var split = Array.IndexOf(bytes, (byte)0xc3) + 1;
            var plugin = await PreviewAsync(Part(Inventory), Mirror(),
                EncodedPart(Convert.ToBase64String(bytes[..split]), 0, false), Clear, Mirror(),
                EncodedPart(Convert.ToBase64String(bytes[split..]), 1), Clear, Part("[]"), Mirror());
            Assert.Equal(["running", "AQID", "blocked", "clear", "empty"], plugin.Events);
        }

        [Fact]
        public async Task RunAsync_DiscardsPartialInventory_WhenGapResetInvalidPartOrDisconnectOccurs()
        {
            var start = Part("[", last: false);
            var end = Part("]", 1);
            var plugin = await PreviewAsync(Part(Inventory), start, Part("]", 2), end, Mirror(),
                start, EncodedPart("!!!!", 1), end, Clear, start, Part(Inventory), Mirror(), start);
            Assert.Equal(["running", "running", "AQID"], plugin.Events);
            Assert.Single(await RunDriverAsync(plugin, InitializeRequest("1.7"), end, Mirror()));
            Assert.Equal(3, plugin.Events.Count);
        }

        [Theory]
        [InlineData(0, true)]
        [InlineData(1, false)]
        public async Task RunAsync_EnforcesAggregateLimit_WhenPartsReachMaximumSize(int excess, bool accepted)
        {
            const int size = 768_000;
            const int limit = 16 * 1024 * 1024;
            var padding = Convert.ToBase64String(Encoding.UTF8.GetBytes(new string(' ', size)));
            var parts = Enumerable.Range(0, limit / size).Select(i => EncodedPart(padding, i, false));
            var plugin = await PreviewAsync([.. parts, Part("[]".PadLeft(limit % size + excess), limit / size), Part(Inventory)]);
            string[] expected = accepted ? ["empty", "running"] : ["running"];
            Assert.Equal(expected, plugin.Events);
        }

        [Fact]
        public async Task RunAsync_SuspendsFramesUntilRecovery_WhenReplacementIsInvalid()
        {
            string[] invalid =
            [
                Part("[]".PadLeft(800_000)), Part("[]".PadLeft(768_001)), EncodedPart("W10=    "), EncodedPart("W1=="), Part("["), Part("{}"),
                Part(Inventory.Replace("running", "disabled")), Part(Inventory.Replace("running", "unavailable")),
                Part(Inventory.Replace("demo/a", "a")), Part(Inventory.Replace("demo/a", "demo/a/b")),
                Part(Inventory.Replace("demo/a", "demo/")), Part(Inventory.Replace("demo/a", "/a")),
                Part(Inventory.Replace("true", "null")), Part(Inventory.Replace("true", "true,\"physicalId\":\"private\"")),
                Part(Inventory.Replace(":1}", ":65537}")), Part(Inventory.Replace(":1}", ":0}")),
                Part(Inventory.Replace(":1}", """:1,"leds":[{"id":"a","x":2,"y":0}]}""")),
                Part(Inventory.Replace(":1}", """:1,"leds":[{"id":"a","x":0}]}""")),
                Part(Inventory.Replace(":1}", """:2,"leds":[{"id":"a","x":0,"y":1}]}"""))
            ];
            foreach (var part in invalid)
            {
                var plugin = await PreviewAsync(Part(Inventory), part, Mirror(), Part(Inventory), Clear);
                Assert.Equal(["running", "running", "clear"], plugin.Events);
            }
        }

        [Fact]
        public async Task RunAsync_IgnoresInvalidFrames_WhenInventoryHasGeometry()
        {
            var geometry = Inventory.Replace(":1}", """:1,"leds":[{"id":"a","x":0,"y":1}]}""");
            var plugin = await PreviewAsync(Part(geometry), Mirror("demo/b"), Mirror("a"),
                Mirror(rgb: "AAAAAQID"), Mirror(rgb: "AQI="), Mirror(rgb: "!!!!"),
                Mirror().Replace("\"z\"", "\"missing\""), Clear.Replace("[]", "[null]"),
                Mirror(rgb: "AAAA"), Part(Inventory.Replace("true", "false")), Mirror(), Clear);
            Assert.Equal(["running", "AAAA", "running"], plugin.Events);
        }

        [Fact]
        public async Task RunAsync_EnforcesZoneAndLedLimits_WhenReplacingDevices()
        {
            static string Zones(int count, int leds) => JsonSerializer.Serialize(
                Enumerable.Range(0, count).Select(i => new { zoneId = $"z{i}", ledCount = leds }));

            const string original = """[{"zoneId":"z","ledCount":1}]""";
            var frame = Clear.Replace("[]", JsonSerializer.Serialize(Enumerable.Range(0, 64)
                .Select(i => new { zoneId = $"z{i}", rgb = "AQID" })));
            var plugin = await PreviewAsync(Part(Inventory.Replace(original, Zones(65, 1))),
                Part(Inventory.Replace(original, Zones(2, 32_769))),
                Part(Inventory.Replace(original, Zones(64, 1))), frame, frame.Replace("z63", "z0"),
                Part(Inventory.Replace(original, Zones(1, 65_536))), Clear);
            Assert.Equal(["running", "AQID", "running", "clear"], plugin.Events);
        }

        [Fact]
        public async Task RunAsync_ContinuesWithoutReplies_WhenPreviewCallbacksFail()
        {
            var plugin = new PreviewPlugin { FailFirst = true };
            Assert.Single(await RunDriverAsync(plugin, InitializeRequest("1.7"), Part(Inventory), Clear,
                Part(Inventory), Mirror(), Clear));
            Assert.Equal(["running", "running", "AQID", "clear"], plugin.Events);
        }

        private sealed class PreviewPlugin(string version = "1.7", string? support = "supported") : StubPlugin, IFocusRgbPlugin
        {
            public List<string> Events { get; } = [];
            public bool FailFirst { get; init; }

            public override Task<InitializeResult> InitializeAsync(InitializeParameters parameters, CancellationToken cancellationToken) =>
                Task.FromResult(new InitializeResult
                {
                    PluginId = "preview", PluginVersion = "0.1.0", ContractVersion = version,
                    Capabilities = support is null ? [] : [new PluginCapability { Id = PreviewCapabilities.Devices, Support = support }]
                });

            public Task OnPreviewInventoryAsync(IReadOnlyList<PreviewDriver> drivers, CancellationToken cancellationToken)
            {
                Events.Add(drivers.Count == 0 ? "empty" : drivers[0].Status);
                return FailFirst && Events.Count == 1 ? Task.FromException(new InvalidOperationException()) : Task.CompletedTask;
            }

            public Task OnPreviewFrameAsync(DriverFrameDevice frame, CancellationToken cancellationToken)
            {
                Events.Add(frame.Zones.Count == 0 ? "clear" : frame.Zones[0].Rgb);
                return FailFirst && Events.Count == 3 ? Task.FromException(new InvalidOperationException()) : Task.CompletedTask;
            }
        }
    }
}
