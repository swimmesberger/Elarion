using Elarion.Abstractions;
using Elarion.Sql;

namespace EdgeTelemetry.Api.Modules.Telemetry.Handlers;

/// <summary>
/// One device by its id: the generated find by key (<c>DeviceRow.ByKey</c>), no statement text in the handler.
/// </summary>
[Handler("telemetry.device")]
[HttpEndpoint("devices/{deviceId}")]
public sealed class GetDevice(ISqlSession db) : IHandler<GetDevice.Query, Result<DeviceRow>> {
    public sealed record Query(string DeviceId) : IQuery;

    public async ValueTask<Result<DeviceRow>> HandleAsync(Query query, CancellationToken ct) {
        var device = await db.FindAsync(DeviceRow.ByKey(query.DeviceId), ct);
        return device is null ? AppError.NotFound($"Device '{query.DeviceId}' is not registered.") : device;
    }
}
