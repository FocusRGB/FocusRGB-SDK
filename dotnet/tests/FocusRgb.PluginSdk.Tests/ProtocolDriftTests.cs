using System.Reflection;
using System.Text.Json;
using FocusRgb.Contracts;

namespace FocusRgb.PluginSdk.Tests
{
    public sealed class ProtocolDriftTests
    {
        [Fact]
        public void ContractVersion_MatchesPinnedProtocol() => Assert.Equal("1.8", ContractVersion.Current);

        [Fact]
        public void ProtocolSchema_UsesPinnedReleaseId()
        {
            using var schema = ReadSchema("plugin-protocol.schema.json");

            Assert.Equal(
                "https://raw.githubusercontent.com/FocusRGB/FocusRGB/spec-v1.8.0/sdk/spec/plugin-protocol.schema.json",
                schema.RootElement.GetProperty("$id").GetString());
        }

        [Fact]
        public void ManifestSchema_UsesPinnedReleaseId()
        {
            using var schema = ReadSchema("plugin-manifest.schema.json");

            Assert.Equal(
                "https://raw.githubusercontent.com/FocusRGB/FocusRGB/spec-v1.8.0/sdk/spec/plugin-manifest.schema.json",
                schema.RootElement.GetProperty("$id").GetString());
        }

        [Fact]
        public void ProtocolSchema_MethodsMatchContractConstants()
        {
            using var schema = ReadSchema("plugin-protocol.schema.json");
            var definitions = schema.RootElement.GetProperty("$defs");
            var schemaMethods = definitions.GetProperty("request").GetProperty("properties")
                .GetProperty("method").GetProperty("enum").EnumerateArray()
                .Concat(definitions.GetProperty("notification").GetProperty("properties")
                    .GetProperty("method").GetProperty("enum").EnumerateArray())
                .Select(value => value.GetString()!)
                .ToHashSet(StringComparer.Ordinal);
            var contractMethods = typeof(PluginMethods).GetFields(BindingFlags.Public | BindingFlags.Static)
                .Select(field => (string)field.GetRawConstantValue()!)
                .ToHashSet(StringComparer.Ordinal);

            Assert.True(contractMethods.SetEquals(schemaMethods));
        }

        [Fact]
        public void ContractVersion_MatchesAllowedVersions_WhenReadingPinnedSchemas()
        {
            using var protocol = ReadSchema("plugin-protocol.schema.json");
            using var manifest = ReadSchema("plugin-manifest.schema.json");
            var definitions = protocol.RootElement.GetProperty("$defs");
            foreach (var shape in new[] { manifest.RootElement, definitions.GetProperty("initializeParameters"),
                         definitions.GetProperty("initializeResult") })
            {
                var versions = shape.GetProperty("properties").GetProperty("contractVersion").GetProperty("enum")
                    .EnumerateArray().Select(value => value.GetString()!).ToArray();
                Assert.Equal(["1.0", "1.1", "1.2", "1.4", "1.5", "1.6", "1.7", "1.8"], versions);
                Assert.All(versions, version => Assert.True(ContractVersion.IsSupported(version)));
            }
        }

        [Fact]
        public void DriverCapabilities_MatchSchema_WhenReadingPinnedProtocol()
        {
            using var schema = ReadSchema("plugin-protocol.schema.json");
            var ids = schema.RootElement.GetProperty("$defs").GetProperty("driverCapability")
                .GetProperty("properties").GetProperty("id").GetProperty("enum").EnumerateArray()
                .Select(id => id.GetString());
            Assert.Equal([DriverCapabilities.Devices, DriverCapabilities.Frames, DriverCapabilities.Status], ids);
        }

        [Fact]
        public void PreviewCapabilities_MatchSchema_WhenReadingPinnedProtocol()
        {
            using var schema = ReadSchema("plugin-protocol.schema.json");
            var capability = schema.RootElement.GetProperty("$defs").GetProperty("pluginCapability");
            Assert.Equal(PreviewCapabilities.Devices, capability.GetProperty("if").GetProperty("anyOf")[1]
                .GetProperty("properties").GetProperty("id").GetProperty("const").GetString());
            Assert.Equal(["supported", "unverified", "unsupported"], capability.GetProperty("then")
                .GetProperty("properties").GetProperty("support").GetProperty("enum").EnumerateArray()
                .Select(value => value.GetString()));
        }

        public static TheoryData<Type, string> ProtocolShapes() => new()
        {
            { typeof(PluginHostInfo), "pluginHostInfo" },
            { typeof(InitializeParameters), "initializeParameters" },
            { typeof(InitializeResult), "initializeResult" },
            { typeof(PluginSdkInfo), "pluginSdkInfo" },
            { typeof(PluginCapability), "pluginCapability" },
            { typeof(PluginReason), "pluginReason" },
            { typeof(PluginStatusResult), "pluginStatusResult" },
            { typeof(PluginSelection), "pluginSelection" },
            { typeof(PluginResourceReference), "pluginResourceReference" },
            { typeof(CatalogListParameters), "catalogListParameters" },
            { typeof(PluginCatalogResult), "pluginCatalogResult" },
            { typeof(PluginCatalogItem), "pluginCatalogItem" },
            { typeof(PluginGameCatalogMetadata), "pluginGameCatalogMetadata" },
            { typeof(PluginDeviceScope), "pluginDeviceScope" },
            { typeof(BindingApplyParameters), "bindingApplyParameters" },
            { typeof(BindingApplyResult), "bindingApplyResult" },
            { typeof(BindingReleaseParameters), "bindingReleaseParameters" },
            { typeof(BindingReleaseResult), "bindingReleaseResult" },
            { typeof(PluginDeactivateResult), "pluginDeactivateResult" },
            { typeof(DriverDevicesListResult), "driverDevicesListResult" },
            { typeof(PreviewInventoryPart), "previewInventoryPart" },
            { typeof(PreviewDriver), "previewDriver" },
            { typeof(PreviewDevice), "previewDevice" },
            { typeof(DriverFrameDevice), "previewFrame" },
            { typeof(DriverDevice), "driverDevice" },
            { typeof(DriverLed), "driverLed" },
            { typeof(DriverZone), "driverZone" },
            { typeof(DriverFrameParameters), "driverFrameParameters" },
            { typeof(DriverFrameDevice), "driverFrameDevice" },
            { typeof(DriverFrameZone), "driverFrameZone" },
            { typeof(DriverReleaseParameters), "driverReleaseParameters" },
            { typeof(DriverFrameResult), "driverFrameResult" },
            { typeof(DriverFrameOutcome), "driverFrameOutcome" },
            { typeof(DriverReleaseResult), "driverReleaseResult" },
            { typeof(DriverReleaseOutcome), "driverReleaseOutcome" },
            { typeof(CancelParameters), "cancelParameters" },
        };

        [Theory]
        [MemberData(nameof(ProtocolShapes))]
        public void ProtocolSchema_ShapesMatchPublicTypes(Type contractType, string definitionName)
        {
            using var schema = ReadSchema("plugin-protocol.schema.json");
            var definition = schema.RootElement.GetProperty("$defs").GetProperty(definitionName);
            var schemaProperties = definition.GetProperty("properties").EnumerateObject()
                .ToDictionary(property => property.Name, property => property.Value, StringComparer.Ordinal);
            var contractProperties = contractType.GetProperties().ToDictionary(
                property => JsonNamingPolicy.CamelCase.ConvertName(property.Name), StringComparer.Ordinal);

            Assert.True(contractProperties.Keys.ToHashSet(StringComparer.Ordinal)
                .SetEquals(schemaProperties.Keys));

            var required = definition.TryGetProperty("required", out var requiredElement)
                ? requiredElement.EnumerateArray().Select(value => value.GetString()!)
                    .ToHashSet(StringComparer.Ordinal)
                : [];
            var nullability = new NullabilityInfoContext();
            var contractRequired = contractProperties
                .Where(pair => Nullable.GetUnderlyingType(pair.Value.PropertyType) is null
                    && (pair.Value.PropertyType.IsValueType
                        || nullability.Create(pair.Value).WriteState == NullabilityState.NotNull))
                .Select(pair => pair.Key)
                .ToHashSet(StringComparer.Ordinal);
            Assert.True(contractRequired.SetEquals(required));

            foreach (var property in contractProperties)
                Assert.Equal(ExpectedSchemaType(property.Value.PropertyType), SchemaType(schemaProperties[property.Key]));
        }

        [Fact]
        public void ManifestSchema_PropertiesMatchPublicType()
        {
            using var schema = ReadSchema("plugin-manifest.schema.json");
            var schemaProperties = schema.RootElement.GetProperty("properties").EnumerateObject()
                .Select(property => property.Name)
                .ToHashSet(StringComparer.Ordinal);
            var contractProperties = typeof(PluginManifest).GetProperties()
                .Select(property => JsonNamingPolicy.CamelCase.ConvertName(property.Name))
                .ToHashSet(StringComparer.Ordinal);

            Assert.True(contractProperties.SetEquals(schemaProperties));
            var resources = schema.RootElement.GetProperty("properties").GetProperty("resources")
                .GetProperty("items").GetProperty("enum").EnumerateArray();
            Assert.Contains(resources, value => value.GetString() == "usb.hid");
        }

        [Fact]
        public void PluginManifest_ReadsModels_WhenDevicesAreDeclared()
        {
            const string json = """
                {"displayName":"Example","devices":[
                  {"id":"board","displayName":"Board","type":"Keyboard","files":["board.png"]},
                  {"id":"mouse","displayName":"Mouse"}
                ]}
                """;
            var manifest = JsonSerializer.Deserialize<PluginManifest>(json, PluginJson.Options)!;
            Assert.Equal("Example", manifest.DisplayName);
            Assert.Equal(2, manifest.Devices!.Count);
            var board = manifest.Devices[0];
            Assert.Equal("board", board.Id);
            Assert.Equal("Board", board.DisplayName);
            Assert.Equal("Keyboard", board.Type);
            Assert.Equal(["board.png"], board.Files);
            Assert.Null(manifest.Devices[1].Type);
            Assert.Null(manifest.Devices[1].Files);
        }

        [Theory]
        [InlineData("""{"devices":[{"id":"board","displayName":"Board","extra":true}]}""")]
        [InlineData("""{"devices":[{"id":"board"}]}""")]
        [InlineData("""{"devices":[{"displayName":"Board"}]}""")]
        public void PluginManifest_RejectsDevice_WhenMembersAreUnknownOrMissing(string json)
        {
            Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<PluginManifest>(json, PluginJson.Options));
        }

        [Fact]
        public void GameCatalogSchema_RequiresUniqueExecutableFileNames()
        {
            using var schema = ReadSchema("plugin-protocol.schema.json");
            var definitions = schema.RootElement.GetProperty("$defs");
            var kinds = definitions.GetProperty("catalogListParameters").GetProperty("properties")
                .GetProperty("kind").GetProperty("enum").EnumerateArray()
                .Select(item => item.GetString());
            var executables = definitions.GetProperty("pluginGameCatalogMetadata")
                .GetProperty("properties").GetProperty("executables");

            Assert.Contains("game", kinds);
            Assert.True(executables.GetProperty("uniqueItems").GetBoolean());
            Assert.Equal(1, executables.GetProperty("items").GetProperty("minLength").GetInt32());
            Assert.Equal("^[^/\\\\]+$", executables.GetProperty("items").GetProperty("pattern").GetString());
        }

        [Fact]
        public void ManifestRuntime_MatchesPinnedProtocol()
        {
            using var schema = ReadSchema("plugin-manifest.schema.json");
            var values = schema.RootElement.GetProperty("properties").GetProperty("runtime")
                .GetProperty("enum").EnumerateArray().Select(item => item.GetString()).ToArray();

            Assert.Equal(["node", "python"], values);
            Assert.Equal(typeof(string), typeof(PluginManifest).GetProperty(nameof(PluginManifest.Runtime))!.PropertyType);
        }

        private static JsonDocument ReadSchema(string fileName)
        {
            var specRoot = Environment.GetEnvironmentVariable("FOCUSRGB_SPEC_ROOT");
            Assert.False(string.IsNullOrWhiteSpace(specRoot),
                "FOCUSRGB_SPEC_ROOT must point to a checkout of FocusRGB tag spec-v1.8.0.");
            var path = Path.Combine(specRoot, "sdk", "spec", fileName);
            Assert.True(File.Exists(path), $"Pinned schema was not found at {path}.");
            return JsonDocument.Parse(File.ReadAllText(path));
        }

        private static string ExpectedSchemaType(Type type)
        {
            type = Nullable.GetUnderlyingType(type) ?? type;
            if (type == typeof(string)) return "string";
            if (type == typeof(double))
            {
                return "number";
            }
            if (type == typeof(bool)) return "boolean";
            if (type == typeof(long) || type == typeof(int)) return "integer";
            if (type == typeof(DateTimeOffset)) return "string:date-time";
            var itemType = type.GetInterfaces().Append(type)
                .FirstOrDefault(candidate => candidate.IsGenericType
                    && candidate.GetGenericTypeDefinition() == typeof(IEnumerable<>))
                ?.GetGenericArguments()[0];
            return itemType is not null
                ? "array:" + ExpectedSchemaType(itemType)
                : "ref:" + JsonNamingPolicy.CamelCase.ConvertName(type.Name);
        }

        private static string SchemaType(JsonElement schema)
        {
            if (schema.TryGetProperty("$ref", out var reference))
            {
                return reference.GetString() == "#/$defs/driverId" ? "string" : "ref:" + reference.GetString()!.Split('/')[^1];
            }
            if (schema.TryGetProperty("enum", out var values) && values.EnumerateArray().All(v => v.ValueKind == JsonValueKind.String))
            {
                return "string";
            }
            var type = schema.GetProperty("type").GetString()!;
            if (type == "array") return "array:" + SchemaType(schema.GetProperty("items"));
            return schema.TryGetProperty("format", out var format) ? type + ":" + format.GetString() : type;
        }
    }
}
