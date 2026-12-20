using Elarion.Abstractions;
using Elarion.Sql;

namespace EdgeTelemetry.Api.Modules.Telemetry.Handlers;

/// <summary>
/// One device by its id: the generated find by key (<c>DeviceRow.ByKey</c>), no statement text in the handler. An
/// unknown id is the declared error <see cref="DeviceNotFound"/>, a case of the result (ADR-0170).
/// </summary>
[Operation("telemetry.device")]
[HttpEndpoint("devices/{deviceId}")]
public sealed class GetDevice(ISqlSession db) : IHandler<GetDevice.Query, Result<DeviceRow, DeviceNotFound>> {
    public sealed record Query(string DeviceId) : IQuery;

    public async ValueTask<Result<DeviceRow, DeviceNotFound>> HandleAsync(Query query, CancellationToken ct) {
        var device = await db.FindAsync(DeviceRow.ByKey(query.DeviceId), ct);
        return device is null ? new DeviceNotFound(query.DeviceId) : device;
    }
}

/// <summary>No device is registered under the id.</summary>
[DeclaredError("telemetry.device_not_found", ErrorKind.NotFound, Message = "The device is not registered.")]
public sealed partial record DeviceNotFound(string DeviceId);
