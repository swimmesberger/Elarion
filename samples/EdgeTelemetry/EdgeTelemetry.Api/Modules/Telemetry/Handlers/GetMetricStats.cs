using Elarion.Abstractions;
using Elarion.Sql;

namespace EdgeTelemetry.Api.Modules.Telemetry.Handlers;

/// <summary>
/// Hourly aggregate — the "full power of SQL" leg: TimescaleDB's <c>time_bucket</c> + plain aggregates
/// stay SQL, and the self-mapping <c>MetricBucket</c> row binds the projection by column name (a
/// <c>[SqlRecord]</c> needs no physical table). The query is declared next to the handler that runs it
/// (<c>[SqlQuery]</c>, ADR-0194): its text is fixed when the project builds, checked against the snapshot's
/// description, and each placeholder binds the parameter of its name. Extension functions need no framework support.
/// </summary>
[Operation("telemetry.stats")]
public sealed partial class GetMetricStats(ISqlSession db, TimeProvider time)
    : IHandler<GetMetricStats.Query, Result<List<MetricBucket>>> {
    public sealed record Query(string DeviceId, string Metric, int Hours) : IQuery;

    public async ValueTask<Result<List<MetricBucket>>> HandleAsync(Query query, CancellationToken ct) {
        return await HourlyAsync(db, query.DeviceId, query.Metric, time.GetUtcNow().AddHours(-query.Hours), ct);
    }

    [SqlQuery("""
        SELECT time_bucket(INTERVAL '1 hour', recorded_at) AS bucket,
               count(*)   AS samples,
               avg(value) AS avg_value,
               min(value) AS min_value,
               max(value) AS max_value
        FROM readings
        WHERE device_id = @deviceId AND metric = @metric AND recorded_at >= @since
        GROUP BY 1
        ORDER BY 1
        """)]
    private static partial Task<List<MetricBucket>> HourlyAsync(
        ISqlStatementSession db, string deviceId, string metric, DateTimeOffset since, CancellationToken ct);
}
