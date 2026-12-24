using Elarion.Abstractions;
using Elarion.Sql;

namespace EdgeTelemetry.Api.Modules.Telemetry.Handlers;

/// <summary>
/// The screen of one device: its row, how many readings it sent and the latest of each metric. Three reads that do not
/// need each other's answers, so a statement batch sends them in one round trip (ADR-0263); each answers its own type. The
/// latest readings are a declared query, which joins the batch because its method takes one.
/// </summary>
[Operation("telemetry.overview")]
[HttpEndpoint("devices/{deviceId}/overview")]
public sealed partial class GetDeviceOverview(ISqlSession db)
    : IHandler<GetDeviceOverview.Query, Result<GetDeviceOverview.Response, DeviceNotFound>> {
    public sealed record Query(string DeviceId) : IQuery;

    public sealed record Response(DeviceRow Device, long Readings, List<ReadingRow> Latest);

    public async ValueTask<Result<Response, DeviceNotFound>> HandleAsync(Query query, CancellationToken ct) {
        var batch = db.CreateBatch();
        var device = batch.QuerySingleOrDefault<DeviceRow>($"{DeviceRow.Select} WHERE device_id = {query.DeviceId}");
        var readings = batch.QueryValue<long>(
            $"SELECT count(*) FROM {ReadingRow.Table} WHERE device_id = {query.DeviceId}");
        var latest = LatestOfEachMetric(batch, query.DeviceId);
        await batch.RunAsync(ct);

        return device.Value is { } row
            ? new Response(row, readings.Value, latest.Value)
            : new DeviceNotFound(query.DeviceId);
    }

    [SqlQuery("""
        SELECT DISTINCT ON (metric) device_id, metric, recorded_at, value, meta
        FROM readings
        WHERE device_id = @deviceId
        ORDER BY metric, recorded_at DESC
        """)]
    private static partial SqlBatchResult<List<ReadingRow>> LatestOfEachMetric(SqlBatch batch, string deviceId);
}
