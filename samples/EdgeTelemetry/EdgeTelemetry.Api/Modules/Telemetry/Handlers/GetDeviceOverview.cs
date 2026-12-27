using Elarion.Abstractions;
using Elarion.Devices;
using Elarion.Sql;

namespace EdgeTelemetry.Api.Modules.Telemetry.Handlers;

/// <summary>
/// The screen of one device: where it hangs, how many readings it sent and the latest of each metric. Three reads that do not
/// need each other's answers, so a statement batch sends them in one round trip (ADR-0263); each answers its own type. The
/// latest readings are a declared query, added to the batch as it would be run on the session. The name of the device, whether
/// it is there and the status it reported come from Elarion.Devices.
/// </summary>
[Operation("telemetry.overview")]
[HttpEndpoint("devices/{deviceId}/overview")]
public sealed partial class GetDeviceOverview(ISqlSession db, IDevices devices)
    : IHandler<GetDeviceOverview.Query, Result<GetDeviceOverview.Response, DeviceNotFound>> {
    public sealed record Query(string DeviceId) : IQuery;

    public sealed record Response(
        string Name, DevicePresence Presence, SensorStatus? Status, InstallationRow Installation, long Readings,
        List<ReadingRow> Latest);

    public async ValueTask<Result<Response, DeviceNotFound>> HandleAsync(Query query, CancellationToken ct) {
        var batch = db.CreateBatch();
        var installation = batch.QuerySingleOrDefault<InstallationRow>(
            $"{InstallationRow.Select} WHERE device_id = {query.DeviceId}");
        var readings = batch.QueryValue<long>(
            $"SELECT count(*) FROM {ReadingRow.Table} WHERE device_id = {query.DeviceId}");
        var latest = batch.Add(LatestOfEachMetric(query.DeviceId));
        await batch.RunAsync(ct);

        var device = await devices.FindAsync(query.DeviceId, ct);
        if (installation.Value is not { } row || device is null) return new DeviceNotFound(query.DeviceId);

        var status = await devices.GetStatusAsync<SensorStatus>(query.DeviceId, ct);
        return new Response(device.Name, device.Presence, status?.Value, row, readings.Value, latest.Value);
    }

    [SqlQuery("""
        SELECT DISTINCT ON (metric) device_id, metric, recorded_at, value, meta
        FROM readings
        WHERE device_id = @deviceId
        ORDER BY metric, recorded_at DESC
        """)]
    private static partial SqlQuery<List<ReadingRow>> LatestOfEachMetric(string deviceId);
}
