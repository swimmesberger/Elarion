using Elarion.Abstractions.Identity;

namespace Elarion.Sql;

/// <summary>
/// What an archived row carries beside its columns (ADR-0155): the instant it was archived (<c>archived_at</c>) and
/// the caller who archived it (<c>archived_by</c>), <see langword="null"/> for work that runs without a caller.
/// Rows archived together in one unit of work take one stamp, so they carry the same instant.
/// </summary>
/// <param name="ArchivedAt">The instant of the archiving; stored in UTC.</param>
/// <param name="ArchivedBy">The caller, usually the user id; <see langword="null"/> when there is none.</param>
public readonly record struct SqlArchiveStamp(DateTimeOffset ArchivedAt, string? ArchivedBy) {
    /// <summary>
    /// The stamp of an archiving now, by <paramref name="caller"/>: the time from <paramref name="timeProvider"/>,
    /// the caller's user id when it is authenticated, else no caller.
    /// </summary>
    public static SqlArchiveStamp Of(TimeProvider timeProvider, ICurrentUser? caller) {
        ArgumentNullException.ThrowIfNull(timeProvider);
        return new SqlArchiveStamp(timeProvider.GetUtcNow(), caller is { IsAuthenticated: true } ? caller.UserId : null);
    }
}
