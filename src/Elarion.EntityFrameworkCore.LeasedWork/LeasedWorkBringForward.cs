using System.Linq.Expressions;

namespace Elarion.EntityFrameworkCore.LeasedWork;

/// <summary>
/// One request for <see cref="LeasedWorkScheduleExtensions.BringForwardAsync{TRow}"/>: make rows with a due time of
/// their own due sooner, without letting requests make a worker run more often than <see cref="MinSpacing"/>
/// (ADR-0132).
/// </summary>
/// <remarks>
/// <para>
/// The lease columns say who holds a row and until when; a row that recurs — a mailbox fetched every ten minutes, a
/// feed polled hourly — also has a consumer column that says when it is due next, used in
/// <see cref="LeasedWorkClaim{TRow}.Eligible"/> (<c>row.NextRunAt &lt;= now</c>). A request ("the user changed
/// something, do not wait for the interval") moves that column to the earliest time the spacing allows:
/// </para>
/// <list type="bullet">
/// <item><see cref="NowUtc"/>, or <see cref="MinSpacing"/> after the row's <see cref="LastAttemptAt"/> when that is
/// later — so a burst of requests starts one run per spacing, not one per request;</item>
/// <item>never later than the row was already due: a row due sooner, or overdue, is left alone;</item>
/// <item>never a row matching <see cref="BackingOff"/>.</item>
/// </list>
/// </remarks>
/// <typeparam name="TRow">The leased work row type.</typeparam>
/// <example>
/// <code>
/// // In the command's transaction: every mailbox the command wrote something for is fetched within a minute.
/// await db.Mailboxes.Where(m =&gt; touched.Contains(m.Id)).BringForwardAsync(new LeasedWorkBringForward&lt;Mailbox&gt; {
///     DueAt = m =&gt; m.NextFetchAt,
///     NowUtc = now,
///     LastAttemptAt = m =&gt; m.LastAttemptAt,
///     MinSpacing = TimeSpan.FromMinutes(1),
///     BackingOff = m =&gt; m.ConsecutiveFailures &gt; 0,
/// }, ct);
/// </code>
/// </example>
public sealed record LeasedWorkBringForward<TRow> where TRow : class, ILeasedWorkRow {
    /// <summary>
    /// The consumer's column that says when the row is due next: a mapped <see cref="DateTimeOffset"/> property of the
    /// row, nullable or not (<c>row =&gt; row.NextRunAt</c>). A <see langword="null"/> value means the row is not
    /// scheduled, and the request schedules it.
    /// </summary>
    public required Expression<Func<TRow, DateTimeOffset?>> DueAt { get; init; }

    /// <summary>The current time: the earliest a row becomes due.</summary>
    public required DateTimeOffset NowUtc { get; init; }

    /// <summary>
    /// When the row's last attempt began — the column <see cref="LeasedWorkClaim{TRow}.OnClaim"/> stamps
    /// (<c>s.SetProperty(row =&gt; row.LastAttemptAt, now)</c>). Required with a positive <see cref="MinSpacing"/>; a
    /// row that was never attempted (<see langword="null"/>) becomes due at <see cref="NowUtc"/>.
    /// </summary>
    public Expression<Func<TRow, DateTimeOffset?>>? LastAttemptAt { get; init; }

    /// <summary>
    /// The least time from the start of one attempt to the next one a request brings forward. Zero (the default)
    /// makes every row due at <see cref="NowUtc"/>.
    /// </summary>
    public TimeSpan MinSpacing { get; init; }

    /// <summary>
    /// The rows a request must leave alone because they wait out a retry backoff the due column itself carries —
    /// typically <c>row =&gt; row.ConsecutiveFailures &gt; 0</c>. <see langword="null"/> excludes none.
    /// </summary>
    /// <remarks>
    /// A backoff written as the finalize's visibility deadline (<see cref="LeasedWorkFinalize{TRow}.VisibleAfterUtc"/>)
    /// needs no predicate here: the claim does not take the row before it, however soon the row is due.
    /// </remarks>
    public Expression<Func<TRow, bool>>? BackingOff { get; init; }
}
