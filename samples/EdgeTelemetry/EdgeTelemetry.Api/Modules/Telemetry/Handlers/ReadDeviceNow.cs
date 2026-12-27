using Elarion.Abstractions;
using Elarion.Devices;

namespace EdgeTelemetry.Api.Modules.Telemetry.Handlers;

/// <summary>
/// What a device measures at this moment. The request waits for the device; one that holds no link is
/// <c>client.not_connected</c> at once, and <c>telemetry.latest</c> has what it measured last.
/// </summary>
[Operation("telemetry.read_device")]
[HttpEndpoint("devices/{deviceId}/now")]
public sealed class ReadDeviceNow(IDeviceCalls calls) : IHandler<ReadDeviceNow.Query, Result<SensorStatus>> {
    public sealed record Query(string DeviceId) : IQuery;

    public ValueTask<Result<SensorStatus>> HandleAsync(Query query, CancellationToken ct) {
        return calls.CallAsync(query.DeviceId, new ReadSensor(), cancellationToken: ct);
    }
}
