using Elarion.Abstractions;
using Elarion.Abstractions.Paging;
using Elarion.Paging;
using Elarion.Sql;

namespace EdgeTelemetry.Api.Modules.Telemetry.Handlers;

/// <summary>
/// A device's readings of one metric as a feed, newest first (spec 0031): a keyset page, so the next page seeks past
/// the last reading the client saw instead of counting the rows before it, and a reading ingested meanwhile neither
/// repeats nor skips a row. Within one device and metric the primary key makes the instant unique, so it orders the
/// feed alone. A cursor the list did not hand out is the declared error <see cref="CursorMalformed"/> (ADR-0170).
/// </summary>
[Operation("telemetry.readings")]
[HttpEndpoint("devices/{deviceId}/readings")]
public sealed class ListReadings(ISqlSession db) : IHandler<ListReadings.Query, Result<Page<ReadingRow>, CursorMalformed>> {
    public sealed record Query : IQuery, IKeysetPageRequest {
        public required string DeviceId { get; init; }

        public required string Metric { get; init; }

        public string? After { get; init; }

        public string? Before { get; init; }

        public int Size { get; init; } = 20;
    }

    private static readonly SqlSortMap<ReadingRow> Sort = SqlSortMap<ReadingRow>
        .CreateBuilder("recordedAt", ReadingRow.SortBy.RecordedAt, SortDirection.Descending)
        .MaxLevels(1)
        .Build();

    public async ValueTask<Result<Page<ReadingRow>, CursorMalformed>> HandleAsync(Query query, CancellationToken ct) {
        try {
            return await db.QueryKeysetPageAsync<ReadingRow>(
                $"{ReadingRow.Select} WHERE device_id = {query.DeviceId} AND metric = {query.Metric}",
                query, Sort, cancellationToken: ct);
        }
        catch (MalformedCursorException) {
            // A cursor of another list, or one a client edited: its own error, not a silent first page.
            return new CursorMalformed();
        }
    }
}

/// <summary>The page cursor is of another list, or a client edited it: its own error, not a silent first page.</summary>
[DeclaredError("telemetry.cursor_malformed", ErrorKind.Validation, Message = "The page cursor is not valid for this list.")]
public sealed partial record CursorMalformed;
