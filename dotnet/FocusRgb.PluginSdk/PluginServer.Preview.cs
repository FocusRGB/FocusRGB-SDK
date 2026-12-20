using System.Text.Json;
using FocusRgb.Contracts;

namespace FocusRgb.PluginSdk
{
    public static partial class PluginServer
    {
        private sealed partial class DriverSession
        {
            private bool _preview;
            private MemoryStream? _parts;
            private int _nextIndex;
            private Dictionary<string, Dictionary<string, int>>? _online;

            public async Task PreviewAsync(string method, JsonElement root, CancellationToken token)
            {
                if (!_preview)
                {
                    return;
                }

                var valid = root.TryGetProperty("params", out var parameters) && root.EnumerateObject().Count() == 3;
                if (method == PluginMethods.PreviewInventory)
                {
                    // A failed replacement must never resume frames against stale geometry.
                    _online = null;
                    try
                    {
                        if (!valid)
                        {
                            throw new JsonException("Invalid preview envelope.");
                        }
                        var drivers = AppendPart(parameters);
                        if (drivers is null)
                        {
                            return;
                        }
                        var online = ValidateInventory(drivers);
                        await plugin.OnPreviewInventoryAsync(drivers, token).ConfigureAwait(false);
                        _online = online;
                    }
                    catch
                    {
                        ResetParts();
                        throw;
                    }
                    return;
                }

                if (!valid || _online is null)
                {
                    return;
                }
                var frame = parameters.Deserialize<DriverFrameDevice>(DriverJson);
                if (frame?.DeviceId is null || !_online.TryGetValue(frame.DeviceId, out var counts)
                    || frame.Zones is not { Count: <= 64 })
                {
                    return;
                }
                var seen = new HashSet<string>();
                foreach (var zone in frame.Zones)
                {
                    if (zone?.ZoneId is null || !seen.Add(zone.ZoneId)
                        || !counts.TryGetValue(zone.ZoneId, out var count) || RgbCount(zone.Rgb) != count)
                    {
                        return;
                    }
                }
                await plugin.OnPreviewFrameAsync(frame, token).ConfigureAwait(false);
            }

            private PreviewDriver[]? AppendPart(JsonElement parameters)
            {
                const int MaxInventoryBytes = 16 * 1024 * 1024;
                var part = parameters.Deserialize<PreviewInventoryPart>(DriverJson);
                if (part is null || part.Data is not { Length: >= 4 and <= 1_024_000 } data
                    || data.Length % 4 != 0 || data.AsSpan().ContainsAny(" \t\r\n"))
                {
                    throw new JsonException("Invalid inventory part.");
                }
                if (part.Index == 0)
                {
                    ResetParts();
                    _parts = new MemoryStream();
                }
                if (_parts is null || part.Index != _nextIndex)
                {
                    throw new JsonException("Unexpected inventory index.");
                }

                var bytes = Convert.FromBase64String(data);
                if (_parts.Length + bytes.Length > MaxInventoryBytes)
                {
                    throw new JsonException("Preview inventory exceeds 16 MiB.");
                }
                // MemoryStream otherwise doubles its capacity beyond the decoded limit.
                if (_parts.Length + bytes.Length > _parts.Capacity && _parts.Capacity > MaxInventoryBytes / 2)
                {
                    _parts.Capacity = MaxInventoryBytes;
                }
                _parts.Write(bytes);
                _nextIndex++;
                if (!part.Last)
                {
                    return null;
                }

                var drivers = ReadInventory(_parts.GetBuffer().AsSpan(0, (int)_parts.Length));
                ResetParts();
                return drivers;
            }

            public void DiscardPreview()
            {
                _online = null;
                ResetParts();
            }

            private void ResetParts()
            {
                _parts?.Dispose();
                _parts = null;
                _nextIndex = 0;
            }

            private static PreviewDriver[] ReadInventory(ReadOnlySpan<byte> bytes)
            {
                // Optional geometry and labels may be absent, but no inventory field accepts explicit null.
                var reader = new Utf8JsonReader(bytes);
                while (reader.Read())
                {
                    if (reader.TokenType == JsonTokenType.Null)
                    {
                        throw new JsonException("Unexpected null in preview inventory.");
                    }
                }
                return JsonSerializer.Deserialize<PreviewDriver[]>(bytes, DriverJson)
                    ?? throw new JsonException("Missing preview inventory.");
            }

            private static Dictionary<string, Dictionary<string, int>> ValidateInventory(PreviewDriver[] drivers)
            {
                var online = new Dictionary<string, Dictionary<string, int>>();
                var ids = new HashSet<string>();
                foreach (var driver in drivers)
                {
                    if (driver.DriverId.Length == 0 || driver.DisplayName.Length == 0
                        || driver.Status is not ("disabled" or "unavailable" or "blocked" or "running")
                        || driver.Devices.Count > 64
                        || (driver.Status is "disabled" or "unavailable" && driver.Devices.Count != 0))
                    {
                        throw new JsonException("Invalid preview driver.");
                    }

                    foreach (var device in driver.Devices)
                    {
                        var id = device.DeviceId;
                        var slash = id.IndexOf('/');
                        if (slash <= 0 || slash == id.Length - 1 || slash != id.LastIndexOf('/')
                            || !id.AsSpan(0, slash).SequenceEqual(driver.DriverId) || !ids.Add(id)
                            || device.DisplayName.EnumerateRunes().Count() is < 1 or > 128
                            || device.Zones.Count is < 1 or > 64)
                        {
                            throw new JsonException("Invalid preview device.");
                        }

                        var counts = new Dictionary<string, int>();
                        var total = 0;
                        foreach (var zone in device.Zones)
                        {
                            if (!ValidZone(zone, true, ref total) || !counts.TryAdd(zone.ZoneId, zone.LedCount))
                            {
                                throw new JsonException("Invalid preview zone.");
                            }
                        }
                        if (device.Online)
                        {
                            online.Add(id, counts);
                        }
                    }
                }
                return online;
            }
        }
    }
}
