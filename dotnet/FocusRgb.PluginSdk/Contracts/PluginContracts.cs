using System.Text.Json.Serialization;

namespace FocusRgb.Contracts
{
    /// <summary>Names the JSON-RPC methods in the stable 1.8 plugin protocol.</summary>
    public static class PluginMethods
    {
        public const string Initialize = "initialize";
        public const string StatusGet = "status/get";
        public const string CatalogList = "catalog/list";
        public const string BindingApply = "binding/apply";
        public const string BindingRelease = "binding/release";
        public const string PluginDeactivate = "plugin/deactivate";
        public const string DriverDevicesList = "driver/devices/list";
        public const string DriverFrame = "driver/frame";
        public const string DriverRelease = "driver/release";
        public const string DriverStatusChanged = "driver/statusChanged";
        public const string PreviewInventory = "preview/inventory";
        public const string PreviewFrame = "preview/frame";
        public const string Shutdown = "shutdown";
        public const string StatusChanged = "status/changed";
        public const string Cancel = "$/cancel";
    }

    /// <summary>Describes an installed plugin package before any process is launched.</summary>
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed class PluginManifest
    {
        public int SchemaVersion { get; init; }
        public string? Id { get; init; }
        public string? DisplayName { get; init; }
        public List<PluginManifestDevice>? Devices { get; init; }
        public string? Version { get; init; }
        public string? ContractVersion { get; init; }
        public string? EntryPoint { get; init; }
        public string? Runtime { get; init; }
        public List<string>? OperatingSystems { get; init; }
        public List<string>? Architectures { get; init; }
        public List<string>? Roles { get; init; }
        public List<string>? Resources { get; init; }
        public string? License { get; init; }
        public string? Source { get; init; }
    }

    /// <summary>Describes a supported driver model independently of physical device instances.</summary>
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed class PluginManifestDevice
    {
        public required string Id { get; init; }
        public required string DisplayName { get; init; }
        public string? Type { get; init; }
        public List<string>? Files { get; init; }
    }

    /// <summary>Identifies the host during the version handshake.</summary>
    public sealed class PluginHostInfo
    {
        public required string Name { get; init; }
        public required string Version { get; init; }
    }

    /// <summary>Starts a plugin session with the host's current contract version.</summary>
    public sealed class InitializeParameters
    {
        public required string ContractVersion { get; init; }
        public required PluginHostInfo Host { get; init; }

        /// <summary>Selected model IDs for 1.8 drivers declaring devices. The driver validates the selection.</summary>
        public IReadOnlyList<string>? SelectedDeviceIds { get; init; }
    }

    /// <summary>Reports plugin identity, negotiated contract version, and declared capabilities.</summary>
    public sealed record InitializeResult
    {
        public required string PluginId { get; init; }
        public required string PluginVersion { get; init; }
        public required string ContractVersion { get; init; }
        public IReadOnlyList<PluginCapability> Capabilities { get; init; } = [];
        public PluginSdkInfo? Sdk { get; init; }
    }

    /// <summary>Identifies the optional SDK implementation for compatibility diagnostics only.</summary>
    public sealed class PluginSdkInfo
    {
        public required string Name { get; init; }
        public required string Language { get; init; }
        public required string Version { get; init; }
    }

    /// <summary>Reports support for one provider-neutral capability.</summary>
    public sealed class PluginCapability
    {
        public required string Id { get; init; }
        public required string Support { get; init; }
        public PluginReason? Reason { get; init; }
    }

    /// <summary>Provides one stable machine code plus an actionable human explanation.</summary>
    public sealed class PluginReason
    {
        public required string Code { get; init; }
        public required string Message { get; init; }
    }

    /// <summary>Reports current provider availability and observable selection.</summary>
    public sealed class PluginStatusResult
    {
        public required string Availability { get; init; }
        public PluginReason? Reason { get; init; }
        public PluginSelection? Current { get; init; }
    }

    /// <summary>Reports the effect and optional layout currently observed by a provider.</summary>
    public sealed class PluginSelection
    {
        public PluginResourceReference? Effect { get; init; }
        public PluginResourceReference? Layout { get; init; }
    }

    /// <summary>References one provider-owned resource without interpreting its opaque ID.</summary>
    public sealed class PluginResourceReference
    {
        public string? ResourceId { get; init; }
        public required string DisplayName { get; init; }
    }

    /// <summary>Requests an effect, layout, or installed-game catalog.</summary>
    public sealed class CatalogListParameters
    {
        public required string Kind { get; init; }
    }

    /// <summary>Reports a supported or unsupported provider catalog.</summary>
    public sealed class PluginCatalogResult
    {
        public required string Support { get; init; }
        public DateTimeOffset? RefreshedAt { get; init; }
        public IReadOnlyList<PluginCatalogItem> Items { get; init; } = [];
        public PluginReason? Reason { get; init; }
    }

    /// <summary>Describes one catalog resource and its present availability.</summary>
    public sealed class PluginCatalogItem
    {
        public required string ResourceId { get; init; }
        public required string DisplayName { get; init; }
        public required bool Available { get; init; }
        public PluginReason? Reason { get; init; }
        public PluginGameCatalogMetadata? Game { get; init; }
    }

    /// <summary>Lists executable file names that identify one installed game without exposing paths.</summary>
    public sealed class PluginGameCatalogMetadata
    {
        public required IReadOnlyList<string> Executables { get; init; }
    }

    /// <summary>Describes the provider-managed or explicit device scope for one binding.</summary>
    public sealed class PluginDeviceScope
    {
        public required string Kind { get; init; }
        public IReadOnlyList<string>? DeviceIds { get; init; }
    }

    /// <summary>Requests application of one fully resolved profile binding.</summary>
    public sealed class BindingApplyParameters
    {
        public required string Profile { get; init; }
        public required string BindingId { get; init; }
        public required string RenderingAuthority { get; init; }
        public required PluginDeviceScope DeviceScope { get; init; }
        public PluginResourceReference? Effect { get; init; }
        public PluginResourceReference? Layout { get; init; }
    }

    /// <summary>Reports whether a binding was applied, rejected, unsupported, or unavailable.</summary>
    public sealed class BindingApplyResult
    {
        public required string Outcome { get; init; }
        public PluginReason? Reason { get; init; }
        public PluginSelection? Actual { get; init; }
    }

    /// <summary>Identifies one binding whose app-owned changes should be released.</summary>
    public sealed class BindingReleaseParameters
    {
        public required string Profile { get; init; }
        public required string BindingId { get; init; }
    }

    /// <summary>Reports whether a release changed anything.</summary>
    public sealed class BindingReleaseResult
    {
        public required string Outcome { get; init; }
    }

    /// <summary>Reports the result of plugin/deactivate without ending the plugin session.</summary>
    public sealed class PluginDeactivateResult
    {
        /// <summary>One of deactivated, still-running, nothing-to-deactivate or unavailable.</summary>
        public required string Outcome { get; init; }
        public PluginReason? Reason { get; init; }
    }

    public static class DriverCapabilities
    {
        public const string Devices = "driver.devices";
        public const string Frames = "driver.frames";
        public const string Status = "driver.status";
    }

    public static class PreviewCapabilities
    {
        public const string Devices = "preview.devices";
    }

    public sealed record PreviewInventoryPart(int Index, bool Last, string Data);

    public sealed record PreviewDriver(
        string DriverId, string DisplayName, string Status, IReadOnlyList<PreviewDevice> Devices);

    public sealed record PreviewDevice(
        string DeviceId, string DisplayName, bool Online, IReadOnlyList<DriverZone> Zones);

    public sealed class DriverDevicesListResult
    {
        public required IReadOnlyList<DriverDevice> Devices { get; init; }
    }

    public sealed class DriverDevice
    {
        public required string DeviceId { get; init; }
        public required string PhysicalId { get; init; }
        public required string DisplayName { get; init; }
        public required bool Online { get; init; }
        public required IReadOnlyList<DriverZone> Zones { get; init; }
    }

    public sealed class DriverZone
    {
        public required string ZoneId { get; init; }
        public required int LedCount { get; init; }
        public IReadOnlyList<DriverLed>? Leds { get; init; }
    }

    public sealed record DriverLed(string Id, double X, double Y, string? Label = null);

    public sealed class DriverFrameParameters
    {
        public required long Sequence { get; init; }
        public required IReadOnlyList<DriverFrameDevice> Devices { get; init; }
    }

    public sealed class DriverFrameDevice
    {
        public required string DeviceId { get; init; }
        public required IReadOnlyList<DriverFrameZone> Zones { get; init; }
    }

    public sealed class DriverFrameZone
    {
        public required string ZoneId { get; init; }
        public required string Rgb { get; init; }
    }

    public sealed class DriverReleaseParameters
    {
        public required IReadOnlyList<string> DeviceIds { get; init; }
    }

    public sealed class DriverFrameResult
    {
        public required IReadOnlyList<DriverFrameOutcome> Outcomes { get; init; }
    }

    public sealed class DriverFrameOutcome
    {
        public required string DeviceId { get; init; }
        public required string Outcome { get; init; }
    }

    public sealed class DriverReleaseResult
    {
        public required IReadOnlyList<DriverReleaseOutcome> Outcomes { get; init; }
    }

    public sealed class DriverReleaseOutcome
    {
        public required string DeviceId { get; init; }
        public required string Outcome { get; init; }
    }

    /// <summary>Identifies a request the host no longer waits for.</summary>
    public sealed class CancelParameters
    {
        public long Id { get; init; }
    }
}
