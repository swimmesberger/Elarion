using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;

namespace Elarion.EntityFrameworkCore.LeasedWork;

/// <summary>
/// Changes when leased work rows that recur are due next (ADR-0132).
/// </summary>
public static class LeasedWorkScheduleExtensions {
    /// <summary>
    /// Brings the next run of <paramref name="rows"/> forward as <paramref name="request"/> says, in one
    /// <c>UPDATE</c>: each row becomes due at the request's time, or its minimum spacing after the row's last attempt
    /// began when that is later. A row already due at or before that time, and a row backing off, is not written.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The statement runs in the caller's transaction when there is one, so the request commits or rolls back with the
    /// change that caused it. It takes no lease and does not touch the lease columns: a row whose retry backoff is the
    /// finalize's visibility deadline stays invisible to the claim until that elapses.
    /// </para>
    /// <para>
    /// <b>A row that is claimed right now is not helped by this call.</b> Its due time lies in the past and its
    /// worker's finalize writes the next one, so a request that arrives during a run must be seen by that finalize:
    /// compute the next due time there from the work that is still waiting (an expression setter, evaluated in the
    /// finalize's own statement), not from the interval alone.
    /// </para>
    /// </remarks>
    /// <param name="rows">The rows to bring forward: the table, filtered to the rows the request is about.</param>
    /// <param name="request">The due column, the time, and the spacing and backoff rule.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <typeparam name="TRow">The leased work row type.</typeparam>
    /// <returns>How many rows became due sooner.</returns>
    /// <exception cref="ArgumentException"><see cref="LeasedWorkBringForward{TRow}.DueAt"/> is not a property of the
    /// row, <see cref="LeasedWorkBringForward{TRow}.MinSpacing"/> is negative, or it is positive without
    /// <see cref="LeasedWorkBringForward{TRow}.LastAttemptAt"/>.</exception>
    public static Task<int> BringForwardAsync<TRow>(
        this IQueryable<TRow> rows,
        LeasedWorkBringForward<TRow> request,
        CancellationToken ct)
        where TRow : class, ILeasedWorkRow {
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(request);
        if (request.MinSpacing < TimeSpan.Zero)
            throw new ArgumentException(
                $"{nameof(LeasedWorkBringForward<TRow>.MinSpacing)} must not be negative.", nameof(request));
        if (request.MinSpacing > TimeSpan.Zero && request.LastAttemptAt is null)
            throw new ArgumentException(
                $"A positive {nameof(LeasedWorkBringForward<TRow>.MinSpacing)} needs " +
                $"{nameof(LeasedWorkBringForward<TRow>.LastAttemptAt)}: the spacing is measured from the start of the " +
                "row's last attempt.", nameof(request));

        var row = request.DueAt.Parameters[0];
        var due = request.DueAt.Body;
        // A non-nullable property reaches a DateTimeOffset? selector through a conversion the compiler adds.
        var column = due is UnaryExpression { NodeType: ExpressionType.Convert } converted ? converted.Operand : due;
        if (column is not MemberExpression { Expression: var owner } || owner != row)
            throw new ArgumentException(
                $"{nameof(LeasedWorkBringForward<TRow>.DueAt)} must select a property of the row " +
                $"(row => row.NextRunAt), but is '{request.DueAt}'.", nameof(request));

        // Locals captured by a lambda, never Expression.Constant: the provider sends them as parameters, so every
        // request shares one query plan and one compiled query.
        var now = request.NowUtc;
        Expression target;
        if (request.LastAttemptAt is { } lastAttemptAt && request.MinSpacing > TimeSpan.Zero) {
            var recently = now - request.MinSpacing;
            var spacingSeconds = request.MinSpacing.TotalSeconds;
            Expression<Func<DateTimeOffset?, DateTimeOffset>> earliest =
                last => last > recently ? last.Value.AddSeconds(spacingSeconds) : now;
            target = Replace(earliest.Body, earliest.Parameters[0],
                Replace(lastAttemptAt.Body, lastAttemptAt.Parameters[0], row));
        }
        else {
            Expression<Func<DateTimeOffset>> atOnce = () => now;
            target = atOnce.Body;
        }

        // Only the rows that become due sooner are written: an unscheduled row, or one due later than the target.
        Expression<Func<DateTimeOffset?, DateTimeOffset, bool>> later = (dueAt, at) => dueAt == null || dueAt > at;
        var sooner = Expression.Lambda<Func<TRow, bool>>(
            Replace(Replace(later.Body, later.Parameters[0], due), later.Parameters[1], target), row);

        if (request.BackingOff is { } backingOff)
            rows = rows.Where(Expression.Lambda<Func<TRow, bool>>(Expression.Not(backingOff.Body), backingOff.Parameters));
        rows = rows.Where(sooner);

        if (column.Type == typeof(DateTimeOffset)) {
            var property = Expression.Lambda<Func<TRow, DateTimeOffset>>(column, row);
            var value = Expression.Lambda<Func<TRow, DateTimeOffset>>(target, row);
            return rows.ExecuteUpdateAsync(setters => setters.SetProperty(property, value), ct);
        }
        else {
            var property = Expression.Lambda<Func<TRow, DateTimeOffset?>>(column, row);
            var value = Expression.Lambda<Func<TRow, DateTimeOffset?>>(
                Expression.Convert(target, typeof(DateTimeOffset?)), row);
            return rows.ExecuteUpdateAsync(setters => setters.SetProperty(property, value), ct);
        }
    }

    private static Expression Replace(Expression body, ParameterExpression parameter, Expression replacement) =>
        new ParameterReplacer(parameter, replacement).Visit(body);

    private sealed class ParameterReplacer(ParameterExpression parameter, Expression replacement) : ExpressionVisitor {
        protected override Expression VisitParameter(ParameterExpression node) =>
            node == parameter ? replacement : node;
    }
}
