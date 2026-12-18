using Elarion.Abstractions.Coordination;
using Elarion.Abstractions.Pipeline;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Elarion.EntityFrameworkCore.UnitOfWork;

/// <summary>
/// What <see cref="DbContextEachInTransactionExtensions.RunEachInTransactionAsync{TItem}"/> did with its items.
/// </summary>
public readonly record struct EachInTransactionResult {
    /// <summary>Items whose work returned <see langword="true"/> and whose transaction committed.</summary>
    public required int Committed { get; init; }

    /// <summary>Items whose work returned <see langword="false"/>; their transaction rolled back.</summary>
    public required int Skipped { get; init; }

    /// <summary>Items whose work or commit threw; their transaction rolled back and the failure was logged.</summary>
    public required int Failed { get; init; }

    /// <summary>Every item the run reached.</summary>
    public int Total => Committed + Skipped + Failed;
}

/// <summary>
/// Runs a piece of work once per item, each in its own transaction, so one item that fails does not undo or stop the
/// others: the shape of a background job that walks a list of rows (send each due notice, close each expired
/// period).
/// </summary>
/// <remarks>
/// <para>
/// Call it from a job marked <c>[NoTransaction]</c>, which has no pipeline transaction: one transaction around the whole
/// list would make every item share the fate of the worst one. Per item this method opens a transaction (on the scope's SQL session when the context was
/// registered with <c>AddElarionDbContext</c>, so the item's statements on the session commit with it; on the context
/// otherwise), runs the work, saves and commits
/// when the work returns <see langword="true"/>, and rolls back when it returns <see langword="false"/> (the item no
/// longer needs the work) or throws. A failure is logged with the item and counted; the run goes on. Cancellation is
/// not a failure: it rolls the current item back and is rethrown.
/// </para>
/// <para>
/// The context's change tracker is cleared after every item, also a failed one, so an entity one item loaded or added
/// never reaches the next item's save. The work therefore loads what it changes itself — pass ids, not tracked
/// entities — and should check the row again under its lock
/// (<see cref="DbContextLockExtensions.LockRowAsync{TEntity}(DbContext, object, RowLockMode, CancellationToken)"/>),
/// because the list was read before the item's transaction began.
/// </para>
/// <para>
/// The method refuses a context that already has a transaction (the items would share it) or unsaved changes (the
/// first item would commit them, and the clear would drop them). Inside a command handler that runs in a transaction,
/// dispatch one command per item through <c>IHandlerSender</c> instead. Each item runs through the context's execution
/// strategy, so a provider configured to retry transient failures retries the item's whole transaction.
/// </para>
/// <para>
/// The method suits many small items that need no retry of their own: a failed item waits for the job's next run. When
/// each item needs its own retries and its own error, the job enqueues a job per item instead, keyed by the item's id
/// (<c>[JobKey]</c>) with <c>WhenWaiting.Keep</c>, so the next run adds no second job for an item that still waits.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// [Job("tasks.dueNotices")]
/// [Schedule(Every = "1h")]
/// [NoTransaction]                                          // each item commits on its own
/// public sealed class SendDueNotices(AppDbContext db, TimeProvider clock, ILogger&lt;SendDueNotices&gt; logger)
///     : IHandler&lt;SendDueNotices.Command&gt; {
///     public sealed record Command : ICommand;
///
///     public async ValueTask&lt;Result&gt; HandleAsync(Command command, CancellationToken ct) {
///         var today = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
///         var due = await db.Tasks.Where(t =&gt; t.DueOn &lt;= today &amp;&amp; t.NotifiedOn == null).Select(t =&gt; t.Id).ToListAsync(ct);
///
///         var result = await db.RunEachInTransactionAsync(due, async (id, ct) =&gt; {
///             if (!await db.LockRowAsync&lt;TaskItem&gt;(id, RowLockMode.NoKeyUpdate, ct)) return false;
///             var task = await db.Tasks.SingleAsync(t =&gt; t.Id == id, ct);
///             if (task.NotifiedOn is not null) return false;   // told meanwhile
///             task.NotifiedOn = today;
///             db.Notices.Add(Notice.TaskDue(task));
///             return true;                                     // saved and committed together
///         }, logger, ct);
///
///         logger.LogInformation("Due notices: {Committed} sent, {Failed} failed", result.Committed, result.Failed);
///         return Result.Success();
///     }
/// }
/// </code>
/// </example>
public static class DbContextEachInTransactionExtensions {
    private static readonly Action<ILogger, object?, Exception?> ItemFailed = LoggerMessage.Define<object?>(
        LogLevel.Error,
        new EventId(1, "EachInTransactionItemFailed"),
        "The work for item {Item} failed; its transaction was rolled back and the run continues.");

    /// <summary>
    /// Runs <paramref name="work"/> for each of <paramref name="items"/>, in order, each in its own transaction on
    /// <paramref name="db"/>.
    /// </summary>
    /// <typeparam name="TItem">The item type; usually a row id. It is logged when its work fails.</typeparam>
    /// <param name="db">The context the work reads and writes through.</param>
    /// <param name="items">The items, read completely before the first transaction opens.</param>
    /// <param name="work">
    /// The work for one item. <see langword="true"/> saves the context's changes and commits;
    /// <see langword="false"/> rolls back and counts the item as skipped. An exception rolls back, is logged and
    /// counts the item as failed.
    /// </param>
    /// <param name="logger">Receives one error per failed item.</param>
    /// <param name="ct">Stops the run before the next item, or inside the current one, which then rolls back.</param>
    /// <returns>How many items committed, were skipped and failed.</returns>
    /// <exception cref="InvalidOperationException">
    /// <paramref name="db"/> already has a transaction or unsaved changes.
    /// </exception>
    public static async Task<EachInTransactionResult> RunEachInTransactionAsync<TItem>(
        this DbContext db,
        IEnumerable<TItem> items,
        Func<TItem, CancellationToken, ValueTask<bool>> work,
        ILogger logger,
        CancellationToken ct = default) {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(work);
        ArgumentNullException.ThrowIfNull(logger);

        if (db.Database.CurrentTransaction is not null)
            throw new InvalidOperationException(
                "RunEachInTransactionAsync opens one transaction per item, but the context already has one, which " +
                "every item would share. Call it outside a transaction (a [NoTransaction] job or command, a query), or " +
                "dispatch one command per item through IHandlerSender.");
        if (db.ChangeTracker.HasChanges())
            throw new InvalidOperationException(
                "RunEachInTransactionAsync clears the change tracker after every item, but the context has unsaved " +
                "changes, which the first item would commit and the clear would drop. Save or discard them first.");

        // Snapshot: the work may change the rows a deferred query would still be reading.
        var snapshot = items as IReadOnlyCollection<TItem> ?? [.. items];
        var strategy = db.Database.CreateExecutionStrategy();
        int committed = 0, skipped = 0, failed = 0;

        // A context created on the SQL session (AddElarionDbContext) begins each item's transaction on the session,
        // so the item's statements on the session and on every other context of the scope commit with it. A context
        // of its own begins it on the context.
        var unitOfWork = SqlSessionOptionsExtension.Find(db);

        foreach (var item in snapshot) {
            ct.ThrowIfCancellationRequested();
            try {
                var done = unitOfWork is null
                    ? await strategy.ExecuteAsync(
                        (db, work, item),
                        static async (state, token) => {
                            // A retried attempt starts from what is committed, like the first one.
                            state.db.ChangeTracker.Clear();
                            var transaction = await state.db.Database.BeginTransactionAsync(token).ConfigureAwait(false);
                            await using (transaction.ConfigureAwait(false)) {
                                if (!await state.work(state.item, token).ConfigureAwait(false))
                                    return false; // disposing the transaction rolls it back

                                await state.db.SaveChangesAsync(token).ConfigureAwait(false);
                                await transaction.CommitAsync(token).ConfigureAwait(false);
                                return true;
                            }
                        },
                        ct).ConfigureAwait(false)
                    : await strategy.ExecuteAsync(
                        (db, work, item, unitOfWork),
                        static async (state, token) => {
                            state.db.ChangeTracker.Clear();
                            var scope = await state.unitOfWork.BeginAsync(UnitOfWorkOptions.Default, token)
                                .ConfigureAwait(false);
                            await using (scope.ConfigureAwait(false)) {
                                if (!await state.work(state.item, token).ConfigureAwait(false))
                                    return false; // disposing the scope rolls it back

                                // Saves the context's changes (and every other enlisted context's), then commits.
                                await scope.CommitAsync(token).ConfigureAwait(false);
                                return true;
                            }
                        },
                        ct).ConfigureAwait(false);

                if (done) committed++;
                else skipped++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) {
                failed++;
                ItemFailed(logger, item, ex);
            }
            finally {
                db.ChangeTracker.Clear();
            }
        }

        return new EachInTransactionResult { Committed = committed, Skipped = skipped, Failed = failed };
    }
}
