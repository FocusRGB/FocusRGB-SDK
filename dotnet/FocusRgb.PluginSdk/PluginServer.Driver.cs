using System.Buffers;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using FocusRgb.Contracts;

namespace FocusRgb.PluginSdk
{
    public static partial class PluginServer
    {
        private sealed partial class DriverSession(IFocusRgbPlugin plugin) : IDisposable
        {
            private const int MaxLeds = 65_536;
            private static readonly SearchValues<char> Base64Alphabet =
                SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/");
            private static readonly JsonSerializerOptions DriverJson = new()
            {
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                AllowDuplicateProperties = false,
                RespectRequiredConstructorParameters = true,
                UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
            };

            private readonly SemaphoreSlim _writes = new(1, 1);
            private volatile Dictionary<(string Device, string Zone), int> _ledCounts = [];
            private long _lastSequence;
            private bool _devices;
            private bool _frames;
            private bool _geometry;
            public bool StatusEnabled { get; private set; }

            public void Dispose()
            {
                DiscardPreview();
                _writes.Dispose();
            }

            public void Configure(string hostVersion, InitializeResult result)
            {
                var declared = new Dictionary<string, bool>();
                bool? preview = null;
                foreach (var capability in result.Capabilities)
                {
                    if (capability.Id == PreviewCapabilities.Devices)
                    {
                        if (result.ContractVersion is not ("1.7" or "1.8")
                            || string.CompareOrdinal(result.ContractVersion, hostVersion) > 0
                            || preview.HasValue
                            || capability.Support is not ("supported" or "unverified" or "unsupported"))
                        {
                            throw new JsonRpcDispatchException(-32603, "Invalid preview capability.");
                        }
                        preview = capability.Support != "unsupported";
                        continue;
                    }

                    if (capability.Id is not (DriverCapabilities.Devices or DriverCapabilities.Frames or DriverCapabilities.Status))
                    {
                        continue;
                    }

                    if (result.ContractVersion is not ("1.5" or "1.6" or "1.7" or "1.8")
                        || string.CompareOrdinal(result.ContractVersion, hostVersion) > 0
                        || capability.Support is not ("supported" or "unverified" or "unsupported")
                        || !declared.TryAdd(capability.Id, capability.Support != "unsupported"))
                    {
                        throw new JsonRpcDispatchException(-32603, "Invalid driver capability.");
                    }
                }

                if (declared.ContainsValue(true) && !declared.GetValueOrDefault(DriverCapabilities.Devices))
                {
                    throw new JsonRpcDispatchException(-32603, "Driver capabilities require driver.devices.");
                }
                _preview = preview == true;
                _geometry = result.ContractVersion is "1.6" or "1.7" or "1.8";
                _devices = declared.GetValueOrDefault(DriverCapabilities.Devices);
                _frames = declared.GetValueOrDefault(DriverCapabilities.Frames);
                StatusEnabled = declared.GetValueOrDefault(DriverCapabilities.Status);
            }

            public async Task<object> DispatchAsync(string method, JsonElement parameters, CancellationToken token)
            {
                if (method == PluginMethods.DriverDevicesList ? !_devices : !_frames)
                {
                    throw new JsonRpcDispatchException(-32601, "Driver capability was not negotiated.");
                }

                if (method == PluginMethods.DriverDevicesList)
                {
                    if (parameters.ValueKind != JsonValueKind.Object || parameters.EnumerateObject().Any())
                    {
                        throw new JsonException("driver/devices/list requires an empty object.");
                    }

                    var result = await plugin.ListDriverDevicesAsync(token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    return result ?? throw new JsonRpcDispatchException(-32603, "Missing driver inventory.");
                }

                // Release waits for earlier writes. Never queue stale frames behind a slow device.
                if (method == PluginMethods.DriverFrame)
                {
                    if (!_writes.Wait(0, token))
                    {
                        throw new JsonException("Driver write already in progress.");
                    }
                }
                else
                {
                    await _writes.WaitAsync(token).ConfigureAwait(false);
                }

                try
                {
                    if (method == PluginMethods.DriverFrame)
                    {
                        var frame = parameters.Deserialize<DriverFrameParameters>(DriverJson)
                            ?? throw new JsonException("Missing driver frame.");
                        return await WriteFrameAsync(frame, token).ConfigureAwait(false);
                    }

                    var release = parameters.Deserialize<DriverReleaseParameters>(DriverJson);
                    if (release?.DeviceIds is not { Count: >= 1 and <= 64 } ids
                        || !ids.All(ValidId) || ids.Distinct().Count() != ids.Count)
                    {
                        throw new JsonException("Invalid release targets.");
                    }

                    var remaining = ids.ToHashSet();
                    var result = await plugin.ReleaseDriverAsync(release, token).ConfigureAwait(false);
                    if (result?.Outcomes is null || result.Outcomes.Count != remaining.Count
                        || result.Outcomes.Any(item => item is null || !remaining.Remove(item.DeviceId)
                            || item.Outcome is not ("released" or "nothing-to-release" or "unavailable")))
                    {
                        throw new JsonRpcDispatchException(-32603, "Invalid driver release outcomes.");
                    }
                    return result;
                }
                finally
                {
                    _writes.Release();
                }
            }

            private async Task<DriverFrameResult> WriteFrameAsync(DriverFrameParameters frame, CancellationToken token)
            {
                if (frame.Sequence <= _lastSequence || frame.Sequence > 9_007_199_254_740_991
                    || frame.Devices is not { Count: >= 1 and <= 64 })
                {
                    throw new JsonException("Invalid frame sequence or device count.");
                }

                var inventory = _ledCounts;
                var devices = new HashSet<string>();
                var zones = new HashSet<string>();
                var rejected = new List<DriverFrameOutcome>();
                var targets = new List<DriverFrameDevice>();
                var total = 0;
                foreach (var device in frame.Devices)
                {
                    if (device is null || !ValidId(device.DeviceId) || !devices.Add(device.DeviceId)
                        || device.Zones is not { Count: >= 1 and <= 64 })
                    {
                        throw new JsonException("Invalid frame device.");
                    }

                    zones.Clear();
                    var matches = true;
                    foreach (var zone in device.Zones)
                    {
                        if (zone is null || !ValidId(zone.ZoneId) || !zones.Add(zone.ZoneId))
                        {
                            throw new JsonException("Invalid frame zone or RGB24 data.");
                        }

                        var count = RgbCount(zone.Rgb);
                        total += count;
                        if (total > MaxLeds)
                        {
                            throw new JsonException("Frame exceeds 65,536 LEDs.");
                        }
                        matches &= inventory.GetValueOrDefault((device.DeviceId, zone.ZoneId)) == count;
                    }

                    if (matches)
                    {
                        targets.Add(device);
                    }
                    else
                    {
                        rejected.Add(new DriverFrameOutcome { DeviceId = device.DeviceId, Outcome = "rejected" });
                    }
                }

                _lastSequence = frame.Sequence;
                if (targets.Count == 0)
                {
                    return new DriverFrameResult { Outcomes = rejected };
                }

                foreach (var item in rejected)
                {
                    devices.Remove(item.DeviceId);
                }

                var request = rejected.Count == 0 ? frame
                    : new DriverFrameParameters { Sequence = frame.Sequence, Devices = targets };
                var result = await plugin.WriteDriverFrameAsync(request, token).ConfigureAwait(false);
                if (result?.Outcomes is null || result.Outcomes.Count != devices.Count
                    || result.Outcomes.Any(item => item is null || !devices.Remove(item.DeviceId)
                        || item.Outcome is not ("accepted" or "offline" or "rejected" or "unavailable")))
                {
                    throw new JsonRpcDispatchException(-32603, "Invalid driver frame outcomes.");
                }
                return rejected.Count == 0 ? result : new DriverFrameResult { Outcomes = [.. result.Outcomes, .. rejected] };
            }

            public Action PrepareInventory(DriverDevicesListResult result)
            {
                if (result.Devices is not { Count: <= 64 })
                {
                    throw new JsonRpcDispatchException(-32603, "Invalid driver inventory.");
                }

                var devices = new HashSet<string>();
                var physical = new HashSet<string>();
                var counts = new Dictionary<(string, string), int>();
                foreach (var device in result.Devices)
                {
                    if (device is null || !ValidId(device.DeviceId) || !devices.Add(device.DeviceId)
                        || device.PhysicalId is not { Length: <= 128 } id || !PhysicalId().IsMatch(id) || !physical.Add(id)
                        || device.DisplayName is not { Length: > 0 } name || name.EnumerateRunes().Count() > 128
                        || device.Zones is not { Count: >= 1 and <= 64 })
                    {
                        throw new JsonRpcDispatchException(-32603, "Invalid driver device.");
                    }

                    var total = 0;
                    foreach (var zone in device.Zones)
                    {
                        if (!ValidZone(zone, _geometry, ref total)
                            || !counts.TryAdd((device.DeviceId, zone.ZoneId), zone.LedCount))
                        {
                            throw new JsonRpcDispatchException(-32603, "Invalid driver zone.");
                        }
                    }
                }
                // Publish in response order only after the envelope passes the transport limit.
                return () => _ledCounts = counts;
            }

            private static int RgbCount(string rgb)
            {
                if (rgb is not { Length: > 0 } || rgb.Length % 4 != 0 || rgb.AsSpan().ContainsAnyExcept(Base64Alphabet))
                {
                    throw new JsonException("Invalid RGB24 data.");
                }
                return rgb.Length / 4;
            }

            private static bool ValidZone(DriverZone zone, bool geometry, ref int total) =>
                zone is not null && ValidId(zone.ZoneId) && zone.LedCount is >= 1 and <= MaxLeds
                && (total += zone.LedCount) <= MaxLeds
                && (zone.Leds is null || (geometry && ValidLeds(zone.Leds, zone.LedCount)));

            private static bool ValidLeds(IReadOnlyList<DriverLed> leds, int count)
            {
                if (leds.Count != count)
                {
                    return false;
                }

                var ids = new HashSet<string>();
                foreach (var led in leds)
                {
                    if (led is null || !ValidId(led.Id) || !ids.Add(led.Id)
                        || led.X is not (>= 0 and <= 1) || led.Y is not (>= 0 and <= 1)
                        || led.Label?.EnumerateRunes().Count() > 128)
                    {
                        return false;
                    }
                }
                return true;
            }

            private static bool ValidId(string id) => id is { Length: >= 1 and <= 64 }
                && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or ':' or '-');

            [GeneratedRegex(@"^(?:mac:[0-9a-f]{12}|(?!mac:)[a-z][a-z0-9-]*:[a-z0-9._-]+)\z")]
            private static partial Regex PhysicalId();
        }
    }
}
