using Elarion.Abstractions.Pipeline;
using Microsoft.Extensions.Logging;

namespace Elarion.Sql;

/// <summary>
/// Runs a piece of work once per item, each in a unit of work of its own, so one item that fails does not undo or stop
/// the others: the shape of a background job that walks a list of rows (send each due notice, close each expired
/// period).
/// </summary>
/// <remarks>
/// <para>
/// Call it from a job marked <c>[NoTransaction]</c>, which has no pipeline transaction: one transaction around the whole
/// list would make every item share the fate of the worst one. Per item this method begins a unit of work, runs the work,
/// commits when it returns <see langword="true"/>, and rolls back when it returns <see langword="false"/> (the item no
/// longer needs the work) or throws. A failure is logged with the item and counted; the run goes on. Cancellation is not
/// a failure: it rolls the current item back and is rethrown.
/// </para>
/// <para>
/// It is a method of the unit of work and not of <see cref="ISqlSession"/>, because only the unit of work can begin a
/// transaction: a one-shot session is an <see cref="ISqlSession"/> too and has none. The scope's session is its unit of
/// work (ADR-0142), so the statements the work runs on the injected <see cref="ISqlSession"/>, the framework's stores
/// and every enlisted EF Core context commit with the item. The items run one after another on the scope's one
/// connection, and none gets a service scope of its own: the work would then write through the session it captured, which
/// is not the one the item's transaction is open on.
/// </para>
/// <para>
/// Pass ids and read the row again under its lock inside the work (<c>FindAsync(TaskItem.ByKey(id),
/// RowLockMode.NoKeyUpdate, ct)</c>), because the list was read before the item's transaction began.
/// </para>
/// <para>
/// The method refuses a unit of work that is open already, which the items would share. Inside a command handler that
/// runs in a transaction, dispatch one command per item through <c>IHandlerSender</c> instead.
/// </para>
/// <para>
/// A handler that writes through an EF Core context on the session (<c>AddElarionDbContext</c>) uses this method too: each
/// item's commit saves the context's changes. The method refuses to start while a context has unsaved changes, which the
/// first item would commit. It discards what the contexts track before the first item and after every item, so an entity
/// loaded before the list is detached and an item reads its rows afresh.
/// </para>
/// <para>
/// The method suits many small items that need no retry of their own: a failed item, also one whose transaction the
/// database aborted, waits for the job's next run. When each item needs its own retries and its own error, the job
/// enqueues a job per item instead, keyed by the item's id (<c>[JobKey]</c>) with <c>WhenWaiting.Keep</c>.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// [Job("tasks.dueNotices")]
/// [Schedule(Every = "1h")]
/// [NoTransaction]                                          // each item commits on its own
/// public sealed partial class SendDueNotices(
///     ISqlSession db, IUnitOfWork unitOfWork, TimeProvider clock, ILogger&lt;SendDueNotices&gt; logger)
///     : IHandler&lt;SendDueNotices.Command&gt; {
///     public sealed record Command : ICommand;
///
///     public async ValueTask&lt;Result&gt; HandleAsync(Command command, CancellationToken ct) {
///         var today = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
///
///         var result = await unitOfWork.RunEachInTransactionAsync(await db.RunAsync(Due(today), ct), async (id, ct) =&gt; {
///             var task = await db.FindAsync(TaskItem.ByKey(id), RowLockMode.NoKeyUpdate, ct);
///             if (task is null || task.NotifiedOn is not null) return false;   // gone, or told meanwhile
///             await db.UpdateAsync(TaskItem.ByKey(id), [TaskItem.Set.NotifiedOn(today)], ct);
///             await db.InsertAsync(Notice.TaskDue(task), ct);
///             return true;                                                     // committed together
///         }, logger, ct);
///
///         logger.LogInformation("Due notices: {Committed} sent, {Failed} failed", result.Committed, result.Failed);
///         return Result.Success();
///     }
///
///     [SqlQuery("SELECT id FROM tasks WHERE due_on &lt;= @today AND notified_on IS NULL")]
///     private static partial SqlQuery&lt;List&lt;Guid&gt;&gt; Due(DateOnly today);
/// }
/// </code>
/// </example>
public static class UnitOfWorkEachInTransactionExtensions {
    /// <summary>
    /// Runs <paramref name="work"/> for each of <paramref name="items"/>, in order, each in its own transaction of
    /// <paramref name="unitOfWork"/>.
    /// </summary>
    /// <typeparam name="TItem">The item type; usually a row id. It is logged when its work fails.</typeparam>
    /// <param name="unitOfWork">The scope's unit of work, which is its SQL session.</param>
    /// <param name="items">The items, read completely before the first transaction opens.</param>
    /// <param name="work">
    /// The work for one item. <see langword="true"/> commits; <see langword="false"/> rolls back and counts the item as
    /// skipped. An exception rolls back, is logged and counts the item as failed.
    /// </param>
    /// <param name="logger">Receives one error per failed item.</param>
    /// <param name="ct">Stops the run before the next item, or inside the current one, which then rolls back.</param>
    /// <returns>How many items committed, were skipped and failed.</returns>
    /// <exception cref="InvalidOperationException">
    /// <paramref name="unitOfWork"/> is open already, or an EF Core context on the session has unsaved changes.
    /// </exception>
    public static async Task<EachInTransactionResult> RunEachInTransactionAsync<TItem>(
        this IUnitOfWork unitOfWork,
        IEnumerable<TItem> items,
        Func<TItem, CancellationToken, ValueTask<bool>> work,
        ILogger logger,
        CancellationToken ct = default) {
        ArgumentNullException.ThrowIfNull(unitOfWork);
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(work);
        ArgumentNullException.ThrowIfNull(logger);

        if (unitOfWork.IsOpen)
            throw new InvalidOperationException(
                "RunEachInTransactionAsync opens one transaction per item, but the scope's unit of work already has " +
                "one, which every item would share. Call it outside a transaction (a [NoTransaction] job or command, " +
                "a query), or dispatch one command per item through IHandlerSender.");

        if ((unitOfWork as SqlSession)?.PendingChanges() is { } pending)
            throw new InvalidOperationException(
                $"RunEachInTransactionAsync opens one transaction per item, and {pending} has unsaved changes, which the " +
                "first item would commit. Save them before the list, or make them part of an item's work.");

        return await EachInTransaction.RunAsync(
            items,
            (item, token) => EachInTransaction.RunItemAsync(unitOfWork, item, work, token),
            // Not the run's token: what a cancelled item left in the scope is discarded too.
            () => unitOfWork.ResetAsync(CancellationToken.None),
            logger,
            ct).ConfigureAwait(false);
    }
}
