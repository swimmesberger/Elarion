using Acme.TimeTracking.Contract;
using Elarion.Abstractions;
using Elarion.Abstractions.Identity;
using Elarion.Abstractions.Paging;
using Elarion.Paging;
using Elarion.Sql;

namespace Acme.TimeTracking.Handlers;

/// <summary>
/// The caller's entries, a page at a time. The session counts the statement, sorts it by a key the client picked from
/// the keys below and cuts the page out of it; a key names a generated sortable column, so the client's text never
/// reaches the statement. Requires <c>timeTracking.listEntries</c>.
/// </summary>
[Operation("timeTracking.listEntries")]
[ProducesError(PagingErrorCodes.SortKeyUnknown, ErrorKind.Validation)]
internal sealed class ListTimeEntries(ISqlSession db, ICurrentUser user)
    : IHandler<ListTimeEntriesQuery, Result<OffsetPage<TimeEntry>>> {
    // Newest day first unless the client asks otherwise; the id breaks ties, so no entry appears on two pages.
    private static readonly SqlSortMap<EntryListRow> Sort = SqlSortMap<EntryListRow>
        .CreateBuilder("day", EntryListRow.SortBy.Day, SortDirection.Descending)
        .ThenBy(EntryListRow.SortBy.Id, SortDirection.Descending)
        .Add("target", EntryListRow.SortBy.TargetName).ThenBy(EntryListRow.SortBy.Id)
        .Add("minutes", EntryListRow.SortBy.Minutes).ThenBy(EntryListRow.SortBy.Id)
        .Build();

    public async ValueTask<Result<OffsetPage<TimeEntry>>> HandleAsync(ListTimeEntriesQuery query, CancellationToken ct) {
        if (Sort.Validate(query.Sort) is { } unknownSort) return unknownSort;

        var page = query.TargetId is { } targetId
            ? await db.QueryOffsetPageAsync<EntryListRow>(
                $"{EntryListRow.Select} WHERE person = {user.UserId} AND target_id = {targetId}", query, Sort,
                maxSize: 100, ct)
            : await db.QueryOffsetPageAsync<EntryListRow>(
                $"{EntryListRow.Select} WHERE person = {user.UserId}", query, Sort, maxSize: 100, ct);

        return page.Map(static row => row.ToEntry());
    }
}
