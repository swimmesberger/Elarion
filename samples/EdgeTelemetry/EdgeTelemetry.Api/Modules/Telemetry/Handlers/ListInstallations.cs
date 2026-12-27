using Elarion.Abstractions;
using Elarion.Abstractions.Paging;
using Elarion.Paging;
using Elarion.Sql;

namespace EdgeTelemetry.Api.Modules.Telemetry.Handlers;

/// <summary>
/// Where the devices hang, as a numbered list (spec 0031): the handler writes the statement, filter and all, and the session
/// counts it, sorts it by the sort the client picked from the keys below and cuts the page out of it. The sort keys
/// name generated sortable columns (<c>InstallationRow.SortBy</c>), so a key can only ever reach a column of the record, and
/// the client's text never reaches the statement. Which devices are there and which are silent is <c>devices.list</c> of the
/// Devices module.
/// </summary>
[Operation("telemetry.installations")]
[HttpEndpoint("devices")]
[ProducesError(PagingErrorCodes.SortKeyUnknown, ErrorKind.Validation)]
public sealed class ListInstallations(ISqlSession db)
    : IHandler<ListInstallations.Query, Result<OffsetPage<InstallationRow>>> {
    public sealed record Query : IQuery, IOffsetPageRequest {
        public Mount? Mount { get; init; }

        public int Page { get; init; } = 1;

        public int Size { get; init; } = 20;

        public string? Sort { get; init; }
    }

    /// <summary>Those outdoors only: the schema exports it, and a client sends it as a ready-made request.</summary>
    [RequestPreset("outdoor")]
    public static readonly Query Outdoor = new() { Mount = Telemetry.Mount.Outdoor };

    // By place unless the client asks otherwise; the device id breaks ties, so the order is total and no device appears
    // on two pages. The schema exports these keys, and the build checks each column is one of InstallationRow's.
    private static readonly SqlSortMap<InstallationRow> Sort = SqlSortMap<InstallationRow>
        .CreateBuilder("place", InstallationRow.SortBy.Place).ThenBy(InstallationRow.SortBy.DeviceId)
        .Add("mount", InstallationRow.SortBy.Mount).ThenBy(InstallationRow.SortBy.DeviceId)
        .Add("deviceId", InstallationRow.SortBy.DeviceId)
        .Build();

    public async ValueTask<Result<OffsetPage<InstallationRow>>> HandleAsync(Query query, CancellationToken ct) {
        if (Sort.Validate(query.Sort) is { } unknownSort) return unknownSort;

        return query.Mount is { } mount
            ? await db.QueryOffsetPageAsync<InstallationRow>(
                $"{InstallationRow.Select} WHERE mount = {mount}", query, Sort, maxSize: 50, ct)
            : await db.QueryOffsetPageAsync<InstallationRow>($"{InstallationRow.Select}", query, Sort, maxSize: 50, ct);
    }
}
