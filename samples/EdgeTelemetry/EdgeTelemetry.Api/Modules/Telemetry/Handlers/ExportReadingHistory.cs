using Elarion.Abstractions;
using Elarion.Sql;

namespace EdgeTelemetry.Api.Modules.Telemetry.Handlers;

/// <summary>
/// A finite, cold export of a device metric's history. Unlike the buffered history query, rows stay on the
/// database reader until the SSE response consumes them — the session's connection stays open for the whole
/// enumeration and is released when the request scope ends. A stream operation: the host maps it, and a caller needs its
/// permission.
/// </summary>
[Operation]
public sealed class ExportReadingHistory(ISqlSession db)
    : IStreamHandler<ExportReadingHistory.Query, ReadingRow> {
    public sealed record Query(string DeviceId, string Metric, int Limit) : IQuery;

    // The checks never await, so the startup stays synchronous and is wrapped once.
    public ValueTask<Result<IAsyncEnumerable<ReadingRow>>> HandleAsync(Query query, CancellationToken ct) {
        return ValueTask.FromResult(Start(query, ct));
    }

    private Result<IAsyncEnumerable<ReadingRow>> Start(Query query, CancellationToken ct) {
        if (string.IsNullOrWhiteSpace(query.DeviceId)) return AppError.Validation("A device id is required.");
        if (string.IsNullOrWhiteSpace(query.Metric)) return AppError.Validation("A metric is required.");
        if (query.Limit is < 1 or > 1_000) return AppError.Validation("Limit must be between 1 and 1000.");

        return Result.Success(db.QueryUnbufferedAsync<ReadingRow>(
            $"""
             {ReadingRow.Select}
             WHERE device_id = {query.DeviceId} AND metric = {query.Metric}
             ORDER BY recorded_at DESC LIMIT {query.Limit}
             """,
            ct));
    }
}
