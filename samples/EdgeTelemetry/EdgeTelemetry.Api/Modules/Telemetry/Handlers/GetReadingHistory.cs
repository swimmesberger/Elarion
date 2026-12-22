using Elarion.Abstractions;
using Elarion.Sql;

namespace EdgeTelemetry.Api.Modules.Telemetry.Handlers;

/// <summary>Recent history for a device+metric, newest first — a declared query, read into <c>ReadingRow</c>.</summary>
[Operation("telemetry.history")]
public sealed partial class GetReadingHistory(ISqlSession db)
    : IHandler<GetReadingHistory.Query, Result<List<ReadingRow>>> {
    public sealed record Query(string DeviceId, string Metric, int Limit) : IQuery;

    public async ValueTask<Result<List<ReadingRow>>> HandleAsync(Query query, CancellationToken ct) {
        return await RecentAsync(db, query.DeviceId, query.Metric, query.Limit, ct);
    }

    [SqlQuery("""
        SELECT device_id, metric, recorded_at, value, meta FROM readings
        WHERE device_id = @deviceId AND metric = @metric
        ORDER BY recorded_at DESC LIMIT @limit
        """)]
    private static partial Task<List<ReadingRow>> RecentAsync(
        ISqlStatementSession db, string deviceId, string metric, int limit, CancellationToken ct);
}
