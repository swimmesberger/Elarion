using Elarion.Abstractions;
using Elarion.Abstractions.Paging;
using Elarion.Paging;
using Elarion.Sql;

namespace EdgeTelemetry.Api.Modules.Telemetry.Handlers;

/// <summary>
/// The device registry as a numbered list (spec 0031): the handler writes the statement, filter and all, and the session
/// counts it, sorts it by the sort the client picked from the keys below and cuts the page out of it. The sort keys
/// name generated sortable columns (<c>DeviceRow.SortBy</c>), so a key can only ever reach a column of the record, and
/// the client's text never reaches the statement.
/// </summary>
[Operation("telemetry.devices")]
[HttpEndpoint("devices")]
[ProducesError(PagingErrorCodes.SortKeyUnknown, ErrorKind.Validation)]
public sealed class ListDevices(ISqlSession db) : IHandler<ListDevices.Query, Result<OffsetPage<DeviceRow>>> {
    public sealed record Query : IQuery, IOffsetPageRequest {
        public DeviceKind? Kind { get; init; }

        public int Page { get; init; } = 1;

        public int Size { get; init; } = 20;

        public string? Sort { get; init; }
    }

    /// <summary>The gateways only: the schema exports it, and a client sends it as a ready-made request.</summary>
    [RequestPreset("gateways")]
    public static readonly Query Gateways = new() { Kind = DeviceKind.Gateway };

    // By name unless the client asks otherwise; the device id breaks ties, so the order is total and no device appears
    // on two pages. The schema exports these keys, and the build checks each column is one of DeviceRow's.
    private static readonly SqlSortMap<DeviceRow> Sort = SqlSortMap<DeviceRow>
        .CreateBuilder("name", DeviceRow.SortBy.Name).ThenBy(DeviceRow.SortBy.DeviceId)
        .Add("kind", DeviceRow.SortBy.Kind).ThenBy(DeviceRow.SortBy.DeviceId)
        .Add("deviceId", DeviceRow.SortBy.DeviceId)
        .Build();

    public async ValueTask<Result<OffsetPage<DeviceRow>>> HandleAsync(Query query, CancellationToken ct) {
        if (Sort.Validate(query.Sort) is { } unknownSort) return unknownSort;

        return query.Kind is { } kind
            ? await db.QueryOffsetPageAsync<DeviceRow>(
                $"{DeviceRow.Select} WHERE kind = {kind}", query, Sort, maxSize: 50, ct)
            : await db.QueryOffsetPageAsync<DeviceRow>($"{DeviceRow.Select}", query, Sort, maxSize: 50, ct);
    }
}
