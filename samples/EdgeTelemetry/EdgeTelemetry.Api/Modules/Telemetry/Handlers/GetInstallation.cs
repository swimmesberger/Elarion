using Elarion.Abstractions;
using Elarion.Sql;

namespace EdgeTelemetry.Api.Modules.Telemetry.Handlers;

/// <summary>
/// Where one device hangs: the generated find by key (<c>InstallationRow.ByKey</c>), no statement text in the handler. An
/// unknown id is the declared error <see cref="DeviceNotFound"/>, a case of the result (ADR-0170).
/// </summary>
[Operation("telemetry.installation")]
[HttpEndpoint("devices/{deviceId}")]
public sealed class GetInstallation(ISqlSession db)
    : IHandler<GetInstallation.Query, Result<InstallationRow, DeviceNotFound>> {
    public sealed record Query(string DeviceId) : IQuery;

    public async ValueTask<Result<InstallationRow, DeviceNotFound>> HandleAsync(Query query, CancellationToken ct) {
        var installation = await db.FindAsync(InstallationRow.ByKey(query.DeviceId), ct);
        return installation is null ? new DeviceNotFound(query.DeviceId) : installation;
    }
}

/// <summary>No device is registered under the id.</summary>
[DeclaredError("telemetry.device_not_found", ErrorKind.NotFound, Message = "The device is not registered.")]
public sealed partial record DeviceNotFound(string DeviceId);
