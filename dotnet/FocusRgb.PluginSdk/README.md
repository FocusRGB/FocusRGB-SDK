# FocusRgb.PluginSdk

Optional .NET helpers for implementing a FocusRGB process plugin. Plugins in other languages can
implement the newline-delimited JSON-RPC protocol directly.

The package includes the public protocol message types in the `FocusRgb.Contracts` namespace, so
plugin projects need only this package.

```csharp
await PluginServer.RunAsync(
    new MyPlugin(),
    Console.In,
    Console.Out,
    Console.Error);
```

Implement `IFocusRgbPlugin`, write protocol messages only through `PluginServer`, and keep logs on
standard error. The language-neutral protocol and schemas are documented at
<https://github.com/FocusRGB/FocusRGB/blob/spec-v1.6.0/sdk/spec/plugin-protocol.md>.
`PluginServer` automatically reports `FocusRgb.PluginSdk`, `dotnet`, and its package version in
the optional diagnostic SDK identity; plugin implementations do not set that field themselves.

Protocol 1.6 accepts versions `1.0`, `1.1`, `1.2`, `1.4`, `1.5` and `1.6` during initialization. Version `1.3` is withdrawn.

## Deactivation

To opt in with 1.4, include `new PluginCapability { Id = "plugin.deactivate", Support = "supported" }`
in the initialization result (`unverified` also qualifies). Implement `DeactivateAsync(CancellationToken)`
to return a `PluginDeactivateResult` with outcome `deactivated`, `still-running`, `nothing-to-deactivate`
or `unavailable` and an optional `PluginReason`. The default returns `nothing-to-deactivate`.
The host handles any required binding release first. Keep the plugin available for future requests.

## LED drivers

Declare the `driver` manifest role and negotiate 1.5 or 1.6. Advertise `DriverCapabilities.Devices`
and implement `ListDriverDevicesAsync`. Add `DriverCapabilities.Frames` for `WriteDriverFrameAsync`
and `ReleaseDriverAsync`, and `DriverCapabilities.Status` for `IPluginHost.NotifyDriverStatusChangedAsync`.
Use support `supported` or `unverified` for each enabled capability.

Return the version your driver supports in `InitializeAsync`, up to the host's offered version.
For 1.5, omit `DriverZone.Leds`. With 1.6, you can supply exactly `LedCount` entries in physical
RGB24 order, for example `new DriverLed("key.a", 0.2, 0.5, "A")`. IDs must be stable and unique
within the zone (1 to 64 ASCII letters, digits or `._:-`). X and Y range from 0 to 1 from the
top left, increasing right and down. Optional labels allow up to 128 Unicode code points.
The complete response must fit in 1 MiB.

The server checks RGB24 buffers against the last device list. Return one outcome per device.
Honor cancellation, stop earlier writes before acknowledging release, and require device-side
expiry about two seconds after the last frame. Never replay a frame to keep output active.

Declare `usb.hid` in manifest `resources` for USB HID access (1.6 or later). For hardware
without firmware expiry, 1.6 requires a watchdog to restore normal mode when frames stop.
Also restore normal mode on release and acknowledge only on success. Document recovery steps
and the risk of colors remaining active after a driver crash.
