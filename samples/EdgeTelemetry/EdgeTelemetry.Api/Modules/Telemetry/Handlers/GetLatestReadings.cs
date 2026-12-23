using Elarion.Abstractions;
using Elarion.Sql;

namespace EdgeTelemetry.Api.Modules.Telemetry.Handlers;

/// <summary>
/// The latest sample of a metric for each of several devices, one row per device that has one: a declared query
/// (<c>[SqlQuery]</c>, ADR-0194) whose <c>deviceIds</c> is bound as one PostgreSQL array, so its text and its prepared
/// statement are the same for any number of devices, none included.
/// </summary>
[Operation("telemetry.latestOfDevices")]
[HttpEndpoint("readings/latest")]
public sealed partial class GetLatestReadings(ISqlSession db)
    : IHandler<GetLatestReadings.Query, Result<List<ReadingRow>>> {
    public sealed record Query(string Metric, string[] DeviceIds) : IQuery;

    public async ValueTask<Result<List<ReadingRow>>> HandleAsync(Query query, CancellationToken ct) {
        return await LatestAsync(db, query.Metric, query.DeviceIds, ct);
    }

    [SqlQuery("""
        SELECT DISTINCT ON (device_id) device_id, metric, recorded_at, value, meta FROM readings
        WHERE metric = @metric AND device_id = ANY(@deviceIds)
        ORDER BY device_id, recorded_at DESC
        """)]
    private static partial Task<List<ReadingRow>> LatestAsync(
        ISqlStatementSession db, string metric, string[] deviceIds, CancellationToken ct);
}
