using System.Text.Json.Serialization;

namespace Elarion.Devices;

/// <summary>
/// The JSON contracts of the events. A module's generated metadata has the events the module declares, not those of a
/// package it consumes, and a durable event bus writes both as JSON, under Native AOT too.
/// </summary>
[JsonSerializable(typeof(DeviceWentOffline))]
[JsonSerializable(typeof(DeviceCameBack))]
[JsonSerializable(typeof(DeviceCommandEnded))]
internal sealed partial class DevicesJsonContext : JsonSerializerContext;
